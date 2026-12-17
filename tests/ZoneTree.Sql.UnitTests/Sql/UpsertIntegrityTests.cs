namespace ZoneTree.Sql.UnitTests.Sql;

[TestFixture("memory")]
[TestFixture("single-file")]
public sealed class UpsertIntegrityTests(string storage) : SqlTestBase(storage)
{
  [TestCase("CASCADE")]
  [TestCase("RESTRICT")]
  public void UpsertEnforcesBothSidesOfAReference(string action)
  {
    Exec($"""
        CREATE TABLE p(id INTEGER PRIMARY KEY);
        CREATE TABLE c(id INTEGER PRIMARY KEY,pid INTEGER REFERENCES p(id) ON UPDATE {action});
        INSERT INTO p VALUES(1); INSERT INTO c VALUES(10,1);
        """);
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO c VALUES(10,99) ON CONFLICT(id) DO UPDATE SET pid=excluded.pid"));
    const string move = "INSERT INTO p VALUES(1) ON CONFLICT(id) DO UPDATE SET id=2";
    if (action == "CASCADE")
    {
      Exec(move);
      Assert.That(Query("SELECT pid FROM c"), Is.EqualTo("2"));
    }
    else
      Assert.Throws<ZoneTreeSqlException>(() => Exec(move));
    Assert.That(Query("PRAGMA foreign_key_check"), Is.Empty);
  }

  [Test]
  public void UpsertRunsUpdateTriggersAndComputesCheckedGeneratedValues()
  {
    Exec("""
        CREATE TABLE t(id INTEGER PRIMARY KEY,x INTEGER,y INTEGER AS (x*2) STORED CHECK(y<10));
        INSERT INTO t(id,x) VALUES(1,2);
        CREATE TABLE audit(op TEXT);
        CREATE TRIGGER bi BEFORE INSERT ON t BEGIN INSERT INTO audit VALUES('bi'); END;
        CREATE TRIGGER bu BEFORE UPDATE ON t BEGIN INSERT INTO audit VALUES('bu'); END;
        CREATE TRIGGER au AFTER UPDATE ON t BEGIN INSERT INTO audit VALUES('au'); END;
        """);
    const string sql = "INSERT INTO t(id,x) VALUES(1,2) ON CONFLICT(id) DO UPDATE SET x=";
    Assert.Throws<ZoneTreeSqlException>(() => Exec(sql + "6"));
    Assert.That(Query(sql + "3 RETURNING x,y"), Is.EqualTo("3|6"));
    Assert.That(Query("SELECT op FROM audit ORDER BY rowid"), Is.EqualTo("bi\nbu\nau"));
  }

  [Test]
  public void ExcludedHasTheCandidateRowidAndNeedsAQualifier()
  {
    Exec("""
        CREATE TABLE t(k TEXT UNIQUE,n INTEGER);
        INSERT INTO t VALUES('a',1);
        INSERT INTO t(rowid,k,n) VALUES(12,'a',2) ON CONFLICT(k) DO UPDATE SET n=excluded.rowid;
        """);
    Assert.That(Query("SELECT rowid,n FROM t"), Is.EqualTo("1|12"));
    Exec("INSERT INTO t VALUES('a',3) ON CONFLICT(k) DO UPDATE SET n=n+1 WHERE k=excluded.k");
    Assert.That(Query("SELECT n FROM t"), Is.EqualTo("13"));
  }

  [Test]
  public void ExcludedIncludesAssignedAndAliasedPrimaryKeys()
  {
    Exec("""
        CREATE TABLE t(id INTEGER PRIMARY KEY,k TEXT UNIQUE,n INTEGER);
        INSERT INTO t VALUES(1,'a',1);
        INSERT INTO t(k,n) VALUES('a',2) ON CONFLICT(k) DO UPDATE SET n=excluded.id;
        """);
    Assert.That(Query("SELECT n FROM t"), Is.EqualTo("2"));
    Exec("INSERT INTO t(rowid,k) VALUES(1,'b') ON CONFLICT(id) DO UPDATE SET k=excluded.k");
    Assert.That(Query("SELECT id,k FROM t"), Is.EqualTo("1|b"));
  }

  [TestCase("")]
  [TestCase("(k) WHERE live=1")]
  public void PartialIndexConflictsRequireMembership(string target)
  {
    Exec("""
        CREATE TABLE t(id INTEGER PRIMARY KEY,k TEXT,live INTEGER);
        CREATE UNIQUE INDEX u ON t(k) WHERE live=1;
        INSERT INTO t VALUES(1,'a',1);
        """);
    Exec($"INSERT INTO t VALUES(2,'a',0) ON CONFLICT {target} DO UPDATE SET live=excluded.live");
    Assert.That(Query("SELECT * FROM t ORDER BY id"), Is.EqualTo("1|a|1\n2|a|0"));
    Exec($"INSERT INTO t VALUES(3,'a',1) ON CONFLICT {target} DO UPDATE SET id=excluded.id");
    Assert.That(Query("SELECT id FROM t ORDER BY id"), Is.EqualTo("2\n3"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO t VALUES(4,'a',1) ON CONFLICT(k) WHERE live=0 DO NOTHING"));
  }

  [Test]
  public void ConflictTargetMustMatchAnExplicitCollation()
  {
    Exec("CREATE TABLE t(k TEXT COLLATE NOCASE UNIQUE); INSERT INTO t VALUES('A')");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO t VALUES('a') ON CONFLICT(k COLLATE BINARY) DO UPDATE SET k='X'"));
    Assert.That(Query("SELECT k FROM t"), Is.EqualTo("A"));
  }

  [Test]
  public void FirstMatchingClauseWinsForEachRow()
  {
    Exec("""
        CREATE TABLE t(id INTEGER PRIMARY KEY,k TEXT UNIQUE,n INTEGER UNIQUE);
        INSERT INTO t VALUES(1,'x',9);
        INSERT INTO t VALUES(2,'x',7),(1,'y',8),(3,'z',9),(4,'a',1)
        ON CONFLICT(id) DO NOTHING
        ON CONFLICT(k) DO UPDATE SET k='y'
        ON CONFLICT DO UPDATE SET n=10;
        """);
    Assert.That(Query("SELECT * FROM t ORDER BY id"), Is.EqualTo("1|y|10\n4|a|1"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO t VALUES(5,'a',1) ON CONFLICT DO NOTHING ON CONFLICT(k) DO NOTHING"));
  }

  [Test]
  public void InsertAliasAppliesToConflictTargetPredicateAndUpdate()
  {
    Exec("CREATE TABLE t(k INTEGER,x INTEGER,live INTEGER); CREATE UNIQUE INDEX ix ON t(k) WHERE live=1; " +
         "INSERT INTO t VALUES(1,10,1)");
    const string sql = "INSERT INTO t AS a VALUES(1,5,1) ON CONFLICT(a.k) WHERE a.live=1 " +
                       "DO UPDATE SET x=a.x+excluded.x WHERE a.k=excluded.k RETURNING x";
    Assert.That(Query(sql), Is.EqualTo("15"));
  }

  [TestCase("other.k")]
  [TestCase("temp.t.k")]
  [TestCase("excluded.k")]
  public void ConflictTargetMustBelongToInsertTable(string target)
  {
    Exec("CREATE TABLE t(k INTEGER PRIMARY KEY,x INTEGER); INSERT INTO t VALUES(1,10)");
    Assert.Throws<ZoneTreeSqlException>(() =>
        Exec($"INSERT INTO t VALUES(1,5) ON CONFLICT({target}) DO UPDATE SET x=0"));
    Assert.That(Query("SELECT x FROM t"), Is.EqualTo("10"));
  }

  [TestCase("id INTEGER PRIMARY KEY,", "rowid")]
  [TestCase("", "oid")]
  [TestCase("", "_rowid_")]
  public void RowidAliasesIdentifyPrimaryKeyConflicts(string key, string target)
  {
    Exec($"CREATE TABLE t({key} x INTEGER UNIQUE); INSERT INTO t(rowid,x) VALUES(3,10)");
    Assert.That(Query($"INSERT INTO t(rowid,x) VALUES(3,5) ON CONFLICT({target}) " +
        "DO UPDATE SET x=excluded.x RETURNING rowid,x"), Is.EqualTo("3|5"));
    Assert.Throws<ZoneTreeSqlException>(() =>
        Exec($"INSERT INTO t(rowid,x) VALUES(4,5) ON CONFLICT({target}) DO NOTHING"));
  }

  [Test]
  public void RepeatedTargetColumnsMatchDistinctPartsOfTheSameUniqueIndex()
  {
    Exec("""
        CREATE TABLE t(k TEXT,n INTEGER);
        CREATE UNIQUE INDEX uk ON t(k COLLATE NOCASE,k COLLATE BINARY);
        INSERT INTO t VALUES('a',1)
        """);
    foreach (var target in new[] { "k,k", "k COLLATE BINARY,k COLLATE NOCASE", "k,k COLLATE NOCASE" })
      Exec($"INSERT INTO t VALUES('a',1) ON CONFLICT({target}) DO UPDATE SET n=n+1");
    Assert.That(Query("SELECT k,n FROM t"), Is.EqualTo("a|4"));
    Assert.Throws<ZoneTreeSqlException>(() =>
        Exec("INSERT INTO t VALUES('b',2) ON CONFLICT(k COLLATE NOCASE,k COLLATE NOCASE) DO NOTHING"));
    Assert.Throws<ZoneTreeSqlException>(() =>
        Exec("INSERT INTO t VALUES('b',2) ON CONFLICT(k,n) DO NOTHING"));
  }

  [Test]
  public void RepeatedConflictTargetCannotReuseOnePartOfACompositeIndex()
  {
    Exec("CREATE TABLE t(k INTEGER,n INTEGER,UNIQUE(k,n))");
    Assert.Throws<ZoneTreeSqlException>(() =>
        Exec("INSERT INTO t VALUES(1,2) ON CONFLICT(k,k) DO NOTHING"));
  }

  [Test]
  public void CompositeConflictTargetRecognizesAnIndexedRowidAlias()
  {
    Exec("""
        CREATE TABLE t(id INTEGER PRIMARY KEY, k TEXT, n INTEGER);
        CREATE UNIQUE INDEX uk ON t(k,oid);
        INSERT INTO t VALUES(1,'x',0);
        """);
    foreach (var target in new[] { "k,oid", "rowid,k", "k,id" })
      Exec($"INSERT INTO t VALUES(1,'x',1) ON CONFLICT({target}) DO UPDATE SET n=n+excluded.n");
    Assert.That(Query("SELECT n FROM t"), Is.EqualTo("3"));
    // A primary key conflict alone does not match the composite target.
    Assert.Throws<ZoneTreeSqlException>(() =>
        Exec("INSERT INTO t VALUES(1,'y',1) ON CONFLICT(k,oid) DO NOTHING"));
  }

  [Test]
  public void ExplicitRowidColumnStillShadowsTheHiddenKeyForConflicts()
  {
    Exec("CREATE TABLE t(rowid INTEGER UNIQUE); INSERT INTO t(oid,rowid) VALUES(1,10)");
    Assert.That(Query("INSERT INTO t(oid,rowid) VALUES(2,10) ON CONFLICT(rowid) DO UPDATE SET rowid=11 " +
        "RETURNING oid,rowid"), Is.EqualTo("1|11"));
  }

  [Test]
  public void TriggerUpsertSeesOldAndNewAlongsideExcludedAndTheCurrentRow()
  {
    Exec("""
        CREATE TABLE src(id INTEGER PRIMARY KEY,x INTEGER);
        CREATE TABLE dst(id INTEGER PRIMARY KEY,x INTEGER);
        INSERT INTO src VALUES(1,2),(2,8);
        INSERT INTO dst VALUES(1,10),(2,20);
        CREATE TRIGGER tu AFTER UPDATE ON src BEGIN
          INSERT INTO dst VALUES(new.id,new.x*2)
            ON CONFLICT(id) DO UPDATE SET x=dst.x+excluded.x+old.x
            WHERE new.x>old.x;
        END;
        UPDATE src SET x=4;
        """);
    Assert.That(Query("SELECT * FROM dst ORDER BY id"), Is.EqualTo("1|20\n2|20"));
    Exec("ALTER TABLE src RENAME COLUMN x TO y; UPDATE src SET y=5 WHERE id=2");
    Assert.That(Query("SELECT x FROM dst WHERE id=2"), Is.EqualTo("34"));
  }
}
