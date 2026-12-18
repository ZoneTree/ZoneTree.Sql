using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.UnitTests.Sql;

[TestFixture("memory")]
[TestFixture("single-file")]
public sealed class VirtualColumnTests(string storage) : SqlTestBase(storage)
{
  [Test]
  public void OnlyRequestedExpressionsRunAndOnlyStoredResultsOccupyTheRow()
  {
    var calls = 0;
    Database.CreateFunction("observe", 1, SqlType.Integer, a => { ++calls; return a[0]; });
    Exec("""
        CREATE TABLE t(id INTEGER PRIMARY KEY, x INTEGER, v INTEGER AS (observe(x)) VIRTUAL,
                       s INTEGER AS (x*2) STORED, v2 INTEGER AS (v+s));
        INSERT INTO t(id,x) VALUES(1,3),(2,5),(3,NULL);
        """);
    Assert.That(calls, Is.Zero);
    Assert.That(Session.Catalog.FindTable("t").StoredOrdinals, Is.EqualTo(new[] { 1, 3 }));
    Assert.That(Query("SELECT s FROM t ORDER BY id"), Is.EqualTo("6\n10\nNULL"));
    Exec("UPDATE t SET x=x+1 WHERE id=2; DELETE FROM t WHERE id=1");
    Assert.That(calls, Is.Zero);
    Assert.That(Query("SELECT v2,v FROM t ORDER BY id"), Is.EqualTo("18|6\nNULL|NULL"));
    Assert.That(calls, Is.EqualTo(2));
    Assert.That(Query("SELECT v FROM t WHERE id=2"), Is.EqualTo("6"));
    Assert.That(calls, Is.EqualTo(3));
    Database.CreateFunction("observe", 1, SqlType.Integer, a => SqlValue.Integer(a[0].Int64+1));
    Assert.That(Query("SELECT v FROM t WHERE id=2"), Is.EqualTo("7"));
  }

  [Test]
  public void AddVirtualColumnDoesNotBackfillOrEvaluateAnUnusedExpression()
  {
    Exec("CREATE TABLE t(x INTEGER); INSERT INTO t VALUES(-9223372036854775808)");
    Exec("ALTER TABLE t ADD COLUMN v INTEGER AS(abs(x)) VIRTUAL");
    Exec("INSERT INTO t(x) VALUES(2)");
    Assert.That(Query("SELECT count(*) FROM t"), Is.EqualTo("2"));
    Assert.That(Query("SELECT v FROM t WHERE rowid=2"), Is.EqualTo("2"));
    Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT v FROM t WHERE rowid=1"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("CREATE INDEX bad ON t(v)"));
    Exec("CREATE INDEX plain ON t(x); REINDEX plain; DELETE FROM t WHERE rowid=1");
    Assert.That(Query("SELECT * FROM t"), Is.EqualTo("2|2"));
  }

  [Test]
  public void UnusedVirtualOutputsOfDerivedRowsNeedNoEvaluation()
  {
    Exec("""
        CREATE TABLE t(id INTEGER PRIMARY KEY,x INTEGER,v INTEGER AS(abs(x)));
        INSERT INTO t VALUES(1,-9223372036854775808),(2,-5);
        CREATE VIEW vals AS SELECT * FROM t;
        """);
    Assert.That(Query("SELECT id FROM vals ORDER BY id"), Is.EqualTo("1\n2"));
    Assert.That(Query("SELECT count(*) FROM (SELECT v FROM t)"), Is.EqualTo("2"));
    Assert.That(Query("SELECT id FROM (SELECT id,v FROM t ORDER BY id LIMIT 1)"), Is.EqualTo("1"));
    Assert.That(Query("WITH q AS (SELECT * FROM vals) SELECT sum(id) FROM q"), Is.EqualTo("3"));
    Assert.That(Query("SELECT a.id FROM (SELECT t.* FROM t LEFT JOIN vals ON vals.id=t.id) a ORDER BY a.id"), Is.EqualTo("1\n2"));
    Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT count(*) FROM (SELECT DISTINCT v FROM t)"));
    Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT id FROM (SELECT id,v FROM t ORDER BY v LIMIT 1)"));
    Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT count(*) FROM vals WHERE v>0"));
  }

  [Test]
  public void SimpleDerivedColumnsKeepVirtualGuardsAndVisibleNames()
  {
    Exec("""
        CREATE TABLE t(id INTEGER PRIMARY KEY,x INTEGER,v INTEGER AS(abs(x)),valid BOOLEAN AS(x>-10));
        INSERT INTO t VALUES(1,-9223372036854775808),(2,-5),(3,NULL);
        CREATE VIEW vals(magnitude,flag,k) AS SELECT v,valid,id FROM t;
        """);
    Assert.That(Query("""
        SELECT CASE WHEN x<-10 THEN 0 ELSE v END FROM (SELECT * FROM t) q ORDER BY id
        """), Is.EqualTo("0\n5\nNULL"));
    Assert.That(Query("SELECT magnitude FROM vals WHERE flag"), Is.EqualTo("5"));
    Assert.That(Query("SELECT * FROM vals WHERE k=2"), Is.EqualTo("5|1|2"));
    Assert.That(Query("""
        SELECT n,if(n=1,0,(SELECT q.m)) FROM (SELECT id AS n,v AS m FROM t) q ORDER BY n
        """), Is.EqualTo("1|0\n2|5\n3|NULL"));
    Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT x FROM vals"));
    Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT q.rowid FROM (SELECT v FROM t) q"));
    Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT magnitude FROM vals WHERE k=1"));
    Assert.That(Query("""
        SELECT a.id,if(a.id=1,0,b.m) FROM t a LEFT JOIN (SELECT id,v AS m FROM t) b
        ON a.id=b.id AND b.id<>3 ORDER BY a.id
        """), Is.EqualTo("1|0\n2|5\n3|NULL"));
  }

  [Test]
  public void SimpleCteKeepsVirtualGuardsAndSharesMultiReaderResults()
  {
    var calls = 0;
    Database.CreateFunction("observe", 1, SqlType.Integer, a => { ++calls; return a[0]; });
    Exec("""
        CREATE TABLE t(x INTEGER,v INTEGER AS(abs(x)),valid BOOLEAN AS(x>-10),w INTEGER AS(observe(x)));
        INSERT INTO t VALUES(-9223372036854775808),(-5),(NULL);
        """);
    Assert.That(Query("""
        WITH q AS (SELECT * FROM t) SELECT CASE WHEN x<-10 THEN 0 ELSE v END FROM q ORDER BY x
        """), Is.EqualTo("NULL\n0\n5"));
    Assert.That(Query("""
        WITH q(m,ok) AS (SELECT v,valid FROM t) SELECT m FROM q WHERE ok
        """), Is.EqualTo("5"));
    Assert.That(Query("""
        WITH first AS (SELECT * FROM t WHERE x IS NOT NULL), q(m,ok) AS (SELECT v,valid FROM first)
        SELECT max(CASE WHEN ok THEN m END) FROM q
        """), Is.EqualTo("5"));
    Assert.That(Query("""
        WITH q(k,m) AS (SELECT rowid,v FROM t) SELECT if(k=1,0,m) FROM q ORDER BY k
        """), Is.EqualTo("0\n5\nNULL"));
    Assert.That(Query("""
        WITH q AS (SELECT valid FROM t), unused AS (SELECT * FROM q) SELECT count(valid) FROM q
        """), Is.EqualTo("2"));
    Assert.That(Query("""
        WITH q AS (SELECT * FROM t) SELECT (SELECT count(*) FROM q),(SELECT count(*) FROM q)
        """), Is.EqualTo("3|3"));
    Assert.That(calls, Is.Zero);
    Assert.That(Query("""
        WITH q(k,n) AS (SELECT rowid,w FROM t) SELECT (SELECT max(n) FROM q),(SELECT count(n) FROM q)
        """), Is.EqualTo("-5|2"));
    Assert.That(calls, Is.EqualTo(3));
    Assert.Throws<ZoneTreeSqlException>(() => Query("""
        WITH q AS MATERIALIZED (SELECT * FROM t) SELECT v FROM q WHERE valid
        """));
  }

  [Test]
  public void NestedFiltersRunBeforeVirtualResultsAndInTheirOriginalOrder()
  {
    Exec("""
        CREATE TABLE t(id INTEGER PRIMARY KEY,x INTEGER,v INTEGER AS(abs(x)),valid BOOLEAN AS(x>-10));
        INSERT INTO t VALUES(1,-9223372036854775808),(2,-5),(3,NULL);
        CREATE VIEW vals AS SELECT * FROM t WHERE id>0;
        """);
    Assert.That(Query("SELECT id,v FROM vals WHERE id>1 ORDER BY id"), Is.EqualTo("2|5\n3|NULL"));
    Assert.That(Query("SELECT v FROM vals WHERE valid"), Is.EqualTo("5"));
    Assert.That(Query("WITH q AS (SELECT * FROM t WHERE id>0) SELECT v FROM q WHERE id=2"), Is.EqualTo("5"));
    Assert.That(Query("SELECT id FROM (SELECT * FROM t WHERE id>1) q WHERE v>0"), Is.EqualTo("2"));
    Assert.That(Query("SELECT id FROM (SELECT * FROM t WHERE id>1) q WHERE (SELECT v>0)"), Is.EqualTo("2"));
    Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT v FROM vals WHERE id=1"));
    Exec("CREATE TABLE docs(id INTEGER PRIMARY KEY,s TEXT,n INTEGER AS(length(s))); INSERT INTO docs VALUES(1,repeat('a',8192))");
    Assert.That(Query("SELECT s,n FROM (SELECT * FROM docs WHERE id>0) q WHERE id=1"),
        Is.EqualTo(new string('a', 8192) + "|8192"));
  }

  [Test]
  public void IndexJoinComputesVirtualOutputsOnlyForRowsPassingTheInnerFilter()
  {
    var calls = 0;
    Database.CreateFunction("observe", 1, SqlType.Integer, a => { ++calls; return a[0]; });
    Exec("""
        CREATE TABLE t(id INTEGER PRIMARY KEY,x INTEGER,raw INTEGER AS(observe(x)),
                       valid BOOLEAN AS(raw>-10),v INTEGER AS(abs(raw)));
        INSERT INTO t VALUES(1,-9223372036854775808),(2,-5),(3,NULL),(4,7);
        INSERT INTO t SELECT value,value FROM generate_series(5,256);
        CREATE TABLE a(id INTEGER PRIMARY KEY);
        INSERT INTO a VALUES(1),(2),(3),(4);
        """);
    const string sql = "SELECT a.id,b.v FROM a JOIN t b ON b.id=a.id WHERE ";
    Assert.That(Query("EXPLAIN QUERY PLAN " + sql + "b.valid"), Does.Contain("INDEX JOIN t"));
    Assert.That(Query(sql + "b.x>-10 ORDER BY a.id"), Is.EqualTo("2|5\n4|7"));
    Assert.That(calls, Is.EqualTo(2));
    calls = 0;
    Assert.That(Query(sql + "b.valid ORDER BY a.id"), Is.EqualTo("2|5\n4|7"));
    Assert.That(calls, Is.EqualTo(4));
    Assert.That(Query(sql + "b.x IS NULL"), Is.EqualTo("3|NULL"));
    Assert.That(Query(sql + "b.x>20"), Is.Empty);
    Assert.Throws<ZoneTreeSqlException>(() => Query(sql + "b.x<0"));
  }

  [Test]
  public void AggregateFilterGuardsVirtualArgumentsAndSortKeys()
  {
    Exec("""
        CREATE TABLE t(id INTEGER PRIMARY KEY,x INTEGER,v INTEGER AS(abs(x)),valid BOOLEAN AS(x>-10));
        INSERT INTO t VALUES(1,-9223372036854775808),(2,-5),(3,NULL),(4,7);
        """);
    const string sql = """
        SELECT sum(v) FILTER(WHERE valid),count(DISTINCT v) FILTER(WHERE valid),
               group_concat(id ORDER BY v DESC) FILTER(WHERE valid),sum(v) FILTER(WHERE 0)
        FROM t
        """;
    Assert.That(Query(sql), Is.EqualTo("12|2|4,2|NULL"));
    Session.QueryMemoryLimit = 65536;
    Assert.That(Query(sql), Is.EqualTo("12|2|4,2|NULL"));
    Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT sum(v) FILTER(WHERE id=1) FROM t"));
  }

  [Test]
  public void ConditionalExpressionsReadVirtualInputsOnlyForSelectedRows()
  {
    Exec("""
        CREATE TABLE t(id INTEGER PRIMARY KEY,x INTEGER,v INTEGER AS(abs(x)),w INTEGER AS(v+1));
        INSERT INTO t VALUES(1,-9223372036854775808),(2,-5),(3,NULL);
        """);
    Assert.That(Query("""
        SELECT CASE WHEN x<-10 THEN 0 ELSE v END, iif(x<-10,0,w), coalesce(x,w),
               CASE id WHEN 1 THEN 0 ELSE (SELECT w) END FROM t ORDER BY id
        """), Is.EqualTo("0|0|-9223372036854775808|0\n5|6|-5|6\nNULL|NULL|NULL|NULL"));
    Assert.That(Query("SELECT id FROM t WHERE CASE WHEN id=1 THEN 0 WHEN v>0 THEN 1 ELSE 0 END"), Is.EqualTo("2"));
    Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT CASE WHEN id=1 THEN w ELSE 0 END FROM t"));
    Assert.That(Query("""
        UPDATE t SET x=CASE WHEN id=1 THEN x ELSE v END RETURNING if(id=1,0,w)
        """), Is.EqualTo("0\n6\nNULL"));
    Assert.That(Query("INSERT INTO t VALUES(4,-9223372036854775808) RETURNING ifnull(42,v)"), Is.EqualTo("42"));
  }

  [Test]
  public void ConditionalVirtualReadsKeepOuterJoinNullsAndColumnConversions()
  {
    Exec("""
        CREATE TABLE a(id INTEGER PRIMARY KEY);
        CREATE TABLE b(id INTEGER PRIMARY KEY, x REAL, d DECIMAL(5,2) AS(coalesce(x,7)), label TEXT AS('present'));
        INSERT INTO a VALUES(1),(2),(3);
        INSERT INTO b VALUES(1,1.236),(2,NULL);
        """);
    Assert.That(Query("""
        SELECT a.id,CASE WHEN a.id>0 THEN b.d END,coalesce(b.label,'missing')
        FROM a LEFT JOIN b ON a.id=b.id ORDER BY a.id
        """), Is.EqualTo("1|1.24|present\n2|7.00|present\n3|NULL|missing"));
    Assert.That(Query("SELECT count(*),coalesce(max(label),'missing') FROM b WHERE id<0"), Is.EqualTo("0|missing"));
  }

  [Test]
  public void ConditionalReadsKeepTheLeftColumnsBinaryCollation()
  {
    Exec("""
        CREATE TABLE t(x TEXT,y TEXT COLLATE NOCASE,v TEXT AS(x));
        INSERT INTO t VALUES('aa','AA');
        """);
    Assert.That(Query("""
        SELECT v=y,CASE WHEN v=y THEN 1 ELSE 0 END,CASE v WHEN y THEN 1 ELSE 0 END,
               if(y=v,1,0),if(v COLLATE NOCASE=y,1,0),coalesce(nullif(v,y),'equal')
        FROM t
        """), Is.EqualTo("0|0|0|1|1|aa"));
  }

  [Test]
  public void GeneratedExpressionsReadGuardedDependenciesOnlyOnDemand()
  {
    var calls = 0;
    Database.CreateFunction("observe", 1, SqlType.Integer, a => { ++calls; return a[0]; });
    Exec("""
        CREATE TABLE t(x INTEGER, m INTEGER AS(observe(abs(x))), v INTEGER AS(m+m),
                       safe INTEGER AS(CASE WHEN x<-10 THEN 0 ELSE v+v END));
        INSERT INTO t VALUES(-9223372036854775808),(-4),(NULL);
        """);
    Assert.That(Query("SELECT safe FROM t ORDER BY rowid"), Is.EqualTo("0\n16\nNULL"));
    Assert.That(calls, Is.EqualTo(2));
    Assert.That(Query("SELECT if(x IS NULL,0,safe) FROM t ORDER BY rowid"), Is.EqualTo("0\n16\n0"));
    Assert.That(Query("SELECT v,safe FROM t WHERE rowid=2"), Is.EqualTo("8|16"));
    Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT m,safe FROM t"));
    Exec("CREATE INDEX ix ON t(safe); UPDATE t SET x=-7 WHERE rowid=2; REINDEX ix");
    Assert.That(Query("SELECT rowid FROM t WHERE safe=28"), Is.EqualTo("2"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("CREATE TABLE bad(x INTEGER,a INTEGER AS(iif(x,b,0)),b INTEGER AS(a+1))"));
  }

  [Test]
  public void StoredColumnsCanGuardAnInvalidVirtualInput()
  {
    Exec("""
        CREATE TABLE t(x INTEGER,v INTEGER AS(abs(x)),s INTEGER AS(iif(x<-10,0,v)) STORED);
        INSERT INTO t VALUES(-9223372036854775808),(-4),(-6),(NULL);
        UPDATE t SET x=-5 WHERE rowid=2;
        """);
    Assert.That(Query("SELECT s FROM t ORDER BY rowid"), Is.EqualTo("0\n5\n6\nNULL"));
  }

  [Test]
  public void AddingStoredColumnGuardsVirtualInputsAndKeepsExistingStoredValues()
  {
    Database.CreateFunction("adjust", 1, SqlType.Integer, a => a[0]);
    Exec("""
        CREATE TABLE t(x INTEGER,v INTEGER AS(abs(x)),s INTEGER AS(adjust(x)) STORED);
        INSERT INTO t VALUES(-9223372036854775808),(-4),(NULL);
        """);
    Database.CreateFunction("adjust", 1, SqlType.Integer, _ => SqlValue.Integer(100));
    Exec("ALTER TABLE t ADD COLUMN n INTEGER AS(CASE WHEN x<-10 THEN 0 ELSE v-s END) STORED");
    Assert.That(Query("SELECT s,n FROM t ORDER BY rowid"), Is.EqualTo("-9223372036854775808|0\n-4|8\nNULL|NULL"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("ALTER TABLE t ADD COLUMN invalid INTEGER AS(v) STORED"));
    Assert.That(Query("SELECT n FROM t ORDER BY rowid"), Is.EqualTo("0\n8\nNULL"));
  }

  [Test]
  public void CheckConstraintsEvaluateOnlySelectedVirtualInputs()
  {
    Exec("""
        CREATE TABLE t(id INTEGER PRIMARY KEY,x INTEGER,v INTEGER AS(abs(x)),d INTEGER AS(id+1),
                       CHECK(CASE WHEN x<-10 THEN 1 ELSE v<8 END), CHECK(d>1));
        INSERT INTO t VALUES(1,-9223372036854775808),(2,-5);
        UPDATE t SET x=-9223372036854775808 WHERE id=2;
        ALTER TABLE t ADD COLUMN extra INTEGER CHECK(iif(x<-10,1,v<7));
        """);
    Assert.Throws<ZoneTreeSqlException>(() => Exec("UPDATE t SET x=-8 WHERE id=1"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO t(id,x) VALUES(3,-7)"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO t(id,x) VALUES(0,-5)"));
    Exec("UPDATE t SET x=-4 WHERE id=1; DELETE FROM t WHERE id=2");
    Assert.That(Query("SELECT v,d FROM t"), Is.EqualTo("4|2"));
  }

  [Test]
  public void VirtualFiltersRunBeforeProjectionAndAssignmentValues()
  {
    var calls = 0;
    Database.CreateFunction("observe", 1, SqlType.Integer, a => { ++calls; return a[0]; });
    Exec("""
        CREATE TABLE t(id INTEGER PRIMARY KEY,x INTEGER,y INTEGER AS(observe(x)),valid BOOLEAN AS(y>-10),
                       magnitude INTEGER AS(abs(y)),w INTEGER AS(magnitude+1));
        INSERT INTO t VALUES(1,-9223372036854775808),(2,-5),(3,NULL),(4,-4);
        """);
    Assert.That(Query("SELECT w FROM t WHERE valid ORDER BY id"), Is.EqualTo("6\n5"));
    Assert.That(calls, Is.EqualTo(4));
    Assert.That(Query("SELECT id,y FROM t WHERE (SELECT valid) ORDER BY id"), Is.EqualTo("2|-5\n4|-4"));
    Assert.That(Query("UPDATE t SET x=magnitude WHERE valid RETURNING x"), Is.EqualTo("5\n4"));
    Assert.That(Query("SELECT x FROM t ORDER BY id"), Is.EqualTo("-9223372036854775808\n5\nNULL\n4"));
    Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT w FROM t WHERE NOT valid"));
  }

  [Test]
  public void PartialIndexComputesVirtualKeysOnlyForMembers()
  {
    Exec("""
        CREATE TABLE t(x INTEGER,v INTEGER AS(abs(x)) VIRTUAL);
        INSERT INTO t(x) VALUES(-9223372036854775808),(5);
        CREATE INDEX ix ON t(v) WHERE x>0;
        REINDEX ix;
        INSERT INTO t(x) VALUES(-9223372036854775808),(NULL);
        UPDATE t SET x=6 WHERE rowid=3;
        UPDATE t SET x=-9223372036854775808 WHERE rowid=2;
        DELETE FROM t WHERE rowid=1;
        """);
    Assert.That(Query("SELECT x,v FROM t WHERE x>0"), Is.EqualTo("6|6"));
    Assert.That(Query("PRAGMA integrity_check"), Is.EqualTo("ok"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("CREATE INDEX bad ON t(v) WHERE x<0"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("CREATE INDEX bad ON t(x) WHERE v>0"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("CREATE INDEX bad ON t(v)"));
  }

  [TestCase("v")]
  [TestCase("v+1")]
  [TestCase("abs(x)")]
  public void PartialUniqueKeyIsCheckedOnlyAfterMembership(string key)
  {
    Exec($"""
        CREATE TABLE t(id INTEGER PRIMARY KEY,x INTEGER,v INTEGER AS(abs(x)));
        INSERT INTO t VALUES(1,-9223372036854775808),(2,5);
        CREATE UNIQUE INDEX ix ON t({key}) WHERE x>0;
        INSERT INTO t VALUES(3,-9223372036854775808);
        UPDATE t SET x=-9223372036854775808 WHERE id=1;
        """);
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Exec("UPDATE t SET x=5 WHERE id=1")).Constraint,
        Is.EqualTo(ZoneTreeSqlConstraint.Unique));
    Exec("""
        UPDATE t SET x=-9223372036854775808 WHERE id=2;
        UPDATE t SET x=5 WHERE id=1;
        INSERT INTO t VALUES(4,5) ON CONFLICT DO NOTHING;
        INSERT OR REPLACE INTO t VALUES(3,6);
        DELETE FROM t WHERE id=2;
        REINDEX ix;
        """);
    Assert.That(Query("SELECT id,v FROM t WHERE x>0 ORDER BY id"), Is.EqualTo("1|5\n3|6"));
    Assert.That(Query("PRAGMA integrity_check"), Is.EqualTo("ok"));
  }

  [Test]
  public void PartialIndexKeyReadsStoredDependenciesAndRollsBackMemberErrors()
  {
    Exec("""
        CREATE TABLE t(id INTEGER PRIMARY KEY,x INTEGER,s TEXT,active BOOLEAN AS(x<>0),
                       n INTEGER AS(length(s)),v INTEGER AS(abs(x)+n));
        INSERT INTO t VALUES(1,1,repeat('a',8192)),(2,0,repeat('b',8193));
        CREATE UNIQUE INDEX ix ON t(v) WHERE active;
        REINDEX ix;
        """);
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() =>
        Exec("INSERT INTO t VALUES(3,2,repeat('c',8191))")).Constraint, Is.EqualTo(ZoneTreeSqlConstraint.Unique));
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() =>
        Exec("INSERT INTO t VALUES(3,7,'ok'),(4,-9223372036854775808,'bad')")).Code, Is.EqualTo(ZoneTreeSqlErrorCode.Range));
    Assert.That(Query("SELECT count(*) FROM t"), Is.EqualTo("2"));
    Exec("UPDATE t SET x=1 WHERE id=2; DELETE FROM t WHERE id=1");
    Assert.That(Query("SELECT v FROM t"), Is.EqualTo("8194"));
  }

  [Test]
  public void ConditionalIndexInputsStayLazyDuringBackfillAndMaintenance()
  {
    Exec("""
        CREATE TABLE t(id INTEGER PRIMARY KEY,x INTEGER,v INTEGER AS(abs(x)));
        INSERT INTO t VALUES(1,-9223372036854775808),(2,-5),(3,NULL);
        CREATE UNIQUE INDEX ex ON t(CASE WHEN x<-10 THEN id ELSE v END);
        CREATE UNIQUE INDEX part ON t(x) WHERE iif(x<-10,0,v>0);
        INSERT INTO t VALUES(4,-9223372036854775808);
        UPDATE t SET x=-7 WHERE id=2;
        REINDEX t;
        """);
    Assert.That(Query("SELECT id FROM t WHERE CASE WHEN x<-10 THEN id ELSE v END=7"), Is.EqualTo("2"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO t VALUES(5,7)"));
    Exec("DELETE FROM t WHERE id=1; INSERT INTO t VALUES(5,1)");
    Assert.That(Query("SELECT id FROM t WHERE CASE WHEN x<-10 THEN id ELSE v END=1"), Is.EqualTo("5"));
  }

  [Test]
  public void GuardedIndexDependenciesStillRequireReindexAfterAFunctionChanges()
  {
    Database.CreateFunction("adjust", 1, SqlType.Integer, a => a[0]);
    Exec("""
        CREATE TABLE t(id INTEGER PRIMARY KEY,x INTEGER,v INTEGER AS(adjust(abs(x))));
        INSERT INTO t VALUES(1,-9223372036854775808),(2,-5);
        CREATE INDEX ex ON t(if(x<-10,0,v));
        CREATE INDEX part ON t(x) WHERE CASE WHEN x<-10 THEN 0 ELSE v>0 END;
        """);
    Database.CreateFunction("adjust", 1, SqlType.Integer, a => SqlValue.Integer(-a[0].Int64));
    try
    {
      Assert.That(Query("SELECT id FROM t WHERE if(x<-10,0,v)=-5"), Is.EqualTo("2"));
      Assert.That(() => Exec("UPDATE t SET x=6 WHERE id=2"), Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("REINDEX"));
      Exec("REINDEX ex");
      Assert.That(() => Exec("DELETE FROM t WHERE id=1"), Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("part"));
    }
    finally
    {
      Exec("REINDEX t");
    }
    Exec("UPDATE t SET x=6 WHERE id=2");
    Assert.That(Query("SELECT id FROM t WHERE if(x<-10,0,v)=-6"), Is.EqualTo("2"));
  }

  [Test]
  public void ReturningReadsOnlyTheRowThatWasWritten()
  {
    Exec("""
        CREATE TABLE t(id INTEGER PRIMARY KEY,x INTEGER,v INTEGER AS(abs(x)));
        INSERT INTO t VALUES(1,-9223372036854775808),(2,-9223372036854775808);
        """);
    Assert.That(Query("UPDATE t SET x=-7 WHERE id=1 RETURNING v"), Is.EqualTo("7"));
    Assert.That(Query("""
        INSERT INTO t VALUES(2,-9223372036854775808) ON CONFLICT(id) DO UPDATE SET x=-8 RETURNING v
        """), Is.EqualTo("8"));
    Assert.That(Query("INSERT INTO t VALUES(1,-9223372036854775808) ON CONFLICT DO NOTHING RETURNING v"), Is.Empty);
    Assert.Throws<ZoneTreeSqlException>(() => Query("UPDATE t SET x=-9223372036854775808 RETURNING v"));
    Assert.That(Query("DELETE FROM t RETURNING v"), Is.EqualTo("7\n8"));
  }

  [Test]
  public void UpsertReadsVirtualInputsOnlyForTheSelectedBranchAndRow()
  {
    Exec("""
        CREATE TABLE t(id INTEGER PRIMARY KEY,x INTEGER,v INTEGER AS(abs(x)),w INTEGER AS(v+1));
        INSERT INTO t VALUES(1,-9223372036854775808),(2,-5);
        INSERT INTO t VALUES(1,-8) ON CONFLICT(id) DO UPDATE SET x=excluded.w WHERE excluded.v=8;
        INSERT INTO t VALUES(2,-9223372036854775808) ON CONFLICT(id) DO UPDATE SET x=t.w WHERE t.v=5;
        INSERT INTO t VALUES(3,-9223372036854775808) ON CONFLICT(id) DO UPDATE SET x=excluded.w;
        INSERT INTO t VALUES(3,-7) ON CONFLICT(id) DO UPDATE SET x=t.w WHERE excluded.v=0;
        INSERT INTO t VALUES(2,-9223372036854775808) ON CONFLICT(id) DO UPDATE SET x=excluded.w WHERE t.v=0;
        """);
    Assert.That(Query("SELECT x FROM t ORDER BY id"), Is.EqualTo("9\n6\n-9223372036854775808"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO t VALUES(3,4) ON CONFLICT DO UPDATE SET x=t.v"));
    Assert.That(Query("""
        INSERT INTO t VALUES(1,-5),(2,-3) ON CONFLICT DO UPDATE SET x=t.v+excluded.w RETURNING v
        """), Is.EqualTo("15\n10"));
  }

  [Test]
  public void TriggerInputsFollowTheEventWhenClauseAndActualOldAndNewReferences()
  {
    Exec("""
        CREATE TABLE t(id INTEGER PRIMARY KEY,x INTEGER,v INTEGER AS(abs(x)),w INTEGER AS(v+1));
        CREATE TABLE log(n INTEGER);
        CREATE TRIGGER d AFTER DELETE ON t BEGIN INSERT INTO log VALUES(old.w); END;
        INSERT INTO t VALUES(1,-9223372036854775808);
        CREATE TRIGGER i AFTER INSERT ON t WHEN new.x>0 BEGIN INSERT INTO log VALUES(new.v); END;
        INSERT INTO t VALUES(2,-9223372036854775808),(3,4);
        CREATE TRIGGER u AFTER UPDATE ON t WHEN old.x<0 AND new.v>0
          BEGIN INSERT INTO log VALUES((SELECT new.w)); END;
        UPDATE t SET x=-7 WHERE id=1;
        DELETE FROM t WHERE id=1;
        """);
    Assert.That(Query("SELECT n FROM log ORDER BY rowid"), Is.EqualTo("4\n8\n8"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("DELETE FROM t WHERE id=2"));
    Assert.That(Query("SELECT id FROM t ORDER BY id"), Is.EqualTo("2\n3"));
  }

  [Test]
  public void AssignmentOnlyReadsVirtualValuesOfSurvivingTargets()
  {
    Exec("""
        CREATE TABLE t(id INTEGER PRIMARY KEY,x INTEGER,y INTEGER,v INTEGER AS(abs(x)));
        INSERT INTO t VALUES(1,-5,0),(2,-9223372036854775808,0);
        UPDATE t SET y=v ORDER BY x DESC LIMIT 1;
        """);
    Assert.That(Query("SELECT id,y FROM t ORDER BY id"), Is.EqualTo("1|5\n2|0"));
    Assert.That(Query("UPDATE t SET y=(SELECT t.v+1) RETURNING y ORDER BY x DESC LIMIT 1"), Is.EqualTo("6"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("UPDATE t SET y=v WHERE id=2"));
    Exec("""
        CREATE TRIGGER u AFTER UPDATE ON t WHEN NEW.id=1 BEGIN DELETE FROM t WHERE id=2; END;
        UPDATE t SET x=v;
        """);
    Assert.That(Query("SELECT id,x FROM t"), Is.EqualTo("1|5"));
  }

  [Test]
  public void RefreshAfterTriggerRecomputesTheSetInputsForTheChangedRow()
  {
    Exec("""
        CREATE TABLE t(id INTEGER PRIMARY KEY,x INTEGER,y INTEGER,z INTEGER,bad INTEGER AS(abs(x)),w INTEGER AS(y+1));
        INSERT INTO t VALUES (1,-9223372036854775808,2,0),(2,-9223372036854775808,5,0);
        CREATE TRIGGER u AFTER UPDATE OF z ON t WHEN new.id=1 BEGIN UPDATE t SET y=10 WHERE id=2; END;
        UPDATE t SET z=w;
        """);
    Assert.That(Query("SELECT id,y,z FROM t ORDER BY id"), Is.EqualTo("1|2|3\n2|10|11"));
  }

  [Test]
  public void ReplacingAFunctionCannotLeaveLookupsUsingTheOldVirtualKeys()
  {
    Database.CreateFunction("adjust", 1, SqlType.Integer, a => a[0]);
    Exec("""
        CREATE TABLE t(id INTEGER PRIMARY KEY,x INTEGER,v INTEGER AS(adjust(x)),w INTEGER AS(v+1) UNIQUE);
        INSERT INTO t VALUES(1,10),(2,20);
        CREATE TABLE child(k INTEGER REFERENCES t(w));
        """);
    const string seek = "SELECT id,w FROM t WHERE w=11";
    Assert.That(Query(seek), Is.EqualTo("1|11"));
    Database.CreateFunction("ADJUST", 1, SqlType.Integer, a => SqlValue.Integer(a[0].Int64+100));
    try
    {
      Assert.That(Query("SELECT w FROM t WHERE id=1"), Is.EqualTo("111"));
      Assert.That(Query(seek), Is.Empty);
      Assert.That(Query("SELECT id,w FROM t WHERE w=111"), Is.EqualTo("1|111"));
      Assert.That(() => Exec("INSERT INTO child VALUES(11)"), Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("REINDEX"));
      Assert.That(() => Exec("UPDATE t SET x=30 WHERE id=2"), Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("REINDEX"));
    }
    finally
    {
      Exec("REINDEX t");
    }
    Exec("UPDATE t SET x=30 WHERE id=2; INSERT INTO child VALUES(111)");
    Assert.That(Query("SELECT id FROM t WHERE w=131"), Is.EqualTo("2"));
  }

  [Test]
  public void ReindexTracksEachIndexDependencyAndIgnoresUnrelatedRegistrations()
  {
    Database.CreateFunction("adjust", 1, SqlType.Integer, a => a[0]);
    Exec("""
        CREATE TABLE t(k INTEGER,x INTEGER,v INTEGER AS(adjust(x)));
        INSERT INTO t VALUES(1,2);
        CREATE INDEX ex ON t(v+1);
        CREATE INDEX inc ON t(k) INCLUDE (v);
        CREATE INDEX part ON t(k) WHERE v>0;
        CREATE INDEX plain ON t(x);
        """);
    Database.CreateFunction("unrelated", 1, SqlType.Integer, a => a[0]);
    Exec("INSERT INTO t VALUES(2,3)");
    Database.CreateFunction("adjust", 1, SqlType.Integer, a => SqlValue.Integer(-a[0].Int64));
    try
    {
      Assert.That(Query("SELECT v FROM t WHERE k=1"), Is.EqualTo("-2"));
      Assert.That(Query("SELECT k FROM t WHERE v+1=-2"), Is.EqualTo("2"));
      // Entries do not store INCLUDE columns, so inc needs no REINDEX.
      Exec("REINDEX ex");
      Assert.That(() => Exec("DELETE FROM t WHERE k=1"), Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("part"));
    }
    finally
    {
      Exec("REINDEX part");
    }
    Exec("DELETE FROM t WHERE k=1");
    Assert.That(Query("SELECT k FROM t WHERE x=3"), Is.EqualTo("2"));
  }

  [Test]
  public void UnrelatedIndexesAndWritesDoNotDemandEveryVirtualValue()
  {
    Exec("""
        CREATE TABLE t(id INTEGER PRIMARY KEY,x INTEGER, bad INTEGER AS(abs(x)), good INTEGER AS(x+1));
        INSERT INTO t(id,x) VALUES(1,-9223372036854775808),(2,5);
        """);
    Assert.That(Query("SELECT bad FROM t WHERE x=5"), Is.EqualTo("5"));
    Assert.That(Query("SELECT bad FROM t WHERE x=5 ORDER BY id"), Is.EqualTo("5"));
    Exec("""
        CREATE INDEX xp ON t(x) WHERE x>1;
        CREATE INDEX ep ON t(good+1);
        ALTER TABLE t ADD s INTEGER AS (good+1) STORED;
        INSERT INTO t(id,x) VALUES(3,-9223372036854775808) ON CONFLICT DO NOTHING;
        INSERT OR REPLACE INTO t(id,x) VALUES(1,2);
        INSERT INTO t(id,x) VALUES(3,4) ON CONFLICT(id) DO UPDATE SET x=excluded.good;
        """);
    Assert.That(Query("SELECT x,good,s FROM t ORDER BY id"), Is.EqualTo("2|3|4\n5|6|7\n5|6|7"));
  }

  [Test]
  public void ScanSeekJoinAndIndexBuildUseTheSameOutOfOrderDependencies()
  {
    Exec("""
        CREATE TABLE t(id INTEGER PRIMARY KEY, v INTEGER AS (s+x), x INTEGER,
                       s INTEGER AS (w+1) STORED, w INTEGER AS (x*2));
        INSERT INTO t(id,x) SELECT value,value FROM generate_series(1,5000);
        CREATE INDEX ix ON t(x);
        CREATE UNIQUE INDEX iv ON t(v);
        CREATE INDEX ex ON t(v+1) WHERE w>4;
        """);
    Assert.That(Query("SELECT count(*) FROM t WHERE v=id*3+1 AND w=id*2"), Is.EqualTo("5000"));
    Assert.That(Query("SELECT v FROM t WHERE x BETWEEN 17 AND 19 ORDER BY x"), Is.EqualTo("52\n55\n58"));
    Assert.That(Query("SELECT v FROM t WHERE id IN (2,4,8) ORDER BY id"), Is.EqualTo("7\n13\n25"));
    Assert.That(Query("SELECT w FROM t WHERE v=52"), Is.EqualTo("34"));
    Assert.That(Query("SELECT sum(t.v) FROM (SELECT 2 AS k UNION ALL SELECT 5) z JOIN t ON z.k=t.id"), Is.EqualTo("23"));
    Exec("REINDEX t; ANALYZE t");
    Assert.That(Query("UPDATE t SET x=6000 WHERE id=2 RETURNING v,w"), Is.EqualTo("18001|12000"));
    Assert.That(Query("SELECT id FROM t WHERE v=18001"), Is.EqualTo("2"));
    Assert.That(Query("DELETE FROM t WHERE id=3 RETURNING v"), Is.EqualTo("10"));
  }

  [Test]
  public void VirtualValuesKeepColumnSemanticsOnReadsAndWrites()
  {
    Exec("""
        CREATE TABLE t(id INTEGER PRIMARY KEY, x REAL, d DECIMAL(5,2) AS (x) VIRTUAL,
                       b INTEGER AS (NULL), a TEXT AS ('constant'), CHECK(d>0));
        INSERT INTO t(x) VALUES(1.236),(NULL);
        """);
    Assert.That(Query("SELECT d,b,a FROM t ORDER BY id"), Is.EqualTo("1.24|NULL|constant\nNULL|NULL|constant"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO t(x) VALUES(-1)"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("ALTER TABLE t ADD required INTEGER AS(b) VIRTUAL NOT NULL"));
    Assert.That(Query("INSERT INTO t(x) VALUES(2.346) RETURNING d"), Is.EqualTo("2.35"));
  }
}

public sealed class VirtualColumnStorageTests
{
  [Test]
  public void ReopenedConditionalIndexesUseTheReregisteredVirtualFunction()
  {
    var path = Path.Combine(Path.GetTempPath(), "ztsql-virtual-index-" + Guid.NewGuid().ToString("N"));
    try
    {
      using (var db = ZoneTreeSqlDatabase.Open(path))
      using (var s = db.OpenSession())
      {
        db.CreateFunction("adjust", 1, SqlType.Integer, a => a[0]);
        s.Execute("""
            CREATE TABLE t(x INTEGER,v INTEGER AS(adjust(abs(x))));
            INSERT INTO t VALUES(-9223372036854775808),(-5);
            CREATE INDEX ex ON t(if(x<-10,0,v));
            CREATE UNIQUE INDEX part ON t(x) WHERE if(x<-10,0,v>0);
            CREATE UNIQUE INDEX part_v ON t(v) WHERE x>=-10;
            """);
      }
      using (var db = ZoneTreeSqlDatabase.Open(path))
      using (var s = db.OpenSession())
      {
        db.CreateFunction("adjust", 1, SqlType.Integer, a => a[0]);
        Assert.That(s.ExecuteScalar("SELECT x FROM t WHERE if(x<-10,0,v)=5"), Is.EqualTo(-5L));
        s.Execute("INSERT INTO t VALUES(-9223372036854775808); REINDEX t");
        Assert.That(Assert.Throws<ZoneTreeSqlException>(() => s.Execute("INSERT INTO t VALUES(5)")).Constraint,
            Is.EqualTo(ZoneTreeSqlConstraint.Unique));
        Assert.Throws<ZoneTreeSqlException>(() => s.Execute("INSERT INTO t VALUES(-5)"));
        Assert.That(s.ExecuteScalar("PRAGMA integrity_check"), Is.EqualTo("ok"));
      }
    }
    finally
    {
      if (Directory.Exists(path))
        Directory.Delete(path, true);
    }
  }

  [TestCase(false)]
  [TestCase(true)]
  public void ReopenReadsExistingRowsAndUsesTheCompactLayoutForNewRows(bool legacyLayout)
  {
    var path = Path.Combine(Path.GetTempPath(), "ztsql-virtual-" + Guid.NewGuid().ToString("N"));
    try
    {
      using (var db = ZoneTreeSqlDatabase.Open(path))
      using (var s = db.OpenSession())
      {
        var kind = legacyLayout ? "STORED" : "VIRTUAL";
        s.Execute($"CREATE TABLE t(x INTEGER, v INTEGER AS(x+1) {kind}); INSERT INTO t(x) VALUES(3); CREATE INDEX iv ON t(v)");
        if (legacyLayout)
        {
          // Reproduce the old catalog format. The column says VIRTUAL even
          // though its physical slot is still present in layout 1.
          var old = db.Catalog.FindTable("t").Clone();
          old.Columns[1].GeneratedStored = false;
          old.Sql = old.Sql.Replace("STORED", "VIRTUAL");
          using var tx = new Transactions.Transaction(db.Store, false, false, recordUndo: false);
          Catalog.CatalogStore.WriteTable(tx, old);
          Assert.That(tx.TryCommit(false), Is.True);
        }
      }
      using (var db = ZoneTreeSqlDatabase.Open(path))
      using (var s = db.OpenSession())
      {
        Assert.That(db.Catalog.FindTable("t").StoredOrdinals, Is.EqualTo(new[] { 0 }));
        s.Execute("INSERT INTO t(x) VALUES(5); REINDEX iv");
        Assert.That(s.ExecuteScalar("SELECT sum(v) FROM t"), Is.EqualTo(10L));
      }
      using (var db = ZoneTreeSqlDatabase.Open(path))
      using (var s = db.OpenSession())
      {
        Assert.That(s.ExecuteScalar("SELECT sum(v) FROM t"), Is.EqualTo(10L));
        s.Execute("ALTER TABLE t RENAME COLUMN x TO n; UPDATE t SET n=n+1");
        Assert.That(s.ExecuteScalar("SELECT sum(v) FROM t"), Is.EqualTo(12L));
        Assert.That(s.ExecuteScalar("PRAGMA integrity_check"), Is.EqualTo("ok"));
      }
    }
    finally
    {
      if (Directory.Exists(path))
        Directory.Delete(path, true);
    }
  }
}
