namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>
/// Large transactions on a database with a write ahead log: their writes go through the
/// write-behind workers into ZoneTree's batched writes, and must survive a reopen.
/// </summary>
public sealed class BatchedWriteTests
{
  string root;

  [SetUp]
  public void CreateDirectory() =>
      root = Path.Combine(Path.GetTempPath(), "ztsql-batched-" + Guid.NewGuid().ToString("N"));

  [TearDown]
  public void DeleteDirectory()
  {
    if (Directory.Exists(root))
      Directory.Delete(root, true);
  }

  ZoneTreeSqlDatabase Open(SynchronousMode mode) =>
      ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { DataDirectory = root, Synchronous = mode });

  const int Rows = 30_000;

  [TestCase(true)]
  [TestCase(false)]
  public void UniqueInsertsAcrossCommitsSeeAllCommittedKeys(bool bulk)
  {
    using var db = Open(SynchronousMode.Normal);
    using var a = db.OpenSession();
    using var b = db.OpenSession();
    a.Execute("CREATE TABLE t(id INTEGER PRIMARY KEY, code TEXT NOT NULL UNIQUE)");
    if (bulk)
      a.Execute("INSERT INTO t SELECT value, 'k' || value FROM generate_series(1, 6000)");
    else
    {
      using var insert = a.Prepare("INSERT INTO t(code) VALUES(?)");
      for (var i = 1; i <= 1500; ++i)
      {
        insert.Bind(1, "k" + i);
        insert.Execute();
      }
    }
    a.Execute("PRAGMA wal_checkpoint(TRUNCATE)");
    b.Execute("INSERT INTO t(code) VALUES('next')");
    a.Execute("INSERT OR IGNORE INTO t(code) VALUES('k1'), ('k1500'), ('next'), ('new'), ('new')");
    Assert.That(a.Changes, Is.EqualTo(1));
    b.Execute("UPDATE t SET code='moved' WHERE id=1");
    a.Execute("INSERT OR IGNORE INTO t(code) VALUES('moved'), ('k1')");
    Assert.That(a.Changes, Is.EqualTo(1));
    Assert.Throws<ZoneTreeSqlException>(() => a.Execute("INSERT INTO t(code) VALUES('aborted'), ('new')"));
    b.Execute("INSERT INTO t(code) VALUES('aborted')");
    Assert.That(b.ExecuteScalar("SELECT count(*) FROM t"), Is.EqualTo((bulk ? 6000 : 1500) + 4));
    Assert.That(b.ExecuteScalar("PRAGMA integrity_check"), Is.EqualTo("ok"));
  }

  [Test]
  public void PendingUpsertsSeeTheLatestValueAcrossBatchesAndDrains()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var s = db.OpenSession();
    s.Execute("CREATE TABLE t(k TEXT PRIMARY KEY, n INTEGER); BEGIN");
    using var upsert = s.Prepare("INSERT INTO t VALUES(?, 1) ON CONFLICT(k) DO UPDATE SET n=n+1");
    const string key = "a long shared prefix for pending writes ";
    for (var pass = 1; pass <= 2; ++pass)
    {
      for (var i = 0; i < Rows; ++i)
      {
        upsert.Bind(1, key + (i % 15));
        upsert.Execute();
      }
      Assert.That(s.ExecuteScalar("SELECT n FROM t WHERE k=?", key + "14"), Is.EqualTo(pass * Rows / 15));
      Assert.That(s.ExecuteScalar("SELECT sum(n) FROM t"), Is.EqualTo(pass * Rows));
    }
    s.Execute("COMMIT");
    Assert.That(s.ExecuteScalar("SELECT min(n) FROM t"), Is.EqualTo(2 * Rows / 15));
  }

  [Test]
  public void UniqueInsertsCheckStoredDirectPendingAndRestoredKeys()
  {
    using var db = Open(SynchronousMode.Normal);
    using var s = db.OpenSession();
    s.Execute("""
        CREATE TABLE t(id INTEGER PRIMARY KEY, code TEXT NOT NULL UNIQUE);
        INSERT INTO t VALUES (1, 'stored'), (2, 'restored');
        PRAGMA wal_checkpoint(TRUNCATE);
        BEGIN;
        SAVEPOINT keep;
        DELETE FROM t WHERE id=2;
        INSERT INTO t SELECT value, 'code-' || value FROM generate_series(3, 9000);
        UPDATE t SET code='changed' WHERE id=3;
        INSERT INTO t VALUES (9001, 'last');
        """);
    void Duplicate(string code)
    {
      var e = Assert.Throws<ZoneTreeSqlException>(() => s.Execute("INSERT INTO t(code) VALUES(?)", code));
      Assert.That(e.Message, Does.Contain("UNIQUE constraint failed"));
    }

    foreach (var code in new[] { "last", "stored", "code-4", "code-9000", "changed" })
      Duplicate(code);
    s.Execute("INSERT INTO t(code) VALUES ('code-3'), ('restored'); ROLLBACK TO keep; RELEASE keep");
    Duplicate("restored");
    s.Execute("INSERT INTO t(code) VALUES ('changed'), ('last'); COMMIT");
    Assert.That(s.ExecuteScalar("SELECT count(*) FROM t"), Is.EqualTo(4L));
    Assert.That(s.ExecuteScalar("PRAGMA integrity_check"), Is.EqualTo("ok"));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void BulkUniqueChecksConflictOnlyWithOverlappingWrites(bool overlaps)
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var a = db.OpenSession();
    using var b = db.OpenSession();
    a.Execute("""
        CREATE TABLE t(id INTEGER PRIMARY KEY, code TEXT UNIQUE);
        BEGIN;
        INSERT INTO t SELECT value, 'k' || value FROM generate_series(1, 6000);
        """);
    b.Execute("INSERT INTO t VALUES (7000, ?)", overlaps ? "k5000" : "k5000b");
    if (overlaps)
    {
      var e = Assert.Throws<ZoneTreeSqlException>(() => a.Execute("COMMIT"));
      Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Busy));
    }
    else
    {
      a.Execute("COMMIT");
      // The load's filter predates the other session's disjoint insert.
      Assert.Throws<ZoneTreeSqlException>(() => b.Execute("INSERT INTO t VALUES (8000, 'k5000b')"));
    }
    Assert.That(b.ExecuteScalar("SELECT count(*) FROM t"), Is.EqualTo(overlaps ? 1L : 6001L));
    Assert.That(b.ExecuteScalar("PRAGMA integrity_check"), Is.EqualTo("ok"));
  }

  static void Load(ZoneTreeSqlSession s)
  {
    using var insert = s.Prepare("INSERT INTO p VALUES (?1, ?2, ?3, ?4)");
    for (var i = 1; i <= Rows; ++i)
    {
      insert.Bind(1, (long)i);
      insert.Bind(2, $"u{i}@x");
      insert.Bind(3, (long)(i % 50));
      insert.Bind(4, (long)(i * 7 % 1000));
      insert.Execute();
    }
  }

  [TestCase(SynchronousMode.Normal)]
  [TestCase(SynchronousMode.Off)]
  public void ABulkLoadAndAnIndexBuildSurviveAReopen(SynchronousMode mode)
  {
    using (var db = Open(mode))
    using (var s = db.OpenSession())
    {
      s.Execute("CREATE TABLE p (id INTEGER PRIMARY KEY, email TEXT NOT NULL UNIQUE, c INTEGER, r INTEGER)");
      s.Execute("CREATE INDEX p_c ON p (c, r)");
      s.Execute("BEGIN");
      Load(s);
      // Several writes of the same keys while the earlier ones still wait in the background.
      s.Execute("UPDATE p SET r = r + 1 WHERE id % 7 = 0");
      s.Execute("UPDATE p SET r = r + 1 WHERE id % 7 = 0");
      s.Execute("DELETE FROM p WHERE id % 10 = 0");
      s.Execute("INSERT INTO p VALUES (?1, 'again@x', 1, 1)", 20L);
      s.Execute("COMMIT");
      // Built from more rows than a transaction writes directly, so through the workers.
      s.Execute("CREATE INDEX p_r ON p (r)");
      Assert.Catch<ZoneTreeSqlException>(() => s.Execute("CREATE UNIQUE INDEX p_c_unique ON p (c)"));
      Assert.That(s.ExecuteScalar("PRAGMA integrity_check"), Is.EqualTo("ok"));
    }
    using (var db = Open(mode))
    using (var s = db.OpenSession())
    {
      var expected = Enumerable.Range(1, Rows).Where(i => i % 10 != 0).ToArray();
      Assert.That(s.ExecuteScalar("SELECT count(*) FROM p"), Is.EqualTo((long)expected.Length + 1));
      long R(int i) => i * 7 % 1000 + (i % 7 == 0 ? 2 : 0);
      Assert.That(s.ExecuteScalar("SELECT sum(r) FROM p"), Is.EqualTo(expected.Sum(i => R(i)) + 1));
      Assert.That(s.ExecuteScalar("SELECT count(*) FROM p WHERE r = 2"),
          Is.EqualTo((long)expected.Count(i => R(i) == 2)));
      Assert.That(s.ExecuteScalar("SELECT count(*) FROM p WHERE c = 3 AND r > 500"),
          Is.EqualTo((long)expected.Count(i => i % 50 == 3 && R(i) > 500)));
      Assert.That(s.ExecuteScalar("SELECT email FROM p WHERE id = 20"), Is.EqualTo("again@x"));
      Assert.That(s.ExecuteScalar("SELECT count(*) FROM sqlite_master WHERE name = 'p_c_unique'"), Is.EqualTo(0L));
      Assert.That(s.ExecuteScalar("PRAGMA integrity_check"), Is.EqualTo("ok"));
    }
  }

  [TestCase(SynchronousMode.Normal)]
  [TestCase(SynchronousMode.Off)]
  public void ARolledBackBulkLoadLeavesNothingAfterAReopen(SynchronousMode mode)
  {
    using (var db = Open(mode))
    using (var s = db.OpenSession())
    {
      s.Execute("CREATE TABLE p (id INTEGER PRIMARY KEY, email TEXT NOT NULL UNIQUE, c INTEGER, r INTEGER)");
      s.Execute("CREATE INDEX p_r ON p (r)");
      s.Execute("INSERT INTO p VALUES (?1, 'kept@x', 1, 1)", 1_000_000L);
      s.Execute("BEGIN");
      Load(s);
      s.Execute("ROLLBACK");
      Assert.That(s.ExecuteScalar("SELECT count(*) FROM p"), Is.EqualTo(1L));
    }
    using (var db = Open(mode))
    using (var s = db.OpenSession())
    {
      Assert.That(s.ExecuteScalar("SELECT count(*) FROM p"), Is.EqualTo(1L));
      Assert.That(s.ExecuteScalar("SELECT count(*) FROM p WHERE r = 7"), Is.EqualTo(0L));
      Assert.That(s.ExecuteScalar("PRAGMA integrity_check"), Is.EqualTo("ok"));
    }
  }
  /// <summary>
  /// A bulk load into a new table, and an index build, skip the WAL and the memory segments and merge
  /// into the disk segment at the commit, adding no segment; uniqueness is still checked against the
  /// transaction's earlier rows, and the data survives a reopen.
  /// </summary>
  [Test]
  public void ALargeInsertIsIngestedIntoTheDiskSegment()
  {
    // A transaction ingests once it writes 16 mutable segments' worth of keys: 16,000 here.
    ZoneTreeSqlDatabase Open(SynchronousMode mode) => ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions
    {
      DataDirectory = root,
      Synchronous = mode,
      MutableSegmentMaxItemCount = 1_000,
    });
    using (var db = Open(SynchronousMode.Normal))
    using (var s = db.OpenSession())
    {
      var maintenance = db.Store.Tree.Maintenance.ZoneTree.Maintenance;
      s.Execute("CREATE TABLE p (id INTEGER PRIMARY KEY, email TEXT NOT NULL UNIQUE, c INTEGER, r INTEGER)");
      s.Execute("CREATE INDEX p_c ON p (c, r)");
      // A duplicate of an ingested row fails its statement, and the transaction goes on.
      s.Execute("BEGIN");
      Load(s);
      Assert.Catch<ZoneTreeSqlException>(() => s.Execute("INSERT INTO p VALUES (30001, 'u77@x', 1, 1)"));
      Assert.Catch<ZoneTreeSqlException>(() => s.Execute("INSERT INTO p VALUES (77, 'new@x', 1, 1)"));
      Assert.That(s.ExecuteScalar("SELECT count(*) FROM p"), Is.EqualTo((long)Rows));
      var bottomSegments = maintenance.BottomSegments.Count;
      s.Execute("COMMIT");
      Assert.That(maintenance.BottomSegments.Count, Is.EqualTo(bottomSegments));
      Assert.That(maintenance.DiskSegment.Length, Is.GreaterThan(2 * Rows));
      Assert.That(maintenance.MutableSegment.Length + maintenance.ReadOnlySegmentsRecordCount, Is.LessThan(Rows));
      var diskLength = maintenance.DiskSegment.Length;
      s.Execute("CREATE INDEX p_r ON p (r)");
      Assert.That(maintenance.BottomSegments.Count, Is.EqualTo(bottomSegments));
      Assert.That(maintenance.DiskSegment.Length, Is.GreaterThanOrEqualTo(diskLength + Rows));
      Assert.That(s.ExecuteScalar("SELECT count(*) FROM p WHERE r = 7"), Is.EqualTo((long)(Rows / 1000)));
      Assert.That(s.ExecuteScalar("SELECT id FROM p WHERE email = 'u12345@x'"), Is.EqualTo(12345L));
      Assert.That(s.ExecuteScalar("PRAGMA integrity_check"), Is.EqualTo("ok"));
    }
    using (var db = Open(SynchronousMode.Normal))
    using (var s = db.OpenSession())
    {
      Assert.That(s.ExecuteScalar("SELECT count(*) FROM p"), Is.EqualTo((long)Rows));
      Assert.That(s.ExecuteScalar("SELECT count(*) FROM p WHERE c = 3"), Is.EqualTo((long)(Rows / 50)));
      Assert.That(s.ExecuteScalar("PRAGMA integrity_check"), Is.EqualTo("ok"));
    }
  }
}
