namespace ZoneTree.Sql.UnitTests.Sql;

[TestFixture("memory")]
[TestFixture("single-file")]
public sealed class ReplacementCascadeTests(string storage) : SqlTestBase(storage)
{

  const string Setup = "CREATE TABLE p(id INTEGER PRIMARY KEY, k TEXT UNIQUE); " +
      "CREATE TABLE c(pid INTEGER REFERENCES p(id) ON DELETE CASCADE); " +
      "INSERT INTO p VALUES(1,'a'); INSERT INTO c VALUES(1); ";

  [TestCase("INSERT INTO p VALUES(3,'a')", "REPLACE INTO p VALUES(2,'a')")]
  [TestCase("INSERT INTO p VALUES(2,'z')", "REPLACE INTO p VALUES(2,'a')")]
  [TestCase("INSERT INTO p VALUES(1,'z')", "REPLACE INTO p VALUES(1,'a')")]
  public void CascadeCannotReclaimACheckedKey(string trigger, string replace)
  {
    Exec(Setup + $"CREATE TRIGGER d AFTER DELETE ON c BEGIN {trigger}; END; BEGIN");
    Assert.Throws<ZoneTreeSqlException>(() => Exec(replace));
    Exec("COMMIT");
    Assert.That(Query("SELECT * FROM p"), Is.EqualTo("1|a"));
    Assert.That(Query("SELECT * FROM c"), Is.EqualTo("1"));
    Assert.That(Query("SELECT id FROM p WHERE k='z'"), Is.Empty);
  }

  [Test]
  public void CascadeCanStillInsertADifferentRow()
  {
    Exec(Setup + "CREATE TRIGGER d AFTER DELETE ON c BEGIN INSERT INTO p VALUES(1,'b'); END; " +
         "REPLACE INTO p VALUES(2,'a')");
    Assert.That(Query("SELECT * FROM p ORDER BY id"), Is.EqualTo("1|b\n2|a"));
  }

  [TestCase("CASCADE", "")]
  [TestCase("SET NULL", "2|NULL|a")]
  public void SelfReferencingReplacementPreservesCascadeResult(string action, string expected)
  {
    Exec($"CREATE TABLE t(id INTEGER PRIMARY KEY,pid INTEGER REFERENCES t(id) ON DELETE {action}, k TEXT UNIQUE); " +
         "INSERT INTO t VALUES(1,NULL,'a'),(2,1,'b'); UPDATE OR REPLACE t SET k='a' WHERE id=2");
    Assert.That(Query("SELECT * FROM t"), Is.EqualTo(expected));
    Assert.That(Query("PRAGMA foreign_key_check"), Is.Empty);
  }

  [Test]
  public void CascadeRemovingTheReplacementCannotStrandAnotherChild()
  {
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY,pid INTEGER REFERENCES t ON DELETE CASCADE,k TEXT UNIQUE); " +
         "CREATE TABLE c(k TEXT REFERENCES t(k)); INSERT INTO t VALUES(1,NULL,'a'),(2,1,'b'); INSERT INTO c VALUES('a')");
    const string update = "UPDATE OR REPLACE t SET k='a' WHERE id=2";
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Exec(update)).Constraint, Is.EqualTo(ZoneTreeSqlConstraint.ForeignKey));
    Assert.That(Query("SELECT * FROM t ORDER BY id"), Is.EqualTo("1|NULL|a\n2|1|b"));
    Exec("BEGIN; PRAGMA defer_foreign_keys=ON; " + update);
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Exec("COMMIT")).Constraint, Is.EqualTo(ZoneTreeSqlConstraint.ForeignKey));
    Exec("INSERT INTO t VALUES(3,NULL,'a'); COMMIT");
    Assert.That(Query("PRAGMA foreign_key_check"), Is.Empty);
  }

  [Test]
  public void CascadeChangingTheGeneratedReplacementKeyCannotStrandAnotherChild()
  {
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY,pid INTEGER REFERENCES t ON DELETE SET NULL, x INTEGER, " +
         "k INTEGER AS (x+COALESCE(pid,0)) STORED UNIQUE); CREATE TABLE c(k INTEGER REFERENCES t(k)); " +
         "INSERT INTO t(id,pid,x) VALUES(1,NULL,10),(2,1,7); INSERT INTO c VALUES(10)");
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Exec("UPDATE OR REPLACE t SET x=9 WHERE id=2")).Constraint,
        Is.EqualTo(ZoneTreeSqlConstraint.ForeignKey));
    Assert.That(Query("SELECT k FROM t ORDER BY id"), Is.EqualTo("10\n8"));
    Assert.That(Query("PRAGMA foreign_key_check"), Is.Empty);
  }

  [Test]
  public void CascadeChangingUpdateTargetDoesNotLeaveAStaleIndexEntry()
  {
    Exec(Setup + "INSERT INTO p VALUES(2,'b'); " +
         "CREATE TRIGGER d AFTER DELETE ON c BEGIN UPDATE p SET k='z' WHERE id=2; END; " +
         "UPDATE OR REPLACE p SET k='a' WHERE id=2");
    Assert.That(Query("SELECT * FROM p"), Is.EqualTo("2|a"));
    Assert.That(Query("SELECT id FROM p WHERE k='z'"), Is.Empty);
  }

  [Test]
  public void UpdateAbortsIfCascadeReclaimsAUniqueKey()
  {
    Exec(Setup + "INSERT INTO p VALUES(2,'b'); CREATE TRIGGER d AFTER DELETE ON c BEGIN INSERT INTO p VALUES(3,'a'); END");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("UPDATE OR REPLACE p SET k='a' WHERE id=2"));
    Assert.That(Query("SELECT * FROM p ORDER BY id"), Is.EqualTo("1|a\n2|b"));
    Assert.That(Query("SELECT * FROM c"), Is.EqualTo("1"));
  }
}
