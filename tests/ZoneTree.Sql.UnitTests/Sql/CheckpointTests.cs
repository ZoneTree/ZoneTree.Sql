namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>
/// Checkpoints move the records in memory to disk: every CheckpointInterval in the background for a writable
/// database on disk, and at once with PRAGMA wal_checkpoint.
/// </summary>
public sealed class CheckpointTests
{
  string root;

  [SetUp]
  public void CreateDirectory() =>
      root = Path.Combine(Path.GetTempPath(), "ztsql-checkpoint-" + Guid.NewGuid().ToString("N"));

  [TearDown]
  public void DeleteDirectory()
  {
    if (Directory.Exists(root))
      Directory.Delete(root, true);
  }

  ZoneTreeSqlDatabase Open(TimeSpan? interval = null, bool readOnly = false) =>
      ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions
      {
        DataDirectory = root,
        CheckpointInterval = interval ?? new ZoneTreeSqlOptions().CheckpointInterval,
        ReadOnly = readOnly,
      });

  static void Load(ZoneTreeSqlSession session, int rows)
  {
    session.Execute("CREATE TABLE IF NOT EXISTS t (id INTEGER PRIMARY KEY, name TEXT)");
    session.Execute($"INSERT INTO t (name) SELECT 'row ' || value FROM generate_series(1, {rows})");
  }

  [Test]
  public void TheIntervalIsAnHourByDefaultForAWritableDatabaseOnDiskOnly()
  {
    Assert.That(new ZoneTreeSqlOptions().CheckpointInterval, Is.EqualTo(TimeSpan.FromMinutes(60)));
    using (var db = Open())
    {
      Assert.That(db.Store.CheckpointInterval, Is.EqualTo(TimeSpan.FromMinutes(60)));
      using var session = db.OpenSession();
      Load(session, 10);
    }
    using (var db = Open(TimeSpan.FromSeconds(90)))
      Assert.That(db.Store.CheckpointInterval, Is.EqualTo(TimeSpan.FromSeconds(90)));
    using (var db = Open(TimeSpan.Zero))
      Assert.That(db.Store.CheckpointInterval, Is.EqualTo(TimeSpan.Zero), "Zero turns them off.");
    using (var db = Open(readOnly: true))
      Assert.That(db.Store.CheckpointInterval, Is.EqualTo(TimeSpan.Zero), "A read-only database holds nothing in memory.");
    using (var db = ZoneTreeSqlDatabase.OpenInMemory())
      Assert.That(db.Store.CheckpointInterval, Is.EqualTo(TimeSpan.Zero), "An in-memory database has no disk to move to.");

    Assert.Throws<ArgumentOutOfRangeException>(() => Open(TimeSpan.FromMilliseconds(-1)));
    Assert.Throws<ArgumentOutOfRangeException>(() => Open(TimeSpan.FromMilliseconds(int.MaxValue + 1L)));
  }

  [Test]
  public void PeriodicCheckpointsMoveTheRecordsInMemoryToDisk()
  {
    using var db = Open(TimeSpan.FromMilliseconds(50));
    using var session = db.OpenSession();
    Load(session, 1000);
    Assert.That(SpinWait.SpinUntil(() => db.Store.InMemoryRecordCount == 0, TimeSpan.FromSeconds(30)), Is.True);
    Assert.That(session.ExecuteScalar("SELECT count(*) FROM t"), Is.EqualTo(1000L));
    session.Execute("UPDATE t SET name = 'again' WHERE id <= 10");
    Assert.That(SpinWait.SpinUntil(() => db.Store.InMemoryRecordCount == 0, TimeSpan.FromSeconds(30)), Is.True, "And again.");
    Assert.That(session.ExecuteScalar("SELECT count(*) FROM t WHERE name = 'again'"), Is.EqualTo(10L));
  }

  [Test]
  public void WalCheckpointMovesThemAtOnce()
  {
    using var db = Open(TimeSpan.Zero);
    using var session = db.OpenSession();
    Load(session, 500);
    var before = db.Store.InMemoryRecordCount;
    Assert.That(before, Is.Positive);

    using (var full = session.Prepare("PRAGMA wal_checkpoint(FULL)"))
    {
      Assert.That(full.Step(), Is.True);
      Assert.That((full.GetName(0), full.GetName(1), full.GetName(2)), Is.EqualTo(("busy", "log", "checkpointed")));
      Assert.That((full.GetInt64(0), full.GetInt64(1), full.GetInt64(2)), Is.EqualTo((0L, before, before)), "FULL waits for the merges.");
      Assert.That(full.Step(), Is.False);
    }
    Assert.That(db.Store.InMemoryRecordCount, Is.Zero);
    Assert.That(session.ExecuteScalar("PRAGMA wal_checkpoint(TRUNCATE)"), Is.EqualTo(0L), "Nothing in memory: busy 0.");

    // PASSIVE, the default, starts the move and returns.
    Load(session, 200);
    using (var passive = session.Prepare("PRAGMA wal_checkpoint"))
    {
      Assert.That(passive.Step(), Is.True);
      var (busy, log, checkpointed) = (passive.GetInt64(0), passive.GetInt64(1), passive.GetInt64(2));
      Assert.That(busy, Is.Zero);
      Assert.That(log, Is.Positive, "The records in memory when it ran.");
      Assert.That(checkpointed, Is.InRange(0L, log), "Those on disk by then: the merge goes on without it.");
    }
    Assert.That(SpinWait.SpinUntil(() => db.Store.InMemoryRecordCount == 0, TimeSpan.FromSeconds(30)), Is.True);
    session.Execute("PRAGMA wal_checkpoint(restart)");
    Assert.That(session.ExecuteScalar("SELECT count(*) FROM t"), Is.EqualTo(700L));

    var e = Assert.Throws<ZoneTreeSqlException>(() => session.Execute("PRAGMA wal_checkpoint(SOMETIMES)"));
    Assert.That(e.Message, Is.EqualTo("invalid wal_checkpoint mode: SOMETIMES"));
  }

  [Test]
  public void WalCheckpointNeedsAWritableDatabaseAndDatabaseSettings()
  {
    using (var db = Open(TimeSpan.Zero))
    {
      using var session = db.OpenSession();
      Load(session, 10);
      session.Restrictions = new ZoneTreeSqlRestrictions { NoDatabaseSettings = true };
      foreach (var sql in new[] { "PRAGMA wal_checkpoint", "PRAGMA wal_checkpoint(FULL)" })
      {
        var e = Assert.Throws<ZoneTreeSqlException>(() => session.Execute(sql), sql);
        Assert.That((e.Code, e.Message), Is.EqualTo((ZoneTreeSqlErrorCode.Auth, "not authorized: PRAGMA wal_checkpoint moves the whole database's records in memory to disk")));
      }
      session.Restrictions = null;
      // A read-only session of a writable database checkpoints it: a checkpoint changes no row.
      session.ReadOnly = true;
      session.Execute("PRAGMA wal_checkpoint(FULL)");
    }
    using (var db = Open(readOnly: true))
    {
      using var session = db.OpenSession();
      var e = Assert.Throws<ZoneTreeSqlException>(() => session.Execute("PRAGMA wal_checkpoint"));
      Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.ReadOnly));
    }
  }
}
