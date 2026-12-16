namespace ZoneTree.Sql.UnitTests.Sql;

[TestFixture("memory")]
[TestFixture("single-file")]
public sealed class SchemaNameTests(string storage) : SqlTestBase(storage)
{

  [Test]
  public void MainAndTempRemainIndependentlyAddressable()
  {
    Exec("CREATE TABLE t(x INTEGER); CREATE TEMP TABLE t(y INTEGER); INSERT INTO main.t VALUES(3); " +
         "INSERT INTO temp.t VALUES(5); UPDATE main.t SET x=x+1; DELETE FROM temp.t WHERE y=4");
    Assert.That(Query("SELECT * FROM main.t CROSS JOIN temp.t"), Is.EqualTo("4|5"));
    Assert.That(Query("SELECT * FROM t"), Is.EqualTo("5"));
    Assert.That(Query("SELECT name FROM main.sqlite_schema WHERE type='table'"), Is.EqualTo("t"));
    Assert.That(Query("SELECT name FROM temp.sqlite_schema WHERE type='table'"), Is.EqualTo("t"));
    Assert.That(Query("PRAGMA main.table_info(t)"), Does.Contain("|x|"));
    Assert.That(Query("PRAGMA temp.table_info(t)"), Does.Contain("|y|"));
  }

  [TestCase("SELECT * FROM temp.t")]
  [TestCase("DELETE FROM temp.t")]
  [TestCase("UPDATE wrong.t SET k=9")]
  [TestCase("INSERT INTO temp.t VALUES(2)")]
  public void QualifiedNameNeverFallsBackToAnotherSchema(string sql)
  {
    Exec("CREATE TABLE t(k INTEGER); INSERT INTO t VALUES(1)");
    Assert.Throws<ZoneTreeSqlException>(() => Exec(sql));
    Assert.That(Query("SELECT * FROM t"), Is.EqualTo("1"));
  }

  [Test]
  public void TemporaryViewShadowsMainTableOnlyForUnqualifiedReads()
  {
    Exec("CREATE TABLE t(x INTEGER); INSERT INTO t VALUES(1); CREATE TEMP VIEW t AS SELECT 2 AS x");
    Assert.That(Query("SELECT * FROM t"), Is.EqualTo("2"));
    Assert.That(Query("SELECT * FROM main.t"), Is.EqualTo("1"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("DELETE FROM t"));
  }
}
