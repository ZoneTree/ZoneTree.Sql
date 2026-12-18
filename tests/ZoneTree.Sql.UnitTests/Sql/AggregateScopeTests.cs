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

  [Test]
  public void BareColumnsComeFromTheSingleExtremumRow()
  {
    Exec("CREATE TABLE t(g INTEGER,x INTEGER,s TEXT); INSERT INTO t VALUES(1,1,'a'),(1,3,'Z'),(1,2,'b'),(2,NULL,'q')");
    Assert.That(Query("SELECT g,s,x,max(x),any_value(s) FROM t GROUP BY g ORDER BY g"), Is.EqualTo("1|Z|3|3|a\n2|q|NULL|NULL|q"));
    Assert.That(Query("SELECT x,MAX(DISTINCT s COLLATE NOCASE) FROM t"), Is.EqualTo("3|Z"));
    Assert.That(Query("SELECT min(-x) FILTER (WHERE x<3),s FROM t"), Is.EqualTo("-2|b"));
    Assert.That(Query("SELECT (SELECT s),max(x ORDER BY s) FROM t"), Is.EqualTo("Z|3"));
    Assert.That(Query("SELECT s,min(x) FILTER (WHERE 0) FROM t"), Is.EqualTo("a|NULL"));
    Assert.That(Query("SELECT s,max(x) FROM t WHERE 0"), Is.EqualTo("NULL|NULL"));
  }

  [Test]
  public void CorrelatedScalarArgumentsContributeTheirOuterDependencies()
  {
    Exec("CREATE TABLE a(x INTEGER); INSERT INTO a VALUES(1),(2),(3); CREATE TABLE b(y INTEGER); INSERT INTO b VALUES(4),(5)");
    Assert.That(Query("SELECT (SELECT sum((SELECT x UNION SELECT 1234)) FROM b) FROM a"), Is.EqualTo("6"));
    Assert.That(Query("SELECT (SELECT sum((SELECT x+y)) FROM b) FROM a ORDER BY x"), Is.EqualTo("11\n13\n15"));
    Assert.That(Query("SELECT (SELECT sum((SELECT (SELECT x))) FROM b) FROM a"), Is.EqualTo("6"));
    Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT (SELECT sum((SELECT max(x)))) FROM a"));
    Exec("DELETE FROM a");
    // The innermost sum reads only a, so it makes the outer query an aggregate query, where x is neither grouped nor aggregated.
    Assert.That(() => Query("SELECT sum(x) OVER (ORDER BY (SELECT max(x) OVER (ORDER BY sum((SELECT x UNION SELECT 1))))) FROM a"),
        Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("must appear in the GROUP BY clause"));
  }
}
