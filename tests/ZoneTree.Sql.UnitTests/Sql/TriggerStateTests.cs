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
}
