namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>ALTER TABLE RENAME TO rewrites the schema that names the table, against SQLite 3.53.</summary>
/// <remarks>Runs on an in-memory database and on a single-file database.</remarks>
[TestFixture("memory")]
[TestFixture("single-file")]
public sealed class RenameTableTests : SqlTestBase
{
  public RenameTableTests(string storage)
      : base(storage)
  {
  }

  [Test]
  public void UniqueIndexesRemainAddressableWhenTheOldTableNameIsReused()
  {
    Exec("""
        CREATE TABLE t(k INTEGER UNIQUE);
        INSERT INTO t VALUES(1);
        BEGIN;
        ALTER TABLE t RENAME TO archive;
        CREATE TABLE t(v TEXT UNIQUE);
        INSERT INTO t VALUES('new');
        COMMIT;
        """);
    if (Database.Options.SingleFile)
    {
      var options = Database.Options;
      Session.Dispose();
      Database.Dispose();
      Database = ZoneTreeSqlDatabase.Open(options);
      Session = Database.OpenSession();
    }
    Assert.That(Query("SELECT count(DISTINCT name) FROM sqlite_schema WHERE type='index'"), Is.EqualTo("2"));
    Exec("DROP TABLE t; REINDEX sqlite_autoindex_archive_1");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO archive VALUES(1)"));
    Assert.That(Query("SELECT k FROM archive"), Is.EqualTo("1"));
  }

  [Test]
  public void AutoIndexCannotHideAnExistingNamedIndex()
  {
    Exec("CREATE TABLE u(x INTEGER); CREATE INDEX sqlite_autoindex_t_1 ON u(x); CREATE TABLE t(k INTEGER UNIQUE)");
    Exec("DROP INDEX sqlite_autoindex_t_1");
    Assert.That(Query("PRAGMA index_list(u)"), Is.Empty);
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO t VALUES(1),(1)"));
  }

  [Test]
  public void RewritesReferences()
  {
    Exec("CREATE TABLE p (id INTEGER PRIMARY KEY, name TEXT)");
    Exec("CREATE TABLE c (id INTEGER PRIMARY KEY, pid INTEGER REFERENCES p (id), FOREIGN KEY (id) REFERENCES p)");
    Exec("CREATE VIEW v AS SELECT p.name, x.id FROM p JOIN c AS x ON x.pid = p.id WHERE p.id > 0");
    Exec("CREATE TRIGGER tp AFTER INSERT ON p BEGIN INSERT INTO c (id, pid) SELECT NEW.id, NEW.id WHERE NEW.id > 100; UPDATE p SET name = upper(p.name) WHERE p.id = NEW.id; END");
    Exec("CREATE TRIGGER tc AFTER DELETE ON c BEGIN DELETE FROM p WHERE id = OLD.pid AND NOT EXISTS (SELECT 1 FROM c WHERE pid = OLD.pid); END");
    Exec("CREATE INDEX p_name ON p (name)");
    Exec("ALTER TABLE p RENAME TO parent");
    Assert.That(Query("SELECT type, name, tbl_name, sql FROM sqlite_schema ORDER BY name"), Is.EqualTo(
        "table|c|c|CREATE TABLE c (id INTEGER PRIMARY KEY, pid INTEGER REFERENCES \"parent\" (id), FOREIGN KEY (id) REFERENCES \"parent\")\n" +
        "index|p_name|parent|CREATE INDEX p_name ON \"parent\" (name)\n" +
        "table|parent|parent|CREATE TABLE \"parent\" (id INTEGER PRIMARY KEY, name TEXT)\n" +
        "trigger|tc|c|CREATE TRIGGER tc AFTER DELETE ON c BEGIN DELETE FROM \"parent\" WHERE id = OLD.pid AND NOT EXISTS (SELECT 1 FROM c WHERE pid = OLD.pid); END\n" +
        "trigger|tp|parent|CREATE TRIGGER tp AFTER INSERT ON \"parent\" BEGIN INSERT INTO c (id, pid) SELECT NEW.id, NEW.id WHERE NEW.id > 100; UPDATE \"parent\" SET name = upper(\"parent\".name) WHERE \"parent\".id = NEW.id; END\n" +
        "view|v|v|CREATE VIEW v AS SELECT \"parent\".name, x.id FROM \"parent\" JOIN c AS x ON x.pid = \"parent\".id WHERE \"parent\".id > 0"));
    // The rewritten schema works: triggers fire, the view reads, foreign keys check.
    Exec("INSERT INTO parent VALUES (101, 'a')");
    Assert.That(Query("SELECT name, id FROM v"), Is.EqualTo("A|101"));
    Assert.That(() => Exec("INSERT INTO c VALUES (5, 999)"), Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("FOREIGN KEY"));
    Exec("DELETE FROM c");
    Assert.That(Query("SELECT count(*) FROM parent"), Is.EqualTo("0"));
  }

  [Test]
  public void QualifiedRowExpressionsFollowTableAndColumnRenames()
  {
    Exec("""
        CREATE TABLE t(x INTEGER CHECK(t.x>0), g INTEGER AS(main.t.x+1), CHECK(t.x<20));
        INSERT INTO t(x) VALUES(3);
        ALTER TABLE t RENAME TO "new t";
        ALTER TABLE "new t" RENAME COLUMN x TO y;
        INSERT INTO "new t"(y) VALUES(5);
        """);
    Assert.That(Query("SELECT g FROM \"new t\" ORDER BY y"), Is.EqualTo("4\n6"));
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Exec("UPDATE \"new t\" SET y=25")).Constraint,
        Is.EqualTo(ZoneTreeSqlConstraint.Check));
    Assert.That(Query("SELECT sql FROM sqlite_schema WHERE name='new t'"), Does.Contain("main.\"new t\".y"));
  }

  [TestCase("CREATE INDEX ix ON t(t.x+1)")]
  [TestCase("CREATE UNIQUE INDEX ix ON t(x) WHERE t.x>0")]
  public void QualifiedIndexExpressionsFollowRenames(string index)
  {
    Exec($"CREATE TABLE t(x INTEGER); INSERT INTO t VALUES(1); {index}; ALTER TABLE t RENAME TO u");
    Assert.That(Query("SELECT x FROM u WHERE u.x+1=2"), Is.EqualTo("1"));
    Exec("INSERT INTO u VALUES(2)");
    Assert.That(Query("SELECT sql FROM sqlite_schema WHERE name='ix'"), Does.Contain("\"u\".x"));
    Assert.That(Query("PRAGMA integrity_check"), Is.EqualTo("ok"));
  }

  [Test]
  public void AliasesKeepTheirQualifiers()
  {
    Exec("CREATE TABLE p (id INTEGER PRIMARY KEY, name TEXT)");
    Exec("CREATE VIEW v AS SELECT p.name FROM p AS p WHERE p.id > 0");
    Exec("ALTER TABLE p RENAME TO q");
    Assert.That(Query("SELECT sql FROM sqlite_schema WHERE name = 'v'"), Is.EqualTo("CREATE VIEW v AS SELECT p.name FROM \"q\" AS p WHERE p.id > 0"));
    Exec("INSERT INTO q VALUES (1, 'x')");
    Assert.That(Query("SELECT name FROM v"), Is.EqualTo("x"));
  }

  [Test]
  public void QualifiersFollowTheirOwnScopeIncludingStarsAndHiddenRowids()
  {
    Exec("CREATE TABLE t(x INTEGER); INSERT INTO t VALUES(41); " +
         "CREATE VIEW v AS SELECT t.*, t.rowid AS r, (SELECT t.x FROM t AS t) AS y FROM t; " +
         "CREATE TABLE log(x INTEGER); CREATE TRIGGER ti AFTER INSERT ON t BEGIN " +
         "INSERT INTO log SELECT t.* FROM t WHERE t.rowid=NEW.rowid; END; " +
         "ALTER TABLE t RENAME TO u");
    Assert.That(Query("SELECT * FROM v"), Is.EqualTo("41|1|41"));
    Exec("INSERT INTO u VALUES(7)");
    Assert.That(Query("SELECT * FROM log"), Is.EqualTo("7"));
  }

  [TestCase("")]
  [TestCase("(id,x)")]
  public void ColumnRenameRewritesUpsertAssignmentsInsideTriggers(string columns)
  {
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY,x INTEGER UNIQUE); CREATE TABLE src(k INTEGER); " +
         $"CREATE TRIGGER ti AFTER INSERT ON src BEGIN INSERT INTO t{columns} VALUES(1,NEW.k) " +
         "ON CONFLICT(x) DO NOTHING ON CONFLICT(id) DO UPDATE SET x=excluded.x; END; " +
         "ALTER TABLE t RENAME COLUMN x TO y; INSERT INTO src VALUES(2),(3),(3)");
    Assert.That(Query("SELECT y FROM t"), Is.EqualTo("3"));
  }

  [Test]
  public void TemporaryDependenciesFollowMainRenamesEvenWhenOldNamesAreReused()
  {
    Exec("CREATE TABLE t(x INTEGER); CREATE TEMP VIEW v AS SELECT t.x,a.x AS y FROM t,t AS a; " +
         "CREATE TEMP TRIGGER ti AFTER INSERT ON t BEGIN UPDATE t SET x=NEW.x+1; END; " +
         "ALTER TABLE t RENAME TO \"new t\"; ALTER TABLE \"new t\" RENAME COLUMN x TO z; " +
         "CREATE TABLE t(x INTEGER); INSERT INTO t VALUES(41); INSERT INTO \"new t\" VALUES(6)");
    Assert.That(Query("SELECT * FROM v"), Is.EqualTo("7|7"));
    Assert.That(Query("SELECT * FROM t"), Is.EqualTo("41"));
    Assert.That(Query("SELECT tbl_name FROM temp.sqlite_schema WHERE name='ti'"), Is.EqualTo("new t"));
  }

  [Test]
  public void RollbackRestoresTemporaryDefinitionsWithTheirMainTable()
  {
    Exec("CREATE TABLE t(x INTEGER); INSERT INTO t VALUES(7); CREATE TEMP VIEW v AS SELECT x FROM t; " +
         "BEGIN; ALTER TABLE t RENAME TO u; SAVEPOINT s; ALTER TABLE u RENAME COLUMN x TO y");
    Assert.That(Query("SELECT y FROM v"), Is.EqualTo("7"));
    Exec("ROLLBACK TO s");
    Assert.That(Query("SELECT x FROM v"), Is.EqualTo("7"));
    Exec("ROLLBACK; INSERT INTO t VALUES(8)");
    Assert.That(Query("SELECT x FROM v ORDER BY x"), Is.EqualTo("7\n8"));
  }

  [Test]
  public void TemporaryShadowAndQualifiedMainReferencesRenameIndependently()
  {
    Exec("CREATE TABLE t(x INTEGER); INSERT INTO t VALUES(1); CREATE TEMP TABLE t(x INTEGER); INSERT INTO t VALUES(2); " +
         "CREATE TEMP VIEW v AS SELECT main.t.x AS a,temp.t.x AS b FROM main.t,temp.t; " +
         "ALTER TABLE main.t RENAME COLUMN x TO y; ALTER TABLE main.t RENAME TO u");
    Assert.That(Query("SELECT * FROM v"), Is.EqualTo("1|2"));
  }
}
