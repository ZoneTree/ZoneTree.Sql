namespace ZoneTree.Sql.UnitTests.Sql;

[TestFixture("memory")]
[TestFixture("single-file")]
public sealed class BufferedWriteTests(string storage) : SqlTestBase(storage)
{
  const string Seed = "CREATE TABLE t(id INTEGER PRIMARY KEY, k INTEGER UNIQUE); INSERT INTO t VALUES(1,10),(2,20);";

  [Test]
  public void ReplaceDoesNotResurrectAQueuedRow()
  {
    Exec(Seed);
    Assert.That(Exec("UPDATE OR REPLACE t SET k=k+10"), Is.EqualTo(1));
    Assert.That(Query("SELECT * FROM t ORDER BY id"), Is.EqualTo("1|20"));
    Assert.That(Query("SELECT id FROM t WHERE k=20"), Is.EqualTo("1"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO t VALUES(3,20)"));
  }

  [TestCase("DELETE FROM t WHERE id=2", "1|11")]
  [TestCase("UPDATE t SET k=30 WHERE id=2", "1|11\n2|31")]
  public void UpdateRefreshesTargetsChangedByATrigger(string change, string expected)
  {
    Exec(Seed + $"CREATE TRIGGER u AFTER UPDATE ON t WHEN NEW.id=1 BEGIN {change}; END;");
    Exec("UPDATE t SET k=k+1");
    Assert.That(Query("SELECT * FROM t ORDER BY id"), Is.EqualTo(expected));
    Assert.That(Query("SELECT id FROM t WHERE k=30"), Is.Empty);
  }
}
