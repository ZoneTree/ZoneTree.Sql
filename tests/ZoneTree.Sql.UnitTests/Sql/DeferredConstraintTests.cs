namespace ZoneTree.Sql.UnitTests.Sql;

[TestFixture("memory")]
[TestFixture("single-file")]
public sealed class DeferredConstraintTests(string storage) : SqlTestBase(storage)
{

  [Test]
  public void AdjacentRealKeysDoNotShareACommitCheck()
  {
    Exec("CREATE TABLE p(x REAL PRIMARY KEY); CREATE TABLE c(x REAL REFERENCES p(x) DEFERRABLE INITIALLY DEFERRED); " +
         "BEGIN; INSERT INTO c VALUES(1.0),(1.0000000000000002); INSERT INTO p VALUES(1.0)");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("COMMIT"));
    Exec("INSERT INTO p VALUES(1.0000000000000002); COMMIT");
    Assert.That(Query("PRAGMA foreign_key_check"), Is.Empty);
  }

  [Test]
  public void CompositeTextKeysMayContainZeroBytes()
  {
    Exec("CREATE TABLE p(x TEXT,y TEXT,PRIMARY KEY(x,y)); " +
         "CREATE TABLE c(x TEXT,y TEXT,FOREIGN KEY(x,y) REFERENCES p(x,y) DEFERRABLE INITIALLY DEFERRED); " +
         "BEGIN; INSERT INTO c VALUES('a'||char(0)||'b','c'),('a','b'||char(0)||'c'); " +
         "INSERT INTO p VALUES('a'||char(0)||'b','c')");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("COMMIT"));
    Exec("ROLLBACK");
  }
}
