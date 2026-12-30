using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.UnitTests.Sql;

[TestFixture("memory")]
[TestFixture("single-file")]
public sealed class ForeignKeyCheckQueryTests(string storage) : SqlTestBase(storage)
{
  [SetUp]
  public void CreateTables()
  {
    Exec("""
        CREATE TABLE parent(id INTEGER PRIMARY KEY);
        CREATE TABLE child(id INTEGER PRIMARY KEY, pid INTEGER REFERENCES parent(id) DEFERRABLE INITIALLY DEFERRED);
        CREATE TABLE other(k TEXT PRIMARY KEY, pid INTEGER REFERENCES parent(id)) WITHOUT ROWID;
        """);
  }

  [Test]
  public void ReportsTheSameViolationsAsTheStandaloneCheck()
  {
    Exec("""
        PRAGMA foreign_keys=OFF;
        INSERT INTO parent VALUES(1);
        INSERT INTO child VALUES(1,1),(2,99),(3,NULL);
        INSERT INTO other VALUES('missing',99);
        """);
    var expected = Query("PRAGMA foreign_key_check");
    Assert.That(expected, Is.EqualTo("child|2|parent|0\nother|NULL|parent|0"));
    Assert.That(Query("SELECT * FROM pragma_foreign_key_check"), Is.EqualTo(expected));
    Assert.That(Query("SELECT * FROM PRAGMA_FOREIGN_KEY_CHECK()"), Is.EqualTo(expected));
    Assert.That(Query("SELECT * FROM pragma_foreign_key_check(NULL)"), Is.EqualTo(expected));
    Assert.That(Query("SELECT * FROM pragma_foreign_key_check(?)", "CHILD"), Is.EqualTo(Query("PRAGMA foreign_key_check(child)")));
    Assert.That(Query("SELECT count(*) FROM pragma_foreign_key_check('parent')"), Is.EqualTo("0"));
    Assert.That(Query("""
        SELECT v.parent, v.fkid, count(*), count(v.rowid)
        FROM pragma_foreign_key_check AS v WHERE v."table" <> 'parent' GROUP BY v.parent, v.fkid
        """), Is.EqualTo("parent|0|2|1"));
    Assert.That(Query("""
        SELECT s.name, v.rowid FROM sqlite_schema s JOIN pragma_foreign_key_check(s.name) v
        ORDER BY s.name
        """), Is.EqualTo("child|2\nother|NULL"));
  }

  [Test]
  public void OrdinaryNamesWinOnlyWithoutParentheses()
  {
    const string bare = "SELECT * FROM pragma_foreign_key_check";
    const string call = "SELECT count(*) FROM pragma_foreign_key_check()";
    using var statement = Session.Prepare(bare);
    Assert.That(statement.Step(), Is.False);
    statement.Reset();
    Exec("CREATE TABLE pragma_foreign_key_check(n INTEGER); INSERT INTO pragma_foreign_key_check VALUES(11)");
    Assert.That(statement.Step(), Is.True);
    Assert.That(statement.GetInt64(0), Is.EqualTo(11));
    statement.Reset();
    Assert.That(Query(call), Is.EqualTo("0"));
    Exec("CREATE TEMP VIEW pragma_foreign_key_check AS SELECT 22 AS n");
    Assert.That(Query(bare), Is.EqualTo("22"));
    Assert.That(Query("WITH pragma_foreign_key_check(n) AS (VALUES(33)) " + bare), Is.EqualTo("33"));
    Assert.That(Query(call), Is.EqualTo("0"));
    Exec("DROP VIEW temp.pragma_foreign_key_check; DROP TABLE pragma_foreign_key_check");
    Assert.That(statement.Step(), Is.False);
  }

  [Test]
  public void UsesMainUnlessTempIsRequested()
  {
    Exec("""
        PRAGMA foreign_keys=OFF;
        INSERT INTO child VALUES(1,7);
        CREATE TEMP TABLE parent(id INTEGER PRIMARY KEY);
        CREATE TEMP TABLE child(id INTEGER PRIMARY KEY, pid INTEGER REFERENCES parent);
        INSERT INTO temp.parent VALUES(7);
        INSERT INTO temp.child VALUES(2,8);
        """);
    Assert.That(Query("SELECT rowid FROM pragma_foreign_key_check('child')"), Is.EqualTo("1"));
    Assert.That(Query("SELECT rowid FROM main.pragma_foreign_key_check"), Is.EqualTo("1"));
    Assert.That(Query("SELECT rowid FROM temp.pragma_foreign_key_check('child')"), Is.EqualTo("2"));
    Assert.That(Query("SELECT rowid FROM temp.pragma_foreign_key_check"), Is.EqualTo("2"));
  }

  [Test]
  public void ReadsTheEnclosingQuerySnapshotEvenIfAnotherSessionCommits()
  {
    Exec("PRAGMA foreign_keys=OFF; INSERT INTO child VALUES(1,99)");
    using var other = Database.OpenSession();
    Database.CreateFunction("repair", 0, SqlType.Text, _ =>
    {
      other.Execute("INSERT INTO parent VALUES(99)");
      return SqlValue.Text("child");
    }, deterministic: false);
    Assert.That(Query("SELECT count(*) FROM pragma_foreign_key_check(repair())"), Is.EqualTo("1"));
    Assert.That(Query("SELECT count(*) FROM pragma_foreign_key_check()"), Is.EqualTo("0"));
  }

  [Test]
  public void SeesDeferredViolationsAndRereadsTheWriteTargetInReturning()
  {
    Exec("BEGIN");
    Assert.That(Query("""
        INSERT INTO child VALUES(1,10),(2,20)
        RETURNING (SELECT count(*) FROM pragma_foreign_key_check)
        """), Is.EqualTo("1\n2"));
    Assert.That(Query("SELECT * FROM pragma_foreign_key_check()"), Is.EqualTo(Query("PRAGMA foreign_key_check")));
    Assert.That(Query("""
        INSERT INTO parent VALUES(10),(20)
        RETURNING (SELECT count(*) FROM pragma_foreign_key_check('child'))
        """), Is.EqualTo("1\n0"));
    Exec("ROLLBACK");
  }

  [Test]
  public void StreamsAcrossChunksAndReleasesTheScanOnInterruptionOrReset()
  {
    Exec("PRAGMA foreign_keys=OFF; INSERT INTO child SELECT value, value FROM generate_series(1,5000)");
    using var statement = Session.Prepare("SELECT rowid FROM pragma_foreign_key_check()");
    Assert.That(statement.Step(), Is.True);
    Assert.That(statement.GetChunkColumn(0).Count, Is.LessThan(5000));
    Session.Interrupt();
    var error = Assert.Throws<ZoneTreeSqlException>(() =>
    {
      while (statement.Step()) { }
    });
    Assert.That(error.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Interrupt));
    statement.Reset();
    Assert.That(statement.Step(), Is.True);
    statement.Reset();
    Assert.That(Query("SELECT count(*) FROM pragma_foreign_key_check"), Is.EqualTo("5000"));
    Assert.That(Query("SELECT rowid FROM pragma_foreign_key_check WHERE rowid > 4999 LIMIT 1"), Is.EqualTo("5000"));
    Exec("DELETE FROM child");
    Assert.That(statement.Step(), Is.False);
  }

  [Test]
  public void LimitCanStopBeforeAnUnrelatedInvalidKey()
  {
    Exec("""
        PRAGMA foreign_keys=OFF;
        INSERT INTO child VALUES(1,99);
        CREATE TABLE invalid_parent(k INTEGER);
        CREATE TABLE invalid_child(k INTEGER REFERENCES invalid_parent(k));
        """);
    Assert.That(Query("SELECT rowid FROM pragma_foreign_key_check LIMIT 1"), Is.EqualTo("1"));
    Assert.That(Query("SELECT count(*) FROM pragma_foreign_key_check('child')"), Is.EqualTo("1"));
    Assert.That(() => Query("SELECT count(*) FROM pragma_foreign_key_check()"),
        Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("foreign key mismatch"));
  }

  [Test]
  public void RejectsUnknownTablesSchemasAndExtraArguments()
  {
    Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT * FROM pragma_foreign_key_check('missing')"));
    Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT * FROM missing.pragma_foreign_key_check()"));
    Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT * FROM pragma_foreign_key_check('child','other')"));
  }
}
