namespace ZoneTree.Sql.UnitTests.Sql;

public sealed class SequenceRestoreTests : SqlTestBase
{
  const string Table = "CREATE TABLE t(id INTEGER PRIMARY KEY AUTOINCREMENT, s TEXT)";
  const string Begin = "BEGIN; DELETE FROM sqlite_sequence;";
  const string Next = "INSERT INTO t(s) VALUES('next') RETURNING id";

  [Test]
  public void SequenceListReadsLiveCountersWithoutAllocatingIds()
  {
    Exec(Table);
    Exec("""
        CREATE TABLE plain(id INTEGER PRIMARY KEY);
        CREATE TEMP TABLE tmp(id INTEGER PRIMARY KEY AUTOINCREMENT);
        CREATE TABLE fresh(id INTEGER PRIMARY KEY AUTOINCREMENT);
        INSERT INTO t VALUES (1,'a'),(900,'b');
        DELETE FROM t WHERE id=900;
        """);
    using var reader = Database.OpenSession();
    reader.ReadOnly = true;
    Assert.That(reader.ExecuteScalar("PRAGMA sequence_list"), Is.EqualTo("fresh"));
    Assert.That(Query("PRAGMA sequence_list"), Is.EqualTo("fresh|0\nt|900"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("PRAGMA sequence_list=1"));
    Assert.That(Query(Next), Is.EqualTo("901"));
    Exec("DELETE FROM t");
    Assert.That(Query("PRAGMA sequence_list"), Is.EqualTo("fresh|0\nt|901"));
    Assert.That(Query(Next), Is.EqualTo("902"));
  }

  [Test]
  public void ScopedRestorationRespectsSavepointsAndIsVisibleOnlyInTheImportingSession()
  {
    Exec(Table);
    Exec("CREATE TABLE u(id INTEGER PRIMARY KEY AUTOINCREMENT)");
    Exec("""
        BEGIN;
        DELETE FROM sqlite_sequence WHERE name='t';
        INSERT INTO sqlite_sequence VALUES('t',900);
        SAVEPOINT before_u;
        DELETE FROM sqlite_sequence WHERE name='u';
        INSERT INTO sqlite_sequence VALUES('u',300);
        """);
    Assert.That(Query("PRAGMA sequence_list"), Is.EqualTo("t|900\nu|300"));
    using var other = Database.OpenSession();
    Assert.That(other.ExecuteScalar(Next), Is.EqualTo(1L));
    Exec("ROLLBACK TO before_u");
    Assert.That(Query("PRAGMA sequence_list"), Is.EqualTo("t|900\nu|0"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO sqlite_sequence VALUES('u',400)"));
    Exec("INSERT INTO sqlite_sequence VALUES('t',901); COMMIT");
    Assert.That(Query(Next), Is.EqualTo("902"));
    Assert.That(Query("INSERT INTO u DEFAULT VALUES RETURNING id"), Is.EqualTo("1"));
  }

  [Test]
  public void RestoresCurrentSqliteDumpWithoutOpeningTheCatalog()
  {
    Exec("""
        PRAGMA foreign_keys=OFF;
        BEGIN TRANSACTION;
        CREATE TABLE t(id INTEGER PRIMARY KEY AUTOINCREMENT, s TEXT);
        INSERT INTO t VALUES(1,unistr('a\u000ab\u0009c\\'));
        PRAGMA writable_schema=ON;
        CREATE TABLE IF NOT EXISTS sqlite_sequence(name,seq);
        DELETE FROM sqlite_sequence;
        INSERT INTO sqlite_sequence VALUES('t',2);
        PRAGMA writable_schema=OFF;
        COMMIT;
        """);
    Assert.That(Query("SELECT s FROM t"), Is.EqualTo("a\nb\tc\\"));
    Assert.That(Query(Next), Is.EqualTo("3"));
    Assert.That(Query("SELECT count(*) FROM sqlite_master WHERE name='sqlite_sequence'"), Is.EqualTo("0"));
  }

  [Test]
  public void EscapedNamesIdentifyTheTableWithoutExecutingExpressions()
  {
    Exec("CREATE TABLE \"hello\nworld\"(id INTEGER PRIMARY KEY AUTOINCREMENT)");
    Exec(Begin + @"INSERT INTO sqlite_sequence VALUES(unistr('hello\u000aworld'),10); COMMIT");
    Assert.That(Query("INSERT INTO \"hello\nworld\" DEFAULT VALUES RETURNING id"), Is.EqualTo("11"));
  }

  [Test]
  public void AReplacedTableDoesNotReceiveThePreviousTablesSequence()
  {
    Exec(Table);
    using var other = Database.OpenSession();
    Exec(Begin + "INSERT INTO sqlite_sequence VALUES('t',5000)");
    other.Execute("DROP TABLE t; " + Table);
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Session.Commit()).Code, Is.EqualTo(ZoneTreeSqlErrorCode.Schema));
    Assert.That(other.ExecuteScalar(Next), Is.EqualTo(1L));
  }

  [Test]
  public void OlderDumpsAndExplicitColumnsNeverLowerLocalIds()
  {
    Exec(Table);
    Exec("INSERT INTO t VALUES (100,'a'); DELETE FROM t WHERE id=100");
    Exec(Begin + "INSERT INTO sqlite_sequence(name,seq) VALUES ('t',10); COMMIT");
    Assert.That(Query(Next), Is.EqualTo("101"));
    Exec(Begin + "INSERT INTO main.sqlite_sequence VALUES ('T',200)");
    Assert.That(Query(Next), Is.EqualTo("201"));
    Exec("COMMIT");
    Assert.That(Query(Next), Is.EqualTo("202"));
  }

  [Test]
  public void AStagedValueIsIsolatedUntilCommitAndRespectsRollback()
  {
    Exec(Table);
    using var other = Database.OpenSession();
    Exec(Begin + "INSERT INTO sqlite_sequence VALUES('t',5000)");
    Assert.That(other.ExecuteScalar(Next), Is.EqualTo(1L));
    Exec("ROLLBACK");
    Assert.That(Query(Next), Is.EqualTo("2"));
    Exec(Begin + """
        INSERT INTO sqlite_sequence VALUES('t',100);
        SAVEPOINT s;
        INSERT INTO sqlite_sequence VALUES('t',8000);
        PRAGMA writable_schema=OFF;
        ROLLBACK TO s;
        INSERT INTO sqlite_sequence VALUES('t',200);
        RELEASE s;
        COMMIT;
        """);
    Assert.That(other.ExecuteScalar(Next), Is.EqualTo(201L));
    Exec("BEGIN; SAVEPOINT before_restore; DELETE FROM sqlite_sequence; ROLLBACK TO before_restore");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO sqlite_sequence VALUES('t',8888)"));
    Exec("ROLLBACK");
  }

  [Test]
  public void ExistingWritersAndCompetingRestoresCannotRewindTheSequence()
  {
    Exec(Table);
    using var other = Database.OpenSession();
    Exec(Begin + "INSERT INTO sqlite_sequence VALUES('t',10)");
    other.Execute(Begin + "INSERT INTO sqlite_sequence VALUES('t',2000); COMMIT");
    Exec("COMMIT");
    Assert.That(Query(Next), Is.EqualTo("2001"));
  }

  [Test]
  public void RefusesArbitraryCatalogWritesOrInvalidSequenceRows()
  {
    Exec(Table);
    Exec("CREATE TABLE plain(id INTEGER PRIMARY KEY)");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("PRAGMA writable_schema=ON"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("DELETE FROM sqlite_sequence"));
    Exec("BEGIN; PRAGMA writable_schema=ON");
    Assert.That(Query("PRAGMA writable_schema"), Is.EqualTo("0"));
    foreach (var sql in new[]
    {
      "CREATE TABLE IF NOT EXISTS sqlite_sequence(name TEXT,seq INTEGER)",
      "CREATE TABLE IF NOT EXISTS sqlite_sequence(seq,name)",
      "CREATE TABLE sqlite_sequence(name,seq)",
      "DELETE FROM sqlite_master", "DELETE FROM sqlite_schema",
      "DELETE FROM sqlite_sequence WHERE 1", "DELETE FROM sqlite_sequence WHERE seq=4",
      "DELETE FROM sqlite_sequence WHERE name=lower('T')", "DELETE FROM sqlite_sequence WHERE name='missing'",
      "DELETE FROM sqlite_sequence WHERE name='plain'", "DELETE FROM sqlite_sequence WHERE name='t' OR 1",
      "INSERT INTO sqlite_sequence VALUES ('t', 2)"
    })
      Assert.Throws<ZoneTreeSqlException>(() => Exec(sql), sql);
    Exec("DELETE FROM sqlite_sequence");
    foreach (var sql in new[]
    {
      "INSERT INTO sqlite_sequence VALUES('missing',1)",
      "INSERT INTO sqlite_sequence VALUES('plain',1)",
      "INSERT INTO sqlite_sequence VALUES('t',-1)",
      "INSERT INTO sqlite_sequence VALUES('t','4')",
      "INSERT INTO sqlite_sequence VALUES('t',9223372036854775808)",
      "INSERT INTO sqlite_sequence VALUES('t',1+2)",
      "INSERT INTO sqlite_sequence SELECT 't',3",
      "INSERT OR REPLACE INTO sqlite_sequence VALUES('t',1)",
      "INSERT INTO sqlite_sequence(seq,name) VALUES('t',1)",
      "INSERT INTO sqlite_sequence VALUES('t',1) RETURNING seq",
      "UPDATE sqlite_sequence SET seq=42"
    })
      Assert.Throws<ZoneTreeSqlException>(() => Exec(sql), sql);
    Exec("PRAGMA writable_schema=OFF");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO sqlite_sequence VALUES('t',20)"));
    Exec("COMMIT");
    Assert.That(Query(Next), Is.EqualTo("1"));
  }

  [Test]
  public void ReadOnlySessionsCannotRestoreSequences()
  {
    Exec(Table);
    Session.ReadOnly = true;
    Exec("BEGIN");
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Exec("DELETE FROM sqlite_sequence")).Code,
        Is.EqualTo(ZoneTreeSqlErrorCode.ReadOnly));
    Exec("ROLLBACK");
  }

  [Test]
  public void LastRowidDoesNotWrap()
  {
    Exec(Table);
    Exec(Begin + "INSERT INTO sqlite_sequence VALUES('t',9223372036854775806); COMMIT");
    Assert.That(Query(Next), Is.EqualTo("9223372036854775807"));
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Query(Next)).Code, Is.EqualTo(ZoneTreeSqlErrorCode.Full));
    Assert.That(Query("SELECT count(*) FROM t"), Is.EqualTo("1"));
  }

  [TestCase("")]
  [TestCase("TEMP")]
  public void RolledBackCreationCannotReserveIdsForANewTable(string schema)
  {
    var path = Path.Combine(Path.GetTempPath(), $"sequence-{Guid.NewGuid():N}.ztdb");
    var options = new ZoneTreeSqlOptions { DataDirectory = path, SingleFile = true };
    try
    {
      using (var db = ZoneTreeSqlDatabase.Open(options))
      using (var session = db.OpenSession())
        session.Execute($"BEGIN; CREATE {schema} TABLE t(id INTEGER PRIMARY KEY AUTOINCREMENT); " +
            "INSERT INTO t VALUES(9223372036854775807); ROLLBACK");
      using (var db = ZoneTreeSqlDatabase.Open(options))
      using (var session = db.OpenSession())
      {
        session.Execute($"CREATE {schema} TABLE fresh(id INTEGER PRIMARY KEY AUTOINCREMENT)");
        Assert.That(session.ExecuteScalar("INSERT INTO fresh DEFAULT VALUES RETURNING id"), Is.EqualTo(1L));
      }
    }
    finally
    {
      File.Delete(path);
    }
  }

  [Test]
  public void UpdatedRowidStaysReservedAfterDeletionAndReopen()
  {
    var path = Path.Combine(Path.GetTempPath(), $"sequence-{Guid.NewGuid():N}.ztdb");
    var options = new ZoneTreeSqlOptions { DataDirectory = path, SingleFile = true };
    try
    {
      using (var db = ZoneTreeSqlDatabase.Open(options))
      using (var session = db.OpenSession())
        session.Execute($"{Table}; INSERT INTO t DEFAULT VALUES; UPDATE t SET id=5000; DELETE FROM t WHERE id=5000");
      using (var db = ZoneTreeSqlDatabase.Open(options))
      using (var session = db.OpenSession())
        Assert.That(session.ExecuteScalar(Next), Is.GreaterThan(5000L));
    }
    finally
    {
      File.Delete(path);
    }
  }

  [Test]
  public void SequenceOnAnEmptyTableSurvivesReopening()
  {
    var path = Path.Combine(Path.GetTempPath(), "sequence-" + Guid.NewGuid().ToString("N"));
    try
    {
      using (var db = ZoneTreeSqlDatabase.Open(path))
      using (var session = db.OpenSession())
        session.Execute($"BEGIN; {Table}; DELETE FROM sqlite_sequence; INSERT INTO sqlite_sequence VALUES('t',9876); COMMIT");
      using (var db = ZoneTreeSqlDatabase.Open(path))
      using (var session = db.OpenSession())
      {
        Assert.That(session.ExecuteScalar("PRAGMA sequence_list"), Is.EqualTo("t"));
        Assert.That(session.ExecuteScalar(Next), Is.EqualTo(9877L));
      }
    }
    finally
    {
      if (Directory.Exists(path))
        Directory.Delete(path, true);
    }
  }

  [Test]
  public void TemporaryShadowDoesNotHideOrReceiveTheMainSequence()
  {
    Exec(Table);
    Exec("INSERT INTO t VALUES(41,'a'); CREATE TEMP TABLE t(id INTEGER PRIMARY KEY AUTOINCREMENT)");
    Assert.That(Query("PRAGMA sequence_list"), Is.EqualTo("t|41"));
    Assert.That(Query("PRAGMA temp.sequence_list"), Is.Empty);
    Exec("BEGIN; DELETE FROM main.sqlite_sequence WHERE name='t'; " +
         "INSERT INTO main.sqlite_sequence VALUES('t',120); COMMIT");
    Assert.That(Query("INSERT INTO main.t DEFAULT VALUES RETURNING id"), Is.EqualTo("121"));
    Assert.That(Query("INSERT INTO temp.t DEFAULT VALUES RETURNING id"), Is.EqualTo("1"));
  }
}
