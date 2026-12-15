using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.UnitTests.Sql;

public sealed class QuerySemanticsTests : SqlTestBase
{
  const string Seed = "CREATE TABLE t(id INTEGER PRIMARY KEY, k INTEGER); INSERT INTO t VALUES (1,10),(2,10),(3,20)";
  const string JoinTables = "CREATE TABLE l(k INTEGER); CREATE TABLE r(k INTEGER); INSERT INTO l VALUES (1); INSERT INTO r VALUES (2)";

  [TestCase("SELECT k FROM l RIGHT JOIN r USING(k)")]
  [TestCase("SELECT k FROM l NATURAL RIGHT JOIN r")]
  [TestCase("SELECT k FROM l FULL JOIN r USING(k) WHERE l.k IS NULL")]
  [TestCase("SELECT * FROM l FULL JOIN r USING(k) WHERE l.k IS NULL")]
  public void MergedKeySurvivesRightOnlyRows(string sql)
  {
    Exec(JoinTables);
    Assert.That(Query(sql), Is.EqualTo("2"));
  }

  [Test]
  public void QualifiedKeysStaySeparateAndChainedJoinsUseTheMergedKey()
  {
    Exec(JoinTables);
    Exec("INSERT INTO l VALUES (3); INSERT INTO r VALUES (3)");
    Assert.That(Query("SELECT k, l.*, r.*, (SELECT k) FROM l NATURAL FULL JOIN r ORDER BY k"),
        Is.EqualTo("1|1|NULL|1\n2|NULL|2|2\n3|3|3|3"));
    Assert.That(Query("SELECT k FROM l FULL JOIN r USING(k) JOIN (SELECT 2 AS k) AS t USING(k)"),
        Is.EqualTo("2"));
    Assert.That(Query("SELECT k, l.k, r.k FROM l RIGHT JOIN r USING(k) WHERE k = 2"),
        Is.EqualTo("2|NULL|2"));
  }

  [Test]
  public void GroupedSubqueryReadsKeyFromGroupedRow()
  {
    Exec(Seed);
    Assert.That(Query("SELECT k, (SELECT t.k), count(*) FROM t GROUP BY k ORDER BY k"),
        Is.EqualTo("10|10|2\n20|20|1"));
  }

  [Test]
  public void NestedReferencesUseTheirOwnQueryLevelAndEvaluationStage()
  {
    Exec(Seed);
    Assert.That(Query("""
        SELECT k, (SELECT (SELECT t.k)), sum((SELECT t.id)),
               (SELECT count(*) FROM t AS u WHERE u.k = t.k)
        FROM t WHERE (SELECT t.id) > 0 GROUP BY k
        HAVING (SELECT t.k) >= 10 ORDER BY (SELECT t.k) DESC
        """), Is.EqualTo("20|20|3|1\n10|10|3|2"));
    Assert.That(Query("SELECT count(*), (SELECT t.id) FROM t GROUP BY k, id ORDER BY id"),
        Is.EqualTo("1|1\n1|2\n1|3"));
    Assert.That(Query("SELECT count(*), (SELECT t.k) FROM t WHERE id = 2"), Is.EqualTo("1|10"));
  }

  [TestCase("'x' NOT IN (SELECT 1)")]
  [TestCase("'a' COLLATE NOCASE IN (SELECT 'A')")]
  public void GroupingPreservesMembershipSemantics(string expression)
  {
    Exec(Seed);
    Assert.That(Query($"SELECT count(*), {expression} FROM t"), Is.EqualTo("3|1"));
  }

  [TestCase("WITH a AS (SELECT t.k AS v) SELECT v FROM a")]
  [TestCase("WITH a AS (SELECT t.k AS v) SELECT (SELECT v FROM a)")]
  [TestCase("WITH a AS (SELECT t.k AS v), b AS (SELECT v FROM a) SELECT v FROM b")]
  [TestCase("SELECT sum(t.k) OVER ()")]
  public void GroupedKeyReachesInnerPlans(string subquery)
  {
    Exec(Seed);
    Assert.That(Query($"SELECT k, ({subquery}), count(*) FROM t GROUP BY k ORDER BY k"),
        Is.EqualTo("10|10|2\n20|20|1"));
  }

  [Test]
  public void CorrelatedCteIsMaterializedOncePerOuterRowAcrossNestedReaders()
  {
    var calls = 0;
    Database.CreateFunction("observe", 1, SqlType.Integer, args =>
    {
      ++calls;
      return args[0];
    });
    Exec(Seed);
    Assert.That(Query("""
        SELECT k, (WITH a AS (SELECT observe(t.k) AS v) SELECT (SELECT v FROM a) + v FROM a)
        FROM t GROUP BY k ORDER BY k
        """), Is.EqualTo("10|20\n20|40"));
    Assert.That(calls, Is.EqualTo(2));
  }

  [Test]
  public void CorrelatedCteDoesNotRetainEarlierChunksOrTheirMemoryCharge()
  {
    Session.QueryMemoryLimit = 64 * 1024;
    Assert.That(Query("""
        SELECT sum((WITH a AS (SELECT g.value AS v) SELECT v FROM a))
        FROM generate_series(1,10000) AS g
        """), Is.EqualTo("50005000"));
  }

  [TestCase("CASE WHEN x < 0 THEN 0 ELSE abs(x) END", "0")]
  [TestCase("COALESCE(1, abs(x))", "1")]
  [TestCase("CASE x WHEN -9223372036854775808 THEN 4 WHEN abs(x) THEN 5 END", "4")]
  [TestCase("CASE WHEN x < 0 THEN 6 WHEN abs(x) > 0 THEN 7 END", "6")]
  [TestCase("COALESCE(NULL, 3, abs(-9223372036854775808))", "3")]
  public void UnselectedExpressionCannotOverflow(string expression, string expected)
  {
    Exec("CREATE TABLE v(x INTEGER); INSERT INTO v VALUES (-9223372036854775808)");
    Assert.That(Query($"SELECT {expression} FROM v"), Is.EqualTo(expected));
  }

  [Test]
  public void ConditionalExpressionsEvaluateEachArgumentOnlyOnPendingRows()
  {
    var calls = new List<long>();
    Database.CreateFunction("record_value", 1, SqlType.Integer, args =>
    {
      calls.Add(args[0].Int64);
      return args[0];
    });
    Exec("""
        CREATE TABLE v(id INTEGER, x INTEGER, y INTEGER);
        INSERT INTO v VALUES (1,NULL,12),(2,21,22),(3,NULL,NULL),(4,41,42),(5,NULL,52);
        """);
    Assert.That(Query("""
        SELECT coalesce(x, y, record_value(id)), CASE record_value(id)
          WHEN 2 THEN x WHEN 3 THEN NULL WHEN 4 THEN x+1 ELSE y+1 END,
          CASE WHEN x IS NOT NULL THEN x WHEN y > 20 THEN record_value(y) END
        FROM v ORDER BY id
        """), Is.EqualTo("12|13|NULL\n21|21|21\n3|NULL|NULL\n41|42|41\n52|53|52"));
    Assert.That(calls, Is.EquivalentTo(new long[] { 1, 2, 3, 4, 5, 3, 52 }));
    Assert.That(Query("SELECT sum(CASE WHEN value%2=0 THEN value WHEN value%2=1 THEN -value END) FROM generate_series(1,10000)"),
        Is.EqualTo("5000"));
  }

  [Test]
  public void MixedChunksSkipUnsafeRowsButStillReportSelectedErrors()
  {
    Exec("CREATE TABLE v(x INTEGER); INSERT INTO v VALUES (-9223372036854775808),(-2),(0)");
    Assert.That(Query("""
        SELECT CASE WHEN x < -2 THEN 0 WHEN abs(x) > 0 THEN abs(x) ELSE 1 END,
               coalesce(CASE WHEN x < -2 THEN 1 END, abs(x))
        FROM v ORDER BY x
        """), Is.EqualTo("0|1\n2|2\n1|0"));
    Assert.That(() => Query("SELECT coalesce(NULL, abs(x)) FROM v"),
        Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("overflow"));
  }

  [Test]
  public void UnselectedConstantFunctionsAreNeverFolded()
  {
    var calls = 0;
    Database.CreateFunction("observe", 1, SqlType.Integer, args =>
    {
      ++calls;
      return args[0];
    }, deterministic: true);
    Assert.That(Query("SELECT CASE WHEN TRUE THEN 1 ELSE observe(2) END, coalesce(3,observe(4))"), Is.EqualTo("1|3"));
    Assert.That(calls, Is.Zero);
  }

  [TestCase("(NULL),(1)")]
  [TestCase("(9007199254740992),(9007199254740993)")]
  public void ZeroRangeIncludesOnlyPeers(string values)
  {
    Exec($"CREATE TABLE w(x INTEGER); INSERT INTO w VALUES {values}");
    Assert.That(Query("SELECT count(*) OVER (ORDER BY x RANGE BETWEEN 0 PRECEDING AND 0 FOLLOWING) FROM w ORDER BY x"),
        Is.EqualTo("1\n1"));
  }

  [TestCase("ROWS")]
  [TestCase("GROUPS")]
  public void FollowingClampsBeforeAdditionCanOverflow(string unit)
  {
    Exec(Seed);
    Assert.That(Query($"SELECT count(*) OVER (ORDER BY id {unit} BETWEEN CURRENT ROW AND 9223372036854775807 FOLLOWING) FROM t ORDER BY id"),
        Is.EqualTo("3\n2\n1"));
    Assert.That(Query($"SELECT count(*) OVER (ORDER BY k {unit} BETWEEN 9223372036854775807 FOLLOWING AND UNBOUNDED FOLLOWING) FROM t"),
        Is.EqualTo("0\n0\n0"));
  }

  [TestCase("ASC NULLS LAST", "1\n2\n1\n2\n2")]
  [TestCase("DESC NULLS FIRST", "2\n1\n1\n2\n2")]
  public void RangeOffsetsRespectOrderAndNullPlacement(string order, string expected)
  {
    Exec("""
        CREATE TABLE w(x INTEGER);
        INSERT INTO w VALUES (NULL),(9223372036854775807),(9223372036854775804),(NULL),(9223372036854775803);
        """);
    Assert.That(Query($"SELECT count(*) OVER (ORDER BY x {order} RANGE BETWEEN 1 PRECEDING AND CURRENT ROW) FROM w ORDER BY x ASC NULLS LAST"),
        Is.EqualTo(expected));
    Assert.That(Query($"SELECT count(*) OVER (ORDER BY x {order} RANGE BETWEEN 1 PRECEDING AND 1 FOLLOWING) FROM w ORDER BY x ASC NULLS LAST"),
        Is.EqualTo("2\n2\n1\n2\n2"));
  }

  [TestCase("REAL", "(1.0),(1.5),(2.25)")]
  [TestCase("DECIMAL", "(-9007199254740993.25),(-9007199254740992.75),(-9007199254740992.0)")]
  public void RangeOffsetsKeepFractionalKeys(string type, string values)
  {
    Exec($"CREATE TABLE w(x {type}); INSERT INTO w VALUES {values}");
    Assert.That(Query("SELECT count(*) OVER (ORDER BY x RANGE BETWEEN 1 PRECEDING AND 1 FOLLOWING) FROM w ORDER BY x"),
        Is.EqualTo("2\n3\n2"));
  }

  [Test]
  public void OffsetRangeRequiresOneSortKeyEvenWithoutRows()
  {
    Exec("CREATE TABLE w(x INTEGER)");
    Assert.That(() => Query("SELECT count(*) OVER (RANGE 1 PRECEDING) FROM w"),
        Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("ORDER BY"));
  }

  [TestCase("SELECT count(DISTINCT k) OVER () FROM t", "DISTINCT")]
  [TestCase("SELECT abs(-4) FILTER (WHERE 0)", "FILTER")]
  [TestCase("SELECT row_number() FILTER (WHERE 0) OVER () FROM t", "FILTER")]
  [TestCase("SELECT LAG(id) FILTER (WHERE 1) OVER (ORDER BY id) FROM t", "FILTER")]
  public void RejectUnsupportedFunctionModifiers(string sql, string modifier)
  {
    Exec(Seed);
    Assert.That(() => Query(sql), Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains(modifier).IgnoreCase);
  }

  [Test]
  public void AggregateWindowsStillSupportFilter()
  {
    Exec(Seed);
    Assert.That(Query("SELECT count(*) FILTER (WHERE k = 10) OVER () FROM t"), Is.EqualTo("2\n2\n2"));
  }
}
