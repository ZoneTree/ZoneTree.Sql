namespace ZoneTree.Sql.UnitTests.Sql;

[TestFixture("memory")]
[TestFixture("single-file")]
public sealed class ConflictPolicyTests(string storage) : SqlTestBase(storage)
{
  [TestCase("FAIL", false, "1\n10")]
  [TestCase("ROLLBACK", false, "")]
  [TestCase("ABORT", false, "10")]
  [TestCase("FAIL", true, "1\n10")]
  [TestCase("ROLLBACK", true, "")]
  [TestCase("ABORT", true, "10")]
  public void ExplicitTransactionHonorsConflictPolicy(string action, bool trigger, string expected)
  {
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY)");
    if (trigger)
      Exec($"CREATE TRIGGER stop BEFORE INSERT ON t WHEN NEW.id=2 BEGIN SELECT RAISE({action},'stop'); END");
    Exec("BEGIN; INSERT INTO t VALUES(10)");
    var sql = trigger ? "INSERT INTO t VALUES(1),(2)" : $"INSERT OR {action} INTO t VALUES(1),(1)";
    Assert.Catch<ZoneTreeSqlException>(() => Exec(sql));
    Assert.That(Session.InTransaction, Is.EqualTo(action != "ROLLBACK"));
    if (Session.InTransaction)
      Exec("COMMIT");
    Assert.That(Query("SELECT * FROM t ORDER BY id"), Is.EqualTo(expected));
  }

  [TestCase("UNIQUE", "1")]
  [TestCase("NOT NULL", "NULL")]
  [TestCase("CHECK(x>0)", "-1")]
  public void AutocommitFailKeepsOnlySuccessfulRows(string constraint, string bad)
  {
    Exec($"CREATE TABLE t(x INTEGER {constraint})");
    Assert.Throws<ZoneTreeSqlException>(() => Exec($"INSERT OR FAIL INTO t VALUES(1),({bad}),(2)"));
    Assert.That(Session.Changes, Is.EqualTo(1));
    Assert.That(Query("SELECT x FROM t"), Is.EqualTo("1"));
  }

  [Test]
  public void FailKeepsSavepointUndoAndForeignKeysStillAbortTheStatement()
  {
    Exec("CREATE TABLE p(id INTEGER PRIMARY KEY); CREATE TABLE c(pid INTEGER REFERENCES p(id)); SAVEPOINT s");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT OR FAIL INTO p VALUES(1),(1)"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT OR FAIL INTO c VALUES(1),(2)"));
    Assert.That(Query("SELECT * FROM c"), Is.Empty);
    Assert.That(Query("SELECT * FROM p"), Is.EqualTo("1"));
    Exec("ROLLBACK TO s; RELEASE s");
    Assert.That(Query("SELECT * FROM p"), Is.Empty);
  }
}
