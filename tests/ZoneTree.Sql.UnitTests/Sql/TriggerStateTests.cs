namespace ZoneTree.Sql.UnitTests.Sql;

[TestFixture("memory")]
[TestFixture("single-file")]
public sealed class TriggerStateTests(string storage) : SqlTestBase(storage)
{

  [Test]
  public void InsertRowidIsVisibleToAfterTriggersAndRestoredOnExit()
  {
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY); CREATE TABLE log(id INTEGER PRIMARY KEY,a INTEGER,b INTEGER); " +
         "CREATE TRIGGER ti AFTER INSERT ON t BEGIN " +
         "INSERT INTO log VALUES(NEW.id*2,last_insert_rowid(),0); UPDATE log SET b=last_insert_rowid(); END; " +
         "CREATE TRIGGER tu AFTER UPDATE ON t BEGIN INSERT INTO log VALUES(41,last_insert_rowid(),0); END; " +
         "INSERT INTO t VALUES(13); UPDATE t SET id=14");
    Assert.That(Query("SELECT * FROM log ORDER BY id"), Is.EqualTo("26|13|26\n41|13|0"));
    Assert.That(Session.LastInsertRowid, Is.EqualTo(13));
  }

  [Test]
  public void NestedChangesCountThePreviousDmlStepAtTheSameDepth()
  {
    Exec("CREATE TABLE a(x INTEGER); CREATE TABLE b(x INTEGER); CREATE TABLE c(x INTEGER); CREATE TABLE log(n INTEGER); " +
         "CREATE TRIGGER ai BEFORE INSERT ON a BEGIN INSERT INTO b VALUES(1),(2); SELECT 1; INSERT INTO log VALUES(changes()); END; " +
         "CREATE TRIGGER bi AFTER INSERT ON b BEGIN INSERT INTO c VALUES(1),(2),(3); INSERT INTO log VALUES(changes()); END");
    Assert.That(Exec("INSERT INTO a VALUES(1)"), Is.EqualTo(1));
    Assert.That(Query("SELECT n FROM log ORDER BY rowid"), Is.EqualTo("3\n3\n2"));
    Assert.That(Query("SELECT changes()"), Is.EqualTo("1"));
  }
}
