namespace ZoneTree.Sql.UnitTests.Sql;

[TestFixture("memory")]
[TestFixture("single-file")]
public sealed class DeferredConstraintTests(string storage) : SqlTestBase(storage)
{
  const string RestrictedParent = "CREATE TABLE p(k INT PRIMARY KEY, name TEXT); " +
      "CREATE TABLE c(pid INT REFERENCES p ON DELETE RESTRICT ON UPDATE RESTRICT); ";

  [Test]
  public void PragmaDefersRestrictUntilAnotherRowRestoresTheKey()
  {
    Exec(RestrictedParent + "INSERT INTO p VALUES(1,'one'),(2,'two'); INSERT INTO c VALUES(1); " +
         "BEGIN; PRAGMA defer_foreign_keys=ON; UPDATE p SET k=k-1; COMMIT");
    Assert.That(Query("SELECT * FROM p ORDER BY k"), Is.EqualTo("0|one\n1|two"));
    Assert.That(Query("SELECT pid FROM c"), Is.EqualTo("1"));
    Assert.That(Query("PRAGMA foreign_key_check"), Is.Empty);
  }

  [Test]
  public void PragmaDefersRestrictUntilAnAfterDeleteTriggerRestoresTheKey()
  {
    Exec(RestrictedParent + "INSERT INTO p VALUES(0,'one'),(1,'two'); INSERT INTO c VALUES(1); " +
         "CREATE TRIGGER restore AFTER DELETE ON p BEGIN INSERT INTO p VALUES(OLD.k,'deleted!'); END; " +
         "BEGIN; PRAGMA defer_foreign_keys=ON; DELETE FROM p WHERE k=1; COMMIT");
    Assert.That(Query("SELECT * FROM p ORDER BY k"), Is.EqualTo("0|one\n1|deleted!"));
    Assert.That(Query("SELECT pid FROM c"), Is.EqualTo("1"));
    Assert.That(Query("PRAGMA foreign_key_check"), Is.Empty);
  }

  [TestCase("UPDATE p SET k=2")]
  [TestCase("DELETE FROM p")]
  public void RestrictRequiresTransactionWideDeferralAndStillChecksAtCommit(string change)
  {
    Exec("CREATE TABLE p(k INTEGER PRIMARY KEY); " +
         "CREATE TABLE c(pid INTEGER REFERENCES p ON UPDATE RESTRICT ON DELETE RESTRICT DEFERRABLE INITIALLY DEFERRED); " +
         "INSERT INTO p VALUES(1); INSERT INTO c VALUES(1); BEGIN");
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Exec(change)).Constraint, Is.EqualTo(ZoneTreeSqlConstraint.ForeignKey));
    Exec("PRAGMA defer_foreign_keys=ON; " + change);
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Exec("COMMIT")).Constraint, Is.EqualTo(ZoneTreeSqlConstraint.ForeignKey));
    Assert.That(Session.InTransaction, Is.True);
    Exec("INSERT INTO p VALUES(1); COMMIT");
    Assert.That(Query("PRAGMA foreign_key_check"), Is.Empty);
  }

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

  [TestCase("INSERT INTO c VALUES(3,99),(1,7)")]
  [TestCase("DROP TABLE root")]
  [TestCase("DROP TABLE temp.root")]
  public void StatementRollbackDiscardsOnlyItsOwnDeferredChecks(string statement)
  {
    // An imported orphan must not be rechecked because a second reference
    // to the same parent appeared only in a rolled-back statement.
    Exec("PRAGMA foreign_keys=OFF; CREATE TABLE p(id INTEGER PRIMARY KEY); " +
         "CREATE TABLE c(id INTEGER PRIMARY KEY, pid INTEGER REFERENCES p DEFERRABLE INITIALLY DEFERRED); " +
         "INSERT INTO c VALUES(1,99); PRAGMA foreign_keys=ON");
    if (statement.StartsWith("DROP", StringComparison.Ordinal))
    {
      var schema = statement.Contains("temp.", StringComparison.Ordinal) ? "TEMP" : "";
      Exec($"CREATE {schema} TABLE root(k INTEGER PRIMARY KEY); " +
           $"CREATE {schema} TABLE link(k INTEGER REFERENCES root ON DELETE CASCADE); " +
           "INSERT INTO root VALUES(1); INSERT INTO link VALUES(1); " +
           "CREATE TEMP TRIGGER fail AFTER DELETE ON link BEGIN INSERT INTO c VALUES(3,99); SELECT RAISE(ABORT,'stop'); END");
    }
    Exec("BEGIN; INSERT INTO c VALUES(2,7)");
    Assert.Catch<ZoneTreeSqlException>(() => Exec(statement));
    Assert.That(Query("SELECT id FROM c ORDER BY id"), Is.EqualTo("1\n2"));
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Exec("COMMIT")).Constraint, Is.EqualTo(ZoneTreeSqlConstraint.ForeignKey));
    Exec("INSERT INTO p VALUES(7); COMMIT");
    Assert.That(Query("PRAGMA foreign_key_check"), Is.EqualTo("c|1|p|0"));
  }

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

  [TestCase("TEXT COLLATE NOCASE", "'abc'", "ABC", "")]
  [TestCase("INTEGER", "1", "01", "DELETE FROM p;")]
  public void RebuiltParentMustMatchTheStoredChildValues(string type, string key, string child, string beforeDrop)
  {
    Exec($"CREATE TABLE p(k {type} PRIMARY KEY); " +
         "CREATE TABLE c(pid TEXT REFERENCES p DEFERRABLE INITIALLY DEFERRED); " +
         $"INSERT INTO p VALUES({key}); INSERT INTO c VALUES(NULL),('{child}'); " +
         $"BEGIN; {beforeDrop} DROP TABLE p; CREATE TABLE p(k TEXT PRIMARY KEY); INSERT INTO p VALUES({key})");
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Exec("COMMIT")).Constraint, Is.EqualTo(ZoneTreeSqlConstraint.ForeignKey));
    Exec($"INSERT INTO p VALUES('{child}'); COMMIT");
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
         begin + "; PRAGMA foreign_keys=ON");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("PRAGMA foreign_keys=OFF"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("PRAGMA foreign_keys=nonsense"));
    Assert.Throws<ZoneTreeSqlException>(() => Session.ForeignKeys = false);
    Assert.That(Query("PRAGMA foreign_keys"), Is.EqualTo("1"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO c VALUES(2)"));
    Exec(end + "; PRAGMA foreign_keys=OFF; " + begin + "; PRAGMA foreign_keys=OFF");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("PRAGMA foreign_keys=ON"));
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

  [TestCase("CREATE TEMP TABLE c(val INTEGER)")]
  [TestCase("CREATE TEMP TABLE p(k INTEGER PRIMARY KEY); INSERT INTO p VALUES(1)")]
  public void TemporaryNamesCannotHidePendingMainViolations(string shadow)
  {
    Exec(Pending + shadow);
    Assert.Throws<ZoneTreeSqlException>(() => Exec("COMMIT"));
    Assert.That(Query("PRAGMA foreign_key_check"), Is.EqualTo("c|1|p|0"));
    Exec("ROLLBACK");
  }

  [Test]
  public void MainChildUsesMainParentAndRemainsVisibleToDelete()
  {
    Exec("CREATE TABLE p(k INTEGER PRIMARY KEY); CREATE TABLE c(k INTEGER REFERENCES p(k)); " +
         "CREATE TEMP TABLE p(k INTEGER PRIMARY KEY); INSERT INTO p VALUES(1)");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO c VALUES(1)"));
    Exec("DROP TABLE temp.p; INSERT INTO p VALUES(1); INSERT INTO c VALUES(1); CREATE TEMP TABLE c(x INTEGER)");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("DELETE FROM p"));
    Assert.That(Query("PRAGMA foreign_key_check"), Is.Empty);
  }

  [TestCase("TEMP", "")]
  [TestCase("", "TEMP")]
  public void DropCascadeChecksDeferredTriggerWritesInTheirOwnSchema(string dropped, string destination)
  {
    Exec($"""
        CREATE {dropped} TABLE p(id INTEGER PRIMARY KEY);
        CREATE {dropped} TABLE c(pid INTEGER REFERENCES p ON DELETE CASCADE);
        INSERT INTO p VALUES(1); INSERT INTO c VALUES(1);
        CREATE {destination} TABLE target(id INTEGER PRIMARY KEY);
        CREATE {destination} TABLE audit(pid INTEGER REFERENCES target DEFERRABLE INITIALLY DEFERRED);
        CREATE TEMP TRIGGER log AFTER DELETE ON c BEGIN INSERT INTO audit VALUES(OLD.pid); END;
        """);
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Exec("DROP TABLE p")).Constraint,
        Is.EqualTo(ZoneTreeSqlConstraint.ForeignKey));
    Assert.That(Query("SELECT * FROM c"), Is.EqualTo("1"));
    Assert.That(Query("SELECT * FROM audit"), Is.Empty);
    Exec("INSERT INTO target VALUES(1); DROP TABLE p");
    Assert.That(Query("SELECT * FROM audit"), Is.EqualTo("1"));
  }

  [Test]
  public void TemporaryChildResolvesOnlyTemporaryParents()
  {
    Exec("CREATE TABLE p(k INTEGER PRIMARY KEY); INSERT INTO p VALUES(1); " +
         "CREATE TEMP TABLE c(pid INTEGER REFERENCES p(k))");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO c VALUES(1)"));
    Exec("CREATE TEMP TABLE p(k INTEGER PRIMARY KEY); PRAGMA foreign_keys=OFF; INSERT INTO c(rowid,pid) VALUES(7,1)");
    Assert.That(Query("PRAGMA temp.foreign_key_check"), Is.EqualTo("c|7|p|0"));
    Assert.That(Query("PRAGMA temporary.foreign_key_check(c)"), Is.EqualTo("c|7|p|0"));
    Assert.That(Query("PRAGMA foreign_key_check"), Is.Empty);
  }
}
