using ZoneTree.Sql.Storage;
using ZoneTree.Transactional.Versioning;

namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>
/// Checkpoints move the records in memory to disk: by ZoneTree's periodic compaction in the background for a
/// writable database on disk, and at once with PRAGMA wal_checkpoint.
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

  /// <summary>Opens with periodic compaction every <paramref name="interval"/>; zero turns it off.</summary>
  ZoneTreeSqlDatabase Open(TimeSpan? interval = null, bool readOnly = false)
  {
    var options = new ZoneTreeSqlOptions { DataDirectory = root, ReadOnly = readOnly };
    if (interval is { } every)
    {
      options.MaintainerOptions.EnablePeriodicCompaction = every != TimeSpan.Zero;
      options.MaintainerOptions.PeriodicCompactionInterval = every;
    }
    return ZoneTreeSqlDatabase.Open(options);
  }

  /// <summary>The interval both maintainers compact at, or zero when neither does.</summary>
  static TimeSpan Interval(ZoneTreeSqlDatabase db)
  {
    TimeSpan Of(ZoneTree.IMaintainer m) => m.EnablePeriodicCompaction ? m.PeriodicCompactionInterval : TimeSpan.Zero;
    var data = Of(db.Store.DataMaintainer);
    Assert.That(Of(db.Store.SystemMaintainer), Is.EqualTo(data), "Both trees compact alike.");
    return data;
  }

  static void Load(ZoneTreeSqlSession session, int rows)
  {
    session.Execute("CREATE TABLE IF NOT EXISTS t (id INTEGER PRIMARY KEY, name TEXT)");
    session.Execute($"INSERT INTO t (name) SELECT 'row ' || value FROM generate_series(1, {rows})");
  }

  [Test]
  public void TheIntervalIsAnHourByDefaultForAWritableDatabaseOnDiskOnly()
  {
    var defaults = new ZoneTreeSqlOptions().MaintainerOptions;
    Assert.That((defaults.EnablePeriodicCompaction, defaults.PeriodicCompactionInterval), Is.EqualTo((true, TimeSpan.FromMinutes(60))));
    using (var db = Open())
    {
      Assert.That(Interval(db), Is.EqualTo(TimeSpan.FromMinutes(60)));
      using var session = db.OpenSession();
      Load(session, 10);
    }
    using (var db = Open(TimeSpan.FromSeconds(90)))
      Assert.That(Interval(db), Is.EqualTo(TimeSpan.FromSeconds(90)));
    using (var db = Open(TimeSpan.Zero))
      Assert.That(Interval(db), Is.EqualTo(TimeSpan.Zero), "Turned off.");
    using (var db = Open(readOnly: true))
      Assert.That(Interval(db), Is.EqualTo(TimeSpan.Zero), "A read-only database holds nothing in memory.");
    using (var db = ZoneTreeSqlDatabase.OpenInMemory())
      Assert.That(Interval(db), Is.EqualTo(TimeSpan.Zero), "An in-memory database has no disk to move to.");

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
  public void PointWritesAfterCheckpointKeepLaterChangesAndNeverResurrectDeletedRows()
  {
    using var db = Open(TimeSpan.Zero);
    using var a = db.OpenSession();
    using var b = db.OpenSession();
    a.Execute("""
        CREATE TABLE t(id INTEGER PRIMARY KEY, n INTEGER, label TEXT UNIQUE);
        CREATE INDEX ix ON t(n);
        INSERT INTO t SELECT value, value, 'k' || value FROM generate_series(1, 3000);
        """);
    db.Checkpoint();
    var settled = db.Store.RowCache.Commits.Settled;
    Assert.That(settled, Is.Not.Null);
    var table = db.Catalog.Tables["t"];
    var probe = new RowidProbe(new TableCodec(table));
    var key = TableCodec.RowidKey(new KeyBuilder(), table.StorageId, 17);
    var tree = db.Store.Tree;
    bool CanRead() => settled.TryRead(tree, tree.Maintenance.LastCommitTimestamp, probe, in key, out _);
    Assert.That(CanRead(), Is.True);
    using var update = a.Prepare("UPDATE t SET n=? WHERE id=?");
    long Set(long id, long value)
    {
      update.Bind(1, value);
      update.Bind(2, id);
      return update.Execute();
    }

    Assert.That(Set(17, 17), Is.EqualTo(1));
    b.Execute("UPDATE t SET label='changed' WHERE id=17");
    Assert.That(CanRead(), Is.False);
    Assert.That(Set(17, 17), Is.EqualTo(1));
    Assert.That(Set(17, -17), Is.EqualTo(1));
    Assert.That(b.ExecuteScalar("SELECT label FROM t INDEXED BY ix WHERE n=-17"), Is.EqualTo("changed"));
    b.Execute("DELETE FROM t WHERE id=18");
    Assert.That(Set(18, -18), Is.Zero);
    b.Execute("INSERT INTO t VALUES (18, 180, 'replacement')");
    Assert.That(Set(18, -18), Is.EqualTo(1));
    Assert.That(a.ExecuteScalar("SELECT label FROM t WHERE n=-18"), Is.EqualTo("replacement"));
    b.Execute("BEGIN; UPDATE t SET n=400 WHERE id=19; ROLLBACK");
    Assert.That(Set(19, -19), Is.EqualTo(1));
    db.Checkpoint();
    Assert.That(Set(20, -20), Is.EqualTo(1));
    b.Execute("UPDATE t SET n=n+1 WHERE id>2000");
    Assert.That(db.Store.RowCache.Commits.Settled, Is.Null);
    Assert.That(Set(2100, -2100), Is.EqualTo(1));
    Assert.That(a.ExecuteScalar("PRAGMA integrity_check"), Is.EqualTo("ok"));
  }

  [Test]
  public void AWriteUsingTheSettledRowStillConflictsWithAConcurrentChange()
  {
    using var db = Open(TimeSpan.Zero);
    using var a = db.OpenSession();
    Load(a, 2000);
    db.Checkpoint();
    var table = db.Catalog.Tables["t"];
    var key = TableCodec.RowidKey(new KeyBuilder(), table.StorageId, 20);
    var probe = new RowidProbe(new TableCodec(table));
    using var tx = new Transactions.Transaction(db.Store, false, false, false);
    Assert.That(tx.TryGetWriteTarget(in key, probe, out var stored, out var fromCheckpoint), Is.True);
    Assert.That(fromCheckpoint, Is.True);
    a.Execute("UPDATE t SET name='later' WHERE id=20");
    var ex = Assert.Throws<ZoneTreeSqlException>(() => tx.Delete(in key, stored));
    Assert.That(ex.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Busy));
    tx.Rollback();
    using var next = new Transactions.Transaction(db.Store, false, false, false);
    Assert.That(next.TryGetWriteTarget(in key, probe, out _, out fromCheckpoint), Is.True);
    Assert.That(fromCheckpoint, Is.False);
    Assert.That(a.ExecuteScalar("SELECT name FROM t WHERE id=20"), Is.EqualTo("later"));
  }

  [Test]
  public void IndexRangeFetchesAcrossGapsAndChangesRespectTheReadersSnapshot()
  {
    using var db = Open(TimeSpan.Zero);
    using var reader = db.OpenSession();
    using var writer = db.OpenSession();
    writer.Execute("""
        CREATE TABLE t(id INTEGER PRIMARY KEY, grp INTEGER, payload INTEGER);
        CREATE INDEX ix ON t(grp);
        INSERT INTO t VALUES (0, 0, 900);
        INSERT INTO t SELECT value, value % 10, value * 7 FROM generate_series(1, 2000) WHERE value<>910;
        """);
    db.Checkpoint();
    using var range = reader.Prepare("SELECT id, payload FROM t INDEXED BY ix WHERE grp=? ORDER BY id");
    long Sum(long group)
    {
      range.Bind(1, group);
      long result = 0;
      while (range.Step())
        result += range.GetInt64(0) + range.GetInt64(1);
      range.Reset();
      return result;
    }
    reader.Execute("BEGIN READ ONLY");
    var before = 8L * (10 * 200 * 201 / 2 - 910) + 900;
    Assert.That(Sum(1), Is.EqualTo(8L * (10 * 199 * 200 / 2 + 200)));
    Assert.That(Sum(0), Is.EqualTo(before));
    writer.Execute("UPDATE t SET payload=-1 WHERE id=400; DELETE FROM t WHERE id=500; INSERT INTO t VALUES(910,0,1)");
    Assert.That(Sum(0), Is.EqualTo(before));
    reader.Execute("COMMIT");
    Assert.That(Sum(0), Is.EqualTo(before - 2801 - 4000 + 911));
    reader.Execute("BEGIN; UPDATE t SET payload=payload+100 WHERE id=910");
    Assert.That(Sum(0), Is.EqualTo(before - 2801 - 4000 + 1011));
    reader.Execute("ROLLBACK");
  }

  [Test]
  public void IndexRangesAfterSmallCommitsReadEachRowsVisibleVersion()
  {
    using var db = Open(TimeSpan.Zero);
    using var reader = db.OpenSession();
    using var writer = db.OpenSession();
    writer.Execute("""
        CREATE TABLE t(id INTEGER PRIMARY KEY, grp INTEGER, payload INTEGER);
        CREATE INDEX ix ON t(grp);
        INSERT INTO t SELECT value, value%3, value*7 FROM generate_series(1,3000);
        """);
    db.Checkpoint();
    writer.Execute("UPDATE t SET payload=-10 WHERE id=10");
    Assert.That(db.Store.RowCache.Commits.Settled, Is.Not.Null);
    reader.Execute("BEGIN READ ONLY");
    const string sql = "SELECT id,payload FROM t INDEXED BY ix WHERE grp=1 AND id BETWEEN 7 AND 22 ORDER BY id";
    static List<(long, long)> Rows(ZoneTreeSqlSession session)
    {
      using var q = session.Prepare(sql);
      var rows = new List<(long, long)>();
      while (q.Step())
        rows.Add((q.GetInt64(0), q.GetInt64(1)));
      return rows;
    }
    (long, long)[] original = [(7, 49), (10, -10), (13, 91), (16, 112), (19, 133), (22, 154)];
    Assert.That(Rows(reader), Is.EqualTo(original));
    writer.Execute("""
        UPDATE t SET payload=-7 WHERE id=7;
        DELETE FROM t WHERE id IN (13,16);
        INSERT INTO t VALUES(16,1,1600);
        UPDATE t SET grp=1 WHERE id=17;
        UPDATE t SET grp=2 WHERE id=19;
        """);
    Assert.That(db.Store.RowCache.Commits.Settled, Is.Not.Null);
    (long, long)[] updated = [(7, -7), (10, -10), (16, 1600), (17, 119), (22, 154)];
    Assert.That(Rows(writer), Is.EqualTo(updated));
    Assert.That(Rows(reader), Is.EqualTo(original));
    reader.Execute("COMMIT");
    Assert.That(Rows(reader), Is.EqualTo(updated));
    db.Checkpoint();
    Assert.That(Rows(reader), Is.EqualTo(updated));
  }

  [Test]
  public void PlainIndexEntriesReadFromDiskShareTheEmptyValue()
  {
    using var db = Open(TimeSpan.Zero);
    using var s = db.OpenSession();
    s.Execute("""
        CREATE TABLE t(id INTEGER PRIMARY KEY, n INTEGER, label TEXT);
        CREATE INDEX ix ON t(n);
        CREATE UNIQUE INDEX ux ON t(label);
        INSERT INTO t VALUES (1, 10, 'a'), (2, 10, NULL), (3, 30, 'c');
        """);
    db.Checkpoint();
    var table = db.Catalog.Tables["t"];
    var codec = new TableCodec(table);
    long plain = table.Indexes.Single(i => i.Name == "ix").StorageId;
    long unique = table.Indexes.Single(i => i.Name == "ux").StorageId;
    var storage = db.Store.Tree.Maintenance.ZoneTree.Maintenance;
    Assert.That(storage.InMemoryRecordCount, Is.Zero);
    var segment = storage.DiskSegment;
    var values = new Dictionary<long, List<byte[]>> { [plain] = [], [unique] = [] };
    segment.AttachIterator();
    try
    {
      for (var position = 0L; position < segment.Length; ++position)
      {
        segment.GetEntry(position, out var key, out var record);
        if (key.Kind != VersionedKeyKind.Data || record.Kind != VersionedValueKind.Value)
          continue;
        var bytes = codec.KeyBytes(in key.Key, out var length);
        var reader = new KeyReader(bytes, 0, length);
        if (values.TryGetValue(reader.ReadInt64(), out var list))
          list.Add(record.Value);
      }
    }
    finally
    {
      segment.DetachIterator();
    }
    // Plain entries, including a unique index's entry with a NULL, read back as
    // the shared empty array. Other unique entries keep the row key.
    Assert.That(values[plain], Has.Count.EqualTo(3));
    Assert.That(values[plain], Has.All.SameAs(Array.Empty<byte>()));
    Assert.That(values[unique].Count(v => ReferenceEquals(v, Array.Empty<byte>())), Is.EqualTo(1));
    Assert.That(values[unique].Count(v => v.Length > 1 && v[0] == 1), Is.EqualTo(2));
    Assert.That(s.ExecuteScalar("SELECT count(*) FROM t INDEXED BY ix WHERE n = 10"), Is.EqualTo(2L));
    Assert.That(s.ExecuteScalar("SELECT id FROM t WHERE label = 'c'"), Is.EqualTo(3L));
    Assert.That(s.ExecuteScalar("PRAGMA integrity_check"), Is.EqualTo("ok"));
  }

  [Test]
  public void RowidPositionsAreOnlyHintsForTheCommittedWriter()
  {
    using var db = Open(TimeSpan.Zero);
    using var session = db.OpenSession();
    session.Execute("CREATE TABLE t(id INTEGER PRIMARY KEY, name TEXT)");
    session.Execute("INSERT INTO t VALUES (0, 'older writer')");
    session.Execute("BEGIN");
    session.Execute("INSERT INTO t SELECT value, 'row ' || value FROM generate_series(1, 2000)");
    session.Execute("INSERT INTO t VALUES (2002, 'after gap')");
    session.Execute("UPDATE t SET name = 'last write' WHERE id = 2");
    session.Execute("COMMIT");
    var table = db.Catalog.Tables["t"];
    var storage = db.Store.Tree.Maintenance.ZoneTree.Maintenance;
    var commit = db.Store.RowCache.LastBulkCommit;
    Assert.That(commit, Is.Not.Null);
    var builder = new KeyBuilder();
    StoreKey Key(long id) => TableCodec.RowidKey(builder, table.StorageId, id);
    var probe = new RowidProbe(new TableCodec(table));
    Assert.That(RowidProbe.TryLease(storage), Is.Null);
    db.Checkpoint();
    var segment = RowidProbe.TryLease(storage);
    Assert.That(segment, Is.Not.Null);
    try
    {
      using var reader = db.Store.Tree.BeginReadOnlyTransaction();
      Assert.That(reader.SnapshotTimestamp, Is.EqualTo(commit.Timestamp));
      foreach (var id in new long[] { 1, 2000, 256, 2 })
      {
        var key = Key(id);
        Assert.That(probe.TryRead(segment, commit, in key, out var value), Is.True);
        Assert.That(reader.TryGet(in key, out var expected), Is.True);
        Assert.That(value, Is.EqualTo(expected));
      }
      Assert.That(probe.TryRead(segment, commit, Key(long.MaxValue), out _), Is.False);
      Assert.That(probe.TryRead(segment, commit, Key(2001), out _), Is.False);
      probe = new RowidProbe(new TableCodec(table));
      Assert.That(probe.TryRead(segment, commit, Key(1), out _), Is.True);
      Assert.That(probe.TryRead(segment, commit, Key(0), out _), Is.False);
    }
    finally
    {
      segment.DetachIterator();
    }
    Assert.That(session.ExecuteScalar("SELECT name FROM t WHERE id = 2002"), Is.EqualTo("after gap"));
  }

  [Test]
  public void PointLookupsShareAndReleaseTheSnapshotsSegmentLease()
  {
    using var db = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions
    {
      DataDirectory = root,
      DiskSegmentOptions = { Mode = Options.DiskSegmentMode.SingleDiskSegment },
    });
    using var session = db.OpenSession();
    Load(session, 3000);
    db.Checkpoint();
    var segment = (ZoneTree.Segments.Disk.DiskSegment<VersionedKey<StoreKey>, VersionedValue<byte[]>>)
        db.Store.Tree.Maintenance.ZoneTree.Maintenance.DiskSegment;
    Assert.That(segment.IteratorReaderCount, Is.Zero);
    const string sql = "SELECT name FROM t WHERE id = ?";
    Assert.That(session.ExecuteScalar(sql, 1), Is.EqualTo("row 1"));
    Assert.That(session.ExecuteScalar(sql, 3000), Is.EqualTo("row 3000"));
    Assert.That(segment.IteratorReaderCount, Is.EqualTo(1));
    session.ReleaseCachedSnapshot();
    Assert.That(segment.IteratorReaderCount, Is.Zero);
    session.Execute("BEGIN READ ONLY");
    Assert.That(session.ExecuteScalar(sql, 2), Is.EqualTo("row 2"));
    Assert.That(segment.IteratorReaderCount, Is.EqualTo(1));
    session.Execute("ROLLBACK");
    Assert.That(segment.IteratorReaderCount, Is.Zero);
  }

  [Test]
  public void ReusedRowidLookupsRespectSnapshotsWritesRollbackAndSegmentReplacement()
  {
    using var db = Open(TimeSpan.Zero);
    using var session = db.OpenSession();
    using var other = db.OpenSession();
    Load(session, 3000);
    db.Checkpoint();
    using var point = session.Prepare("SELECT name FROM t WHERE id = ?");
    string Name(long id)
    {
      point.Bind(1, id);
      var name = point.Step() ? point.GetString(0) : null;
      point.Reset();
      return name;
    }
    session.Execute("BEGIN READ ONLY");
    Assert.That(Name(1), Is.EqualTo("row 1"));
    other.Execute("UPDATE t SET name = 'new' WHERE id = 42");
    other.Execute("DELETE FROM t WHERE id = 43");
    Assert.That(Name(42), Is.EqualTo("row 42"));
    db.Checkpoint();
    Assert.That(Name(43), Is.EqualTo("row 43"));
    session.Execute("COMMIT");
    Assert.That(Name(42), Is.EqualTo("new"));
    Assert.That(Name(43), Is.Null);
    session.Execute("BEGIN");
    session.Execute("UPDATE t SET name = 'uncommitted'");
    Assert.That(Name(42), Is.EqualTo("uncommitted"));
    session.Execute("ROLLBACK");
    Assert.That(Name(42), Is.EqualTo("new"));
    Assert.That(Name(3000), Is.EqualTo("row 3000"));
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
