namespace ZoneTree.Sql.UnitTests.Sql;

[TestFixture("memory")]
[TestFixture("single-file")]
public sealed class DropColumnIntegrityTests(string storage) : SqlTestBase(storage)
{
  [Test]
  public void CannotDropTheLastNonGeneratedColumn()
  {
    Exec("CREATE TABLE t(x INTEGER, g INTEGER AS(1)); INSERT INTO t(x) VALUES(42)");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("ALTER TABLE t DROP COLUMN x"));
    Assert.That(Query("SELECT * FROM t"), Is.EqualTo("42|1"));
    Exec("ALTER TABLE t DROP COLUMN g");
    Assert.That(Query("SELECT * FROM t"), Is.EqualTo("42"));
  }

  [Test]
  public void DroppedColumnTakesItsOwnChecksEvenWhenTheyReadAnotherColumn()
  {
    Exec("CREATE TABLE t(id INTEGER, x INTEGER CONSTRAINT positive CHECK(id>0)); " +
         "ALTER TABLE t DROP COLUMN x; INSERT INTO t VALUES(-1)");
    Assert.That(Query("SELECT * FROM t"), Is.EqualTo("-1"));
  }

  [Test]
  public void IdenticalSurvivingCheckStillApplies()
  {
    Exec("CREATE TABLE t(id INTEGER CHECK(id>0), x INTEGER CHECK(id>0)); ALTER TABLE t DROP COLUMN x");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO t VALUES(-1)"));
  }

  [TestCase("CREATE TABLE t(id INTEGER, x INTEGER CHECK(x>0), CHECK(x>0))")]
  [TestCase("CREATE TABLE t(id INTEGER, x INTEGER REFERENCES p(id), FOREIGN KEY(x) REFERENCES p(id))")]
  public void TableConstraintIsNotOwnedByTheDroppedColumn(string sql)
  {
    Exec("CREATE TABLE p(id INTEGER PRIMARY KEY); " + sql);
    Assert.Throws<ZoneTreeSqlException>(() => Exec("ALTER TABLE t DROP COLUMN x"));
    Assert.That(Query("SELECT COUNT(*) FROM t"), Is.EqualTo("0"));
  }

  [TestCase("CREATE VIEW v AS SELECT x FROM t")]
  [TestCase("CREATE VIEW v AS SELECT * FROM t; CREATE VIEW w AS SELECT x FROM v")]
  [TestCase("CREATE TRIGGER ti AFTER INSERT ON t BEGIN INSERT INTO log VALUES(NEW.x); END")]
  [TestCase("CREATE TRIGGER ti AFTER INSERT ON log BEGIN UPDATE t SET x=NEW.y; END")]
  public void CannotInvalidateExistingSchemaObjects(string dependent)
  {
    Exec("CREATE TABLE t(id INTEGER,x INTEGER); CREATE TABLE log(y INTEGER); " + dependent);
    Assert.Throws<ZoneTreeSqlException>(() => Exec("ALTER TABLE t DROP COLUMN x"));
    Exec("INSERT INTO t VALUES(1,2)");
    Assert.That(Query("SELECT x FROM t"), Is.EqualTo("2"));
  }

  [Test]
  public void UnrelatedNamesAndPreexistingBrokenViewsDoNotBlockDrop()
  {
    Exec("CREATE TABLE t(id INTEGER,x INTEGER); CREATE TABLE u(x INTEGER); " +
         "CREATE VIEW v AS SELECT x FROM u; CREATE TABLE missing(x INTEGER); CREATE VIEW future AS SELECT x FROM missing; DROP TABLE missing; " +
         "ALTER TABLE t DROP COLUMN x; INSERT INTO t VALUES(1)");
    Assert.That(Query("SELECT * FROM t"), Is.EqualTo("1"));
  }
}
