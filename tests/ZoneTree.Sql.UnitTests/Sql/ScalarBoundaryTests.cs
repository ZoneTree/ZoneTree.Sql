namespace ZoneTree.Sql.UnitTests.Sql;

[TestFixture("memory")]
[TestFixture("single-file")]
public sealed class ScalarBoundaryTests(string storage) : SqlTestBase(storage)
{

  [Test]
  public void ShiftClampsBeforeNegatingTheMinimumInteger()
  {
    Exec("CREATE TABLE t(n INTEGER); INSERT INTO t VALUES(-9223372036854775808),(-64),(-1),(0),(1),(64)");
    Assert.That(Query("SELECT 32>>n,-32<<n FROM t ORDER BY n"),
        Is.EqualTo("0|-1\n0|-1\n64|-16\n32|-32\n16|-64\n0|0"));
    Assert.That(Query("SELECT 32 << -9223372036854775808, -32 >> -9223372036854775808, -32 >> 9223372036854775807"),
        Is.EqualTo("0|0|-1"));
  }
}
