namespace ZoneTree.Sql.UnitTests.Sql;

[TestFixture("memory")]
[TestFixture("single-file")]
public sealed class SchemaIntegrityTests(string storage) : SqlTestBase(storage)
{
  [TestCase("CREATE TABLE bad(x INTEGER, PRIMARY KEY(x NULLS FIRST))")]
  [TestCase("CREATE TABLE bad(x INTEGER, UNIQUE(x NULLS LAST))")]
  [TestCase("CREATE INDEX bad ON t(x DESC NULLS FIRST)")]
  [TestCase("CREATE INDEX bad ON t(abs(x) NULLS LAST)")]
  [TestCase("INSERT INTO t VALUES(2) ON CONFLICT(x NULLS FIRST) DO NOTHING")]
  public void KeysCannotSilentlyDiscardNullOrdering(string sql)
  {
    Exec("CREATE TABLE t(x INTEGER UNIQUE); INSERT INTO t VALUES(NULL),(1)");
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Exec(sql)).Message, Does.Contain("NULLS"));
    Assert.That(Query("SELECT name FROM sqlite_schema WHERE name='bad'"), Is.Empty);
    Assert.That(Query("SELECT x FROM t ORDER BY x NULLS LAST"), Is.EqualTo("1\nNULL"));
  }

  [TestCase("CREATE TABLE bad(x INTEGER, UNIQUE(x AUTOINCREMENT))")]
  [TestCase("CREATE INDEX bad ON t(x AUTOINCREMENT)")]
  [TestCase("CREATE UNIQUE INDEX bad ON t(abs(x) AUTOINCREMENT)")]
  [TestCase("INSERT INTO t VALUES(1) ON CONFLICT(x AUTOINCREMENT) DO NOTHING")]
  public void AutoIncrementIsOnlyValidOnAPrimaryKey(string sql)
  {
    Exec("CREATE TABLE t(x INTEGER UNIQUE)");
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Exec(sql)).Message, Does.Contain("AUTOINCREMENT"));
    Assert.That(Query("SELECT name FROM sqlite_schema WHERE name='bad'"), Is.Empty);
    Assert.That(Query("SELECT x FROM t"), Is.Empty);
  }

  [Test]
  public void AddedReferenceIsRegisteredAndEnforced()
  {
    Exec("""
        CREATE TABLE p(id INTEGER PRIMARY KEY); INSERT INTO p VALUES(1);
        CREATE TABLE c(id INTEGER PRIMARY KEY); INSERT INTO c VALUES(10);
        ALTER TABLE c ADD COLUMN pid INTEGER REFERENCES p(id) ON DELETE CASCADE;
        """);
    Assert.That(Query("PRAGMA foreign_key_list(c)"), Does.Contain("p|pid|id|NO ACTION|CASCADE"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO c VALUES(11,99)"));
    Exec("UPDATE c SET pid=1; DELETE FROM p");
    Assert.That(Query("SELECT * FROM c"), Is.Empty);
  }

  [Test]
  public void AddingReferenceCannotInvalidateExistingRows()
  {
    Exec("CREATE TABLE p(id INTEGER PRIMARY KEY); CREATE TABLE c(id INTEGER PRIMARY KEY); INSERT INTO c VALUES(1)");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("ALTER TABLE c ADD COLUMN pid INTEGER DEFAULT 99 REFERENCES p(id)"));
    Assert.That(Query("SELECT * FROM c"), Is.EqualTo("1"));
  }

  [TestCase("RESTRICT")]
  [TestCase("NO ACTION DEFERRABLE INITIALLY DEFERRED")]
  public void CannotDropReferencedParent(string action)
  {
    Exec($"CREATE TABLE p(id INTEGER PRIMARY KEY); CREATE TABLE c(pid INTEGER REFERENCES p(id) ON DELETE {action});" +
        "INSERT INTO p VALUES(1); INSERT INTO c VALUES(1)");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("DROP TABLE p"));
    Assert.That(Query("SELECT id FROM p"), Is.EqualTo("1"));
    Assert.That(Query("PRAGMA foreign_key_check"), Is.Empty);
  }

  [Test]
  public void CascadeTriggerCannotLeaveReferencesToADroppedTable()
  {
    Exec("""
        CREATE TABLE p(id INTEGER PRIMARY KEY);
        CREATE TABLE c(pid INTEGER REFERENCES p ON DELETE CASCADE);
        INSERT INTO p VALUES(1); INSERT INTO c VALUES(1);
        CREATE TRIGGER restore AFTER DELETE ON c BEGIN
          INSERT INTO p VALUES(2);
          INSERT INTO c VALUES(2);
        END;
        """);
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Exec("DROP TABLE p")).Constraint,
        Is.EqualTo(ZoneTreeSqlConstraint.ForeignKey));
    Exec("BEGIN; PRAGMA defer_foreign_keys=ON; DROP TABLE p");
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Exec("COMMIT")).Constraint,
        Is.EqualTo(ZoneTreeSqlConstraint.ForeignKey));
    Exec("ROLLBACK");
    Assert.That(Query("SELECT * FROM p"), Is.EqualTo("1"));
    Assert.That(Query("SELECT * FROM c"), Is.EqualTo("1"));
    Assert.That(Query("PRAGMA foreign_key_check"), Is.Empty);
  }

  [Test]
  public void DropCascadesAtomicallyWithoutParentDeleteTriggers()
  {
    Exec("""
        CREATE TABLE p(id INTEGER PRIMARY KEY);
        CREATE TABLE c(pid INTEGER REFERENCES p(id) ON DELETE CASCADE);
        CREATE TABLE log(n INTEGER);
        CREATE TRIGGER t AFTER DELETE ON p BEGIN INSERT INTO log VALUES(1); END;
        INSERT INTO p VALUES(1); INSERT INTO c VALUES(1);
        BEGIN; DROP TABLE p;
        """);
    Assert.That(Query("SELECT * FROM c"), Is.Empty);
    Exec("ROLLBACK");
    Assert.That(Query("SELECT * FROM c"), Is.EqualTo("1"));
    Exec("DROP TABLE p");
    Assert.That(Query("SELECT * FROM c"), Is.Empty);
    Assert.That(Query("SELECT * FROM log"), Is.Empty);
  }

  [TestCase("INTEGER DEFAULT 0 CHECK(y>0)")]
  [TestCase("INTEGER NOT NULL DEFAULT NULL")]
  [TestCase("INTEGER AS (x*2) VIRTUAL CHECK(y<6)")]
  public void AddedConstraintsValidateExistingRowsAndRollBack(string definition)
  {
    Exec("CREATE TABLE t(x INTEGER); INSERT INTO t VALUES(2),(3)");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("ALTER TABLE t ADD COLUMN y " + definition));
    Assert.That(Query("SELECT * FROM t ORDER BY x"), Is.EqualTo("2\n3"));
  }

  [TestCase("VIRTUAL")]
  [TestCase("STORED")]
  public void AddedGeneratedColumnCoversOldAndNewRows(string kind)
  {
    Exec("""
        CREATE TABLE t(x INTEGER); CREATE INDEX ix ON t(x);
        INSERT INTO t SELECT value FROM generate_series(1,3000);
        """);
    Exec($"ALTER TABLE t ADD COLUMN y INTEGER GENERATED ALWAYS AS (x*2) {kind} NOT NULL");
    Exec("INSERT INTO t(x) VALUES(3001)");
    Assert.That(Query("SELECT COUNT(*) FROM t WHERE y=x*2"), Is.EqualTo("3001"));
    Assert.That(Query("SELECT y FROM t WHERE x=10"), Is.EqualTo("20"));
  }

  [Test]
  public void AddedDefaultsUseTheSameStoredTypesForEveryLayout()
  {
    Exec("""
        CREATE TABLE t(id INTEGER PRIMARY KEY);
        INSERT INTO t VALUES(1);
        ALTER TABLE t ADD COLUMN b BLOB NOT NULL DEFAULT X'AB';
        ALTER TABLE t ADD COLUMN d DECIMAL(5,2) DEFAULT 1.234 CHECK(d=1.23);
        ALTER TABLE t ADD COLUMN n INTEGER NOT NULL DEFAULT (-5);
        INSERT INTO t(id) VALUES(2);
        """);
    if (Database.Options.SingleFile)
    {
      var options = Database.Options;
      Session.Dispose();
      Database.Dispose();
      Database = ZoneTreeSqlDatabase.Open(options);
      Session = Database.OpenSession();
    }
    Assert.That(Query("SELECT hex(b),d,n FROM t ORDER BY id"), Is.EqualTo("AB|1.23|-5\nAB|1.23|-5"));
  }

  [TestCase("TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP")]
  [TestCase("DECIMAL(3,2) DEFAULT 9.999")]
  public void InvalidExistingDefaultCannotBePublished(string definition)
  {
    Exec("CREATE TABLE t(x INTEGER); INSERT INTO t VALUES(1)");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("ALTER TABLE t ADD COLUMN y " + definition));
    Assert.That(Query("SELECT * FROM t"), Is.EqualTo("1"));
  }

  [TestCase("CREATE TABLE bad(x INTEGER DEFAULT(?1))")]
  [TestCase("CREATE TABLE bad(x INTEGER CHECK(x>@limit))")]
  [TestCase("CREATE TABLE bad(x INTEGER, y INTEGER AS(x+?))")]
  [TestCase("ALTER TABLE src ADD COLUMN y INTEGER CHECK(y>?)")]
  [TestCase("CREATE INDEX bad ON src(x) WHERE x>?")]
  [TestCase("CREATE VIEW bad AS SELECT ? AS x")]
  [TestCase("CREATE TRIGGER bad AFTER INSERT ON src BEGIN UPDATE src SET x=?1; END")]
  public void PersistentDefinitionsCannotCaptureStatementParameters(string ddl)
  {
    Exec("CREATE TABLE src(x INTEGER)");
    Assert.That(() => Exec(ddl), Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("parameters prohibited"));
    Assert.That(Query("SELECT name FROM sqlite_schema"), Is.EqualTo("src"));
    Exec("INSERT INTO src VALUES(1)");
    Assert.That(Query("SELECT * FROM src"), Is.EqualTo("1"));
  }

  [TestCase("CREATE TABLE bad(x INTEGER DEFAULT ((SELECT 1)))")]
  [TestCase("CREATE TABLE bad(x INTEGER CHECK(x IN (SELECT 1)))")]
  [TestCase("CREATE TABLE bad(x INTEGER, CHECK(EXISTS (SELECT x FROM src)))")]
  [TestCase("CREATE TABLE bad(x INTEGER CHECK(missing>0))")]
  [TestCase("ALTER TABLE src ADD COLUMN y INTEGER CHECK(y IN src)")]
  public void InvalidRowConstraintsAreRejectedBeforePublishingTheSchema(string ddl)
  {
    Exec("CREATE TABLE src(x INTEGER)");
    Assert.Throws<ZoneTreeSqlException>(() => Exec(ddl));
    Assert.That(Query("SELECT name FROM sqlite_schema"), Is.EqualTo("src"));
    Exec("CREATE TABLE ok(x INTEGER CHECK(x<y),y INTEGER DEFAULT 3); INSERT INTO ok(x) VALUES(2)");
    Assert.That(Query("SELECT * FROM ok"), Is.EqualTo("2|3"));
  }
}
