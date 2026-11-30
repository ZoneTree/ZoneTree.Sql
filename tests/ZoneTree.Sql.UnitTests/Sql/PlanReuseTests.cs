namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>
/// Plans that disposed statements leave to their session, and hash joins that keep their
/// table while re-opened in one execution, against results from SQLite 3.53.
/// </summary>
public sealed class PlanReuseTests : SqlTestBase
{
  string Run(string sql, params object[] args)
  {
    using var s = Session.Prepare(sql);
    s.BindAll(args);
    var rows = new List<string>();
    while (s.Step())
      rows.Add(string.Join("|", Enumerable.Range(0, s.ColumnCount).Select(c => s.GetValue(c).IsNull ? "NULL" : s.GetValue(c).ToString())));
    return string.Join("\n", rows);
  }

  [Test]
  public void ReusesAPlanUntilTheSchemaChanges()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");
    Exec("INSERT INTO t VALUES (1, 'a'), (2, 'b')");
    const string sql = "SELECT v FROM t WHERE id >= ? ORDER BY id";
    Assert.That(Run(sql, 1), Is.EqualTo("a\nb"));
    Assert.That(Run(sql, 2), Is.EqualTo("b"));
    // A parameter of another type binds again.
    Assert.That(Run(sql, 1.5), Is.EqualTo("b"));
    Exec("ALTER TABLE t ADD COLUMN w INTEGER");
    Exec("INSERT INTO t VALUES (3, 'c', 7)");
    Assert.That(Run(sql, 2), Is.EqualTo("b\nc"));
    Assert.That(Run("SELECT * FROM t WHERE id = ?", 3), Is.EqualTo("3|c|7"));
    // Two statements of the same SQL at once each have a plan.
    using var a = Session.Prepare(sql);
    using var b = Session.Prepare(sql);
    a.BindAll([1]);
    b.BindAll([3]);
    Assert.That(a.Step() && b.Step(), Is.True);
    Assert.That(a.GetValue(0).ToString() + b.GetValue(0), Is.EqualTo("ac"));
  }

  /// <summary>Past one batch of rows, later rows still read the table as the statement began.</summary>
  [Test]
  public void UpdateSubqueriesReadTheTableAsTheStatementBegan()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, n INTEGER)");
    Exec("INSERT INTO t SELECT value, 1 FROM generate_series(1, 3000)");
    Exec("UPDATE t SET n = (SELECT sum(u.n) FROM t AS u WHERE u.id < t.id) WHERE id > 1");
    Assert.That(Query("SELECT count(*) FROM t WHERE n <> id - 1 AND id > 1"), Is.EqualTo("0"));
    Exec("UPDATE t SET n = 0 WHERE n > (SELECT avg(n) FROM t)");
    Assert.That(Query("SELECT count(*), max(n) FROM t WHERE n > 0"), Is.EqualTo("1500|1499"));
  }

  [Test]
  public void CorrelatedSubqueriesInOneStatement()
  {
    Exec("CREATE TABLE g (id INTEGER PRIMARY KEY, name TEXT)");
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, gid INTEGER, n INTEGER)");
    Exec("INSERT INTO g VALUES (1, 'a'), (2, 'b')");
    Exec("INSERT INTO t VALUES (1, 1, 0), (2, 1, 0), (3, 2, 0), (4, 2, 0), (5, 1, 0)");
    const string count = "SELECT t.id, (SELECT count(*) FROM t AS u JOIN g ON g.id = u.gid WHERE u.gid = t.gid AND g.name IN ('a', 'b')) FROM t ORDER BY t.id";
    Assert.That(Query(count), Is.EqualTo("1|3\n2|3\n3|2\n4|2\n5|3"));
    // docs/differences.md: every row reads the table as the statement began, as in
    // PostgreSQL; SQLite's rows see the rows updated before them (1, 3, 6, 6, 7).
    Exec("UPDATE t SET n = (SELECT count(*) + sum(u.n) FROM t AS u JOIN g ON g.id = u.gid WHERE g.name = 'a' AND u.id <= t.id)");
    Assert.That(Query("SELECT id, n FROM t ORDER BY id"), Is.EqualTo("1|1\n2|2\n3|2\n4|2\n5|3"));
    Assert.That(Run(count), Is.EqualTo("1|3\n2|3\n3|2\n4|2\n5|3"));
  }
}
