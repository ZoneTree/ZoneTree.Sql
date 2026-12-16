namespace ZoneTree.Sql.UnitTests.Sql;

[TestFixture("memory")]
[TestFixture("single-file")]
public sealed class AggregateScopeTests(string storage) : SqlTestBase(storage)
{

  [Test]
  public void OuterArgumentsAggregateTheirOwnInputBeforeWindows()
  {
    Exec("CREATE TABLE a(x INTEGER); INSERT INTO a VALUES(1),(2),(3); CREATE TABLE b(y INTEGER); INSERT INTO b VALUES(4),(5)");
    Assert.That(Query("SELECT (SELECT sum(x+1)+sum(y) FROM b),COUNT(*) OVER() FROM a"), Is.EqualTo("18|1"));
    Assert.That(Query("SELECT (SELECT json_object('k',json_group_array(x ORDER BY x DESC) FILTER(WHERE x>1))) FROM a"),
        Is.EqualTo("{\"k\":[3,2]}"));
    Assert.That(Query("SELECT (SELECT z FROM (SELECT sum(x) AS z)) FROM a"), Is.EqualTo("6"));
    Assert.That(Query("SELECT (SELECT sum(x+y) FROM b), (SELECT count(*) FROM b) FROM a ORDER BY x"),
        Is.EqualTo("11|2\n13|2\n15|2"));
  }

  [Test]
  public void InnerWhereCanReferenceAnOuterAggregateButNotALocalOne()
  {
    Exec("CREATE TABLE t(k INTEGER,x INTEGER); INSERT INTO t VALUES(1,2),(1,3),(2,3),(2,4)");
    Assert.That(Query("SELECT k,(SELECT count(*) FROM t b WHERE b.x=max(a.x)) FROM t a GROUP BY k ORDER BY k"),
        Is.EqualTo("1|2\n2|1"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("SELECT * FROM t WHERE (SELECT max(t.x))>1"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("SELECT (SELECT 1 FROM t b WHERE max(b.x)>0) FROM t a"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("SELECT sum((SELECT sum(t.x))) FROM t"));
  }
}
