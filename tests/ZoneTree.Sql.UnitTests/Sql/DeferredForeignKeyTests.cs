namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>
/// Deferred foreign keys, against SQLite 3.53: DEFERRABLE INITIALLY DEFERRED keys and
/// PRAGMA defer_foreign_keys are checked when the transaction commits.
/// </summary>
/// <remarks>Runs on an in-memory database and on a single-file database.</remarks>
[TestFixture("memory")]
[TestFixture("single-file")]
public sealed class DeferredForeignKeyTests : SqlTestBase
{
  public DeferredForeignKeyTests(string storage)
      : base(storage)
  {
  }

  [SetUp]
  public void CreateTables()
  {
    Exec("PRAGMA foreign_keys = ON");
    Exec("CREATE TABLE p (id INTEGER PRIMARY KEY, name TEXT)");
    Exec("CREATE TABLE c (id INTEGER PRIMARY KEY, pid INTEGER REFERENCES p (id) DEFERRABLE INITIALLY DEFERRED)");
    Exec("CREATE TABLE i (id INTEGER PRIMARY KEY, pid INTEGER REFERENCES p (id))");
  }

  static void Fails(Action action) =>
      Assert.That(action, Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("FOREIGN KEY constraint failed"));

  [Test]
  public void ChecksAtCommit()
  {
    Exec("BEGIN");
    Exec("INSERT INTO c VALUES (1, 10)");
    Exec("INSERT INTO p VALUES (10, 'a')");
    Exec("COMMIT");
    Assert.That(Query("SELECT pid FROM c"), Is.EqualTo("10"));
  }

  [Test]
  public void FailedCommitLeavesTheTransactionOpen()
  {
    Exec("BEGIN");
    Exec("INSERT INTO c VALUES (1, 10)");
    Fails(() => Exec("COMMIT"));
    Assert.That(Session.InTransaction, Is.True);
    // Fix it and commit, as SQLite allows.
    Exec("DELETE FROM c WHERE id = 1");
    Exec("COMMIT");
    Assert.That(Query("SELECT count(*) FROM c"), Is.EqualTo("0"));
  }

  [Test]
  public void AutocommitChecksAtStatementEnd()
  {
    Fails(() => Exec("INSERT INTO c VALUES (1, 10)"));
    Assert.That(Query("SELECT count(*) FROM c"), Is.EqualTo("0"));
    Exec("INSERT INTO p VALUES (10, 'a')");
    Exec("INSERT INTO c VALUES (1, 10)");
    // Deleting the parent breaks the key at the statement's end.
    Fails(() => Exec("DELETE FROM p"));
    Assert.That(Query("SELECT count(*) FROM p"), Is.EqualTo("1"));
  }

  [Test]
  public void ParentChangesAreDeferred()
  {
    Exec("INSERT INTO p VALUES (10, 'a')");
    Exec("INSERT INTO c VALUES (1, 10)");
    Exec("BEGIN");
    Exec("DELETE FROM p WHERE id = 10");
    Exec("INSERT INTO p VALUES (10, 'b')");
    Exec("COMMIT");
    Exec("BEGIN");
    Exec("UPDATE p SET id = 11");
    Fails(() => Exec("COMMIT"));
    Exec("UPDATE c SET pid = 11");
    Exec("COMMIT");
    Assert.That(Query("SELECT c.id, p.name FROM c JOIN p ON p.id = c.pid"), Is.EqualTo("1|b"));
  }

  [Test]
  public void ImmediateKeysStillFailAtOnce()
  {
    Exec("BEGIN");
    Fails(() => Exec("INSERT INTO i VALUES (1, 10)"));
    Exec("ROLLBACK");
  }

  [Test]
  public void PragmaDefersEveryKeyUntilTheTransactionEnds()
  {
    Exec("BEGIN");
    Exec("PRAGMA defer_foreign_keys = ON");
    Assert.That(Query("PRAGMA defer_foreign_keys"), Is.EqualTo("1"));
    Exec("INSERT INTO i VALUES (1, 10)");
    Exec("INSERT INTO p VALUES (10, 'a')");
    Exec("COMMIT");
    Assert.That(Query("PRAGMA defer_foreign_keys"), Is.EqualTo("0"));
    Exec("BEGIN");
    Fails(() => Exec("INSERT INTO i VALUES (2, 20)"));
    Exec("ROLLBACK");
  }

  [Test]
  public void RollbackDropsPendingChecks()
  {
    Exec("BEGIN");
    Exec("INSERT INTO c VALUES (1, 10)");
    Exec("ROLLBACK");
    Exec("BEGIN");
    Exec("INSERT INTO p VALUES (5, 'x')");
    Exec("COMMIT");
    Assert.That(Query("SELECT count(*) FROM c"), Is.EqualTo("0"));
  }
}
