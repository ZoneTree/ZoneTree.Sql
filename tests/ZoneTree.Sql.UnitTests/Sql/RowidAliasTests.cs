namespace ZoneTree.Sql.UnitTests.Sql;

[TestFixture("memory")]
[TestFixture("single-file")]
public sealed class RowidAliasTests(string storage) : SqlTestBase(storage)
{

  [TestCase("UPDATE t SET id=10")]
  [TestCase("UPDATE t SET rowid=10")]
  [TestCase("INSERT INTO t VALUES(1) ON CONFLICT(id) DO UPDATE SET id=10")]
  public void CheckSeesUpdatedRowid(string update)
  {
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY CHECK(rowid<5)); INSERT INTO t VALUES(1)");
    Assert.Throws<ZoneTreeSqlException>(() => Exec(update));
    Assert.That(Query("SELECT rowid FROM t"), Is.EqualTo("1"));
  }

  [Test]
  public void BeforeTriggersAndGeneratedValuesSeeNewAlias()
  {
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY, x INTEGER AS(rowid*2)); CREATE TABLE log(id INTEGER, r INTEGER); " +
         "CREATE TRIGGER bi BEFORE INSERT ON t BEGIN INSERT INTO log VALUES(NEW.id,NEW.rowid); END; " +
         "CREATE TRIGGER bu BEFORE UPDATE ON t BEGIN INSERT INTO log VALUES(NEW.id,NEW.rowid); END; " +
         "INSERT INTO t(rowid) VALUES(7); UPDATE t SET id=8");
    Assert.That(Query("SELECT * FROM log ORDER BY rowid"), Is.EqualTo("7|7\n8|8"));
    Assert.That(Query("SELECT x FROM t"), Is.EqualTo("16"));
  }
}
