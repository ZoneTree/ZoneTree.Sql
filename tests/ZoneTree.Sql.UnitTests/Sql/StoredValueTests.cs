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
}
