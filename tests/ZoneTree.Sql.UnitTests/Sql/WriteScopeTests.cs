namespace ZoneTree.Sql.UnitTests.Sql;

[TestFixture("memory")]
[TestFixture("single-file")]
public sealed class WriteScopeTests(string storage) : SqlTestBase(storage)
{

  const string Setup = "CREATE TABLE t(id INTEGER PRIMARY KEY,x INTEGER); INSERT INTO t VALUES(1,1),(2,2),(3,3); " +
      "CREATE TABLE u(k INTEGER,y INTEGER); INSERT INTO u VALUES(1,10),(2,20),(3,30); ";

  [TestCase("t", "")]
  [TestCase("v", "")]
  [TestCase("src", "WITH src AS (SELECT x FROM t)")]
  public void MultiRowValuesReadsTheOriginalTargetBeforeWriting(string source, string prefix)
  {
    Exec("CREATE TABLE t(x INTEGER); INSERT INTO t VALUES(10); CREATE VIEW v AS SELECT x FROM t");
    Assert.That(Exec($"""
        {prefix} INSERT INTO t VALUES(9),((SELECT count(*) FROM {source})),
          ((SELECT sum(x) FROM {source})),(last_insert_rowid())
        """), Is.EqualTo(4));
    Assert.That(Query("SELECT x FROM t ORDER BY rowid"), Is.EqualTo("10\n9\n1\n10\n1"));
    Assert.That(Query("SELECT changes(),last_insert_rowid()"), Is.EqualTo("4|5"));
  }

  [Test]
  public void ReturningReadsEachNewRowAfterTheValuesExpressionsHaveFinished()
  {
    Exec("CREATE TABLE t(x INTEGER); INSERT INTO t VALUES(10)");
    Assert.That(Query("""
        INSERT INTO t VALUES(9),(last_insert_rowid()),(last_insert_rowid())
        RETURNING x,last_insert_rowid(),(SELECT count(*) FROM t)
        """), Is.EqualTo("9|2|2\n1|3|3\n1|4|4"));
  }

  [TestCase("BEFORE")]
  [TestCase("AFTER")]
  public void MultiRowValuesCannotObservePreviousInsertTriggerWrites(string timing)
  {
    Exec("CREATE TABLE t(x INTEGER); INSERT INTO t VALUES(10); CREATE TABLE log(n INTEGER)");
    using var insert = Session.Prepare("""
        INSERT INTO t VALUES(9),((SELECT count(*) FROM log)),(last_insert_rowid())
        """);
    Assert.That(insert.Step(), Is.False);
    insert.Reset();
    Assert.That(Query("SELECT x FROM t ORDER BY rowid"), Is.EqualTo("10\n9\n0\n3"));
    Exec($"CREATE TRIGGER ti {timing} INSERT ON t BEGIN INSERT INTO log VALUES(NEW.x); END");
    Assert.That(insert.Step(), Is.False);
    Assert.That(Query("SELECT n FROM log ORDER BY rowid"), Is.EqualTo("9\n0\n4"));
  }

  [Test]
  public void InsertTriggersBufferComputedInputsButKeepLiteralAndParameterRowsDirect()
  {
    Exec("""
        CREATE TABLE t(s TEXT);
        CREATE TRIGGER ti AFTER INSERT ON t BEGIN SELECT 1; END
        """);
    Assert.That(Query("EXPLAIN ANALYZE INSERT INTO t VALUES('a'),(CAST(last_insert_rowid() AS TEXT))"),
        Does.Contain("VALUES (2 rows)"));
    Assert.That(Query("EXPLAIN ANALYZE INSERT INTO t VALUES('b'),('c')"), Does.Not.Contain("VALUES (2 rows)"));
    Session.QueryMemoryLimit = 1024;
    Assert.That(Query("INSERT INTO t VALUES(?1),(?1) RETURNING length(s)", new string('a', 2000)),
        Is.EqualTo("2000\n2000"));
  }

  [Test]
  public void MultiRowValuesAreReadBeforeInsteadOfInsertTriggers()
  {
    Exec("""
        CREATE TABLE t(x INTEGER);
        INSERT INTO t VALUES(10);
        CREATE VIEW v AS SELECT x FROM t;
        CREATE TRIGGER vi INSTEAD OF INSERT ON v BEGIN INSERT INTO t VALUES(NEW.x); END
        """);
    Exec("INSERT INTO v VALUES(9),((SELECT count(*) FROM t)),((SELECT sum(x) FROM v))");
    Assert.That(Query("SELECT x FROM t ORDER BY rowid"), Is.EqualTo("10\n9\n1\n10"));
    Assert.That(Query("SELECT changes(),last_insert_rowid()"), Is.EqualTo("0|1"));
  }

  [Test]
  public void AnUnrelatedReadKeepsTheRowByRowValuesSemantics()
  {
    Exec("CREATE TABLE t(x INTEGER); CREATE TABLE u(n INTEGER); INSERT INTO u VALUES(10)");
    Exec("INSERT INTO t VALUES(9),((SELECT count(*) FROM u)),(last_insert_rowid())");
    Assert.That(Query("SELECT x FROM t ORDER BY rowid"), Is.EqualTo("9\n1\n2"));
  }

  [Test]
  public void BufferedValuesChargeTheSourceBeforeWritingTheFirstRow()
  {
    Exec("CREATE TABLE t(s TEXT); INSERT INTO t VALUES('start')");
    Session.QueryMemoryLimit = 1024;
    var error = Assert.Throws<ZoneTreeSqlException>(() => Exec(
        "INSERT INTO t VALUES(repeat('a',1500)),((SELECT s FROM t LIMIT 1))"));
    Assert.That(error.Code, Is.EqualTo(ZoneTreeSqlErrorCode.NoMem));
    Assert.That(Query("SELECT s FROM t"), Is.EqualTo("start"));
    Assert.That(Exec("INSERT INTO t VALUES('a'),('b')"), Is.EqualTo(2));
  }

  [Test]
  public void WithShadowsPhysicalTableInUpdateAndDelete()
  {
    Exec(Setup);
    Assert.That(Exec("WITH u AS (SELECT 2 AS k) UPDATE t SET x=99 WHERE id IN (SELECT k FROM u)"), Is.EqualTo(1));
    Assert.That(Exec("WITH u AS (SELECT 1 AS k) DELETE FROM t WHERE id IN (SELECT k FROM u)"), Is.EqualTo(1));
    Assert.That(Query("SELECT * FROM t ORDER BY id"), Is.EqualTo("2|99\n3|3"));
  }

  [Test]
  public void RecursiveSourceAndReturningUseTheWriteScope()
  {
    Exec(Setup);
    Assert.That(Query("WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<2) " +
        "UPDATE t SET x=i*7 FROM n WHERE id=i RETURNING (SELECT max(i) FROM n)"), Is.EqualTo("2\n2"));
    Assert.That(Query("SELECT x FROM t ORDER BY id"), Is.EqualTo("7\n14\n3"));
  }

  [TestCase("RIGHT JOIN r USING(k)")]
  [TestCase("FULL JOIN r USING(k)")]
  [TestCase("NATURAL RIGHT JOIN r")]
  public void MergedSourceKeyDoesNotReadTheUpdateTarget(string join)
  {
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY,x INTEGER); INSERT INTO t VALUES(1,5); " +
         "CREATE TABLE l(k INTEGER); CREATE TABLE r(k INTEGER); INSERT INTO l VALUES(2); INSERT INTO r VALUES(3)");
    Exec($"UPDATE t SET x=k FROM l {join} WHERE l.k IS NULL AND k=3");
    Assert.That(Query("SELECT * FROM t"), Is.EqualTo("1|3"));
  }

  [Test]
  public void LimitedWritesRejectLiteralSortKeysBeforeChangingRows()
  {
    Exec(Setup);
    string[] statements =
    [
      "DELETE FROM t ORDER BY 'x' DESC LIMIT 1",
      "UPDATE t SET x=0 ORDER BY 'id' COLLATE NOCASE LIMIT 1",
      "UPDATE t SET x=y FROM u WHERE id=k ORDER BY y, -1.5 LIMIT 1",
      "DELETE FROM t RETURNING id ORDER BY NULL LIMIT 1",
      "UPDATE t SET x=0 ORDER BY 1 DESC LIMIT 1",
    ];
    foreach (var sql in statements)
    {
      Assert.That(() => Query(sql), Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("ORDER BY"), sql);
      Assert.That(Query("SELECT id,x FROM t ORDER BY id"), Is.EqualTo("1|1\n2|2\n3|3"));
    }
  }

  [Test]
  public void LimitedWritesStillOrderByColumnsExpressionsAndParameters()
  {
    Exec(Setup);
    Assert.That(Exec("""UPDATE t SET x=9 ORDER BY "x" DESC LIMIT 1"""), Is.EqualTo(1));
    Assert.That(Query("SELECT id FROM t WHERE x=9"), Is.EqualTo("3"));
    Assert.That(Exec("DELETE FROM t ORDER BY ?1, abs(x-2) LIMIT 1", "x"), Is.EqualTo(1));
    Assert.That(Query("SELECT id FROM t ORDER BY id"), Is.EqualTo("1\n3"));
  }

  [Test]
  public void JoinedUpdateLimitsTargetsAfterSortingAndRemovingDuplicateMatches()
  {
    Exec(Setup + "INSERT INTO u VALUES(3,31),(2,21)");
    var sql = "UPDATE t SET x=u.y FROM u WHERE t.id=u.k RETURNING id,x ORDER BY id DESC,u.y DESC LIMIT 1 OFFSET 1";
    Assert.That(Query(sql), Is.EqualTo("2|21"));
    Assert.That(Query("SELECT * FROM t ORDER BY id"), Is.EqualTo("1|1\n2|21\n3|3"));
    Assert.That(Exec("UPDATE t SET x=0 FROM u LIMIT 0"), Is.Zero);
  }

  [Test]
  public void JoinedUpdateSkipsExpressionsOutsideSelectedTargets()
  {
    Exec(Setup + "INSERT INTO u VALUES(1,-9223372036854775808)");
    Assert.That(Exec("UPDATE t SET x=abs(y) FROM u WHERE id=k ORDER BY id,y DESC LIMIT 2"), Is.EqualTo(2));
    Assert.That(Query("SELECT x FROM t ORDER BY id"), Is.EqualTo("10\n20\n3"));
  }

  [Test]
  public void JoinedUpdateCountsCompositeKeyTargetsOnce()
  {
    Exec("CREATE TABLE a(x TEXT COLLATE NOCASE,y INTEGER,z INTEGER,PRIMARY KEY(x,y)); " +
         "INSERT INTO a VALUES('A',1,0),('a',2,0),('B',1,0); CREATE TABLE b(i INTEGER); INSERT INTO b VALUES(1),(2)");
    Assert.That(Exec("UPDATE a SET z=i FROM b ORDER BY x,y,i LIMIT 2"), Is.EqualTo(2));
    Assert.That(Query("SELECT z FROM a ORDER BY x,y"), Is.EqualTo("1\n1\n0"));
  }

  [Test]
  public void JoinedViewUpdateKeepsDistinctOccurrencesOfEqualRows()
  {
    Exec(Setup + "CREATE VIEW v AS SELECT 1 AS a FROM t; CREATE TABLE log(n INTEGER); " +
         "CREATE TRIGGER vu INSTEAD OF UPDATE ON v BEGIN INSERT INTO log VALUES(NEW.a); END; " +
         "UPDATE v SET a=u.y FROM u ORDER BY y LIMIT 2");
    Assert.That(Query("SELECT n FROM log"), Is.EqualTo("10\n10"));
  }

  [Test]
  public void DuplicateCteCannotRedirectAWriteButNestedScopeCanShadow()
  {
    Exec(Setup);
    var error = Assert.Throws<ZoneTreeSqlException>(() =>
        Exec("WITH u AS (SELECT 1 AS k), U AS (SELECT 2 AS k) DELETE FROM t WHERE id IN (SELECT k FROM u)"));
    Assert.That(error.Message, Does.Contain("duplicate WITH"));
    Assert.That(Query("SELECT count(*) FROM t"), Is.EqualTo("3"));
    Assert.That(Query("WITH u AS (SELECT 1 AS k) SELECT k,(WITH u AS (SELECT 2 AS k) SELECT k FROM u) FROM u"),
        Is.EqualTo("1|2"));
  }

  [Test]
  public void ForwardCteShadowsPhysicalTableAndUsesDeclarationScope()
  {
    Exec(Setup);
    Assert.That(Exec("WITH a AS (WITH b AS (SELECT 1 AS k) SELECT k FROM u), " +
        "u AS (SELECT k FROM b), b AS (SELECT 2 AS k) DELETE FROM t WHERE id IN (SELECT k FROM a)"), Is.EqualTo(1));
    Assert.That(Query("SELECT id FROM t ORDER BY id"), Is.EqualTo("1\n3"));
    Assert.That(Query("SELECT id,(WITH a AS (SELECT k FROM u), u AS (SELECT t.x AS k) SELECT k FROM a) FROM t ORDER BY id"),
        Is.EqualTo("1|1\n3|3"));
  }

  [TestCase("u AS (SELECT k FROM u)")]
  [TestCase("a AS (SELECT k FROM u), u AS (SELECT k FROM a)")]
  [TestCase("u(k) AS (SELECT 1 UNION ALL SELECT k+1 FROM u JOIN a USING(k)), a AS (SELECT k FROM u)")]
  public void CircularCteCannotFallThroughToPhysicalTable(string definitions)
  {
    Exec(Setup);
    var error = Assert.Throws<ZoneTreeSqlException>(() =>
        Exec($"WITH RECURSIVE {definitions} DELETE FROM t WHERE id IN (SELECT k FROM u)"));
    Assert.That(error.Message, Does.Contain("circular reference"));
    Assert.That(Query("WITH u AS (SELECT k FROM main.u) SELECT count(*) FROM u"), Is.EqualTo("3"));
    Assert.That(Query("SELECT count(*) FROM t"), Is.EqualTo("3"));
  }

  [TestCase("UPDATE t SET x=abs(x), X=7")]
  [TestCase("UPDATE t SET (x,rowid)=(abs(x),abs(x)), id=1,x=7")]
  [TestCase("UPDATE t SET (x,X)=(abs(x),7)")]
  [TestCase("UPDATE t SET x=abs(t.x), x=v FROM (SELECT 7 AS v)")]
  [TestCase("INSERT INTO t VALUES(1,7) ON CONFLICT(id) DO UPDATE SET x=abs(x),x=excluded.x")]
  public void OnlyTheLastAssignmentToEachPhysicalColumnRuns(string sql)
  {
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY,x INTEGER); INSERT INTO t VALUES(1,-9223372036854775808)");
    Assert.That(Exec(sql), Is.EqualTo(1));
    Assert.That(Query("SELECT * FROM t"), Is.EqualTo("1|7"));
  }

  [Test]
  public void RepeatedAssignmentsValidateNamesAndUseTheOriginalRow()
  {
    Exec("CREATE TABLE t(x INTEGER,y INTEGER); INSERT INTO t VALUES(1,2); CREATE TABLE log(n INTEGER); " +
         "CREATE TRIGGER tr AFTER UPDATE OF x ON t BEGIN INSERT INTO log VALUES(NEW.x); END");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("UPDATE t SET x=missing,x=2"));
    Exec("UPDATE t SET x=3, y=x, x=4, x=y+3");
    Assert.That(Query("SELECT * FROM t"), Is.EqualTo("5|1"));
    Assert.That(Query("SELECT * FROM log"), Is.EqualTo("5"));
  }

  [Test]
  public void ShadowedRowidIsSeparateFromRepeatedHiddenRowidAliases()
  {
    Exec("CREATE TABLE t(rowid INTEGER, x INTEGER); INSERT INTO t VALUES(1,2)");
    Exec("UPDATE t SET (rowid,oid)=(5,3), _rowid_=6, x=7");
    Assert.That(Query("SELECT rowid,oid,x FROM t"), Is.EqualTo("5|6|7"));
  }

  [TestCase("INSERT INTO t VALUES(4,4) RETURNING u.*")]
  [TestCase("UPDATE t SET x=5 FROM u WHERE id=k RETURNING u.*")]
  [TestCase("DELETE FROM t RETURNING typo.*")]
  public void ReturningStarCannotSilentlyReadTheWrongTable(string sql)
  {
    Exec(Setup);
    Assert.Throws<ZoneTreeSqlException>(() => Exec(sql));
    Assert.That(Query("SELECT * FROM t ORDER BY id"), Is.EqualTo("1|1\n2|2\n3|3"));
    Assert.That(Query("UPDATE t AS a SET x=7 WHERE id=2 RETURNING a.*"), Is.EqualTo("2|7"));
    Assert.That(Query("DELETE FROM t WHERE id=1 RETURNING t.*"), Is.EqualTo("1|1"));
  }

  [TestCase("DELETE FROM t ORDER BY x")]
  [TestCase("UPDATE t SET x=4 ORDER BY x")]
  [TestCase("UPDATE t SET x=i FROM (SELECT 4 AS i) ORDER BY i")]
  public void OrderedWritesRequireALimitBeforeAnyRowChanges(string sql)
  {
    Exec("CREATE TABLE t(x INTEGER); INSERT INTO t VALUES(1),(2)");
    var error = Assert.Throws<ZoneTreeSqlException>(() => Exec(sql));
    Assert.That(error.Message, Does.Contain("ORDER BY without LIMIT"));
    Assert.That(Query("SELECT x FROM t ORDER BY x"), Is.EqualTo("1\n2"));
  }

  [Test]
  public void ReturningAcceptsBothTheTargetNameAndItsAlias()
  {
    Exec(Setup);
    Assert.That(Query("INSERT INTO t AS a VALUES(4,40) RETURNING A.id,t.x,a.rowid"), Is.EqualTo("4|40|4"));
    Assert.That(Query("""
        UPDATE t AS a SET x=u.y FROM u WHERE a.id=u.k AND a.id=2
        RETURNING a.id, a.x+1, t.x, (SELECT y FROM u WHERE k=a.id), (SELECT a.y FROM u a WHERE a.k=1)
        """), Is.EqualTo("2|21|20|20|10"));
    Assert.That(Query("DELETE FROM t AS a WHERE a.id=3 RETURNING t.id,a.x,a.*"), Is.EqualTo("3|3|3|3"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("UPDATE t AS a SET x=0 FROM u WHERE a.id=u.k RETURNING u.y"));
    Assert.That(Query("SELECT x FROM t WHERE id=2"), Is.EqualTo("20"));
  }

  [Test]
  public void RenameKeepsTheReturningAliasAndRewritesTheTableQualifier()
  {
    Exec(Setup);
    Exec("""
        CREATE TRIGGER ai AFTER INSERT ON u BEGIN
          UPDATE t AS a SET x=NEW.y WHERE a.id=NEW.k RETURNING t.id,a.x;
        END;
        ALTER TABLE t RENAME TO dest;
        INSERT INTO u VALUES(2,42);
        """);
    Assert.That(Query("SELECT x FROM dest WHERE id=2"), Is.EqualTo("42"));
  }

  [Test]
  public void ReturningRefreshesOnlySubqueriesThatReadTheTarget()
  {
    Exec("CREATE TABLE t(x INTEGER)");
    Assert.That(Query("""
        INSERT INTO t VALUES(1),(2),(3)
        RETURNING (SELECT count(*) FROM t)+(SELECT last_insert_rowid()),
                  (SELECT count(*)+(SELECT last_insert_rowid()) FROM t),
                  EXISTS(SELECT 1 FROM t WHERE x>1), x IN (SELECT x FROM t),
                  x IN (SELECT last_insert_rowid())
        """), Is.EqualTo("2|2|0|1|1\n3|3|1|1|0\n4|4|1|1|0"));
  }

  [Test]
  public void ReturningRefreshesNestedTargetReadsThroughAnInLookup()
  {
    Exec("""
        CREATE TABLE t(x INTEGER);
        CREATE TABLE u(k INTEGER PRIMARY KEY);
        INSERT INTO u VALUES(1),(2),(3)
        """);
    Assert.That(Query("""
        INSERT INTO t VALUES(1),(2),(3)
        RETURNING (SELECT sum(k) FROM u WHERE k IN (SELECT x FROM t))
        """), Is.EqualTo("1\n3\n6"));
  }

  [Test]
  public void ReturningCtesReadTheTargetAfterEachWrite()
  {
    Exec("""
        CREATE TABLE t(x INTEGER);
        CREATE VIEW totals AS WITH items AS MATERIALIZED (SELECT x FROM t) SELECT sum(x) AS total FROM items;
        """);
    const string total = "(WITH q AS (SELECT sum(x) AS total FROM t) SELECT total FROM q)";
    Assert.That(Query("INSERT INTO t VALUES(1),(2),(3) RETURNING " + total), Is.EqualTo("1\n3\n6"));
    Assert.That(Query("UPDATE t SET x=x+1 RETURNING (SELECT total FROM totals)"), Is.EqualTo("7\n8\n9"));
    Assert.That(Query("DELETE FROM t RETURNING " + total), Is.EqualTo("7\n4\nNULL"));
  }

  [Test]
  public void ReturningRefreshesNestedCteReadersButKeepsIndependentResults()
  {
    Exec("CREATE TABLE t(x INTEGER)");
    Assert.That(Query("""
        INSERT INTO t VALUES(1),(2),(3) RETURNING
          (WITH items AS (SELECT x FROM t),
                totals AS (SELECT sum(x) AS total FROM items),
                first_row AS MATERIALIZED (SELECT last_insert_rowid() AS n)
           SELECT (SELECT total FROM totals) + n FROM first_row)
        """), Is.EqualTo("2\n4\n7"));
  }

  [Test]
  public void ReturningDoesNotRereadAnUnrelatedTableAfterEachTrigger()
  {
    Exec("""
        CREATE TABLE t(x INTEGER);
        CREATE TABLE log(x INTEGER);
        CREATE TRIGGER ai AFTER INSERT ON t BEGIN INSERT INTO log VALUES(NEW.x); END
        """);
    const string sql = "INSERT INTO t VALUES(1),(2) RETURNING (SELECT count(*) FROM log),(SELECT count(*) FROM t)";
    Assert.That(Query(sql), Is.EqualTo("0|1\n0|2"));
    Assert.That(Query(sql), Is.EqualTo("2|3\n2|4"));
  }

  [Test]
  public void ReturningReadsTheTargetAfterEachRowBeforeAfterTriggers()
  {
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY,x INTEGER); CREATE VIEW totals AS SELECT sum(x) AS total FROM t");
    Assert.That(Query("INSERT INTO t VALUES(1,1),(2,2),(3,3) RETURNING id,(SELECT total FROM totals)"),
        Is.EqualTo("1|1\n2|3\n3|6"));
    Assert.That(Query("UPDATE t SET x=x+1 RETURNING id,(SELECT sum(x) FROM t)"), Is.EqualTo("1|7\n2|8\n3|9"));
    Assert.That(Query("DELETE FROM t RETURNING id,(SELECT sum(x) FROM t)"), Is.EqualTo("1|7\n2|4\n3|NULL"));
    Exec("CREATE TRIGGER ai AFTER INSERT ON t BEGIN UPDATE t SET x=99 WHERE id=new.id; END");
    Assert.That(Query("INSERT INTO t VALUES (1,5) RETURNING x,(SELECT x FROM t)"), Is.EqualTo("5|5"));
    Assert.That(Query("SELECT x FROM t"), Is.EqualTo("99"));
  }
}
