namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>
/// ZoneTreeSqlOptions.ReadOnly and ZoneTreeSqlSession.ReadOnly (PRAGMA query_only): writes fail with
/// ReadOnly, reads and transactions run, and a read-only open changes no file.
/// </summary>
public sealed class ReadOnlyTests
{
  string root;

  [SetUp]
  public void SetUp() => root = Path.Combine(Path.GetTempPath(), "ztsql-readonly-" + Guid.NewGuid().ToString("N"));

  [TearDown]
  public void TearDown()
  {
    foreach (var path in new[] { root, root + "-copy" })
    {
      if (Directory.Exists(path))
        Directory.Delete(path, true);
    }
  }

  static Dictionary<string, (long Length, DateTime Written)> Files(string root) =>
      Directory.GetFiles(root, "*", SearchOption.AllDirectories)
          .ToDictionary(path => path, path => (new FileInfo(path).Length, File.GetLastWriteTimeUtc(path)));

  internal static void AssertReadOnly(ZoneTreeSqlSession session, string sql)
  {
    var e = Assert.Throws<ZoneTreeSqlException>(() => session.Execute(sql), sql);
    Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.ReadOnly), sql);
    Assert.That(e.Message, Is.EqualTo("attempt to write a readonly database"), sql);
  }

  internal static readonly string[] Writes =
  [
    "INSERT INTO t (v) VALUES ('x')",
    "INSERT INTO t (v) VALUES ('x') RETURNING id",
    "REPLACE INTO t (id, v) VALUES (1, 'x')",
    "UPDATE t SET v = 'x' WHERE id = 1",
    "DELETE FROM t WHERE id = 1",
    // Without a WHERE, a large delete takes the truncate path.
    "DELETE FROM t",
    "WITH n AS (SELECT 1 AS v) INSERT INTO t (v) SELECT v FROM n",
    "CREATE TABLE u (x INTEGER)",
    "CREATE TEMP TABLE u (x INTEGER)",
    "CREATE INDEX t_v2 ON t(v)",
    "CREATE VIEW w AS SELECT 1",
    "DROP TABLE t",
    "DROP INDEX t_v",
    "ALTER TABLE t ADD COLUMN w INTEGER",
    "ALTER TABLE t RENAME TO t2",
    "ANALYZE",
    "VACUUM",
  ];

  void CreateDatabase()
  {
    using var db = ZoneTreeSqlDatabase.Open(root);
    using var s = db.OpenSession();
    s.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");
    s.Execute("CREATE INDEX t_v ON t(v)");
    s.Execute("CREATE VIEW odd AS SELECT id FROM t WHERE id % 2 = 1");
    s.Execute("INSERT INTO t SELECT value, 'v' || value FROM generate_series(1, 2000)");
  }

  [Test]
  public void ReadOnlyDatabaseRefusesEveryWriteAndChangesNoFile()
  {
    CreateDatabase();
    var before = Files(root);
    using (var db = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { DataDirectory = root, ReadOnly = true }))
    using (var s = db.OpenSession())
    {
      Assert.That(db.IsReadOnly, Is.True);
      Assert.That(s.ReadOnly, Is.True);
      s.ReadOnly = false;
      Assert.That(s.ReadOnly, Is.True, "a session of a read-only database stays read-only");
      foreach (var sql in Writes)
        AssertReadOnly(s, sql);
      Assert.That(Assert.Throws<ZoneTreeSqlException>(db.Checkpoint).Code, Is.EqualTo(ZoneTreeSqlErrorCode.ReadOnly));

      // Reads, transactions and savepoints run; a write in them fails and leaves them open.
      Assert.That(s.ExecuteScalar("SELECT count(*) FROM t"), Is.EqualTo(2000L));
      Assert.That(s.ExecuteScalar("SELECT count(*) FROM odd"), Is.EqualTo(1000L));
      Assert.That(s.ExecuteScalar("SELECT v FROM t WHERE v = 'v7'"), Is.EqualTo("v7"));
      Assert.That(s.ExecuteScalar("PRAGMA query_only"), Is.EqualTo(1L));
      s.Execute("PRAGMA table_info(t)");
      s.Execute("EXPLAIN SELECT * FROM t");
      foreach (var begin in new[] { "BEGIN", "BEGIN IMMEDIATE", "BEGIN EXCLUSIVE" })
      {
        s.Execute(begin);
        s.Execute("SAVEPOINT a");
        Assert.That(s.ExecuteScalar("SELECT count(*) FROM t"), Is.EqualTo(2000L), begin);
        AssertReadOnly(s, "INSERT INTO t (v) VALUES ('x')");
        Assert.That(s.InTransaction, Is.True);
        s.Execute("ROLLBACK TO a");
        s.Execute("RELEASE a");
        s.Execute("COMMIT");
      }

      // VACUUM INTO writes another database, not this one.
      s.Execute("VACUUM INTO ?", root + "-copy");
    }
    Assert.That(Files(root), Is.EqualTo(before));
    using (var copy = ZoneTreeSqlDatabase.Open(root + "-copy"))
    using (var s = copy.OpenSession())
      Assert.That(s.ExecuteScalar("SELECT count(*) FROM t"), Is.EqualTo(2000L));
  }

  [Test]
  public void ReadOnlyOpenCreatesNothing()
  {
    var e = Assert.Throws<ZoneTreeSqlException>(() => ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { DataDirectory = root, ReadOnly = true }));
    Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.CantOpen));
    Assert.That(Directory.Exists(root), Is.False);

    Directory.CreateDirectory(root);
    e = Assert.Throws<ZoneTreeSqlException>(() => ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { DataDirectory = root, ReadOnly = true }));
    Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.CantOpen));
    Assert.That(Directory.GetFileSystemEntries(root), Is.Empty);
  }

  [Test]
  public void ReadOnlyDatabaseLeavesDroppedStorageForAWritableOpen()
  {
    using (var db = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { DataDirectory = root, PurgeDroppedStorage = false }))
    using (var s = db.OpenSession())
    {
      s.Execute("CREATE TABLE gone (x INTEGER)");
      s.Execute("INSERT INTO gone SELECT value FROM generate_series(1, 100)");
      s.Execute("DROP TABLE gone");
      s.Execute("CREATE TABLE kept (x INTEGER)");
    }
    var before = Files(root);
    using (var db = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { DataDirectory = root, ReadOnly = true }))
    using (var s = db.OpenSession())
      Assert.That(s.ExecuteScalar("SELECT count(*) FROM kept"), Is.EqualTo(0L));
    Assert.That(Files(root), Is.EqualTo(before));
  }

  [Test]
  public void InMemoryReadOnlyDatabaseIsEmpty()
  {
    using var db = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { InMemory = true, ReadOnly = true });
    using var s = db.OpenSession();
    Assert.That(s.ExecuteScalar("SELECT count(*) FROM sqlite_schema"), Is.EqualTo(0L));
    AssertReadOnly(s, "CREATE TABLE t (x INTEGER)");
  }

  [Test]
  public void ReadOnlySessionRefusesWritesWhileOthersWrite()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var reader = db.OpenSession();
    using var writer = db.OpenSession();
    writer.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");
    writer.Execute("INSERT INTO t SELECT value, 'v' || value FROM generate_series(1, 2000)");

    reader.Execute("PRAGMA query_only = ON");
    Assert.That(reader.ReadOnly, Is.True);
    foreach (var sql in Writes)
      AssertReadOnly(reader, sql);

    // The writer is not affected, and the reader sees its commits.
    writer.Execute("INSERT INTO t (v) VALUES ('new')");
    Assert.That(reader.ExecuteScalar("SELECT count(*) FROM t"), Is.EqualTo(2001L));

    reader.ReadOnly = false;
    Assert.That(reader.ExecuteScalar("PRAGMA query_only"), Is.EqualTo(0L));
    reader.Execute("INSERT INTO t (v) VALUES ('mine')");
    Assert.That(writer.ExecuteScalar("SELECT count(*) FROM t"), Is.EqualTo(2002L));
  }

  [Test]
  public void ReadOnlyLaterInATransactionRefusesItsNextWrites()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var s = db.OpenSession();
    s.Execute("CREATE TABLE t (x INTEGER)");
    s.Execute("BEGIN");
    s.Execute("INSERT INTO t VALUES (1)");
    s.ReadOnly = true;
    AssertReadOnly(s, "INSERT INTO t VALUES (2)");
    // What it wrote before commits.
    s.Execute("COMMIT");
    Assert.That(s.ExecuteScalar("SELECT count(*) FROM t"), Is.EqualTo(1L));
  }
}
