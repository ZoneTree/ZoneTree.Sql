namespace ZoneTree.Sql.UnitTests.Sql;

[TestFixture("memory")]
[TestFixture("single-file")]
public sealed class WriteScopeTests(string storage) : SqlTestBase(storage)
{

  const string Setup = "CREATE TABLE t(id INTEGER PRIMARY KEY,x INTEGER); INSERT INTO t VALUES(1,1),(2,2),(3,3); " +
      "CREATE TABLE u(k INTEGER,y INTEGER); INSERT INTO u VALUES(1,10),(2,20),(3,30); ";

  [Test]
  public void WithShadowsPhysicalTableInUpdateAndDelete()
  {
    Exec(Setup);
    Assert.That(Exec("WITH u AS (SELECT 2 AS k) UPDATE t SET x=99 WHERE id IN (SELECT k FROM u)"), Is.EqualTo(1));
    Assert.That(Exec("WITH u AS (SELECT 1 AS k) DELETE FROM t WHERE id IN (SELECT k FROM u)"), Is.EqualTo(1));
    Assert.That(Query("SELECT * FROM t ORDER BY id"), Is.EqualTo("2|99\n3|3"));
  }

  [Test]
  public void RecursiveSourceAndReturningUseTheWriteScope()
  {
    Exec(Setup);
    Assert.That(Query("WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<2) " +
        "UPDATE t SET x=i*7 FROM n WHERE id=i RETURNING (SELECT max(i) FROM n)"), Is.EqualTo("2\n2"));
    Assert.That(Query("SELECT x FROM t ORDER BY id"), Is.EqualTo("7\n14\n3"));
  }
}
