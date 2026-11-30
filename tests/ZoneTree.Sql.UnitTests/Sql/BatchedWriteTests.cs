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

  ZoneSqlDatabase Open(SynchronousMode mode) =>
      ZoneSqlDatabase.Open(new ZoneSqlOptions { DataDirectory = root, Synchronous = mode });

  const int Rows = 30_000;

  static void Load(ZoneSqlSession s)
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
      Assert.Catch<ZoneSqlException>(() => s.Execute("CREATE UNIQUE INDEX p_c_unique ON p (c)"));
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
}
