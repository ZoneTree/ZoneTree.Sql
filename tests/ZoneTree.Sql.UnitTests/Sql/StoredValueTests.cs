namespace ZoneTree.Sql.UnitTests.Sql;

[TestFixture("memory")]
[TestFixture("single-file")]
public sealed class StoredValueTests(string storage) : SqlTestBase(storage)
{
  [TestCase("REAL", "1.5", "0.0")]
  [TestCase("DECIMAL", "1.5", "0")]
  [TestCase("TEXT", "'1'", "'0'")]
  public void CheckUsesSqlTruth(string type, string truth, string falsity)
  {
    Exec($"CREATE TABLE t(x {type} CHECK(x)); INSERT INTO t VALUES({truth}),(NULL)");
    Assert.That(() => Exec($"UPDATE t SET x={falsity}"), Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("CHECK"));
    Assert.That(Query("SELECT count(*) FROM t"), Is.EqualTo("2"));
  }
}
