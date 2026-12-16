namespace ZoneTree.Sql.UnitTests.Sql;

[TestFixture("memory")]
[TestFixture("single-file")]
public sealed class DropColumnIntegrityTests(string storage) : SqlTestBase(storage)
{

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
}
