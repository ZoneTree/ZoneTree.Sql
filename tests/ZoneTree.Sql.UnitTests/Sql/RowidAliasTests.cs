namespace ZoneTree.Sql.UnitTests.Sql;

[TestFixture("memory")]
[TestFixture("single-file")]
public sealed class RowidAliasTests(string storage) : SqlTestBase(storage)
{
  [TestCase("DEFAULT 99")]
  [TestCase("AUTOINCREMENT DEFAULT (abs(-9223372036854775808))")]
  public void OmittedRowidAliasUsesTheAllocatorEvenWithADeclaredDefault(string declaration)
  {
    Exec($"""
        CREATE TABLE t(id INTEGER PRIMARY KEY {declaration}, v INTEGER DEFAULT 7);
        CREATE TABLE log(n INTEGER);
        CREATE TRIGGER bi BEFORE INSERT ON t BEGIN INSERT INTO log VALUES(NEW.id); END
        """);
    Assert.That(Query("INSERT INTO t DEFAULT VALUES RETURNING id,v"), Is.EqualTo("1|7"));
    Assert.That(Query("INSERT INTO t(v) SELECT 8 RETURNING id,v"), Is.EqualTo("2|8"));
    Assert.That(Query("INSERT INTO t(v) VALUES(9),(10) RETURNING id,v"), Is.EqualTo("3|9\n4|10"));
    Assert.That(Query("SELECT n FROM log ORDER BY rowid"), Is.EqualTo("-1\n-1\n-1\n-1"));
    Assert.That(Query("SELECT last_insert_rowid()"), Is.EqualTo("4"));
  }

  [Test]
  public void DescendingTableConstraintStillNamesTheRowid([Values("", "AUTOINCREMENT")] string increment)
  {
    Exec($"CREATE TABLE t(v TEXT, id INTEGER, PRIMARY KEY(id DESC {increment}))");
    Assert.That(Query("INSERT INTO t(v) VALUES('a') RETURNING id,rowid"), Is.EqualTo("1|1"));
    Assert.That(Query("INSERT INTO t(oid,v) VALUES(20,'b') RETURNING id,rowid"), Is.EqualTo("20|20"));
    Assert.That(Query("UPDATE t SET rowid=5 WHERE id=1 RETURNING id,rowid"), Is.EqualTo("5|5"));
    Assert.That(Query("SELECT id,v FROM t ORDER BY id DESC"), Is.EqualTo("20|b\n5|a"));
  }

  [TestCase("CREATE TABLE t(id INTEGER PRIMARY KEY DESC DEFAULT 9)")]
  [TestCase("CREATE TABLE t(id INTEGER DEFAULT 9, PRIMARY KEY(id DESC)) WITHOUT ROWID")]
  public void DescendingExplicitKeysKeepTheirDefault(string sql)
  {
    Exec(sql);
    Assert.That(Query("INSERT INTO t DEFAULT VALUES RETURNING id"), Is.EqualTo("9"));
    Assert.That(Query("SELECT last_insert_rowid()"), Is.EqualTo("0"));
  }

  [Test]
  public void SizedIntegerPrimaryKeysAreExplicit([Values] bool inline)
  {
    var columns = inline ? "k INTEGER(8) PRIMARY KEY DEFAULT 10" : "k INTEGER(8) DEFAULT 10, PRIMARY KEY(k)";
    Exec($"CREATE TABLE t({columns})");
    Assert.That(Query("INSERT INTO t DEFAULT VALUES RETURNING k"), Is.EqualTo("10"));
    Assert.That(Query("SELECT last_insert_rowid()"), Is.EqualTo("0"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO t VALUES(NULL)"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec(inline
        ? "CREATE TABLE bad(k INTEGER(8) PRIMARY KEY AUTOINCREMENT)"
        : "CREATE TABLE bad(k INTEGER(8), PRIMARY KEY(k AUTOINCREMENT))"));
  }

  [Test]
  public void ExplicitIntegerPrimaryKeyKeepsItsDefaultWithoutRowid()
  {
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY DEFAULT 99) WITHOUT ROWID");
    Assert.That(Query("INSERT INTO t DEFAULT VALUES RETURNING id"), Is.EqualTo("99"));
  }

  [TestCase("UPDATE t SET id=10")]
  [TestCase("UPDATE t SET rowid=10")]
  [TestCase("INSERT INTO t VALUES(1) ON CONFLICT(id) DO UPDATE SET id=10")]
  public void CheckSeesUpdatedRowid(string update)
  {
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY CHECK(rowid<5)); INSERT INTO t VALUES(1)");
    Assert.Throws<ZoneTreeSqlException>(() => Exec(update));
    Assert.That(Query("SELECT rowid FROM t"), Is.EqualTo("1"));
  }

  [Test]
  public void BeforeTriggersAndGeneratedValuesSeeNewAlias()
  {
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY, x INTEGER AS(rowid*2)); CREATE TABLE log(id INTEGER, r INTEGER); " +
         "CREATE TRIGGER bi BEFORE INSERT ON t BEGIN INSERT INTO log VALUES(NEW.id,NEW.rowid); END; " +
         "CREATE TRIGGER bu BEFORE UPDATE ON t BEGIN INSERT INTO log VALUES(NEW.id,NEW.rowid); END; " +
         "INSERT INTO t(rowid) VALUES(7); UPDATE t SET id=8");
    Assert.That(Query("SELECT * FROM log ORDER BY rowid"), Is.EqualTo("7|7\n8|8"));
    Assert.That(Query("SELECT x FROM t"), Is.EqualTo("16"));
  }

  [TestCase("rowid,oid")]
  [TestCase("_rowid_,rowid")]
  [TestCase("oid,OID")]
  public void InsertCannotAssignTheSameHiddenRowidTwice(string names)
  {
    Exec("CREATE TABLE t(x INTEGER)");
    Assert.That(() => Exec($"INSERT INTO t({names},x) VALUES(7,8,1)"),
        Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("specified more than once"));
    Assert.That(Query("SELECT count(*) FROM t"), Is.EqualTo("0"));
    Exec("CREATE TABLE u(rowid INTEGER); INSERT INTO u(rowid,oid) VALUES(7,8)");
    Assert.That(Query("SELECT rowid,oid FROM u"), Is.EqualTo("7|8"));
  }

  [TestCase("CREATE INDEX ix ON t(rowid+1)", "ADD COLUMN ROWID INTEGER DEFAULT 100")]
  [TestCase("CREATE UNIQUE INDEX ix ON t(v) WHERE oid>1", "RENAME COLUMN x TO oid")]
  [TestCase("CREATE INDEX ix ON t(_rowid_)", "ADD COLUMN _rowid_ TEXT")]
  [TestCase("ALTER TABLE t ADD COLUMN g INTEGER AS (rowid+1)", "RENAME COLUMN x TO rowid")]
  [TestCase("ALTER TABLE t ADD COLUMN y INTEGER CHECK(oid>0)", "ADD COLUMN oid INTEGER DEFAULT -1")]
  public void AlterCannotRetargetStoredRowidReferences(string dependency, string change)
  {
    Exec($"CREATE TABLE t(v INTEGER,x INTEGER); INSERT INTO t VALUES(99,100),(409,100); {dependency}");
    Assert.Throws<ZoneTreeSqlException>(() => Exec($"ALTER TABLE t {change}"));
    Assert.That(Query("SELECT v FROM t WHERE rowid+1=2"), Is.EqualTo("99"));
    Assert.That(Query("PRAGMA integrity_check"), Is.EqualTo("ok"));
  }

  [Test]
  public void UnusedRowidNamesCanStillBeDeclared()
  {
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY,x INTEGER); CREATE INDEX ix ON t(oid+1); " +
         "ALTER TABLE t ADD COLUMN rowid INTEGER; ALTER TABLE t RENAME COLUMN x TO _rowid_; " +
         "ALTER TABLE t RENAME COLUMN id TO oid; INSERT INTO t VALUES(1,2,3)");
    Assert.That(Query("SELECT oid,_rowid_,rowid FROM t WHERE oid+1=2"), Is.EqualTo("1|2|3"));
  }

  [Test]
  public void WithoutRowidKeepsAnIntegerPrimaryKeyExplicit()
  {
    Exec("CREATE TABLE a(id INTEGER PRIMARY KEY); INSERT INTO a VALUES(3); " +
         "CREATE TABLE t(id INTEGER PRIMARY KEY) WITHOUT ROWID; INSERT INTO t VALUES(123456)");
    Assert.That(Query("SELECT last_insert_rowid(),id FROM t"), Is.EqualTo("3|123456"));
    Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT t.rowid FROM t"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO t VALUES(NULL)"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("CREATE TABLE bad(id INTEGER PRIMARY KEY AUTOINCREMENT) WITHOUT ROWID"));
    Assert.That(Query("SELECT last_insert_rowid()"), Is.EqualTo("3"));
  }
}
