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
}
