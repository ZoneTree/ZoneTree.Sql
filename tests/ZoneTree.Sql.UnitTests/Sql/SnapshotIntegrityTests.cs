namespace ZoneTree.Sql.UnitTests.Sql;

[TestFixture("memory")]
[TestFixture("single-file")]
public sealed class SnapshotIntegrityTests(string storage) : SqlTestBase(storage)
{
  [TestCase("BEGIN")]
  [TestCase("BEGIN ISOLATION LEVEL SNAPSHOT")]
  public void ATransactionCannotSwitchViewDefinitionsMidSnapshot(string begin)
  {
    Exec("CREATE VIEW policy AS SELECT 1 AS allowed");
    Exec(begin);
    Assert.That(Query("SELECT allowed FROM policy"), Is.EqualTo("1"));
    using var other = Database.OpenSession();
    other.Execute("BEGIN; DROP VIEW policy; CREATE VIEW policy AS SELECT 0 AS allowed; COMMIT");
    var error = Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT allowed FROM policy"));
    Assert.That(error.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Schema));
    Exec("ROLLBACK");
    Assert.That(Query("SELECT allowed FROM policy"), Is.EqualTo("0"));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void SerializableWritesCannotRelyOnARetiredView(bool trigger)
  {
    Exec("CREATE TABLE backup(active INTEGER); INSERT INTO backup VALUES(1); " +
         "CREATE VIEW service AS SELECT 1 AS active");
    if (trigger)
      Exec("CREATE TRIGGER guard BEFORE UPDATE ON backup WHEN (SELECT active FROM service)=0 " +
           "BEGIN SELECT RAISE(ABORT,'last service'); END");
    var sql = trigger ? "UPDATE backup SET active=0" : "UPDATE backup SET active=0 WHERE (SELECT active FROM service)=1";
    using var update = Session.Prepare(sql);
    // Warm the statement and any trigger programs in a different transaction.
    Exec("BEGIN");
    update.Step();
    update.Reset();
    Exec("ROLLBACK; BEGIN");
    update.Step();
    Assert.That(Query("SELECT active FROM backup"), Is.EqualTo("0"));
    using var other = Database.OpenSession();
    other.Execute("BEGIN");
    Assert.That(other.ExecuteScalar("SELECT active FROM backup"), Is.EqualTo(1));
    other.Execute("DROP VIEW service; CREATE VIEW service AS SELECT 0 AS active; COMMIT");
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Exec("COMMIT")).Code, Is.EqualTo(ZoneTreeSqlErrorCode.Schema));
    Assert.That(Query("SELECT active FROM backup"), Is.EqualTo("1"));
  }

  [TestCase("DROP TRIGGER vi", true)]
  [TestCase("CREATE VIEW unrelated AS SELECT 1", false)]
  public void WritesThroughAViewDependOnItsInsteadOfTriggers(string ddl, bool invalidated)
  {
    Exec("CREATE TABLE t(k INTEGER); CREATE VIEW v AS SELECT k FROM t; " +
         "CREATE TRIGGER vi INSTEAD OF INSERT ON v BEGIN INSERT INTO t VALUES(NEW.k); END; " +
         "BEGIN ISOLATION LEVEL SNAPSHOT; INSERT INTO v VALUES(1)");
    using var other = Database.OpenSession();
    other.Execute(ddl);
    if (invalidated)
      Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Exec("COMMIT")).Code, Is.EqualTo(ZoneTreeSqlErrorCode.Schema));
    else
      Exec("COMMIT");
    Assert.That(Query("SELECT k FROM t"), Is.EqualTo(invalidated ? "" : "1"));
  }

  [TestCase("PRAGMA integrity_check")]
  [TestCase("PRAGMA quick_check")]
  public void IntegrityCheckReadsTheTransactionsOwnIndexBuild(string check)
  {
    Exec("CREATE TABLE t(k INTEGER); INSERT INTO t VALUES(1); BEGIN; CREATE INDEX ix ON t(k); INSERT INTO t VALUES(2)");
    Assert.That(Query(check), Is.EqualTo("ok"));
    Exec("ROLLBACK");
    Assert.That(Query("SELECT k FROM t"), Is.EqualTo("1"));
    Assert.That(Query("PRAGMA index_list(t)"), Is.Empty);
  }

  [Test]
  public void IntegrityCheckRejectsAnIndexNewerThanTheSnapshot()
  {
    Exec("CREATE TABLE t(k INTEGER); INSERT INTO t VALUES(1); BEGIN ISOLATION LEVEL SNAPSHOT");
    Assert.That(Query("SELECT k FROM t"), Is.EqualTo("1"));
    using var other = Database.OpenSession();
    other.Execute("CREATE INDEX ix ON t(k)");
    var error = Assert.Throws<ZoneTreeSqlException>(() => Query("PRAGMA integrity_check"));
    Assert.That(error.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Schema));
    Exec("COMMIT");
    Assert.That(Query("PRAGMA integrity_check"), Is.EqualTo("ok"));
  }

  [TestCase("CREATE UNIQUE INDEX ux ON t(k)", true)]
  [TestCase("CREATE UNIQUE INDEX ux ON t(k)", false)]
  [TestCase("ALTER TABLE t ADD COLUMN v INTEGER AS(k+1) STORED NOT NULL", true)]
  [TestCase("ALTER TABLE t ADD COLUMN v INTEGER AS(k+1) STORED NOT NULL", false)]
  [TestCase("ALTER TABLE t ADD COLUMN a INTEGER DEFAULT 0 CHECK(k<15)", false)]
  [TestCase("ALTER TABLE t ADD COLUMN a INTEGER NOT NULL", false)]
  public void SnapshotCannotPublishSchemaThatMissedARow(string ddl, bool insertFirst)
  {
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY, k INTEGER); BEGIN ISOLATION LEVEL SNAPSHOT");
    Assert.That(Query("SELECT * FROM t"), Is.Empty);
    using var other = Database.OpenSession();
    if (insertFirst)
      other.Execute("INSERT INTO t VALUES(2,20)");
    Exec(ddl);
    if (!insertFirst)
      other.Execute("INSERT INTO t VALUES(2,20)");
    var ex = Assert.Throws<ZoneTreeSqlException>(() => Exec("COMMIT"));
    Assert.That(ex.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Busy));
    Assert.That(Query("SELECT * FROM t WHERE k=20"), Is.EqualTo("2|20"));
    Assert.That(Query("PRAGMA index_list(t)"), Is.Empty);
  }

  const string Parent = "CREATE TABLE p(id INTEGER PRIMARY KEY); " +
      "CREATE TABLE c(pid INTEGER REFERENCES p(id)); INSERT INTO p VALUES(1); BEGIN ISOLATION LEVEL SNAPSHOT";

  [TestCase("DELETE FROM p")]
  [TestCase("UPDATE p SET id=2")]
  [TestCase("CREATE TEMP TABLE copy AS SELECT pid FROM c WHERE pid=1")]
  [TestCase("INSERT INTO source VALUES(1)")]
  [TestCase("INSERT INTO guarded VALUES(1)")]
  public void NestedReadsCannotUseAnIndexNewerThanTheSnapshot(string statement)
  {
    Exec("CREATE TABLE p(id INTEGER PRIMARY KEY); CREATE TABLE c(pid INTEGER REFERENCES p); " +
         "INSERT INTO p VALUES(1); INSERT INTO c VALUES(1); " +
         "CREATE TABLE source(k INTEGER); CREATE TABLE guarded(k INTEGER); CREATE TABLE log(k INTEGER); " +
         "CREATE TRIGGER record AFTER INSERT ON source BEGIN INSERT INTO log SELECT pid FROM c WHERE pid=1; END; " +
         "CREATE TRIGGER check_row AFTER INSERT ON guarded WHEN EXISTS(SELECT 1 FROM c WHERE pid=1) " +
         "BEGIN INSERT INTO log VALUES(1); END; BEGIN ISOLATION LEVEL SNAPSHOT");
    Assert.That(Query("SELECT pid FROM c"), Is.EqualTo("1"));
    using var other = Database.OpenSession();
    other.Execute("CREATE INDEX ix ON c(pid)");
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Exec(statement)).Code, Is.EqualTo(ZoneTreeSqlErrorCode.Schema));
    Exec("COMMIT");
    Assert.That(Query("SELECT * FROM p"), Is.EqualTo("1"));
    Assert.That(Query("SELECT * FROM source UNION ALL SELECT * FROM guarded"), Is.Empty);
    Assert.That(Query("PRAGMA foreign_key_check"), Is.Empty);
  }

  [TestCase("INSERT INTO c VALUES(1)", "DELETE FROM p")]
  [TestCase("DELETE FROM p", "INSERT INTO c VALUES(1)")]
  [TestCase("DROP TABLE p", "INSERT INTO c VALUES(1)")]
  public void SnapshotCannotCommitAnOrphan(string first, string concurrent)
  {
    Exec(Parent);
    using var other = Database.OpenSession();
    Exec(first);
    other.Execute(concurrent);
    var ex = Assert.Throws<ZoneTreeSqlException>(() => Exec("COMMIT"));
    Assert.That(ex.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Busy));
    Assert.That(Query("PRAGMA foreign_key_check"), Is.Empty);
  }

  [TestCase("DROP INDEX uk; CREATE UNIQUE INDEX uk ON p(k)", "INSERT INTO c VALUES(1)")]
  [TestCase("DROP INDEX uk; CREATE UNIQUE INDEX uk ON p(k)", "PRAGMA foreign_key_check")]
  [TestCase("ALTER TABLE c ADD COLUMN extra INTEGER", "PRAGMA foreign_key_check(c)")]
  [TestCase("DROP INDEX uk; CREATE UNIQUE INDEX uk ON p(k)", "SELECT * FROM pragma_foreign_key_check")]
  [TestCase("ALTER TABLE c ADD COLUMN extra INTEGER", "SELECT * FROM pragma_foreign_key_check('c')")]
  public void DirectForeignKeyReadsRequireVisibleTables(string ddl, string statement)
  {
    Exec("CREATE TABLE p(k INTEGER); CREATE UNIQUE INDEX uk ON p(k); " +
         "CREATE TABLE c(pid INTEGER REFERENCES p(k)); INSERT INTO p VALUES(1); INSERT INTO c VALUES(1); " +
         "BEGIN ISOLATION LEVEL SNAPSHOT");
    Assert.That(Query("SELECT pid FROM c"), Is.EqualTo("1"));
    using var other = Database.OpenSession();
    other.Execute(ddl);
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Exec(statement)).Code, Is.EqualTo(ZoneTreeSqlErrorCode.Schema));
    Exec("ROLLBACK");
    Assert.That(Query("PRAGMA foreign_key_check"), Is.Empty);
    Assert.That(Query("SELECT pid FROM c"), Is.EqualTo("1"));
  }

  [TestCase("BEGIN", "DELETE FROM p WHERE id=1", "CREATE TABLE c(pid INTEGER REFERENCES p(id))")]
  [TestCase("BEGIN ISOLATION LEVEL SNAPSHOT", "UPDATE p SET id=2", "ALTER TABLE c ADD COLUMN pid INTEGER REFERENCES p(id)")]
  public void ParentWriteCannotCommitPastANewForeignKey(string begin, string write, string ddl)
  {
    Exec("CREATE TABLE p(id INTEGER PRIMARY KEY); INSERT INTO p VALUES(1)");
    if (ddl.StartsWith("ALTER", StringComparison.Ordinal))
      Exec("CREATE TABLE c(x INTEGER)");
    Exec(begin);
    Exec(write);
    using var other = Database.OpenSession();
    other.Execute(ddl);
    other.Execute("INSERT INTO c(pid) VALUES(1)");

    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Exec("COMMIT")).Code, Is.EqualTo(ZoneTreeSqlErrorCode.Schema));
    Assert.That(Query("SELECT id FROM p"), Is.EqualTo("1"));
    Assert.That(Query("SELECT pid FROM c"), Is.EqualTo("1"));
    Assert.That(Query("PRAGMA foreign_key_check"), Is.Empty);
  }

  [Test]
  public void UnrelatedParentRowDoesNotConflictWithRowidCheck()
  {
    Exec(Parent);
    using var other = Database.OpenSession();
    Exec("INSERT INTO c VALUES(1)");
    other.Execute("INSERT INTO p VALUES(2)");
    Exec("COMMIT");
    Assert.That(Query("SELECT * FROM c"), Is.EqualTo("1"));
  }

  [Test]
  public void SnapshotAlsoProtectsUniqueParentKeys()
  {
    Exec("CREATE TABLE p(x TEXT UNIQUE); CREATE TABLE c(x TEXT REFERENCES p(x)); " +
         "INSERT INTO p VALUES('x'); BEGIN ISOLATION LEVEL SNAPSHOT; INSERT INTO c VALUES('x')");
    using var other = Database.OpenSession();
    other.Execute("DELETE FROM p");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("COMMIT"));
    Assert.That(Query("PRAGMA foreign_key_check"), Is.Empty);
  }

  // Schema reads in a transaction see its snapshot, as its data reads do: a dump never lists
  // the schema of one moment beside the rows of another.
  [Test]
  public void SchemaReadsInATransactionSeeItsSnapshot()
  {
    Exec("CREATE TABLE t1(x INTEGER); CREATE TABLE t2(y INTEGER); INSERT INTO t1 VALUES(1)");
    using var other = Database.OpenSession();
    Exec("BEGIN READ ONLY");
    Assert.That(Query("SELECT count(*) FROM t1"), Is.EqualTo("1"));
    other.Execute("INSERT INTO t1 VALUES(2); DROP TABLE t2");
    Assert.That(Query("SELECT count(*) FROM t1"), Is.EqualTo("1"));
    Assert.That(Query("SELECT name FROM sqlite_schema ORDER BY name"), Is.EqualTo("t1\nt2"));
    other.Execute("ALTER TABLE t1 ADD COLUMN z INTEGER");
    Assert.That(Query("PRAGMA table_info(t1)"), Is.EqualTo("0|x|INTEGER|0|NULL|0"));
    Exec("COMMIT");
    Assert.That(Query("SELECT name FROM sqlite_schema ORDER BY name"), Is.EqualTo("t1"));
    Assert.That(Query("PRAGMA table_info(t1)"), Is.EqualTo("0|x|INTEGER|0|NULL|0\n1|z|INTEGER|0|NULL|0"));
  }
}
