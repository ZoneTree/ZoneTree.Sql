namespace ZoneTree.Sql.UnitTests.Sql;

[TestFixture("memory")]
[TestFixture("single-file")]
public sealed class TransactionalSchemaTests(string storage) : SqlTestBase(storage)
{

  [Test]
  public void FailedIndexBuildDoesNotMutateThePreviousStatementSchema()
  {
    Exec("BEGIN; CREATE TABLE t(x INTEGER); INSERT INTO t VALUES(1),(1)");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("CREATE UNIQUE INDEX ux ON t(x)"));
    Assert.That(Query("SELECT x FROM t WHERE x=1"), Is.EqualTo("1\n1"));
    Exec("COMMIT");
    Assert.That(Query("SELECT x FROM t WHERE x=1"), Is.EqualTo("1\n1"));
    Assert.That(Query("PRAGMA index_list(t)"), Is.Empty);
  }
}
