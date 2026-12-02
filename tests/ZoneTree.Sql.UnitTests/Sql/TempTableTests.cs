namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>TEMP tables, views, indexes and triggers: one session's, dropped when it closes.</summary>
/// <remarks>Runs on an in-memory database and on a single-file database.</remarks>
[TestFixture("memory")]
[TestFixture("single-file")]
public sealed class TempTableTests : SqlTestBase
{
  public TempTableTests(string storage)
      : base(storage)
  {
  }

  static long Count(ZoneTreeSqlSession s, string sql)
  {
    using var q = s.Prepare(sql);
    Assert.That(q.Step(), Is.True);
    var v = q.GetInt64(0);
    q.Reset();
    return v;
  }

  [Test]
  public void VisibleOnlyToTheirSession()
  {
    Exec("CREATE TEMP TABLE scratch (id INTEGER PRIMARY KEY, v TEXT)");
    Exec("INSERT INTO scratch (v) VALUES ('a'), ('b')");
    Assert.That(Query("SELECT count(*) FROM scratch"), Is.EqualTo("2"));
    using var other = Database.OpenSession();
    Assert.That(() => Count(other, "SELECT count(*) FROM scratch"), Throws.TypeOf<ZoneTreeSqlException>());
    other.Execute("CREATE TEMP TABLE scratch (x INTEGER)");
    other.Execute("INSERT INTO scratch VALUES (7), (8), (9)");
    Assert.That(Count(other, "SELECT count(*) FROM scratch"), Is.EqualTo(3));
    Assert.That(Query("SELECT count(*) FROM scratch"), Is.EqualTo("2"));
  }

  [Test]
  public void ShadowJoinAndIndex()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");
    Exec("INSERT INTO t VALUES (1, 'main')");
    Exec("CREATE TEMPORARY TABLE ids (id INTEGER, label TEXT)");
    Exec("CREATE INDEX ids_label ON ids (label)");
    Exec("INSERT INTO ids VALUES (1, 'x'), (1, 'y')");
    Assert.That(Query("SELECT t.v, ids.label FROM t JOIN ids ON ids.id = t.id WHERE ids.label = 'y'"), Is.EqualTo("main|y"));
    Exec("CREATE TEMP TABLE t (z TEXT)");
    Exec("INSERT INTO t VALUES ('temp')");
    Assert.That(Query("SELECT * FROM t"), Is.EqualTo("temp"));
    Exec("DROP TABLE t");
    Assert.That(Query("SELECT v FROM t"), Is.EqualTo("main"));
    Assert.That(Query("SELECT type, name FROM sqlite_temp_schema ORDER BY name"), Is.EqualTo("table|ids\nindex|ids_label"));
    Assert.That(Query("SELECT name FROM sqlite_schema"), Is.EqualTo("t"));
  }

  [Test]
  public void ViewsTriggersAndTransactions()
  {
    Exec("CREATE TABLE log (msg TEXT)");
    Exec("CREATE TEMP TABLE t (v INTEGER)");
    Exec("CREATE TEMP VIEW big AS SELECT v FROM t WHERE v > 5");
    Exec("CREATE TEMP TRIGGER t_log AFTER INSERT ON t BEGIN INSERT INTO log VALUES ('inserted ' || new.v); END");
    Exec("INSERT INTO t VALUES (3), (9)");
    Assert.That(Query("SELECT v FROM big"), Is.EqualTo("9"));
    Assert.That(Query("SELECT msg FROM log ORDER BY msg"), Is.EqualTo("inserted 3\ninserted 9"));
    Exec("BEGIN");
    Exec("CREATE TEMP TABLE gone (x INTEGER)");
    Exec("INSERT INTO t VALUES (10)");
    Exec("ROLLBACK");
    Assert.That(() => Query("SELECT * FROM gone"), Throws.TypeOf<ZoneTreeSqlException>());
    Assert.That(Query("SELECT count(*) FROM t"), Is.EqualTo("2"));
    Exec("BEGIN");
    Exec("CREATE TEMP TABLE kept (x INTEGER)");
    Exec("INSERT INTO kept VALUES (1)");
    Exec("COMMIT");
    Assert.That(Query("SELECT count(*) FROM kept"), Is.EqualTo("1"));
  }

  [Test]
  public void DroppedWhenTheSessionCloses()
  {
    var directory = Path.Combine(Path.GetTempPath(), "ztsql-temp-" + Guid.NewGuid().ToString("N"));
    try
    {
      using (var db = ZoneTreeSqlDatabase.Open(directory))
      {
        using (var s = db.OpenSession())
        {
          s.Execute("CREATE TABLE keep (x INTEGER)");
          s.Execute("INSERT INTO keep VALUES (1)");
          s.Execute("CREATE TEMP TABLE scratch (x INTEGER)");
          s.Execute("INSERT INTO scratch VALUES (1), (2)");
        }
        using var t = db.OpenSession();
        Assert.That(() => Count(t, "SELECT count(*) FROM scratch"), Throws.TypeOf<ZoneTreeSqlException>());
        // A session that never closes, as when the process dies: its rows stay stored.
        var abandoned = db.OpenSession();
        abandoned.Execute("CREATE TEMP TABLE lost (x INTEGER)");
        abandoned.Execute("INSERT INTO lost VALUES (1), (2), (3)");
        GC.KeepAlive(abandoned);
      }
      using (var db = ZoneTreeSqlDatabase.Open(directory))
      using (var s = db.OpenSession())
      {
        Assert.That(Count(s, "SELECT count(*) FROM keep"), Is.EqualTo(1));
        // No rows of any TEMP table remain stored.
        using var tx = new Transactions.Transaction(db.Store, true, false, false);
        var b = new Storage.KeyBuilder();
        b.WriteInt64(ZoneTreeSqlDatabase.TemporaryIdStart);
        var start = b.ToKey();
        using var it = tx.CreateIterator(false, 0, false);
        it.Seek(in start);
        Assert.That(it.Next(), Is.False);
      }
    }
    finally
    {
      if (Directory.Exists(directory))
        Directory.Delete(directory, true);
    }
  }
}
