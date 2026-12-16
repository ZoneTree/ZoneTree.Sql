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

  [Test]
  public void DerivedRowsHaveAddressableNamesWithoutRenamingDirectResults()
  {
    const string projection = "SELECT 1 a,2 a,3 A,4 \"a:1\"";
    Assert.That(Labels(projection), Is.EqualTo(new[] { "a", "a", "A", "a:1" }));
    Exec("CREATE VIEW v AS " + projection + "; CREATE TABLE t AS " + projection);
    foreach (var source in new[] { "v", "t", "(" + projection + ")" })
    {
      Assert.That(Labels("SELECT * FROM " + source), Is.EqualTo(new[] { "a", "a:1", "A:2", "a:3" }));
      Assert.That(Query("SELECT a,\"a:1\",\"a:2\",\"a:3\" FROM " + source), Is.EqualTo("1|2|3|4"));
    }
    Assert.That(Query("WITH c(x,x) AS (SELECT 1,2) SELECT x,\"x:1\" FROM c"), Is.EqualTo("1|2"));
    Exec("CREATE TABLE log(x INTEGER); CREATE TRIGGER vi INSTEAD OF INSERT ON v BEGIN INSERT INTO log VALUES(NEW.\"a:2\"); END");
    Exec("INSERT INTO v VALUES(1,2,3,4)");
    Assert.That(Query("SELECT x FROM log"), Is.EqualTo("3"));
  }

  [Test]
  public void MissingTablesInStoredViewsReportTheirSchema()
  {
    Exec("CREATE TABLE t(x INTEGER); CREATE VIEW v AS SELECT x FROM t; DROP TABLE t; CREATE TEMP TABLE t(y INTEGER)");
    Assert.That(() => Query("SELECT * FROM v"), Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("main.t"));
    Assert.That(() => Query("SELECT * FROM missing"), Throws.TypeOf<ZoneTreeSqlException>().With.Message.EqualTo("no such table: missing"));
  }

  [Test]
  public void WideDerivedRowsPreserveExistingNamesAndSkipTakenSuffixes()
  {
    var columns = string.Join(", ", Enumerable.Range(1, 16).Select(i => $"{i} c{i}"));
    var query = $"SELECT {columns}, 17 \"c1:1\", 18 C1";
    Assert.That(Query($"SELECT c1, c16, \"c1:1\", \"c1:2\" FROM ({query})"), Is.EqualTo("1|16|17|18"));
  }
}
