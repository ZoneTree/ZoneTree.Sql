using ZoneTree.Sql.Parsing;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.UnitTests.Sql;

public sealed class QuerySemanticsTests : SqlTestBase
{
  const string Seed = "CREATE TABLE t(id INTEGER PRIMARY KEY, k INTEGER); INSERT INTO t VALUES (1,10),(2,10),(3,20)";
  const string JoinTables = "CREATE TABLE l(k INTEGER); CREATE TABLE r(k INTEGER); INSERT INTO l VALUES (1); INSERT INTO r VALUES (2)";

  [TestCase("group_concat")]
  [TestCase("string_agg")]
  public void ConcatenationChargesOnlySeparatorsItAppends(string function)
  {
    Session.QueryMemoryLimit = 1024;
    var error = Assert.Throws<ZoneTreeSqlException>(() =>
        Query($"SELECT length({function}('x',repeat('s',600))) FROM generate_series(1,3)"));
    Assert.That(error.Code, Is.EqualTo(ZoneTreeSqlErrorCode.NoMem));
    Assert.That(Query($"""
        SELECT length({function}('x',CASE WHEN value=1 THEN repeat('s',2000) ELSE '' END))
        FROM generate_series(1,800)
        """), Is.EqualTo("800"));
    Assert.That(Query($"SELECT length({function}('x',NULL)) FROM generate_series(1,800)"), Is.EqualTo("800"));
  }

  [TestCase("value%3", "2", "1")]
  [TestCase("NULL", "2", "NULL")]
  [TestCase("CASE WHEN value=4096 THEN NULL ELSE 1 END", "2", "NULL")]
  [TestCase("CASE WHEN value%2=0 THEN x'00' ELSE x'0000' END", "x'0000'", "1")]
  [TestCase("value", "'word'", "0")]
  [TestCase("CASE WHEN value=5000 THEN NULL ELSE value END", "'word'", "NULL")]
  public void InSubqueriesChargeOnlyRetainedKeysAcrossBatches(string projection, string probe, string expected)
  {
    Session.QueryMemoryLimit = 1024;
    Assert.That(Query($"SELECT {probe} IN (SELECT {projection} FROM generate_series(1,5000))"), Is.EqualTo(expected));
  }

  [Test]
  public void CorrelatedInSubqueriesReleaseThePreviousProbesKeys()
  {
    Session.QueryMemoryLimit = 800;
    Assert.That(Query("""
        SELECT g.value IN (SELECT value FROM generate_series(g.value,10)),
               g.value NOT IN (SELECT value FROM generate_series(g.value+1,10))
        FROM generate_series(1,3) AS g
        """), Is.EqualTo("1|1\n1|1\n1|1"));
  }

  [Test]
  public void CorrelatedInCanCompareOneProbeAgainstAnEntireStream()
  {
    Session.QueryMemoryLimit = 1024;
    Assert.That(Query("""
        SELECT g.value IN (SELECT value FROM generate_series(1,g.value)),
               g.value NOT IN (SELECT value FROM generate_series(1,g.value-1)),
               g.value NOT IN (SELECT value FROM generate_series(1,g.value-1) UNION ALL SELECT NULL)
        FROM generate_series(4999,5001) AS g
        """), Is.EqualTo("1|1|NULL\n1|1|NULL\n1|1|NULL"));
  }

  [Test]
  public void CorrelatedMembershipDistinguishesEmptyMissingNullAndMatchingRows()
  {
    Exec("CREATE TABLE probe(n INTEGER, s TEXT); INSERT INTO probe VALUES(0,NULL),(1,NULL),(2,'X'),(3,'X'),(4,'z')");
    Assert.That(Query("""
        SELECT s COLLATE NOCASE IN (SELECT CASE WHEN value=1 THEN NULL ELSE 'x' END FROM generate_series(1,p.n)),
               s NOT IN (SELECT 'x' FROM generate_series(1,p.n)),
               'bad' IN (SELECT CASE WHEN value=2 THEN NULL ELSE value END FROM generate_series(1,p.n))
        FROM probe p ORDER BY n
        """), Is.EqualTo("0|1|0\nNULL|NULL|0\n1|1|NULL\n1|1|NULL\nNULL|1|NULL"));
  }

  [Test]
  public void InSubqueriesStillChargeDistinctKeysAndTheirBytes()
  {
    Session.QueryMemoryLimit = 1024;
    foreach (var sql in new[]
    {
      "SELECT 1 IN (SELECT value FROM generate_series(1,5000))",
      "SELECT x'00' IN (SELECT zeroblob(2048))",
    })
      Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Query(sql)).Code, Is.EqualTo(ZoneTreeSqlErrorCode.NoMem));
  }

  [TestCase("DECIMAL", "1.00", "1")]
  [TestCase("REAL", "-0.0", "0.0")]
  public void SecondaryIndexPreservesNumericTextInFiltersAndProjections(string type, string first, string second)
  {
    Exec($"""
        CREATE TABLE t(k {type}, v {type} AS (k) VIRTUAL);
        INSERT INTO t VALUES('{first}'),('{second}'),(NULL);
        """);
    foreach (var column in new[] { "k", "v" })
    {
      var query = $"SELECT rowid,CAST({column} AS TEXT) FROM t WHERE {column}={second} AND CAST({column} AS TEXT)='{first}'";
      Assert.That(Query(query), Is.EqualTo($"1|{first}"));
      Exec($"CREATE INDEX ix_{column} ON t({column} DESC)");
      Assert.That(Query("EXPLAIN QUERY PLAN " + query), Does.Contain("INDEX ix_" + column));
      Assert.That(Query(query), Is.EqualTo($"1|{first}"));
      Assert.That(Query($"SELECT CAST({column} AS TEXT) FROM t WHERE {column}={second} ORDER BY rowid"),
          Is.EqualTo($"{first}\n{second}"));
    }
  }

  [TestCase("k")]
  [TestCase("v")]
  public void DecimalIndexPreservesTheSignOfStoredAndVirtualZero(string column)
  {
    Exec("""
        CREATE TABLE t(k DECIMAL(8,2), v DECIMAL(8,2) AS (k) VIRTUAL);
        INSERT INTO t VALUES('-0.00'),('0.00'),(NULL);
        """);
    var sql = $"SELECT rowid FROM t WHERE {column}=0 AND CAST(CAST({column} AS REAL) AS TEXT)='-0.0'";
    Assert.That(Query(sql), Is.EqualTo("1"));
    Exec($"CREATE INDEX ix ON t({column})");
    Assert.That(Query("EXPLAIN QUERY PLAN " + sql), Does.Contain("INDEX ix"));
    Assert.That(Query(sql), Is.EqualTo("1"));
  }

  [TestCase("REAL")]
  [TestCase("DECIMAL(8,2)")]
  public void CoveringIndexJoinPreservesTheSignOfZero(string type)
  {
    Exec($"""
        CREATE TABLE s(k {type});
        INSERT INTO s VALUES('-0.00'),('0.00');
        INSERT INTO s SELECT value FROM generate_series(1,1000);
        CREATE INDEX sk ON s(k);
        CREATE TABLE j(k {type});
        INSERT INTO j VALUES(0),(5);
        ANALYZE;
        """);
    const string sql = "SELECT CAST(CAST(s.k AS REAL) AS TEXT) FROM j JOIN s ON j.k=s.k ORDER BY s.rowid";
    Assert.That(Query("EXPLAIN QUERY PLAN " + sql), Does.Contain("INDEX JOIN s USING COVERING INDEX sk"));
    Assert.That(Query(sql), Is.EqualTo("-0.0\n0.0\n5.0"));
  }

  [TestCase("UNION ALL")]
  [TestCase("UNION")]
  [TestCase("INTERSECT")]
  [TestCase("EXCEPT")]
  public void SetOperatorsRequireCompatibleColumnsRegardlessOfOrder(string op)
  {
    Exec("CREATE TABLE a(i INTEGER, r REAL); CREATE TABLE b(t TEXT, data BLOB); " +
         "INSERT INTO a VALUES(1,0.0); INSERT INTO b VALUES('1',x'414243')");
    foreach (var (left, right) in new[] { ("i FROM a", "t FROM b"), ("r FROM a", "data FROM b") })
    {
      Incompatible($"SELECT {left} {op} SELECT {right}");
      Incompatible($"SELECT {right} {op} SELECT {left}");
    }
    Assert.That(Query("SELECT CAST(i AS TEXT) FROM a UNION SELECT t FROM b"), Is.EqualTo("1"));
  }

  [Test]
  public void ACompoundInsertCannotSilentlyStoreABlobAsZero()
  {
    Exec("CREATE TABLE dest(v REAL); INSERT INTO dest VALUES(4.5)");
    Incompatible("INSERT INTO dest SELECT 0.0 UNION ALL SELECT x'414243'");
    Assert.That(Query("SELECT v FROM dest"), Is.EqualTo("4.5"));
    Assert.That(Query("SELECT x,typeof(x) FROM (SELECT NULL x UNION ALL SELECT 1 UNION ALL SELECT 2.5)"),
        Is.EqualTo("NULL|null\n1|real\n2.5|real"));
  }

  [TestCase("VALUES (1),(x'31')")]
  [TestCase("SELECT CASE WHEN 1 THEN 0.0 ELSE x'41' END")]
  [TestCase("SELECT COALESCE(NULL, 0.0, x'41')")]
  [TestCase("SELECT IFNULL(1,x'41')")]
  [TestCase("SELECT IIF(TRUE, 0.0, x'41')")]
  [TestCase("SELECT NULLIF(0.0,x'41')")]
  [TestCase("SELECT min(0.0,x'41')")]
  [TestCase("SELECT lag(0.0,1,x'41') OVER ()")]
  [TestCase("WITH RECURSIVE c(x) AS (SELECT x'01' UNION ALL SELECT 5 FROM c LIMIT 2) SELECT x FROM c")]
  public void IncompatibleResultsRequireAnExplicitCast(string sql) => Incompatible(sql);

  void Incompatible(string sql)
  {
    var error = Assert.Throws<ZoneTreeSqlException>(() => Query(sql), sql);
    Assert.That(error.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Mismatch), sql);
    Assert.That(error.Message, Does.Contain("CAST"));
  }

  const string Readings = """
      CREATE TABLE readings(id INTEGER PRIMARY KEY, raw TEXT);
      INSERT INTO readings VALUES(1,'-9223372036854775808'),(2,'2');
      """;

  [TestCase("")]
  [TestCase("ORDER BY id")]
  public void OffsetSkipsTheExpressionsOfDiscardedRows(string order)
  {
    Exec(Readings);
    Assert.That(Query($"SELECT abs(CAST(raw AS INTEGER)) FROM readings {order} LIMIT 1 OFFSET 1"), Is.EqualTo("2"));
  }

  [Test]
  public void ValuesStopsAtTheRequestedRowsInScalarAndLimitedQueries()
  {
    Assert.That(Query("SELECT (VALUES (7),(abs(-9223372036854775808)))"), Is.EqualTo("7"));
    Assert.That(Query("SELECT * FROM (VALUES (1),(abs(-9223372036854775808))) LIMIT 1"), Is.EqualTo("1"));
    Assert.That(Query("SELECT * FROM (VALUES (abs(-9223372036854775808)),(4)) LIMIT 1 OFFSET 1"), Is.EqualTo("4"));
    Assert.That(Query("VALUES (abs(-9223372036854775808)),(4),(abs(-9223372036854775808)) LIMIT 1 OFFSET 1"),
        Is.EqualTo("4"));
    Assert.That(Query("SELECT * FROM (VALUES (1),(2),(3)) WHERE column1>1 LIMIT 1"), Is.EqualTo("2"));
  }

  [Test]
  public void ValuesResumesAcrossBatchesAndResetsAtADifferentOffset()
  {
    var rows = string.Join(',', Enumerable.Range(1, 4100).Select(i => i == 2049 ? "(NULL)" : $"({i})"));
    using var q = Session.Prepare($"VALUES {rows} LIMIT ?1 OFFSET ?2");
    foreach (var (take, skip) in new[] { (3, 2047), (0, 1000), (-1, 1), (2, 4099), (3, 0) })
    {
      q.Bind(1, take);
      q.Bind(2, skip);
      var end = take < 0 ? 4100 : Math.Min(4100, skip + take);
      for (var i = skip + 1; i <= end; ++i)
      {
        Assert.That(q.Step(), Is.True);
        if (i == 2049)
          Assert.That(q.GetValue(0).IsNull, Is.True);
        else
          Assert.That(q.GetInt64(0), Is.EqualTo(i));
      }
      Assert.That(q.Step(), Is.False);
      q.Reset();
    }
  }

  [Test]
  public void ScalarSubqueriesEvaluateOnlyTheFirstResultExpression()
  {
    Assert.That(Query("""
        SELECT (SELECT CASE WHEN value>5 THEN abs(-9223372036854775808) ELSE value END
                FROM generate_series(1,100) WHERE value>=5)
        """), Is.EqualTo("5"));
    Assert.That(Query("""
        SELECT (SELECT CASE WHEN value>5 THEN abs(-9223372036854775808) ELSE value END
                FROM generate_series(1,100) LIMIT 12 OFFSET 4)
        """), Is.EqualTo("5"));
    Assert.That(Query("SELECT (SELECT value FROM generate_series(1,5) ORDER BY value DESC)"), Is.EqualTo("5"));
    Assert.That(Query("SELECT (SELECT 1 LIMIT 0)"), Is.EqualTo("NULL"));
  }

  [Test]
  public void CorrelatedScalarSubqueriesStopAtTheFirstMatchForEachOuterRow()
  {
    var calls = 0;
    Database.CreateFunction("observe", 1, SqlType.Integer, args =>
    {
      ++calls;
      return args[0];
    });
    Assert.That(Query("""
        SELECT (SELECT observe(g.value) FROM generate_series(1,5) g WHERE g.value>=s.value)
        FROM generate_series(1,6) s
        """), Is.EqualTo("1\n2\n3\n4\n5\nNULL"));
    Assert.That(calls, Is.EqualTo(5));
  }

  [Test]
  public void LimitZeroDoesNotOpenBlockingInputsOrReadTheOffset()
  {
    Exec(Seed);
    Assert.That(Query("SELECT id FROM t LIMIT 0 OFFSET NULL"), Is.Empty);
    Assert.That(Query("SELECT sum(abs(-9223372036854775808)) FROM t LIMIT 0"), Is.Empty);
    Assert.That(Query("SELECT count(*) OVER (ORDER BY id ROWS -1 PRECEDING) FROM t LIMIT 0"), Is.Empty);
    Assert.That(Query("SELECT id FROM t UNION ALL SELECT id FROM t LIMIT 0 OFFSET abs(-9223372036854775808)"), Is.Empty);
    Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT id FROM t LIMIT 1 OFFSET NULL"));
    Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT id FROM t LIMIT NULL"));
  }

  [Test]
  public void SortedLimitZeroSkipsInputKeysAndOffset()
  {
    Assert.That(Query("""
        SELECT value FROM generate_series(1,5)
        ORDER BY abs(-9223372036854775808) LIMIT 0
        """), Is.Empty);
    Assert.That(Query("""
        SELECT value FROM generate_series(1,5) ORDER BY value DESC LIMIT 0 OFFSET NULL
        """), Is.Empty);
    Assert.That(Query("""
        SELECT sum(abs(-9223372036854775808)) AS n FROM generate_series(1,5) ORDER BY n LIMIT 0
        """), Is.Empty);
  }

  [Test]
  public void RecursiveLimitZeroDoesNotReadTheOffset()
  {
    Assert.That(Query("""
        WITH RECURSIVE c(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM c LIMIT 0 OFFSET NULL)
        SELECT count(*) FROM c
        """), Is.EqualTo("0"));
  }

  [Test]
  public void LimitEvaluatesOnlyTheRequestedProjectionAfterFiltering()
  {
    Assert.That(Query("""
        SELECT CASE WHEN value>5 THEN abs(-9223372036854775808) ELSE value END
        FROM generate_series(1,100) WHERE value>3 LIMIT 2
        """), Is.EqualTo("4\n5"));
  }

  [Test]
  public void LimitAndOffsetCallUserFunctionsOnlyForReturnedRows()
  {
    var calls = 0;
    Database.CreateFunction("observe", 1, SqlType.Integer, args =>
    {
      ++calls;
      return args[0];
    });
    Assert.That(Query("""
        SELECT observe(value) FROM generate_series(1,5000) WHERE value%2=0 LIMIT 2 OFFSET 1024
        """), Is.EqualTo("2050\n2052"));
    Assert.That(calls, Is.EqualTo(2));
    Assert.That(Query("SELECT DISTINCT observe(value%2) FROM generate_series(1,5) ORDER BY 1 LIMIT 1 OFFSET 1"), Is.EqualTo("1"));
    Assert.That(calls, Is.EqualTo(7));
  }

  [TestCase("SELECT count(*) FROM (SELECT abs(CAST(raw AS INTEGER)) AS v FROM readings)", "2")]
  [TestCase("SELECT count(*) FROM (SELECT * FROM (SELECT abs(CAST(raw AS INTEGER)) AS v FROM readings) q) r", "2")]
  [TestCase("SELECT id FROM (SELECT * FROM (SELECT id,abs(CAST(raw AS INTEGER)) AS v FROM readings) q) r ORDER BY id", "1\n2")]
  [TestCase("SELECT id FROM (SELECT id,abs(CAST(raw AS INTEGER)) AS v FROM readings) ORDER BY id", "1\n2")]
  [TestCase("SELECT id FROM (SELECT id,abs(CAST(raw AS INTEGER)) AS v FROM readings ORDER BY id LIMIT 1)", "1")]
  [TestCase("SELECT id FROM (SELECT id,abs(CAST(raw AS INTEGER)) AS v FROM readings ORDER BY raw DESC LIMIT 1)", "2")]
  [TestCase("WITH q AS (SELECT id,abs(CAST(raw AS INTEGER)) AS v FROM readings) SELECT sum(id) FROM q", "3")]
  public void UnusedScalarOutputsCannotFailTheOuterQuery(string sql, string expected)
  {
    Exec(Readings);
    Assert.That(Query(sql), Is.EqualTo(expected));
  }

  [TestCase("SELECT count(v) FROM (SELECT abs(CAST(raw AS INTEGER)) AS v FROM readings)")]
  [TestCase("SELECT count(*) FROM (SELECT DISTINCT abs(CAST(raw AS INTEGER)) AS v FROM readings)")]
  [TestCase("SELECT count(*) FROM (SELECT abs(CAST(raw AS INTEGER)) AS v FROM readings) WHERE v>1")]
  [TestCase("SELECT id FROM (SELECT id,abs(CAST(raw AS INTEGER)) AS v FROM readings ORDER BY v LIMIT 1)")]
  [TestCase("SELECT (SELECT q.v) FROM (SELECT abs(CAST(raw AS INTEGER)) AS v FROM readings) q")]
  public void RequiredOutputsStillReportTheirErrors(string sql)
  {
    Exec(Readings);
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Query(sql)).Code, Is.EqualTo(ZoneTreeSqlErrorCode.Range));
  }

  [Test]
  public void UnionAllForwardsOnlyNeededColumnsButSetComparisonsKeepTheWholeRow()
  {
    Exec(Readings);
    Exec("ALTER TABLE readings ADD COLUMN v INTEGER AS(abs(CAST(raw AS INTEGER)))");
    const string left = "SELECT id,abs(CAST(raw AS INTEGER)) AS magnitude FROM readings";
    const string right = "SELECT id,v FROM readings";
    Assert.That(Query($"SELECT sum(id) FROM (SELECT * FROM ({left} UNION ALL {right}) q) r"), Is.EqualTo("6"));
    Assert.That(Query($"SELECT sum(id) FROM (SELECT id,0.0 FROM readings UNION ALL {right})"), Is.EqualTo("6"));
    Assert.Throws<ZoneTreeSqlException>(() => Query($"SELECT count(magnitude) FROM ({left} UNION ALL {right})"));
    foreach (var op in new[] { "UNION", "INTERSECT", "EXCEPT" })
      Assert.Throws<ZoneTreeSqlException>(() => Query($"SELECT sum(id) FROM ({left} {op} {right})"), op);
    Assert.That(Query("SELECT count(*) FROM (SELECT id,1 FROM readings UNION SELECT id,2 FROM readings)"), Is.EqualTo("4"));
  }

  [Test]
  public void SharedCteComputesTheUnionOfReaderInputsOnlyOnce()
  {
    var calls = 0;
    Database.CreateFunction("observe", 1, SqlType.Integer, a => { ++calls; return a[0]; }, deterministic: false);
    Exec(Readings);
    Exec("ALTER TABLE readings ADD COLUMN v INTEGER AS(abs(CAST(raw AS INTEGER)))");
    Assert.That(Query("""
        WITH q AS (SELECT id,observe(id+1) AS b,v,abs(CAST(raw AS INTEGER)) AS unused FROM readings),
             first AS (SELECT max(id) AS x FROM q), second AS (SELECT sum(b) AS y FROM q)
        SELECT x,y FROM first,second
        """), Is.EqualTo("2|5"));
    Assert.That(calls, Is.EqualTo(2));
    Assert.That(Query("""
        WITH q AS (SELECT * FROM readings)
        SELECT a.id,b.raw FROM q a JOIN q b ON a.id=b.id ORDER BY a.id
        """), Is.EqualTo("1|-9223372036854775808\n2|2"));
    Assert.Throws<ZoneTreeSqlException>(() => Query("""
        WITH q AS (SELECT * FROM readings) SELECT (SELECT max(id) FROM q),(SELECT max(v) FROM q)
        """));
  }

  [Test]
  public void UnusedCteChainsDoNotForceUnusedColumnsInReachableReaders()
  {
    Exec(Readings);
    const string source = """
        WITH unused AS (SELECT * FROM nested),
             nested AS (WITH alias AS (SELECT v FROM q) SELECT v FROM alias),
             q AS (SELECT id,abs(CAST(raw AS INTEGER)) AS v FROM readings)

        """;
    Assert.That(Query(source + "SELECT sum(id) FROM q"), Is.EqualTo("3"));
    Assert.That(Query(source + "SELECT (SELECT sum(id) FROM q),(SELECT max(id) FROM q)"), Is.EqualTo("3|2"));
    Assert.Throws<ZoneTreeSqlException>(() => Query(source + "SELECT (SELECT sum(id) FROM q),v FROM unused"));
  }

  [Test]
  public void WindowLimitAndAssignmentSubqueriesContributeTheirCteInputs()
  {
    Exec(Readings);
    Exec("ALTER TABLE readings ADD COLUMN v INTEGER AS(abs(CAST(raw AS INTEGER)))");
    const string source = "WITH q AS (SELECT id,id+5 AS n,id+2 AS k,v FROM readings) ";
    Assert.That(Query(source + """
        SELECT id,lead(id,1,(SELECT max(n) FROM q)) OVER(ORDER BY id)
        FROM q ORDER BY id LIMIT (SELECT max(k) FROM q)
        """), Is.EqualTo("1|2\n2|7"));
    Assert.That(Query(source + """
        UPDATE readings SET raw=CAST((SELECT max(n) FROM q) AS TEXT)
        WHERE id IN (SELECT id FROM q) RETURNING raw,(SELECT max(k) FROM q)
        """), Is.EqualTo("7|4\n7|4"));
  }

  [Test]
  public void ProjectionKeepsSharedCteReadersAndApplicationFunctions()
  {
    Exec(Seed);
    Assert.That(Query("""
        WITH q AS (SELECT id+1 AS a,k+1 AS b FROM t)
        SELECT (SELECT sum(a) FROM q), (SELECT sum(b) FROM q)
        """), Is.EqualTo("9|43"));
    var calls = 0;
    Database.CreateFunction("observe", 1, SqlType.Integer, args => { ++calls; return args[0]; }, deterministic: false);
    Assert.That(Query("SELECT count(*) FROM (SELECT observe(id)+1 FROM t)"), Is.EqualTo("3"));
    Assert.That(calls, Is.EqualTo(3));
  }

  [TestCase("COALESCE(a.id,-1)")]
  [TestCase("CASE WHEN a.id IS NULL THEN -1 ELSE a.id END")]
  public void ProjectedFallbackCannotOverwriteAnOuterJoinColumn(string fallback)
  {
    Exec("""
        CREATE TABLE src(id INT PRIMARY KEY, f INT);
        INSERT INTO src VALUES (1,1),(2,2),(3,NULL),(4,NULL);
        CREATE TABLE dst(original INT NOT NULL, fallback INT);
        """);
    const string from = "FROM src a RIGHT JOIN src b ON a.id=b.f";
    Assert.That(Query($"SELECT a.id,{fallback},a.id IS NULL {from} ORDER BY b.id"),
        Is.EqualTo("1|1|0\n2|2|0\nNULL|-1|1\nNULL|-1|1"));
    var error = Assert.Throws<ZoneTreeSqlException>(() =>
        Exec($"INSERT INTO dst SELECT a.id,{fallback} {from}"));
    Assert.That(error.Constraint, Is.EqualTo(ZoneTreeSqlConstraint.NotNull));
    Assert.That(Query("SELECT count(*) FROM dst"), Is.EqualTo("0"));
  }

  [Test]
  public void ConstantFallbackAfterAFullScanBatchKeepsTheOriginalNulls()
  {
    const int size = Execution.DataChunk.DefaultCapacity;
    Exec($"""
        CREATE TABLE src(id INT PRIMARY KEY, v INT);
        WITH RECURSIVE seq(id) AS (SELECT 1 UNION ALL SELECT id+1 FROM seq WHERE id < {size + 2})
        INSERT INTO src SELECT id,CASE WHEN id <= {size} THEN id END FROM seq;
        CREATE TABLE dst(original INT, fallback INT);
        INSERT INTO dst SELECT v, COALESCE(v,-1) FROM src;
        """);
    Assert.That(Query("SELECT count(*), count(original) FROM dst WHERE fallback=-1"), Is.EqualTo("2|0"));
  }

  [TestCase("ASC")]
  [TestCase("DESC")]
  public void IndexDirectionCannotChangeNullOrderingOrDeleteTarget(string direction)
  {
    Exec("CREATE TABLE a(id INTEGER PRIMARY KEY, x INTEGER); INSERT INTO a VALUES (1,NULL),(2,40),(3,10)");
    Exec($"CREATE INDEX ix ON a(x {direction})");
    const string first = "SELECT id FROM a ORDER BY x ASC NULLS LAST LIMIT 1";
    Assert.That(Query(first), Is.EqualTo("3"));
    Assert.That(Query("SELECT id FROM a ORDER BY x DESC NULLS FIRST LIMIT 1"), Is.EqualTo("1"));
    Assert.That(Query("SELECT id FROM a ORDER BY x ASC NULLS FIRST"), Is.EqualTo("1\n3\n2"));
    Assert.That(Query("SELECT id FROM a ORDER BY x DESC NULLS LAST"), Is.EqualTo("2\n3\n1"));
    Exec($"DELETE FROM a WHERE id=({first})");
    Assert.That(Query("SELECT id FROM a ORDER BY id"), Is.EqualTo("1\n2"));
  }

  [Test]
  public void SortBoundsAndPositionalReferencesKeepTheirFullWidth()
  {
    Exec(Seed);
    Assert.That(Query("SELECT id FROM t ORDER BY -id LIMIT 9223372036854775806 OFFSET 2"), Is.EqualTo("1"));
    Assert.That(Query("SELECT id FROM t ORDER BY -id LIMIT 3 OFFSET 9223372036854775807"), Is.Empty);
    // A grouped constant, not position 1: one group, whose id comes from the row max() picks.
    Assert.That(Query("SELECT count(*) FROM (SELECT id, max(id) FROM t GROUP BY 4294967297)"), Is.EqualTo("1"));
    // Not position 1: a position out of range, as PostgreSQL and SQL Server report it.
    Assert.That(() => Query("SELECT id FROM t ORDER BY 4294967297 DESC,id"),
        Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("out of range"));
    Assert.That(() => Query("SELECT id FROM t UNION ALL SELECT id FROM t ORDER BY 4294967297"),
        Throws.TypeOf<ZoneTreeSqlException>());
  }

  [TestCase("count(id,k)")]
  [TestCase("count(DISTINCT id,k)")]
  [TestCase("count(id,k) OVER ()")]
  public void CountRejectsExtraArguments(string expression)
  {
    Exec(Seed);
    Assert.That(() => Query($"SELECT {expression} FROM t"), Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("count"));
    Assert.That(Query("SELECT count(),count(*),count(k) FROM t"), Is.EqualTo("3|3|3"));
  }

  [TestCase("w FROM t WINDOW w AS (), W AS ()", "duplicate")]
  [TestCase("w FROM t WINDOW w AS (w)", "circular")]
  [TestCase("w FROM t WINDOW w AS (v), v AS (w)", "circular")]
  [TestCase("w FROM t WINDOW w AS (missing)", "no such window")]
  [TestCase("(w ORDER BY k) FROM t WINDOW w AS (ORDER BY id)", "ORDER BY")]
  [TestCase("(w PARTITION BY k) FROM t WINDOW w AS (ORDER BY id)", "PARTITION")]
  [TestCase("(w) FROM t WINDOW w AS (ORDER BY id ROWS 1 PRECEDING)", "frame")]
  [TestCase("v FROM t WINDOW w AS (ORDER BY id ROWS 1 PRECEDING), v AS (w ROWS 2 PRECEDING)", "frame")]
  public void InvalidWindowDefinitionsRaiseSqlErrors(string spec, string message)
  {
    Exec(Seed);
    Assert.That(() => Query("SELECT sum(id) OVER " + spec), Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains(message));
  }

  [Test]
  public void DistinctOrderRecognizesTheSelectedWindowExpression()
  {
    Exec(Seed);
    Assert.That(Query("""
        SELECT DISTINCT k, count(*) OVER w FROM t WINDOW w AS (PARTITION BY k)
        ORDER BY COUNT(*) OVER (PARTITION BY k) DESC
        """), Is.EqualTo("10|2\n20|1"));
    Assert.That(Query("""
        SELECT DISTINCT k, row_number() OVER (ORDER BY id) FROM t
        ORDER BY row_number() OVER (ORDER BY id) DESC
        """), Is.EqualTo("20|3\n10|2\n10|1"));
    const string rolling = "sum(id) OVER (ORDER BY id ROWS 1 PRECEDING)";
    Assert.That(Query($"SELECT DISTINCT {rolling} + 1 FROM t ORDER BY {rolling} + 1 DESC"),
        Is.EqualTo("6\n4\n2"));
  }

  [TestCase("sum(k) OVER (ORDER BY id ROWS 1 PRECEDING)")]
  [TestCase("sum(id) FILTER (WHERE k = 10) OVER (ORDER BY id ROWS 1 PRECEDING)")]
  [TestCase("sum(id) OVER (PARTITION BY k ORDER BY id ROWS 1 PRECEDING)")]
  [TestCase("sum(id) OVER (ORDER BY id DESC ROWS 1 PRECEDING)")]
  [TestCase("sum(id) OVER (ORDER BY id RANGE 1 PRECEDING)")]
  [TestCase("sum(id) OVER (ORDER BY id ROWS 2 PRECEDING)")]
  [TestCase("sum(id) OVER (ORDER BY id ROWS 1 PRECEDING EXCLUDE CURRENT ROW)")]
  public void DistinctOrderRejectsADifferentWindowExpression(string order)
  {
    Exec(Seed);
    Assert.That(() => Query($"SELECT DISTINCT sum(id) OVER (ORDER BY id ROWS 1 PRECEDING) FROM t ORDER BY {order}"),
        Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("ORDER BY term does not match"));
  }

  [Test]
  public void WindowCallsWithVolatileArgumentsStayIndependent()
  {
    Exec(Seed);
    var calls = 0;
    Database.CreateFunction("tick", 1, SqlType.Integer, args =>
    {
      ++calls;
      return args[0];
    }, deterministic: false);
    Assert.That(Query("SELECT sum(tick(id)) OVER (), sum(tick(id)) OVER () FROM t"),
        Is.EqualTo("6|6\n6|6\n6|6"));
    Assert.That(calls, Is.EqualTo(6));
  }

  [Test]
  public void NamedWindowChainsKeepPartitionsOrderingAndFramesWithinTheDepthLimit()
  {
    Exec(Seed);
    Assert.That(Query("""
        SELECT sum(id) OVER framed, sum(id) OVER (ordered ROWS CURRENT ROW)
        FROM t WINDOW base AS (PARTITION BY k), ordered AS (base ORDER BY id),
                      framed AS (ordered ROWS 1 PRECEDING)
        ORDER BY id
        """), Is.EqualTo("1|1\n3|2\n3|3"));
    var chain = string.Join(",", Enumerable.Range(1, 401).Select(i => $"w{i} AS (w{i - 1})"));
    Assert.That(() => Query($"SELECT count(*) OVER w401 FROM t WINDOW w0 AS (), {chain}"),
        Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("maximum depth"));
  }

  [TestCase("LIMIT 1")]
  [TestCase("LIMIT 1 OFFSET 1")]
  [TestCase("ORDER BY id DESC")]
  [TestCase("ORDER BY k LIMIT 1")]
  [TestCase("UNION ALL SELECT 1")]
  [TestCase("UNION ALL SELECT 1.5")]
  public void ExistsDoesNotEvaluateUnusedExpressions(string suffix)
  {
    Exec(Seed);
    Assert.That(Query($"SELECT EXISTS(SELECT abs(-9223372036854775808) FROM t {suffix})"), Is.EqualTo("1"));
  }

  [Test]
  public void ExistsPreservesCardinalityAndSetKeys()
  {
    Exec(Seed);
    Assert.That(Query("""
        SELECT EXISTS(SELECT DISTINCT abs(-9223372036854775808) FROM t),
               EXISTS(SELECT id FROM t ORDER BY abs(-9223372036854775808)),
               EXISTS(SELECT id FROM t LIMIT 0),
               EXISTS(SELECT DISTINCT k FROM t ORDER BY k LIMIT 1 OFFSET 2),
               EXISTS(SELECT k FROM t LIMIT 1 OFFSET 2),
               EXISTS(SELECT 1 UNION SELECT 1 LIMIT 1 OFFSET 1),
               EXISTS(SELECT 1 UNION ALL SELECT 1 LIMIT 1 OFFSET 1),
               EXISTS(SELECT 1 INTERSECT SELECT 2),
               EXISTS(SELECT 1 EXCEPT SELECT 2),
               EXISTS(VALUES(abs(-9223372036854775808)))
        """), Is.EqualTo("1|1|0|0|1|0|1|0|1|1"));
    Assert.That(Query("SELECT EXISTS(SELECT DISTINCT abs(-9223372036854775808) FROM t LIMIT 1 OFFSET 0)"), Is.EqualTo("1"));
    Assert.That(Query("SELECT EXISTS(SELECT x FROM (SELECT abs(-9223372036854775808) AS x FROM t) LIMIT 1)"), Is.EqualTo("1"));
    Assert.That(Query("""
        SELECT id FROM t WHERE EXISTS(
          SELECT abs(-9223372036854775808) FROM t AS u WHERE u.k=t.k LIMIT 1 OFFSET 1)
        ORDER BY id
        """), Is.EqualTo("1\n2"));
  }

  [Test]
  public void WindowFilterGuardsArgumentsButKeepsFramePositions()
  {
    Exec("""
        CREATE TABLE t(id INTEGER PRIMARY KEY,x INTEGER,v INTEGER AS(abs(x)),valid BOOLEAN AS(x>-10));
        INSERT INTO t VALUES(1,-9223372036854775808),(2,-5),(3,NULL),(4,7);
        """);
    Assert.That(Query("""
        SELECT id,sum(abs(x)) FILTER(WHERE valid) OVER (ORDER BY id),
               sum(v) FILTER(WHERE valid) OVER (ORDER BY id ROWS BETWEEN 1 PRECEDING AND CURRENT ROW),
               sum(v) FILTER(WHERE 0) OVER ()
        FROM t ORDER BY id
        """), Is.EqualTo("1|NULL|NULL|NULL\n2|5|5|NULL\n3|5|5|NULL\n4|12|7|NULL"));
    Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT sum(v) FILTER(WHERE id=1) OVER () FROM t"));
    Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT sum(x) FILTER(WHERE valid) OVER (ORDER BY v) FROM t"));
  }

  [Test]
  public void WindowFilterSeesGroupedAggregates()
  {
    Exec(Seed);
    Assert.That(Query("""
        SELECT k, sum(count(*)) FILTER(WHERE count(*)>1) OVER (),
                  count(*) FILTER(WHERE max(id)=3) OVER (ORDER BY k)
        FROM t GROUP BY k ORDER BY k
        """), Is.EqualTo("10|2|0\n20|2|1"));
  }

  [TestCase("SELECT count(*) AS n FROM t GROUP BY n")]
  [TestCase("SELECT row_number() OVER () AS rn FROM t GROUP BY rn")]
  [TestCase("SELECT row_number() OVER () FROM t GROUP BY 1")]
  [TestCase("SELECT sum(row_number() OVER ()) OVER () FROM t")]
  [TestCase("SELECT row_number() OVER (ORDER BY rank() OVER ()) FROM t")]
  [TestCase("SELECT row_number() OVER (PARTITION BY rank() OVER ()) FROM t")]
  [TestCase("SELECT count(*) FROM t HAVING row_number() OVER () > 0")]
  [TestCase("SELECT count(*) FILTER (WHERE count(*)>1) FROM t")]
  [TestCase("SELECT count(*) FILTER (WHERE row_number() OVER ()>1) OVER () FROM t")]
  public void IllegalAggregateOrWindowRaisesSqlError(string query)
  {
    Exec(Seed);
    Assert.That(() => Query(query), Throws.TypeOf<ZoneTreeSqlException>());
  }

  [Test]
  public void MixedMembershipRetainsNullsWithoutOverridingMatches()
  {
    Exec("CREATE TABLE q(id INTEGER PRIMARY KEY, code INTEGER, label TEXT); INSERT INTO q VALUES (1,NULL,'y'),(2,20,'y'),(3,NULL,'x')");
    Assert.That(Query("""
        SELECT 'x' IN (code,label), 'x' NOT IN (code,label),
               'x' IN (code,code+1,'y'), 'x' NOT IN (code,code+1,'y')
        FROM q ORDER BY id
        """), Is.EqualTo("NULL|NULL|NULL|NULL\n0|1|0|1\n1|0|NULL|NULL"));
    Exec("DELETE FROM q WHERE 'x' NOT IN (code,'y')");
    Assert.That(Query("SELECT id FROM q ORDER BY id"), Is.EqualTo("1\n3"));
  }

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
  public void FullJoinOrdersByTheMergedKeyUnlessAnExplicitAliasShadowsIt()
  {
    Exec(JoinTables);
    Exec("INSERT INTO l VALUES (3); INSERT INTO r VALUES (3)");
    Assert.That(Query("SELECT l.k, r.k FROM l FULL JOIN r USING(k) ORDER BY k LIMIT 1"), Is.EqualTo("1|NULL"));
    Assert.That(Query("SELECT l.k, r.k, k FROM l NATURAL FULL JOIN r ORDER BY k DESC"),
        Is.EqualTo("3|3|3\nNULL|2|2\n1|NULL|1"));
    Assert.That(Query("SELECT l.k AS k, r.k FROM l FULL JOIN r USING(k) ORDER BY k LIMIT 1"), Is.EqualTo("NULL|2"));
    Assert.That(Query("""
        SELECT a.*, r.* FROM (SELECT 10 AS x, 20 AS y, k FROM l) AS a FULL JOIN r USING(k)
        ORDER BY k LIMIT 1
        """), Is.EqualTo("10|20|1|NULL"));
    Assert.That(Query("""
        SELECT a.*, r.k AS sort_key FROM (SELECT 10 AS x, 20 AS y, k FROM l) AS a FULL JOIN r USING(k)
        ORDER BY sort_key LIMIT 1
        """), Is.EqualTo("10|20|1|NULL"));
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
    Assert.That(Query("SELECT count(*), (SELECT t.k) FROM t WHERE id = 2 GROUP BY k"), Is.EqualTo("1|10"));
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

  [TestCase("")]
  [TestCase("ORDER BY value ROWS 8 PRECEDING")]
  [TestCase("ORDER BY value ROWS BETWEEN CURRENT ROW AND UNBOUNDED FOLLOWING")]
  public void WindowAggregateStateSharesTheBudgetWithItsRows(string frame)
  {
    Session.QueryMemoryLimit = 1024;
    var sql = $"SELECT json_group_array(value) OVER ({frame}) FROM generate_series(1,10)";
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Query(sql)).Code,
        Is.EqualTo(ZoneTreeSqlErrorCode.NoMem));
    Session.QueryMemoryLimit = 2048;
    Assert.That(Query(sql).Split('\n'), Has.Length.EqualTo(10));
  }

  [Test]
  public void CompletedWindowPartitionsReleaseTheirAggregateState()
  {
    Session.MaxDegreeOfParallelism = 1;
    Session.QueryMemoryLimit = 4096;
    Assert.That(Query("""
        SELECT length(json_group_array(value) OVER (PARTITION BY value%8))
        FROM generate_series(1,40)
        """).Split('\n'), Has.Length.EqualTo(40));
  }

  [Test]
  public void WindowResultsShareUnchangedConcatenationsAndChargeDistinctOnes()
  {
    Session.QueryMemoryLimit = 12 * 1024;
    const string sql = """
        SELECT length(group_concat(repeat('x',20)) OVER (ORDER BY value {0}))
        FROM generate_series(1,64)
        """;
    foreach (var frame in new[] { "ROWS UNBOUNDED PRECEDING", "ROWS 20 PRECEDING" })
      Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Query(string.Format(sql, frame))).Code,
          Is.EqualTo(ZoneTreeSqlErrorCode.NoMem));
    Assert.That(Query(string.Format(sql, "ROWS BETWEEN UNBOUNDED PRECEDING AND UNBOUNDED FOLLOWING")),
        Is.EqualTo(string.Join('\n', Enumerable.Repeat("1343", 64))));
  }

  [Test]
  public void WindowResultsChargeApplicationBlobsButReuseExistingTextInputs()
  {
    Database.CreateAggregate<long>("payload", 1, SqlType.Blob, () => 0,
        (n, _) => n + 1, n => SqlValue.Blob(new byte[1024]));
    Session.QueryMemoryLimit = 8192;
    var error = Assert.Throws<ZoneTreeSqlException>(() =>
        Query("SELECT length(payload(value) OVER (ORDER BY value)) FROM generate_series(1,16)"));
    Assert.That(error.Code, Is.EqualTo(ZoneTreeSqlErrorCode.NoMem));
    Assert.That(Query("""
        SELECT length(max(CASE WHEN value=1 THEN repeat('x',2048) END) OVER (ORDER BY value))
        FROM generate_series(1,16)
        """), Is.EqualTo(string.Join('\n', Enumerable.Repeat("2048", 16))));
  }

  [TestCase("SELECT b FROM t ORDER BY n DESC LIMIT 1")]
  [TestCase("SELECT n FROM t ORDER BY CASE WHEN n=100 THEN repeat('z',4096) ELSE 'a' END DESC LIMIT 1")]
  public void TopNChargesRetainedPayloadsAndComputedSortKeys(string query)
  {
    Session.MaxDegreeOfParallelism = 1;
    Exec("""
        CREATE TABLE t(n INTEGER, b BLOB);
        INSERT INTO t SELECT value, CASE WHEN value=100 THEN zeroblob(4096) ELSE NULL END
        FROM generate_series(1,100);
        """);
    Session.QueryMemoryLimit = 1024;
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Query(query)).Code, Is.EqualTo(ZoneTreeSqlErrorCode.NoMem));
    Assert.That(Query("SELECT b FROM t ORDER BY n LIMIT 1"), Is.EqualTo("NULL"));
  }

  [Test]
  public void TopNDoesNotChargeEvictedOrRejectedPayloads()
  {
    Session.MaxDegreeOfParallelism = 1;
    Exec("""
        CREATE TABLE t(n INTEGER, s TEXT);
        INSERT INTO t VALUES (1,repeat('a',4096)),(2,NULL),(3,'small'),(0,repeat('b',4096));
        """);
    Session.QueryMemoryLimit = 1024;
    Assert.That(Query("SELECT s FROM t ORDER BY n DESC LIMIT 2"), Is.EqualTo("small\nNULL"));
    Assert.That(Query("SELECT s FROM t ORDER BY n<>2,n LIMIT 1"), Is.EqualTo("NULL"));
  }

  [Test]
  public void TopNShrinksItsReservationWhenALaterBatchReplacesTheHeap()
  {
    Session.QueryMemoryLimit = 1024;
    Assert.That(Query("""
        SELECT length(s), row_number() OVER (), count(*) OVER ()
        FROM (SELECT repeat('x',CASE WHEN value=2049 THEN 400 ELSE 800 END) AS s
              FROM generate_series(1,2049) ORDER BY value DESC LIMIT 1)
        """), Is.EqualTo("400|1|1"));
  }

  [Test]
  public void ClosedAggregateLeavesTheBudgetForTheNextUnionBranch([Values] bool grouped)
  {
    Session.MaxDegreeOfParallelism = 1;
    Session.QueryMemoryLimit = 1024;
    var first = grouped
        ? "SELECT count(*) AS n FROM generate_series(1,8) GROUP BY value"
        : "SELECT length(group_concat(repeat('x',700))) AS n";
    Assert.That(Query($"""
        SELECT sum(n) FROM (
          {first}
          UNION ALL SELECT value FROM (SELECT value FROM generate_series(1,20) ORDER BY value DESC LIMIT 20))
        """), Is.EqualTo(grouped ? "218" : "910"));
  }

  [Test]
  public void SetSpillLeavesSpaceForASortOfTheRemainingRows([Values("UNION", "EXCEPT")] string operation)
  {
    Session.QueryMemoryLimit = 900;
    Assert.That(Query($"""
        SELECT value FROM (
          SELECT value FROM generate_series(1,100) {operation} SELECT 101
          LIMIT 10 OFFSET 20)
        ORDER BY value DESC LIMIT 3
        """), Is.EqualTo("30\n29\n28"));
  }

  [Test]
  public void ClosedDistinctLeavesTheBudgetForTheNextUnionBranch()
  {
    Session.QueryMemoryLimit = 900;
    Assert.That(Query("""
        SELECT sum(value) FROM (
          SELECT DISTINCT value FROM generate_series(1,10)
          UNION ALL SELECT value FROM (SELECT value FROM generate_series(1,20) ORDER BY value DESC LIMIT 20))
        """), Is.EqualTo("265"));
  }

  [TestCase(0)]
  [TestCase(1048576)]
  [TestCase(256)]
  public void HashJoinStopsTestingPairsAtTheRequestedMatch(int limit)
  {
    Session.MaxDegreeOfParallelism = 1;
    Exec("""
        CREATE TABLE l(k INTEGER); INSERT INTO l VALUES (1);
        CREATE TABLE r(k INTEGER, id INTEGER); INSERT INTO r SELECT 1,value FROM generate_series(1,3000)
        """);
    var tested = 0;
    Database.CreateFunction("keep_pair", 2, SqlType.Boolean, args =>
    {
      ++tested;
      return SqlValue.Boolean(args[0].Int64 == 1 && args[1].Int64 % 2 == 1);
    });
    Session.QueryMemoryLimit = limit;
    const string from = "FROM l LEFT JOIN r ON l.k=r.k AND keep_pair(l.k,r.id)";
    Assert.That(Query($"SELECT l.k,r.id%2 {from} LIMIT 1 OFFSET 2"), Is.EqualTo("1|1"));
    Assert.That(tested, Is.EqualTo(6));
    using var scalar = Session.Prepare($"SELECT (SELECT r.id%2 {from})");
    for (var i = 0; i < 2; ++i)
    {
      tested = 0;
      Assert.That(scalar.Step(), Is.True);
      Assert.That(scalar.GetValue(0).Int64, Is.EqualTo(1));
      Assert.That(tested, Is.EqualTo(2));
      scalar.Reset();
    }
  }

  [TestCase(0)]
  [TestCase(1048576)]
  public void HashJoinDoesNotEvaluateAnUnusedFailingPredicate(int limit)
  {
    Session.MaxDegreeOfParallelism = 1;
    Exec("""
        CREATE TABLE l(k INTEGER); INSERT INTO l VALUES (1);
        CREATE TABLE r(k INTEGER,id INTEGER); INSERT INTO r VALUES (1,1),(1,2)
        """);
    Session.QueryMemoryLimit = limit;
    Assert.That(Query("""
        SELECT l.k,r.id FROM l LEFT JOIN r ON l.k=r.k AND
          CASE WHEN r.id=2 THEN l.k>0 ELSE abs(-9223372036854775808)>0 END LIMIT 1
        """), Is.EqualTo("1|2"));
  }

  [TestCase(0)]
  [TestCase(1048576)]
  public void HashJoinResumesWithinAChainAndMarksOnlyPassingPairs(int limit)
  {
    Session.MaxDegreeOfParallelism = 1;
    Exec("""
        CREATE TABLE l(k INTEGER, id INTEGER); INSERT INTO l VALUES (1,1),(1,2),(1,3),(NULL,4);
        CREATE TABLE r(k INTEGER, id INTEGER); INSERT INTO r SELECT 1,value FROM generate_series(1,5000)
        """);
    Session.QueryMemoryLimit = limit;
    Assert.That(Query("""
        SELECT l.id,count(*),count(r.id),min(r.id),max(r.id)
        FROM l FULL JOIN r ON l.k=r.k AND r.id>(l.id-1)*2500 AND r.id<=l.id*2500 AND r.id<>4096
        GROUP BY l.id ORDER BY l.id NULLS LAST
        """), Is.EqualTo("1|2500|2500|1|2500\n2|2499|2499|2501|5000\n3|1|0|NULL|NULL\n4|1|0|NULL|NULL\nNULL|1|1|4096|4096"));
    Assert.That(Query("SELECT count(*) FROM l JOIN r ON l.k=r.k"), Is.EqualTo("15000"));
    Assert.That(Query("SELECT r.id FROM l LEFT JOIN r ON l.k=r.k LIMIT 3 OFFSET 4999"), Is.EqualTo("1\n5000\n4999"));
  }

  [TestCase(0)]
  [TestCase(1048576)]
  public void HashJoinResumesAtAndWithinCompositeKeyChains(int limit)
  {
    Session.MaxDegreeOfParallelism = 1;
    Exec("""
        CREATE TABLE l(id INTEGER, k TEXT COLLATE NOCASE, g INTEGER);
        INSERT INTO l VALUES (1,'A',1),(2,'a',2),(3,NULL,2),(4,'B',1),(5,'b',2);
        CREATE TABLE r(k TEXT COLLATE NOCASE, g INTEGER, id INTEGER);
        INSERT INTO r SELECT 'a',1,value FROM generate_series(1,2048);
        INSERT INTO r SELECT 'A',2,value FROM generate_series(1,2049);
        INSERT INTO r VALUES ('B',2,42),(NULL,2,43)
        """);
    Session.QueryMemoryLimit = limit;
    // The first chain ends exactly at a batch boundary. The second crosses
    // one and is followed by null and missing keys before the last match.
    Assert.That(Query("""
        SELECT l.id,count(*),count(r.id),sum(r.id)
        FROM l LEFT JOIN r ON l.k=r.k AND l.g=r.g
        GROUP BY l.id ORDER BY l.id
        """), Is.EqualTo("1|2048|2048|2098176\n2|2049|2049|2100225\n3|1|0|NULL\n4|1|0|NULL\n5|1|1|42"));
  }

  [Test]
  public void NestedLoopStopsTestingPairsAtTheRequestedMatch()
  {
    Exec("""
        CREATE TABLE l(id INTEGER); INSERT INTO l VALUES (1),(2);
        CREATE TABLE r(id INTEGER); INSERT INTO r SELECT value FROM generate_series(1,3000)
        """);
    var tested = 0;
    Database.CreateFunction("keep_pair", 2, SqlType.Boolean, args =>
    {
      ++tested;
      return SqlValue.Boolean(args[0].Int64 == 1 && args[1].Int64 % 2 == 0);
    });
    const string sql = "SELECT l.id,r.id FROM l LEFT JOIN r ON keep_pair(l.id,r.id) LIMIT 1 OFFSET 2";
    Assert.That(Query(sql), Is.EqualTo("1|6"));
    Assert.That(tested, Is.EqualTo(6));
    using var scalar = Session.Prepare("SELECT (SELECT r.id FROM l LEFT JOIN r ON keep_pair(l.id,r.id))");
    for (var i = 0; i < 2; ++i)
    {
      tested = 0;
      Assert.That(scalar.Step(), Is.True);
      Assert.That(scalar.GetValue(0).Int64, Is.EqualTo(2));
      Assert.That(tested, Is.EqualTo(2));
      scalar.Reset();
    }
    Assert.That(Query("""
        SELECT l.id,r.id FROM l LEFT JOIN r ON
          CASE WHEN r.id=1 THEN l.id>0 ELSE abs(-9223372036854775808)>0 END LIMIT 1
        """), Is.EqualTo("1|1"));
  }

  [Test]
  public void NestedLoopResumesPairsAndEmitsOnlyUnmatchedOuterRows()
  {
    Exec("""
        CREATE TABLE l(id INTEGER); INSERT INTO l VALUES (1),(2),(3);
        CREATE TABLE r(id INTEGER); INSERT INTO r SELECT value FROM generate_series(1,5000)
        """);
    Assert.That(Query("""
        SELECT l.id,count(*),count(r.id),min(r.id),max(r.id)
        FROM l FULL JOIN r ON r.id>(l.id-1)*2500 AND r.id<=l.id*2500 AND r.id<>4096
        GROUP BY l.id ORDER BY l.id NULLS LAST
        """), Is.EqualTo("1|2500|2500|1|2500\n2|2499|2499|2501|5000\n3|1|0|NULL|NULL\nNULL|1|1|4096|4096"));
    Assert.That(Query("SELECT count(*) FROM l CROSS JOIN r"), Is.EqualTo("15000"));
    Assert.That(Query("SELECT count(*) FROM l FULL JOIN r ON FALSE"), Is.EqualTo("5003"));
    Exec("DELETE FROM r");
    Assert.That(Query("SELECT l.id,r.id FROM l LEFT JOIN r ON TRUE ORDER BY l.id"), Is.EqualTo("1|NULL\n2|NULL\n3|NULL"));
  }

  [Test]
  public void CorrelatedHashBuildIsReusedWithinTheBatchThenReleased()
  {
    Session.MaxDegreeOfParallelism = 1;
    Exec("""
        CREATE TABLE l(k INTEGER); CREATE TABLE r(k INTEGER);
        INSERT INTO l SELECT value FROM generate_series(1,10);
        INSERT INTO r SELECT value FROM generate_series(1,10)
        """);
    var calls = 0;
    Database.CreateFunction("build_key", 1, SqlType.Integer, args =>
    {
      ++calls;
      return args[0];
    }, deterministic: true);
    Session.QueryMemoryLimit = 1024;
    Assert.That(Query("""
        SELECT sum(n) FROM (
          SELECT (SELECT count(*) FROM l JOIN r ON l.k+o.value=build_key(r.k)) AS n
          FROM generate_series(1,3) o
          UNION ALL SELECT value FROM (SELECT value FROM generate_series(1,20) ORDER BY value DESC LIMIT 20))
        """), Is.EqualTo("234"));
    Assert.That(calls, Is.EqualTo(10));
  }

  [TestCase("LEFT JOIN")]
  [TestCase("JOIN")]
  public void ClosedHashJoinLeavesTheBudgetForTheNextUnionBranch(string join)
  {
    Session.MaxDegreeOfParallelism = 1;
    Exec("""
        CREATE TABLE l(k INTEGER); CREATE TABLE r(k INTEGER);
        INSERT INTO l SELECT value FROM generate_series(1,10);
        INSERT INTO r SELECT value FROM generate_series(1,10)
        """);
    Session.QueryMemoryLimit = 1024;
    Assert.That(Query($"""
        SELECT sum(k) FROM (
          SELECT l.k FROM l {join} r ON l.k=r.k
          UNION ALL SELECT value FROM (SELECT value FROM generate_series(1,20) ORDER BY value DESC LIMIT 20))
        """), Is.EqualTo("265"));
  }

  [Test]
  public void ClosedNestedLoopLeavesTheBudgetForTheNextUnionBranch()
  {
    Exec("CREATE TABLE t(n INTEGER); INSERT INTO t SELECT value FROM generate_series(1,64)");
    // The build holds n and the hidden rowid. Both branches fit individually.
    Session.QueryMemoryLimit = 1400;
    Assert.That(Query("SELECT sum(t.n) FROM (SELECT 0 AS i) a LEFT JOIN t ON t.n>a.i"), Is.EqualTo("2080"));
    Assert.That(Query("""
        SELECT sum(n) FROM (
          SELECT t.n FROM (SELECT 0 AS i) a LEFT JOIN t ON t.n>a.i
          UNION ALL SELECT value FROM (SELECT value FROM generate_series(1,20) ORDER BY value DESC LIMIT 20))
        """), Is.EqualTo("2290"));
  }

  [Test]
  public void ClosedSortLeavesTheBudgetForTheNextUnionBranch()
  {
    Session.MaxDegreeOfParallelism = 1;
    Session.QueryMemoryLimit = 900;
    const string branch = "SELECT value FROM (SELECT value FROM generate_series(1,32) ORDER BY value DESC LIMIT 20)";
    Assert.That(Query($"SELECT sum(value) FROM ({branch} UNION ALL {branch})"), Is.EqualTo("900"));
  }

  [Test]
  public void ClosedWindowsLeaveTheBudgetForTheNextUnionBranch()
  {
    Session.QueryMemoryLimit = 1024;
    const string branch = "SELECT row_number() OVER () + count(*) OVER () AS n FROM generate_series(1,10)";
    Assert.That(Query($"SELECT sum(n) FROM ({branch} UNION ALL {branch})"), Is.EqualTo("310"));
  }

  [Test]
  public void WindowOnLeftOfInBelongsToTheEnclosingQuery()
  {
    Exec(Seed);
    Assert.That(Query("SELECT row_number() OVER (ORDER BY id) IN (SELECT 1) FROM t ORDER BY id"),
        Is.EqualTo("1\n0\n0"));
    Assert.That(Query("SELECT id FROM t ORDER BY row_number() OVER (ORDER BY id) IN (SELECT 1), id"),
        Is.EqualTo("2\n3\n1"));
    Assert.That(Query("SELECT k, sum(count(*)) OVER () NOT IN (SELECT t.k) FROM t GROUP BY k ORDER BY k"),
        Is.EqualTo("10|1\n20|1"));
  }

  [TestCase("ROWS BETWEEN CURRENT ROW AND 1 PRECEDING")]
  [TestCase("ROWS BETWEEN UNBOUNDED FOLLOWING AND UNBOUNDED FOLLOWING")]
  [TestCase("GROUPS BETWEEN UNBOUNDED PRECEDING AND UNBOUNDED PRECEDING")]
  [TestCase("RANGE BETWEEN 1 FOLLOWING AND 1 PRECEDING")]
  [TestCase("RANGE 1 FOLLOWING")]
  public void RejectReversedFrameCategoriesEvenWithoutRows(string frame)
  {
    Exec("CREATE TABLE t(id INTEGER)");
    Assert.That(() => Query($"SELECT count(*) OVER w FROM t WINDOW w AS (ORDER BY id {frame})"),
        Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("frame"));
  }

  [Test]
  public void EmptyWindowInputDoesNotEvaluateFrameOffsets()
  {
    Exec(Seed);
    const string sql = """
        SELECT sum(id) OVER (ORDER BY id ROWS ?1 PRECEDING),
               first_value(id) OVER (ORDER BY id RANGE BETWEEN CURRENT ROW AND ?2 FOLLOWING)
        FROM t WHERE id=?3
        """;
    Assert.That(Query(sql, -1, -2, 0), Is.Empty);
    Assert.Throws<ZoneTreeSqlException>(() => Query(sql, -1, 0, 1));
    Assert.Throws<ZoneTreeSqlException>(() => Query(sql, 0, -2, 1));
    Assert.That(Query(sql, 0, 0, 1), Is.EqualTo("1|1"));
  }

  [Test]
  public void BoundsInTheSameCategoryCanDefineAnEmptyFrame()
  {
    Exec(Seed);
    Assert.That(Query("SELECT count(*) OVER (ORDER BY id ROWS BETWEEN 2 FOLLOWING AND 1 FOLLOWING) FROM t"),
        Is.EqualTo("0\n0\n0"));
  }

  [TestCase("GROUPS CURRENT ROW EXCLUDE GROUP")]
  [TestCase("ROWS CURRENT ROW EXCLUDE CURRENT ROW")]
  [TestCase("ROWS BETWEEN 2 FOLLOWING AND 1 FOLLOWING EXCLUDE TIES")]
  [TestCase("ROWS BETWEEN 2 FOLLOWING AND 1 FOLLOWING EXCLUDE NO OTHERS")]
  public void NthValueSkipsPositionValidationForEmptyExcludedFrames(string frame)
  {
    Exec(Seed);
    Assert.That(Query($"""
        SELECT nth_value(id,0) OVER w, nth_value(id,NULL) OVER w
        FROM t WINDOW w AS (ORDER BY k {frame})
        """), Is.EqualTo("NULL|NULL\nNULL|NULL\nNULL|NULL"));
  }

  [Test]
  public void NthValueValidatesEachRequestedPosition()
  {
    Exec(Seed);
    Assert.That(Query("""
        SELECT nth_value(id,id-1) OVER w, nth_value(id,9223372036854775807) OVER w
        FROM t WINDOW w AS (ORDER BY id ROWS UNBOUNDED PRECEDING EXCLUDE CURRENT ROW) ORDER BY id
        """), Is.EqualTo("NULL|NULL\n1|NULL\n2|NULL"));
    Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT nth_value(id,0) OVER (ROWS CURRENT ROW EXCLUDE TIES) FROM t"));
    Assert.Throws<ZoneTreeSqlException>(() =>
        Query("SELECT nth_value(id,NULL) OVER (ORDER BY id ROWS BETWEEN 2 FOLLOWING AND 1 FOLLOWING) FROM t"));
  }

  [TestCase("1 PRECEDING AND 1 FOLLOWING EXCLUDE CURRENT ROW", "2|2|NULL|2\n1|3|3|4\n2|4|4|6\n3|5|5|8\n4|4|NULL|4")]
  [TestCase("1 PRECEDING AND 1 FOLLOWING EXCLUDE GROUP", "NULL|NULL|NULL|NULL\n3|3|NULL|3\n2|2|NULL|2\n5|5|NULL|5\n4|4|NULL|4")]
  [TestCase("1 PRECEDING AND 1 FOLLOWING EXCLUDE TIES", "1|1|NULL|1\n2|3|3|5\n2|3|3|5\n4|5|5|9\n4|5|5|9")]
  [TestCase("2 PRECEDING AND 1 PRECEDING EXCLUDE TIES", "NULL|NULL|NULL|NULL\nNULL|NULL|NULL|NULL\n1|2|2|3\n2|2|NULL|2\n3|4|4|7")]
  [TestCase("1 FOLLOWING AND 2 FOLLOWING EXCLUDE GROUP", "3|3|NULL|3\n3|4|4|7\n5|5|NULL|5\n5|5|NULL|5\nNULL|NULL|NULL|NULL")]
  public void FrameExclusionsClipPeerGroupsToTheFrame(string bounds, string expected)
  {
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY, k INTEGER); INSERT INTO t VALUES (1,1),(2,1),(3,2),(4,2),(5,3)");
    Assert.That(Query($"""
        SELECT first_value(id) OVER w, last_value(id) OVER w, nth_value(id,2) OVER w, sum(id) OVER w
        FROM t WINDOW w AS (ORDER BY k ROWS BETWEEN {bounds}) ORDER BY id
        """), Is.EqualTo(expected));
  }

  [Test]
  public void RankingAndOffsetFunctionsIgnoreFrameExpressions()
  {
    Exec(Seed);
    Assert.That(Query("""
        SELECT row_number() OVER w, rank() OVER w, dense_rank() OVER w, ntile(2) OVER w,
               lag(id) OVER w, lead(id) OVER w, percent_rank() OVER w, cume_dist() OVER w
        FROM t WINDOW w AS (ORDER BY id ROWS BETWEEN -1 PRECEDING AND NULL FOLLOWING)
        ORDER BY id
        """), Is.EqualTo("1|1|1|1|NULL|2|0|0.3333333333333333\n2|2|2|1|1|3|0.5|0.6666666666666666\n3|3|3|2|2|NULL|1|1"));
    Assert.That(Query("SELECT rank() OVER (ORDER BY id ROWS abs(-9223372036854775808) PRECEDING) FROM t"),
        Is.EqualTo("1\n2\n3"));
    Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT rank() OVER (RANGE 1 PRECEDING) FROM t"));
    Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT first_value(id) OVER (ORDER BY id ROWS -1 PRECEDING) FROM t"));
  }

  [Test]
  public void LagAndLeadUseTheDefaultForANullOffset()
  {
    Exec(Seed);
    Assert.That(Query("""
        SELECT lag(id,NULL,99) OVER w, lead(id,NULL,id+10) OVER w, lag(id,NULL) OVER w
        FROM t WINDOW w AS (ORDER BY id) ORDER BY id
        """), Is.EqualTo("99|11|NULL\n99|12|NULL\n99|13|NULL"));
  }

  [Test]
  public void NtileUsesTheFirstOrderedRowOfEachPartition()
  {
    Exec(Seed);
    Assert.That(Query("SELECT ntile(id) OVER (ORDER BY id), ntile(4-id) OVER (ORDER BY id) FROM t ORDER BY id"),
        Is.EqualTo("1|1\n1|2\n1|3"));
    Assert.That(Query("SELECT ntile(id) OVER (PARTITION BY k ORDER BY id DESC) FROM t ORDER BY id"),
        Is.EqualTo("2\n1\n1"));
    Assert.That(Query("SELECT ntile(CASE WHEN id=2 THEN 0 ELSE 2 END) OVER (ORDER BY id) FROM t ORDER BY id"),
        Is.EqualTo("1\n1\n2"));
    Assert.That(() => Query("SELECT ntile(id-1) OVER (ORDER BY id) FROM t"), Throws.TypeOf<ZoneTreeSqlException>());
  }

  [TestCase("REAL")]
  [TestCase("DECIMAL")]
  public void FractionalRangeOffsetsKeepBothBoundaries(string type)
  {
    Exec($"CREATE TABLE w(x {type}); INSERT INTO w VALUES (-1.25),(-0.75),(-0.5),(0.25),(NULL)");
    Assert.That(Query("""
        SELECT count(*) OVER (ORDER BY x DESC NULLS FIRST RANGE BETWEEN 0.5 PRECEDING AND 0.25 FOLLOWING)
        FROM w ORDER BY x NULLS LAST
        """), Is.EqualTo("2\n2\n2\n1\n1"));
    Assert.That(Query("SELECT count(*) OVER (ORDER BY x RANGE BETWEEN ?1 PRECEDING AND ?1 FOLLOWING) FROM w ORDER BY x NULLS LAST", 0.5),
        Is.EqualTo("2\n3\n2\n1\n1"));
  }

  [Test]
  public void PreparedRangeRebindsOffsetsWithoutRounding()
  {
    Exec(Seed);
    using var statement = Session.Prepare("SELECT count(*) OVER (ORDER BY id RANGE ?1 PRECEDING) FROM t ORDER BY id");
    foreach (var (offset, expected) in new (object, long[])[] {
        (1L, [1, 2, 2]), (0.5, [1, 1, 1]), (1.25m, [1, 2, 2]), (2L, [1, 2, 3]) })
    {
      statement.Bind(1, offset);
      var counts = new List<long>();
      while (statement.Step())
        counts.Add(statement.GetValue(0).Int64);
      Assert.That(counts, Is.EqualTo(expected));
      statement.Reset();
    }
  }

  [Test]
  public void FractionalRangeOffsetsDoNotRoundLargeIntegerKeys()
  {
    Exec("CREATE TABLE w(x INTEGER); INSERT INTO w VALUES (9007199254740992),(9007199254740993),(9007199254740994)");
    Assert.That(Query("""
        SELECT count(*) OVER (ORDER BY x RANGE BETWEEN 0.5 PRECEDING AND 0.5 FOLLOWING),
               count(*) OVER (ORDER BY x RANGE BETWEEN 0.5 FOLLOWING AND 1.5 FOLLOWING)
        FROM w ORDER BY x
        """), Is.EqualTo("1|1\n1|1\n1|0"));
    Assert.That(() => Query("SELECT count(*) OVER (ORDER BY x RANGE -0.5 PRECEDING) FROM w"), Throws.TypeOf<ZoneTreeSqlException>());
    Assert.That(() => Query("SELECT count(*) OVER (ORDER BY x ROWS 0.5 PRECEDING) FROM w"), Throws.TypeOf<ZoneTreeSqlException>());
    Assert.That(() => Query("SELECT count(*) OVER (ORDER BY x GROUPS 0.5 PRECEDING) FROM w"), Throws.TypeOf<ZoneTreeSqlException>());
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

  [TestCase("ASC", "PRECEDING", "0\n1")]
  [TestCase("ASC", "FOLLOWING", "1\n0")]
  [TestCase("DESC", "PRECEDING", "0\n0")]
  [TestCase("DESC", "FOLLOWING", "0\n0")]
  public void RealRangeOffsetsShiftTheCorrectSideOfTheBoundary(string order, string direction, string expected)
  {
    Exec("CREATE TABLE w(x REAL); INSERT INTO w VALUES(0.3),(0.4)");
    Assert.That(Query($"SELECT count(*) OVER (ORDER BY x {order} RANGE BETWEEN 0.1 {direction} AND 0.1 {direction}) " +
        "FROM w ORDER BY x"), Is.EqualTo(expected));
  }

  [Test]
  public void SignedPositionalTermsUseTheResultSlotAndRangeCheck()
  {
    Exec(Seed);
    Assert.That(Query("SELECT id,-id FROM t ORDER BY +2"), Is.EqualTo("3|-3\n2|-2\n1|-1"));
    Assert.That(Query("SELECT k,count(*) FROM t GROUP BY +1 ORDER BY -(-1)"), Is.EqualTo("10|2\n20|1"));
    Assert.That(Query("SELECT 2,1 UNION ALL SELECT 1,2 ORDER BY +2"), Is.EqualTo("2|1\n1|2"));
    Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT id FROM t ORDER BY -1"));
    Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT id FROM t GROUP BY -1"));
  }

  [Test]
  public void SortExpressionsResolveSelectAliasesWithoutShadowingInputColumns()
  {
    Exec(Seed);
    Assert.That(Query("SELECT id-2 AS x FROM t ORDER BY -abs(x),id"), Is.EqualTo("-1\n1\n0"));
    Assert.That(Query("SELECT id AS k FROM t ORDER BY -k,id"), Is.EqualTo("3\n1\n2"));
    Assert.That(Query("SELECT sum(id) AS x FROM t GROUP BY k ORDER BY -x"), Is.EqualTo("3\n3"));
    Assert.That(Query("SELECT sum(id) OVER (ORDER BY id) AS x FROM t ORDER BY -x"), Is.EqualTo("6\n3\n1"));
    Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT sum(id) AS x FROM t ORDER BY max(x)"));
    Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT row_number() OVER () AS x FROM t ORDER BY sum(x)"));
  }

  [Test]
  public void CompoundOrderCanUseLaterAliasesAndPrefersTheLeftmostMatch()
  {
    Assert.That(Query("SELECT 3 AS a UNION ALL SELECT NULL AS b ORDER BY b"), Is.EqualTo("NULL\n3"));
    Assert.That(Query("""
        SELECT 3 AS a,2 AS b UNION ALL SELECT 1 AS c,5 AS d
        UNION ALL SELECT 2 AS d,6.5 AS c ORDER BY c
        """), Is.EqualTo("1|5\n2|6.5\n3|2"));
    Assert.That(Query("SELECT 2 AS a,1 AS b UNION ALL SELECT 1 AS b,2 AS a ORDER BY a LIMIT 1"), Is.EqualTo("1|2"));
    Assert.That(() => Query("SELECT 1 a UNION ALL SELECT 2 b ORDER BY missing"), Throws.TypeOf<ZoneTreeSqlException>());
  }

  [TestCase("INTERSECT", 2_048)]
  [TestCase("EXCEPT", 1)]
  public void LargeValuesSetsSizeEachMembershipBufferIndependently(string op, int expected)
  {
    static string Values(int start, int count) =>
        "VALUES " + string.Join(",", Enumerable.Range(start, count).Select(i => $"({i})"));
    var sql = $"SELECT count(*) FROM ({Values(0, 2_049)} {op} {Values(1, 2_050)})";
    Assert.That(Session.ExecuteScalar(sql), Is.EqualTo(expected));
  }

  [Test]
  public void SortAndHavingCannotImplicitlyCollapseANonAggregateQuery()
  {
    Exec(Seed);
    Assert.That(() => Query("SELECT id FROM t ORDER BY 1 + min(k)"),
        Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("min()"));
    Assert.That(() => Query("SELECT id FROM t HAVING count(*)>1"),
        Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("non-aggregate"));
    Assert.That(Query("SELECT k FROM t GROUP BY k ORDER BY min(id)"), Is.EqualTo("10\n20"));
    Assert.That(Query("SELECT count(*) FROM t HAVING count(*)>1 ORDER BY min(k)"), Is.EqualTo("3"));
    Assert.That(Query("SELECT id FROM t ORDER BY (SELECT min(k) FROM t),id"), Is.EqualTo("1\n2\n3"));
  }

  [Test]
  public void HavingResolvesAliasesAfterInputNamesAndRejectsNestedAggregates()
  {
    Exec(Seed);
    Assert.That(Query("SELECT k AS g,count(*) AS n FROM t GROUP BY k HAVING g=10 AND n>1"), Is.EqualTo("10|2"));
    Assert.That(Query("SELECT count(*) AS k FROM t GROUP BY k HAVING k=20"), Is.EqualTo("1"));
    Assert.That(() => Query("SELECT coalesce(min(id)+5,11) AS m FROM t GROUP BY id HAVING max(m+5)<10"),
        Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("aggregate"));
  }

  [TestCase("INTEGER")]
  [TestCase("REAL")]
  [TestCase("DECIMAL")]
  public void ImpliedJoinFiltersOnlyEvaluateFallibleTermsOnJoinedRows(string type)
  {
    Exec("""
        CREATE TABLE customer(id INTEGER PRIMARY KEY, region INTEGER);
        CREATE TABLE sale(id INTEGER PRIMARY KEY, customer_id INTEGER, amount TEXT, price INTEGER, units INTEGER);
        INSERT INTO customer VALUES(1,1),(2,2);
        INSERT INTO sale VALUES(1,1,'10',20,2),(2,2,NULL,12,3),(3,99,'invalid',50,0);
        """);
    const string sql = """
        SELECT s.id FROM customer c JOIN sale s ON c.id=s.customer_id
        WHERE (c.region=1 AND s.price/s.units>0) OR (c.region=2 AND s.amount IS NULL)
        ORDER BY s.id
        """;
    var cast = sql.Replace("s.price/s.units", $"CAST(s.amount AS {type})");
    Assert.That(Query(sql), Is.EqualTo("1\n2"));
    Assert.That(Query(cast), Is.EqualTo("1\n2"));
    // Both sides still get an early filter when every branch supplies a safe term.
    var guarded = sql.Replace("s.price/s.units", "s.units>0 AND s.price/s.units");
    var plan = Query("EXPLAIN QUERY PLAN " + guarded);
    Assert.That(plan.Split('\n').Count(line => line.EndsWith("|FILTER", StringComparison.Ordinal)), Is.EqualTo(2), plan);
    Assert.That(Query(guarded), Is.EqualTo("1\n2"));
    Exec("INSERT INTO customer VALUES(99,1)");
    Assert.That(() => Query(sql), Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("division by zero"));
    Assert.That(() => Query(cast), Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("cannot cast"));
  }

  [Test]
  public void ImpliedJoinFiltersPushDownArithmeticAndStatementStableDates()
  {
    Exec("""
        CREATE TABLE customer(id INTEGER PRIMARY KEY, region INTEGER);
        CREATE TABLE sale(customer_id INTEGER, sold TEXT, price INTEGER, units INTEGER);
        INSERT INTO customer VALUES (1,1),(2,2),(3,2);
        INSERT INTO sale VALUES (1,'2023-01-01',6,2),(2,'2024-02-01',4,1),(3,'invalid',6,2);
        """);
    const string sql = """
        SELECT c.id FROM customer c JOIN sale s ON c.id=s.customer_id
        WHERE (c.region=1 AND s.price*s.units/100.0>0.1) OR (c.region=2 AND strftime('%Y',s.sold)='2024')
        ORDER BY c.id
        """;
    var plan = Query("EXPLAIN QUERY PLAN " + sql);
    Assert.That(plan.Split('\n').Count(line => line.EndsWith("|FILTER", StringComparison.Ordinal)), Is.EqualTo(2), plan);
    Assert.That(Query(sql), Is.EqualTo("1\n2"));
  }

  [Test]
  public void ImpliedJoinFiltersCannotRepeatAVolatilePredicate()
  {
    Exec(JoinTables);
    var calls = 0;
    Database.CreateFunction("first_call", 1, SqlType.Boolean, _ => SqlValue.Boolean(++calls == 1), deterministic: false);
    Assert.That(Query("""
        SELECT l.k,r.k FROM l JOIN r ON 1
        WHERE (first_call(l.k) AND r.k=2) OR (l.k=0 AND r.k=0)
        """), Is.EqualTo("1|2"));
    Assert.That(calls, Is.EqualTo(1));
  }

  [TestCase("(SELECT b.j) = c.k")]
  [TestCase("EXISTS (SELECT 1 WHERE b.j = c.k)")]
  public void CorrelatedJoinConditionReadsItsOwnInputs(string condition)
  {
    Exec("CREATE TABLE a(i INTEGER); CREATE TABLE b(j INTEGER); CREATE TABLE c(k INTEGER); " +
         "INSERT INTO a VALUES(11); INSERT INTO b VALUES(22),(NULL); INSERT INTO c VALUES(11),(22)");
    var sql = $"SELECT a.i,b.j,c.k FROM a JOIN (b JOIN c ON {condition}) ON 1";
    Assert.That(Query(sql), Is.EqualTo("11|22|22"));
    Assert.That(Query($"SELECT count(*) FROM a JOIN (b JOIN c ON {condition}) ON 1"), Is.EqualTo("1"));
  }

  [TestCase(0)]
  [TestCase(1048576)]
  public void CorrelatedHashJoinRecomputesBuildKeysForEachOuterRow(int limit)
  {
    Exec("""
        CREATE TABLE offsets(x INTEGER);
        INSERT INTO offsets VALUES(1),(2),(NULL),(0),(1);
        CREATE TABLE a(k INTEGER); INSERT INTO a VALUES(1),(2),(3);
        CREATE TABLE b(k INTEGER); INSERT INTO b VALUES(1),(2);
        """);
    Session.QueryMemoryLimit = limit;
    const string sql = """
        SELECT (SELECT count(*) FROM a JOIN b ON a.k = b.k + o.x)
        FROM offsets o ORDER BY o.rowid
        """;
    Assert.That(Query(sql), Is.EqualTo("2\n1\n0\n2\n2"));
  }

  [Test]
  public void CorrelatedHashJoinCannotCacheAVolatileBuildKey()
  {
    Exec(JoinTables + "; CREATE TABLE offsets(x INTEGER); INSERT INTO offsets VALUES(1),(1),(1)");
    var calls = 0;
    Database.CreateFunction("next_key", 1, SqlType.Integer, a => SqlValue.Integer(a[0].Int64 + calls++), deterministic: false);
    Assert.That(Query("""
        SELECT (SELECT count(*) FROM l JOIN r ON l.k + o.x = next_key(r.k))
        FROM offsets o ORDER BY o.rowid
        """), Is.EqualTo("1\n0\n0"));
    Assert.That(calls, Is.EqualTo(3));
  }

  [TestCase("ON g.value=o.x")]
  [TestCase("ON g.value+limits.n=o.x+limits.n")]
  [TestCase("ON g.value=(SELECT o.x)")]
  [TestCase("ON TRUE WHERE g.value=o.x")]
  public void LateralJoinPredicatesReadTheEnclosingQuery(string predicate)
  {
    Exec("""
        CREATE TABLE offsets(x INTEGER); INSERT INTO offsets VALUES(1),(2),(3),(NULL);
        CREATE TABLE limits(n INTEGER); INSERT INTO limits VALUES(2);
        """);
    Assert.That(Query($"""
        SELECT (SELECT sum(g.value) FROM limits JOIN generate_series(1,limits.n) g {predicate})
        FROM offsets o ORDER BY o.rowid
        """), Is.EqualTo("1\n2\nNULL\nNULL"));
  }

  [Test]
  public void LateralLeftJoinKeepsArgumentAndPredicateScopesSeparate()
  {
    Exec("""
        CREATE TABLE offsets(x INTEGER); INSERT INTO offsets VALUES(1),(2),(3);
        CREATE TABLE limits(n INTEGER); INSERT INTO limits VALUES(1),(2);
        """);
    Assert.That(Query("""
        SELECT (SELECT count(*) FROM limits LEFT JOIN generate_series(o.x,limits.n) g ON g.value>=o.x)
        FROM offsets o ORDER BY o.rowid
        """), Is.EqualTo("3\n2\n2"));
  }

  [TestCase("NULL,2")]
  [TestCase("-2,NULL")]
  [TestCase("2,NULL,-1")]
  [TestCase("1,2,NULL")]
  public void ExplicitNullSeriesArgumentProducesNoRows(string arguments)
  {
    Assert.That(Query($"SELECT value FROM generate_series({arguments})"), Is.Empty);
  }

  [Test]
  public void ASeriesLimitStopsEvaluationAtTheLastRequestedRow()
  {
    Assert.That(Query("""
        SELECT abs(value) FROM generate_series(-9223372036854775807,-9223372036854775808,-1) LIMIT 1
        """), Is.EqualTo("9223372036854775807"));
    Assert.That(Query("""
        SELECT CASE WHEN value>2049 THEN abs(-9223372036854775808) ELSE value END
        FROM generate_series(1,5000) LIMIT 1 OFFSET 2048
        """), Is.EqualTo("2049"));
    // A selective consumer can request more rows after the initial hint.
    Assert.That(Query("SELECT value FROM generate_series(1,5000) WHERE value>4000 LIMIT 2"), Is.EqualTo("4001\n4002"));
  }

  [TestCase("ON CASE WHEN g.value>1 THEN abs(-9223372036854775808) ELSE g.value END <= l.n")]
  [TestCase("ON TRUE WHERE CASE WHEN g.value>1 THEN abs(-9223372036854775808) ELSE g.value END > 0")]
  public void ALateralSeriesSizesTheRightBatchForTheRemainingMatches(string predicate)
  {
    Exec("CREATE TABLE limits(n INTEGER); INSERT INTO limits VALUES(1),(2)");
    Assert.That(Query($"""
        SELECT g.value FROM limits l JOIN generate_series(1,l.n) g {predicate} LIMIT 2
        """), Is.EqualTo("1\n1"));
  }

  [Test]
  public void LateralSeriesCannotReuseThePreviousStopOrStepForNull()
  {
    Exec("""
        CREATE TABLE ranges(lo INTEGER, hi INTEGER, stride INTEGER);
        INSERT INTO ranges VALUES(1,3,1),(1,NULL,1),(1,3,NULL),(3,1,-1),(NULL,1,-1);
        """);
    Assert.That(Query("""
        SELECT r.rowid, count(g.value) FROM ranges r LEFT JOIN generate_series(r.lo,r.hi,r.stride) g
        GROUP BY r.rowid ORDER BY r.rowid
        """), Is.EqualTo("1|3\n2|0\n3|0\n4|3\n5|0"));
  }

  [Test]
  public void LimitedLateralJoinStopsBeforeReadingLaterBatches()
  {
    Exec("CREATE TABLE limits(n INTEGER); INSERT INTO limits VALUES(5000)");
    // A later batch would fail even though both consumers have enough rows.
    const string source = """
        FROM limits l JOIN generate_series(1,l.n) g ON TRUE
        WHERE CASE WHEN g.value>3000 THEN abs(-9223372036854775808) ELSE g.value END > 0
        """;
    Assert.That(Query("SELECT g.value " + source + " LIMIT 2"), Is.EqualTo("1\n2"));
    Assert.That(Query("SELECT EXISTS(SELECT 1 " + source + ")"), Is.EqualTo("1"));
    Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT count(*) " + source));
  }

  [Test]
  public void LateralLimitStopsBeforeOpeningTheNextFunctionAfterSeveralBatches()
  {
    Exec("CREATE TABLE limits(n INTEGER); INSERT INTO limits VALUES(2049),(-9223372036854775808)");
    Assert.That(Query("""
        SELECT g.value FROM limits l,generate_series(1,abs(l.n)) g LIMIT 1 OFFSET 2048
        """), Is.EqualTo("2049"));
  }

  [Test]
  public void LateralSeriesRestartsAfterAnEarlyResetAndStopsAtTheLimit()
  {
    Exec("CREATE TABLE starts(n INTEGER); INSERT INTO starts VALUES(5),(-9223372036854775808)");
    // The series has no stop. Fail promptly if it reads past the needed batches.
    using var q = Session.Prepare("""
        SELECT g.value FROM starts s, generate_series(abs(s.n)) g
        WHERE CASE WHEN g.value>5000 THEN abs(-9223372036854775808) ELSE 1 END
        LIMIT ?1
        """);
    foreach (var take in new[] { 1, 3000, 3 })
    {
      q.Bind(1, take);
      Assert.That(q.Step(), Is.True);
      Assert.That(q.GetInt64(0), Is.EqualTo(5));
      if (take != 1)
      {
        var count = 1;
        while (q.Step())
          ++count;
        Assert.That(count, Is.EqualTo(take));
      }
      q.Reset();
    }
  }

  [Test]
  public void LateralLeftJoinResumesPartialMatchesAndNullExtendsOnlyEmptyInputs()
  {
    Exec("CREATE TABLE limits(n INTEGER); INSERT INTO limits VALUES(1),(5000),(0),(2)");
    const string source = """
        FROM limits l LEFT JOIN generate_series(1,l.n) g ON g.value+l.n>2
        """;
    Assert.That(Query("SELECT l.n,count(*),count(g.value),sum(g.value) " + source + " GROUP BY l.n ORDER BY l.n"),
        Is.EqualTo("0|1|0|NULL\n1|1|0|NULL\n2|2|2|3\n5000|5000|5000|12502500"));
    Assert.That(Query("SELECT l.n,g.value " + source + " LIMIT 5 OFFSET 4999"),
        Is.EqualTo("5000|4999\n5000|5000\n0|NULL\n2|1\n2|2"));
    Assert.That(Query("""
        SELECT (SELECT g.value FROM limits l,generate_series(1,l.n) g
                WHERE g.value>=o.n LIMIT 1)
        FROM limits o ORDER BY o.rowid
        """), Is.EqualTo("1\n5000\n1\n2"));
  }

  [TestCase("RIGHT")]
  [TestCase("FULL")]
  public void OuterJoinsRejectAmbiguousKeysButAllowAlreadyMergedOrDerivedInputs(string kind)
  {
    Exec("CREATE TABLE a(k INTEGER); CREATE TABLE b(k INTEGER); CREATE TABLE c(k INTEGER); " +
         "INSERT INTO a VALUES(1); INSERT INTO b VALUES(1); INSERT INTO c VALUES(1)");
    Assert.That(() => Query($"SELECT * FROM a {kind} JOIN (b,c) USING(k)"),
        Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("ambiguous"));
    Assert.That(() => Query($"SELECT * FROM a NATURAL {kind} JOIN (b,c)"),
        Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("ambiguous"));
    Assert.That(() => Query($"SELECT * FROM a,b {kind} JOIN c USING(k)"),
        Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("ambiguous"));
    Assert.That(Query($"SELECT * FROM a {kind} JOIN (b JOIN c USING(k)) USING(k)"), Is.EqualTo("1"));
    Assert.That(Query($"SELECT * FROM a {kind} JOIN (SELECT * FROM b,c) USING(k)"), Is.EqualTo("1|1"));
    Assert.That(Query("SELECT * FROM a LEFT JOIN (b,c) USING(k)"), Is.EqualTo("1|1"));
  }

  [Test]
  public void UsingRequiresDistinctKeysAndPreservesValidMultiColumnJoins()
  {
    Exec("CREATE TABLE a(k INTEGER,v INTEGER); CREATE TABLE b(k INTEGER,v INTEGER); " +
         "INSERT INTO a VALUES(1,2),(1,3); INSERT INTO b VALUES(1,2)");
    Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT * FROM a JOIN b USING(k,k)"));
    Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT * FROM a FULL JOIN b USING(k,v,K)"));
    Assert.That(Query("SELECT * FROM a JOIN b USING(k,v)"), Is.EqualTo("1|2"));
    Assert.That(Query("SELECT * FROM a NATURAL FULL JOIN b ORDER BY v"), Is.EqualTo("1|2\n1|3"));
  }

  [Test]
  public void CompoundOrderMatchesQualifiedInputsBeforeTheirAliasesReplaceThem()
  {
    Exec("CREATE TABLE a(p INTEGER,q INTEGER); CREATE TABLE b(x INTEGER,y INTEGER); " +
         "INSERT INTO a VALUES(9,2),(1,7); INSERT INTO b VALUES(1,8),(7,2)");
    const string sql = "SELECT p PX,q QX FROM a UNION ALL SELECT x XX,y YX FROM b ORDER BY ";
    Assert.That(Query(sql + "b.x,QX"), Is.EqualTo("1|7\n1|8\n7|2\n9|2"));
    Assert.That(Query(sql + "a.q,XX"), Is.EqualTo("7|2\n9|2\n1|7\n1|8"));
    Assert.Throws<ZoneTreeSqlException>(() => Query(sql + "a.p, b.XX"));
  }

  [TestCase("ORDER BY 1", "EXCEPT")]
  [TestCase("LIMIT 1", "UNION ALL")]
  [TestCase("ORDER BY 1 LIMIT 2", "INTERSECT")]
  public void MisplacedCompoundClausesFailAtTheOperator(string clause, string op)
  {
    var prefix = $"SELECT 1 {clause} ";
    var error = Assert.Throws<SqlSyntaxException>(() => Query($"{prefix}{op} SELECT 2"));
    Assert.That(error.Position, Is.EqualTo(prefix.Length));
  }

  [TestCase("a.x, b.x")]
  [TestCase("a.x AS ax, b.x AS bx")]
  public void CompoundOrderSkipsAmbiguousSourcesAndFindsALaterAlias(string projection)
  {
    Exec("CREATE TABLE a(x INTEGER); CREATE TABLE b(x INTEGER); INSERT INTO a VALUES(1); INSERT INTO b VALUES(3)");
    var sql = $"SELECT {projection} FROM a,b UNION ALL SELECT 2,1";
    Assert.That(Query(sql + " AS x ORDER BY x LIMIT 1"), Is.EqualTo("2|1"));
    Assert.That(Query(sql + " AS x ORDER BY a.x LIMIT 1"), Is.EqualTo("1|3"));
    Assert.Throws<ZoneTreeSqlException>(() => Query(sql + " ORDER BY x"));
    Assert.That(Query("SELECT a.x AS x, b.x FROM a,b UNION ALL SELECT 2,1 AS x ORDER BY x LIMIT 1"),
        Is.EqualTo("1|3"));
  }
}
