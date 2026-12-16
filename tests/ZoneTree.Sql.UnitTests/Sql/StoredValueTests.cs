namespace ZoneTree.Sql.UnitTests.Sql;

[TestFixture("memory")]
[TestFixture("single-file")]
public sealed class StoredValueTests(string storage) : SqlTestBase(storage)
{
  [TestCase("REAL", "1.5", "0.0")]
  [TestCase("DECIMAL", "1.5", "0")]
  [TestCase("TEXT", "'1'", "'0'")]
  public void CheckUsesSqlTruth(string type, string truth, string falsity)
  {
    Exec($"CREATE TABLE t(x {type} CHECK(x)); INSERT INTO t VALUES({truth}),(NULL)");
    Assert.That(() => Exec($"UPDATE t SET x={falsity}"), Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("CHECK"));
    Assert.That(Query("SELECT count(*) FROM t"), Is.EqualTo("2"));
  }

  [Test]
  public void GeneratedValuesAndChecksUseRoundedColumns()
  {
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY,x DECIMAL(5,2) CHECK(x>0),y DECIMAL AS (x*100) STORED)");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO t(id,x) VALUES(1,0.004)"));
    Exec("INSERT INTO t(id,x) VALUES(2,1.234)");
    Assert.That(Query("SELECT x,y=x*100 FROM t"), Is.EqualTo("1.23|1"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("UPDATE t SET x=0.004"));
    Exec("UPDATE t SET x=1.236");
    Assert.That(Query("SELECT x,y=x*100 FROM t"), Is.EqualTo("1.24|1"));
  }

  [Test]
  public void BeforeInsertSeesScaledValuesAndTheirGeneratedColumns()
  {
    Exec("""
        CREATE TABLE t(x DECIMAL(5,1), g DECIMAL AS(x*2));
        CREATE TABLE log(x DECIMAL, g DECIMAL);
        CREATE TRIGGER bi BEFORE INSERT ON t BEGIN INSERT INTO log VALUES(NEW.x, NEW.g); END;
        CREATE TRIGGER limit_x BEFORE INSERT ON t WHEN NEW.x>=1 BEGIN SELECT RAISE(ABORT,'too much'); END;
        INSERT INTO t(x) VALUES(0.64);
        """);
    Assert.That(Query("SELECT * FROM log"), Is.EqualTo("0.6|1.2"));
    var error = Assert.Catch<ZoneTreeSqlException>(() => Exec("INSERT INTO t(x) VALUES(0.98)"));
    Assert.That(error.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Constraint));
    Assert.That(Query("SELECT * FROM t"), Is.EqualTo("0.6|1.2"));
    Assert.That(Query("SELECT count(*) FROM log"), Is.EqualTo("1"));
  }

  [Test]
  public void InsertPreviewIsSeparateFromTheConflictingRowOfAnUpsert()
  {
    Exec("""
        CREATE TABLE t(id INTEGER PRIMARY KEY, x DECIMAL(5,1));
        INSERT INTO t VALUES(1,1);
        CREATE TABLE log(x DECIMAL);
        CREATE TRIGGER bi BEFORE INSERT ON t BEGIN INSERT INTO log VALUES(NEW.x); END;
        INSERT INTO t VALUES(1,0.64),(2,0.98),(1,3.21)
        ON CONFLICT(id) DO UPDATE SET x=t.x+excluded.x;
        """);
    Assert.That(Query("SELECT x FROM log ORDER BY rowid"), Is.EqualTo("0.6\n1.0\n3.2"));
    Assert.That(Query("SELECT * FROM t ORDER BY id"), Is.EqualTo("1|4.8\n2|1.0"));
  }

  [Test]
  public void AssignedKeyParticipatesInValidation()
  {
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY CHECK(id>100),x TEXT)");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO t(x) VALUES('a')"));
    Exec("CREATE TABLE u(id INTEGER PRIMARY KEY,x INTEGER,y INTEGER AS (id*2) STORED); INSERT INTO u(x) VALUES(9)");
    Assert.That(Query("SELECT id,y FROM u"), Is.EqualTo("1|2"));
  }

  [Test]
  public void ReplacementsAreCheckedAfterDefaultSubstitution()
  {
    Exec("CREATE TABLE t(x INTEGER NOT NULL DEFAULT 3 CHECK(x<2))");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT OR REPLACE INTO t VALUES(NULL)"));
    Exec("CREATE TABLE c(x INTEGER NOT NULL DEFAULT 99 REFERENCES p(id)); CREATE TABLE p(id INTEGER PRIMARY KEY)");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT OR REPLACE INTO c VALUES(NULL)"));
  }

  [Test]
  public void UpsertCandidateMustSatisfyChecksAndNotNull()
  {
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY,x INTEGER NOT NULL CHECK(x>0)); INSERT INTO t VALUES(1,2)");
    foreach (var value in new[] { "NULL", "-1" })
      Assert.Throws<ZoneTreeSqlException>(() => Exec($"INSERT INTO t VALUES(1,{value}) ON CONFLICT(id) DO UPDATE SET x=8"));
    Assert.That(Query("SELECT x FROM t"), Is.EqualTo("2"));
  }

  [Test]
  public void IgnoreSkipsBeforeCheckingTheForeignKey()
  {
    Exec("""
        CREATE TABLE p(id INTEGER PRIMARY KEY); INSERT INTO p VALUES(1);
        CREATE TABLE c(id INTEGER PRIMARY KEY,pid INTEGER REFERENCES p(id));
        INSERT INTO c VALUES(10,1);
        INSERT OR IGNORE INTO c VALUES(10,99),(11,1);
        """);
    Assert.That(Query("SELECT id FROM c ORDER BY id"), Is.EqualTo("10\n11"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT OR IGNORE INTO c VALUES(12,99)"));
    Assert.That(Query("PRAGMA foreign_key_check"), Is.Empty);
  }

  [Test]
  public void BeforeTriggerCanIgnoreACheckViolation()
  {
    Exec("""
        CREATE TABLE t(x INTEGER CHECK(x>0));
        CREATE TRIGGER bi BEFORE INSERT ON t WHEN NEW.x < 0 BEGIN SELECT RAISE(IGNORE); END;
        INSERT INTO t VALUES(-1),(1);
        """);
    Assert.That(Query("SELECT x FROM t"), Is.EqualTo("1"));
  }

  [TestCase("g", "g")]
  [TestCase("g+1", "g+1")]
  public void MovingGeneratedIndexKeysCannotVisitATargetTwice(string key, string predicate)
  {
    Exec($"CREATE TABLE t(id INTEGER PRIMARY KEY,x INTEGER,g INTEGER AS (b*2),b INTEGER AS (x+1) STORED); " +
         $"CREATE INDEX ix ON t({key}); INSERT INTO t(id,x) SELECT value,value FROM generate_series(1,6000)");
    var sql = $"UPDATE t SET x=x+10000 WHERE {predicate}>=2 AND {predicate}<60000";
    Assert.That(Query("EXPLAIN QUERY PLAN " + sql), Does.Contain("INDEX ix"));
    Assert.That(Exec(sql), Is.EqualTo(6_000));
    Assert.That(Query("SELECT count(*) FROM t WHERE x<>id+10000 OR g<>(x+1)*2"), Is.EqualTo("0"));
  }

  [TestCase("x INTEGER AS(1)")]
  [TestCase("x INTEGER, g INTEGER AS(x+1) DEFAULT 3")]
  [TestCase("x INTEGER, g INTEGER AS(x+1) AS(2)")]
  [TestCase("x INTEGER, g INTEGER AS(g+1)")]
  [TestCase("x INTEGER, g INTEGER AS(h+1), h INTEGER AS(g+1)")]
  [TestCase("x INTEGER, g INTEGER AS(missing+1)")]
  [TestCase("x INTEGER, g INTEGER AS((SELECT 1))")]
  [TestCase("x INTEGER, g INTEGER AS(abs(random()))")]
  public void InvalidGeneratedColumnsCannotLeaveAnUnwritableTable(string definition)
  {
    Assert.Throws<ZoneTreeSqlException>(() => Exec($"CREATE TABLE t({definition})"));
    Exec("CREATE TABLE t(x INTEGER,g INTEGER AS(h+1),h INTEGER AS(x+1)); INSERT INTO t(x) VALUES(1)");
    Assert.That(Query("SELECT * FROM t"), Is.EqualTo("1|3|2"));
  }

  [TestCase("AS(random())")]
  [TestCase("AS(missing+1) CHECK (x>0)")]
  [TestCase("AS(g+1) CHECK (x>0)")]
  [TestCase("AS(random()) CHECK (x>0)")]
  [TestCase("AS((SELECT 7))")]
  [TestCase("DEFAULT 1 AS(x+1)")]
  public void InvalidGeneratedColumnDoesNotChangeExistingRows(string definition)
  {
    Exec("CREATE TABLE t(x INTEGER); INSERT INTO t VALUES(2)");
    Assert.Throws<ZoneTreeSqlException>(() => Exec($"ALTER TABLE t ADD COLUMN g INTEGER {definition}"));
    Assert.That(Query("SELECT * FROM t"), Is.EqualTo("2"));
  }
}
