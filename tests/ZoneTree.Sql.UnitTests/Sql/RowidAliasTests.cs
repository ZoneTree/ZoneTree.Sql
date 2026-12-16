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

  [TestCase("rowid,oid")]
  [TestCase("_rowid_,rowid")]
  [TestCase("oid,OID")]
  public void InsertCannotAssignTheSameHiddenRowidTwice(string names)
  {
    Exec("CREATE TABLE t(x INTEGER)");
    Assert.That(() => Exec($"INSERT INTO t({names},x) VALUES(7,8,1)"),
        Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("specified more than once"));
    Assert.That(Query("SELECT count(*) FROM t"), Is.EqualTo("0"));
    Exec("CREATE TABLE u(rowid INTEGER); INSERT INTO u(rowid,oid) VALUES(7,8)");
    Assert.That(Query("SELECT rowid,oid FROM u"), Is.EqualTo("7|8"));
  }
}
