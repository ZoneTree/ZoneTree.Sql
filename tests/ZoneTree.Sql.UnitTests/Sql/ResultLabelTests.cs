namespace ZoneTree.Sql.UnitTests.Sql;

[TestFixture("memory")]
[TestFixture("single-file")]
public sealed class ResultLabelTests(string storage) : SqlTestBase(storage)
{

  string[] Labels(string sql)
  {
    using var statement = Session.Prepare(sql);
    return Enumerable.Range(0, statement.ColumnCount).Select(statement.GetName).ToArray();
  }

  [Test]
  public void NestedViewsNameExpressionsFromTheirOwnSql()
  {
    Exec("CREATE TABLE t(b INTEGER, c INTEGER); INSERT INTO t VALUES (1,3); " +
         "CREATE VIEW v AS SELECT c-b,t.b+t.c FROM t; CREATE VIEW w AS SELECT *,42+5 FROM v");
    Assert.That(Labels("SELECT *,20+1 FROM w"), Is.EqualTo(new[] { "c-b", "t.b+t.c", "42+5", "20+1" }));
    Assert.That(Query("SELECT \"t.b+t.c\",\"c-b\" FROM w"), Is.EqualTo("4|2"));
  }

  [Test]
  public void DirectColumnsUseTheirDeclaredLabelsIncludingRowidAliases()
  {
    Exec("CREATE TABLE t(Alpha INTEGER PRIMARY KEY, BeTa TEXT); CREATE TABLE u(a INT); " +
         "CREATE VIEW v(x,y) AS SELECT * FROM t");
    Assert.That(Labels("SELECT ROWID,beta,(_rowid_),oid,alpha AS y FROM t"),
        Is.EqualTo(new[] { "Alpha", "BeTa", "Alpha", "Alpha", "y" }));
    Assert.That(Labels("SELECT OID,ROWID,_rowid_ FROM u"), Is.EqualTo(new[] { "rowid", "rowid", "rowid" }));
    Assert.That(Labels("SELECT v.x,(Y) FROM v"), Is.EqualTo(new[] { "x", "y" }));
    Assert.That(Labels("INSERT INTO t VALUES (1,NULL) RETURNING oid,(beTA)"), Is.EqualTo(new[] { "Alpha", "BeTa" }));
  }
}
