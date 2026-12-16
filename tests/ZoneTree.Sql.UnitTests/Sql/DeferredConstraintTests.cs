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

  const string Pending = "CREATE TABLE p(k INTEGER PRIMARY KEY); " +
      "CREATE TABLE c(x INTEGER, pid INTEGER REFERENCES p(k) DEFERRABLE INITIALLY DEFERRED); " +
      "BEGIN; INSERT INTO c VALUES(0,1); ";

  [Test]
  public void RenamingAChildCannotHideAViolation()
  {
    Exec(Pending + "ALTER TABLE c RENAME TO new_c; CREATE TABLE c(z INTEGER)");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("COMMIT"));
    Exec("INSERT INTO p VALUES(1); COMMIT");
  }

  [TestCase("ALTER TABLE p RENAME TO new_p; INSERT INTO new_p VALUES(1)")]
  [TestCase("ALTER TABLE c RENAME COLUMN pid TO pid2; INSERT INTO p VALUES(1)")]
  [TestCase("ALTER TABLE c DROP COLUMN x; INSERT INTO p VALUES(1)")]
  [TestCase("ALTER TABLE c DROP COLUMN pid")]
  [TestCase("DROP TABLE c; CREATE TABLE c(z INTEGER)")]
  public void CommitUsesSurvivingConstraintsAndCurrentOrdinals(string change)
  {
    Exec(Pending + change + "; COMMIT");
    Assert.That(Query("PRAGMA foreign_key_check"), Is.Empty);
  }

  [Test]
  public void AddedGeneratedKeyIsCheckedAgainstTheNewSchema()
  {
    Exec("CREATE TABLE p(k INTEGER PRIMARY KEY); CREATE TABLE c(x INTEGER); INSERT INTO c VALUES(2)");
    Assert.Throws<ZoneTreeSqlException>(() => Exec(
        "ALTER TABLE c ADD COLUMN k INTEGER AS(x+1) REFERENCES p(k) DEFERRABLE INITIALLY DEFERRED"));
    Assert.That(Query("SELECT * FROM c"), Is.EqualTo("2"));
  }

  [TestCase("BEGIN", "COMMIT")]
  [TestCase("SAVEPOINT s", "RELEASE s")]
  public void CannotDisableOrEnableForeignKeysMidTransaction(string begin, string end)
  {
    Exec("CREATE TABLE p(k INTEGER PRIMARY KEY); CREATE TABLE c(k INTEGER REFERENCES p(k)); " +
         begin + "; PRAGMA foreign_keys=OFF");
    Assert.That(Query("PRAGMA foreign_keys"), Is.EqualTo("1"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO c VALUES(2)"));
    Exec(end + "; PRAGMA foreign_keys=OFF; " + begin + "; PRAGMA foreign_keys=ON");
    Assert.That(Query("PRAGMA foreign_keys"), Is.EqualTo("0"));
    Exec(end + "; PRAGMA foreign_keys=ON");
  }

  [TestCase("INSERT INTO p VALUES(1)", false)]
  [TestCase("INSERT INTO c VALUES(2)", true)]
  [TestCase("CREATE TABLE t(x INTEGER)", false)]
  [TestCase("CREATE TEMP TABLE t(x INTEGER)", false)]
  [TestCase("DELETE FROM p", false)]
  public void AutocommitEndsDeferralOnSuccessAndFailure(string statement, bool fails)
  {
    Exec("CREATE TABLE p(k INTEGER PRIMARY KEY); CREATE TABLE c(k INTEGER REFERENCES p(k)); " +
         "PRAGMA defer_foreign_keys=ON");
    if (fails)
      Assert.Throws<ZoneTreeSqlException>(() => Exec(statement));
    else
      Exec(statement);
    Assert.That(Query("PRAGMA defer_foreign_keys"), Is.EqualTo("0"));
    Exec("BEGIN");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO c VALUES(99)"));
    Exec("ROLLBACK");
  }
}
