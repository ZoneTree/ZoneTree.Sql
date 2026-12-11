namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>
/// Expressions that read no column, evaluated where no table rows exist: VALUES rows, column defaults,
/// table-function arguments and trigger conditions. Functions that run per row, such as datetime('now')
/// and random(), must compute their one value there, not nothing.
/// </summary>
public sealed class PerRowFunctionTests : SqlTestBase
{
  [Test]
  public void InsertValuesComputeThem()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, at TEXT, n INTEGER, next TEXT)");
    Exec("INSERT INTO t VALUES (1, datetime('now'), abs(random() % 10) + 1, date(?1, '+1 day'))", "2026-01-31");
    Assert.That(Query("SELECT length(at), n BETWEEN 1 AND 10, next FROM t"), Is.EqualTo("19|1|2026-02-01"));
  }

  [Test]
  public void DefaultsComputeThem()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, created TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP, day TEXT DEFAULT (date('now')))");
    Exec("INSERT INTO t (id) VALUES (1)");
    Assert.That(Query("SELECT created = datetime(created), day = date('now') FROM t"), Is.EqualTo("1|1"));
  }

  [Test]
  public void ValuesQueriesAndTableFunctionsComputeThem()
  {
    Assert.That(Query("SELECT length(column1) FROM (VALUES (datetime('now')))"), Is.EqualTo("19"));
    Assert.That(Query("SELECT count(*) FROM generate_series(1, 2 + abs(random() % 1))"), Is.EqualTo("2"));
  }

  [Test]
  public void TriggerConditionsComputeThem()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY)");
    Exec("CREATE TABLE log (id INTEGER)");
    Exec("CREATE TRIGGER t_ai AFTER INSERT ON t WHEN date('now') > '2000-01-01' BEGIN INSERT INTO log VALUES (NEW.id); END");
    Exec("INSERT INTO t VALUES (7)");
    Assert.That(Query("SELECT id FROM log"), Is.EqualTo("7"));
  }
}
