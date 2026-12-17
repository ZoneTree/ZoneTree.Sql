using System.Diagnostics;
using System.Globalization;

namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>
/// Runs queries whose sorts, aggregates, joins, DISTINCT and set operations spill to disk
/// under a tiny memory limit, and compares them row by row with the same queries over the
/// same data without a limit.
/// </summary>
public sealed class SpillTests
{
  /// <summary>The limit spilling operators see: a few blocks of rows, so every input above a handful spills.</summary>
  const long Tiny = 16 * 1024;

  string temp;

  [SetUp]
  public void CreateTemp()
  {
    temp = Path.Combine(Path.GetTempPath(), "ztsql-spill-test-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(temp);
  }

  [TearDown]
  public void DeleteTemp()
  {
    if (Directory.Exists(temp))
      Directory.Delete(temp, true);
  }

  ZoneTreeSqlDatabase Open(long forcedLimit, bool parallel = false) => ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions
  {
    InMemory = true,
    MaxDegreeOfParallelism = parallel ? 4 : 1,
    ForceParallelPartitions = parallel ? 7 : 0,
    ForceQueryMemoryLimit = forcedLimit,
    TempDirectory = temp,
  });

  static void Fill(ZoneTreeSqlSession s, int rows = 3000)
  {
    s.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, g INTEGER, v INTEGER, r REAL, s TEXT, d DECIMAL(10, 2), big TEXT, b BOOLEAN)");
    s.Execute("CREATE TABLE u (id INTEGER PRIMARY KEY, k INTEGER, w TEXT, x INTEGER)");
    s.Execute("CREATE TABLE skew (id INTEGER PRIMARY KEY, k INTEGER, label TEXT)");
    var random = new Random(11);
    var words = new[] { "apple", "Apple", "APPLE", "banana", "cherry", "avocado", "Banana", "kiwi" };
    s.Execute("BEGIN");
    for (var i = 1; i <= rows; ++i)
    {
      object g = random.Next(12) == 0 ? null : random.Next(400);
      object v = random.Next(15) == 0 ? null : random.Next(1000) - 100;
      object r = random.Next(15) == 0 ? null : Math.Round(random.NextDouble() * 1000 - 200, 3);
      object w = random.Next(20) == 0 ? null : words[random.Next(words.Length)] + random.Next(40);
      object d = random.Next(9) == 0 ? null : (decimal)random.Next(10000) / 4;
      var big = new string((char)('a' + random.Next(26)), random.Next(50, 400)) + i.ToString(CultureInfo.InvariantCulture);
      object b = random.Next(10) == 0 ? null : random.Next(2) == 0;
      s.Execute("INSERT INTO t VALUES (?, ?, ?, ?, ?, ?, ?, ?)", i, g, v, r, w, d, big, b);
    }
    for (var i = 1; i <= rows / 2; ++i)
    {
      object k = random.Next(10) == 0 ? null : random.Next(500);
      object w = random.Next(10) == 0 ? null : words[random.Next(words.Length)] + random.Next(40);
      s.Execute("INSERT INTO u VALUES (?, ?, ?, ?)", i, k, w, random.Next(1000) - 100);
    }
    // One key with most of the rows: a partition no hash splits.
    for (var i = 1; i <= 1200; ++i)
      s.Execute("INSERT INTO skew VALUES (?, ?, ?)", i, i % 10 == 0 ? i : 7, "l" + (i % 13).ToString(CultureInfo.InvariantCulture));
    s.Execute("COMMIT");
  }

  /// <summary>The rows of a query as text, reals to every digit unless rounded for parallel sums.</summary>
  static List<string> Rows(ZoneTreeSqlSession s, string sql, bool sort, bool roundReals = false)
  {
    var rows = new List<string>();
    using var q = s.Prepare(sql);
    while (q.Step())
    {
      var cells = new string[q.ColumnCount];
      for (var c = 0; c < cells.Length; ++c)
      {
        var v = q.GetValue(c);
        cells[c] = v.IsNull ? "NULL"
            : v.Type == Types.SqlType.Real ? v.Double.ToString(roundReals ? "G9" : "R", CultureInfo.InvariantCulture)
            : v.ToString();
      }
      rows.Add(string.Join("|", cells));
    }
    if (sort)
      rows.Sort(StringComparer.Ordinal);
    return rows;
  }

  /// <summary>Runs each query with and without spilling and checks the results match, and that the spill happened and was cleaned up.</summary>
  void Compare(string[] queries, bool sort, bool parallel = false, bool expectSpill = true)
  {
    using var referenceDb = Open(0);
    using var spillDb = Open(Tiny, parallel);
    using var reference = referenceDb.OpenSession();
    using var spilled = spillDb.OpenSession();
    Fill(reference);
    Fill(spilled);
    foreach (var sql in queries)
    {
      var before = spillDb.SpillFiles;
      var expected = Rows(reference, sql, sort, parallel);
      var actual = Rows(spilled, sql, sort, parallel);
      Assert.That(actual, Is.EqualTo(expected), sql);
      if (expectSpill)
        Assert.That(spillDb.SpillFiles, Is.GreaterThan(before), "no spill: " + sql);
      Assert.That(Directory.EnumerateFiles(temp), Is.Empty, "spill files left: " + sql);
    }
  }

  static readonly string[] SortQueries =
  [
    "SELECT id, g, v FROM t ORDER BY g",
    "SELECT id, g, v FROM t ORDER BY g DESC",
    "SELECT id, v, r FROM t ORDER BY v DESC, r NULLS FIRST",
    "SELECT id, s FROM t ORDER BY s COLLATE NOCASE NULLS LAST, id DESC",
    "SELECT id, s FROM t ORDER BY s NULLS FIRST",
    "SELECT id, d, b FROM t ORDER BY b DESC NULLS LAST, d",
    "SELECT id, big FROM t ORDER BY big DESC",
    "SELECT id, length(big), s FROM t ORDER BY substr(big, 1, 1), s",
    "SELECT id, v FROM t ORDER BY v % 7, v LIMIT 200000 OFFSET 13",
    "SELECT id, v FROM t ORDER BY v LIMIT 150000 OFFSET 2990",
    "SELECT t.id, u.w FROM t JOIN u ON u.k = t.g ORDER BY u.w, t.id DESC",
    "SELECT g, count(*) AS c FROM t GROUP BY g ORDER BY c DESC, g",
  ];

  [Test]
  public void SortsMatchInMemoryIncludingTies() => Compare(SortQueries, sort: false);

  static readonly string[] AggregateQueries =
  [
    "SELECT g, count(*), count(v), sum(v), total(r), sum(r), avg(r), avg(v), min(v), max(v), min(r), max(r) FROM t GROUP BY g",
    "SELECT g, sum(d), avg(d), min(d), max(d), min(s), max(s), min(s COLLATE NOCASE), max(b), any_value(g) FROM t GROUP BY g",
    "SELECT g, group_concat(s), group_concat(v, ';'), string_agg(s, '+') FROM t GROUP BY g",
    "SELECT g, v, max(id), s FROM t GROUP BY g",
    "SELECT g, group_concat(s ORDER BY v DESC NULLS LAST, id), group_concat(DISTINCT s COLLATE NOCASE ORDER BY id DESC) FILTER (WHERE b) FROM t GROUP BY g",
    "SELECT g, json_group_array(CASE WHEN b THEN json_array(id) ELSE s END ORDER BY id) FROM t GROUP BY g",
    "SELECT g, json_group_array(v), json_group_object(s, v) FROM t WHERE s IS NOT NULL GROUP BY g",
    "SELECT g, count(DISTINCT s), count(DISTINCT s COLLATE NOCASE), sum(DISTINCT v) FROM t GROUP BY g",
    "SELECT g, count(DISTINCT v), avg(DISTINCT v) FROM t GROUP BY g",
    "SELECT g, count(*) FILTER (WHERE v > 50), sum(v) FILTER (WHERE s LIKE 'a%'), group_concat(s) FILTER (WHERE b) FROM t GROUP BY g",
    "SELECT s COLLATE NOCASE, count(*), sum(v) FROM t GROUP BY s COLLATE NOCASE",
    "SELECT g, v % 5, b, count(*), max(big) FROM t GROUP BY g, v % 5, b",
    "SELECT length(big), count(*), max(big) FROM t GROUP BY length(big)",
    "SELECT g, count(*) FROM t GROUP BY g HAVING count(*) > 8",
    "SELECT id % 1000, sum(v) FROM t GROUP BY id % 1000",
    "SELECT count(*), count(DISTINCT g), sum(v), group_concat(s) FROM t",
  ];

  [Test]
  public void AggregatesMatchInMemory() => Compare(AggregateQueries[..^1], sort: false);

  [Test]
  public void UngroupedAggregatesDoNotSpill() => Compare(AggregateQueries[^1..], sort: false, expectSpill: false);

  static readonly string[] JoinQueries =
  [
    "SELECT t.id, u.id FROM t JOIN u ON u.k = t.g",
    "SELECT t.id, u.id, u.w FROM t LEFT JOIN u ON u.k = t.g",
    "SELECT t.id, u.id FROM t RIGHT JOIN u ON u.k = t.g",
    "SELECT t.id, u.id FROM t FULL JOIN u ON u.k = t.g",
    "SELECT t.id, u.id FROM t JOIN u ON u.k = t.g AND u.x < t.v",
    "SELECT t.id, u.id FROM t LEFT JOIN u ON u.k = t.g AND u.x < t.v",
    "SELECT t.id, u.w FROM t LEFT JOIN u ON u.k = t.g AND u.x > 0 AND length(u.w) < t.v",
    "SELECT t.id, u.id FROM t FULL JOIN u ON u.k = t.g AND u.x > t.v",
    "SELECT t.id, u.id FROM t JOIN u ON u.w = t.s",
    "SELECT t.id, u.id FROM t JOIN u ON u.w = t.s COLLATE NOCASE AND u.k % 3 = t.g % 3",
    "SELECT a.id, b.id FROM skew a JOIN skew b ON a.k = b.k WHERE a.id < 300",
    "SELECT a.id, b.id FROM skew a LEFT JOIN skew b ON a.k = b.k AND b.id % 7 = a.id % 7",
    "SELECT a.id, b.id FROM skew a FULL JOIN skew b ON a.k = b.k + 1",
    "SELECT t.id, s.id FROM t RIGHT JOIN skew s ON s.k = t.g",
  ];

  [Test]
  public void JoinsMatchInMemory() => Compare(JoinQueries, sort: true);

  [TestCase(12000, true)]
  [TestCase(25000, false)]
  public void HashJoinChargesComputedTextAndItsEncodedLookupKeys(long limit, bool spills)
  {
    using var db = Open(limit);
    using var s = db.OpenSession();
    s.Execute("CREATE TABLE l(k INTEGER); CREATE TABLE r(k INTEGER)");
    s.Execute("INSERT INTO l SELECT value FROM generate_series(1,11)");
    s.Execute("INSERT INTO r SELECT value FROM generate_series(1,10)");
    // Both the stored key vectors and the distinct dictionary keys hold
    // about 10 KB. Neither input contains a text column.
    Assert.That(s.ExecuteScalar("""
        SELECT sum(coalesce(r.k,-1)) FROM l LEFT JOIN r
        ON repeat('x',1000+l.k)=repeat('x',1000+r.k)
        """), Is.EqualTo(54));
    Assert.That(db.SpillFiles > 0, Is.EqualTo(spills));
    Assert.That(Directory.EnumerateFiles(temp), Is.Empty);
  }

  static readonly string[] DistinctAndSetQueries =
  [
    "SELECT DISTINCT g, s FROM t",
    "SELECT DISTINCT s COLLATE NOCASE FROM t",
    "SELECT DISTINCT v % 50, b FROM t",
    "SELECT DISTINCT substr(big, 1, 2), g FROM t",
    "SELECT g FROM t UNION SELECT k FROM u",
    "SELECT s, g FROM t UNION SELECT w, k FROM u",
    "SELECT g FROM t UNION ALL SELECT k FROM u",
    "SELECT g FROM t INTERSECT SELECT k FROM u",
    "SELECT g, v % 3 FROM t EXCEPT SELECT k, x % 3 FROM u",
    "SELECT s FROM t EXCEPT SELECT w FROM u",
    "SELECT v FROM t INTERSECT SELECT x FROM u",
    "SELECT id % 700 FROM t EXCEPT SELECT id FROM u WHERE id % 2 = 0",
  ];

  [Test]
  public void DistinctAndSetOperationsMatchInMemoryInOrder() => Compare(DistinctAndSetQueries, sort: false, expectSpill: false);

  [Test]
  public void DistinctAndSetOperationsSpill()
  {
    // Each of these holds more rows than the tiny limit.
    Compare(["SELECT DISTINCT g, s FROM t", "SELECT s, g FROM t UNION SELECT w, k FROM u", "SELECT g, v % 3 FROM t EXCEPT SELECT k, x % 3 FROM u",
        "SELECT id % 1400 FROM t INTERSECT SELECT id FROM u"], sort: false);
  }

  [Test]
  public void SetOperationsWithASmallRightSideSpillTheirLeftRows()
  {
    // The right side fits; the left side's distinct rows do not, and only those that pass may spill.
    Compare(["SELECT id % 1000, id % 7 FROM t EXCEPT SELECT k, x % 7 FROM u WHERE k < 40"], sort: false);
    Compare(["SELECT id % 1000, id % 7 FROM t INTERSECT SELECT k, x % 7 FROM u WHERE k < 40",
        "SELECT s, id % 900 FROM t INTERSECT SELECT w, k FROM u WHERE k < 30"], sort: false, expectSpill: false);
  }

  static readonly string[] WindowQueries =
  [
    "SELECT id, row_number() OVER (PARTITION BY g ORDER BY v) FROM t",
    "SELECT id, sum(v) OVER (PARTITION BY g ORDER BY id ROWS BETWEEN 2 PRECEDING AND CURRENT ROW) FROM t",
    "SELECT id, rank() OVER (PARTITION BY s COLLATE NOCASE ORDER BY g DESC NULLS LAST) FROM t",
    "SELECT id, dense_rank() OVER (PARTITION BY b, v % 3 ORDER BY r) FROM t",
    "SELECT id, lag(v) OVER (PARTITION BY g ORDER BY r), id FROM t",
    "SELECT id, lead(s, 2, 'none') OVER (PARTITION BY v % 17 ORDER BY id DESC) FROM t",
    "SELECT id, ntile(3) OVER (PARTITION BY g ORDER BY big) FROM t",
    "SELECT id, first_value(big) OVER (PARTITION BY g ORDER BY v ROWS BETWEEN 1 PRECEDING AND 1 FOLLOWING) FROM t",
    "SELECT id, sum(r) OVER (PARTITION BY g ORDER BY v RANGE BETWEEN 50 PRECEDING AND CURRENT ROW) FROM t",
    "SELECT id, count(*) OVER (PARTITION BY g ORDER BY r DESC RANGE BETWEEN 2.5 PRECEDING AND 0.25 FOLLOWING) FROM t",
    "SELECT id, count(*) FILTER (WHERE v > 0) OVER (PARTITION BY g) FROM t",
    "SELECT id, sum(abs(v)) FILTER (WHERE v < 0) OVER (PARTITION BY g ORDER BY id ROWS 2 PRECEDING) FROM t",
    "SELECT id, group_concat(s) OVER (PARTITION BY g ORDER BY id) FROM t",
    "SELECT id, json_group_array(CASE WHEN b THEN json_array(id) ELSE s END) OVER (PARTITION BY g ORDER BY id ROWS 1 PRECEDING) FROM t",
    "SELECT g, count(*), rank() OVER (ORDER BY count(*) DESC) FROM t GROUP BY g",
    "SELECT DISTINCT g, max(v) OVER (PARTITION BY g) FROM t",
  ];

  [Test]
  public void SpilledWindowsReleaseTextResultsBeforeTheNextPartition()
  {
    using var db = Open(0);
    using var s = db.OpenSession();
    const string sql = """
        SELECT group_concat(repeat('x',40)) OVER (PARTITION BY value%16 ORDER BY value)
        FROM generate_series(1,128)
        """;
    var expected = Rows(s, sql, sort: false);
    s.QueryMemoryLimit = 4096;
    Assert.That(Rows(s, sql, sort: false), Is.EqualTo(expected));
    Assert.That(db.SpillFiles, Is.Positive);
    Assert.That(Directory.EnumerateFiles(temp), Is.Empty);
  }

  [Test]
  public void ParallelWindowPartitionsShareTheResultBudget()
  {
    using var db = Open(0, parallel: true);
    using var s = db.OpenSession();
    const string sql = """
        SELECT group_concat(repeat('x',40)) OVER (PARTITION BY value%8 ORDER BY value)
        FROM generate_series(1,64)
        """;
    s.QueryMemoryLimit = 10240;
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Rows(s, sql, sort: false)).Code,
        Is.EqualTo(ZoneTreeSqlErrorCode.NoMem));
    Assert.That(db.SpillFiles, Is.Zero);
    s.QueryMemoryLimit = 32768;
    Assert.That(Rows(s, sql, sort: false), Has.Count.EqualTo(64));
  }

  [Test]
  public void OneBatchWindowsCheckThePartitionLimitAndSpillSmallerPartitions()
  {
    using var db = Open(0);
    using var s = db.OpenSession();
    const string sql = "SELECT value,row_number() OVER (PARTITION BY value%16 ORDER BY value DESC) FROM generate_series(1,128)";
    var expected = Rows(s, sql, sort: false);
    s.QueryMemoryLimit = 1024;
    var before = db.SpillFiles;
    Assert.That(Rows(s, sql, sort: false), Is.EqualTo(expected));
    Assert.That(db.SpillFiles, Is.GreaterThan(before));
    Assert.That(Directory.EnumerateFiles(temp), Is.Empty);
  }

  [TestCase("")]
  [TestCase("PARTITION BY value%1")]
  public void OneBatchCannotBypassTheWindowPartitionLimit(string partition)
  {
    using var db = Open(0);
    using var s = db.OpenSession();
    s.QueryMemoryLimit = 1024;
    var sql = $"SELECT row_number() OVER ({partition} ORDER BY value) FROM generate_series(1,128)";
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Rows(s, sql, sort: false)).Code,
        Is.EqualTo(ZoneTreeSqlErrorCode.NoMem));
    Assert.That(Directory.EnumerateFiles(temp), Is.Empty);
    s.QueryMemoryLimit = 0;
    Assert.That(Rows(s, sql, sort: false), Has.Count.EqualTo(128));
  }

  [Test]
  public void WindowsSpillAndMatchInMemory() => Compare(WindowQueries, sort: false);

  [Test]
  public void InterruptedWindowReleasesRunsAndStopsItsPartition([Values] bool parallel)
  {
    using var db = Open(parallel ? 0 : Tiny, parallel);
    using var s = db.OpenSession();
    var steps = 0;
    db.CreateAggregate<long>("stop_window", 1, Types.SqlType.Integer, () => 0, (n, _) =>
    {
      if (++steps == 1)
        s.Interrupt();
      return n + 1;
    }, Types.SqlValue.Integer);
    // One partition takes either the parallel or the spilled path.
    const string sql = """
        SELECT stop_window(value) OVER (PARTITION BY value%1 ORDER BY value ROWS 256 PRECEDING)
        FROM generate_series(1,512)
        """;
    var error = Assert.Throws<ZoneTreeSqlException>(() => s.ExecuteScalar(sql));
    Assert.That(error.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Interrupt));
    Assert.That(steps, Is.InRange(1, 2048));
    Assert.That(db.SpillFiles > 0, Is.EqualTo(!parallel));
    Assert.That(Directory.EnumerateFiles(temp), Is.Empty);
    Assert.That(s.ExecuteScalar("SELECT 1"), Is.EqualTo(1));
  }

  [Test]
  public void SeveralWindowsOverSpilledInputsMatchInMemory() => Compare(
  [
    "SELECT id, row_number() OVER (PARTITION BY g ORDER BY v), sum(v) OVER (ORDER BY id) FROM t",
    "SELECT g, count(*), rank() OVER (ORDER BY count(*) DESC), sum(count(*)) OVER (PARTITION BY g % 5) FROM t GROUP BY g",
  ], sort: false, expectSpill: false);

  [Test]
  public void CorrelatedSubqueriesSpillOnEveryRun() => Compare(
  [
    "SELECT id, (SELECT count(*) FROM (SELECT DISTINCT t2.g, t2.s FROM t t2 WHERE t2.v > t.v)) FROM t WHERE id % 250 = 0",
    "SELECT id, (SELECT group_concat(g) FROM (SELECT g FROM t t2 WHERE t2.v < t.v ORDER BY big LIMIT 150000)) FROM t WHERE id % 400 = 0",
    // Keep enough build rows for the join itself to spill. A correlated
    // IN no longer holds the preceding outer row's keys during the build.
    "SELECT id FROM t WHERE v IN (SELECT u.x FROM u JOIN t t3 ON t3.g = u.k WHERE t3.id % 11 = t.id % 11) AND id % 100 = 0",
  ], sort: false);

  [Test]
  public void StatementsThatWriteFromSpillingQueries()
  {
    using var referenceDb = Open(0);
    using var spillDb = Open(Tiny);
    using var reference = referenceDb.OpenSession();
    using var spilled = spillDb.OpenSession();
    foreach (var s in new[] { reference, spilled })
    {
      Fill(s);
      s.Execute("CREATE TABLE copy (n INTEGER PRIMARY KEY, id INTEGER, big TEXT)");
      s.Execute("CREATE TABLE totals (g INTEGER, c INTEGER, list TEXT)");
      s.Execute("INSERT INTO copy SELECT row_number() OVER (ORDER BY big), id, big FROM t");
      s.Execute("INSERT INTO totals SELECT g, count(*), group_concat(s) FROM t GROUP BY g");
      s.Execute("UPDATE copy SET big = (SELECT max(t.s) FROM t WHERE t.g = copy.id % 400) WHERE n % 3 = 0");
      s.Execute("DELETE FROM copy WHERE id IN (SELECT DISTINCT t.id FROM t JOIN u ON u.k = t.g WHERE u.x > 500)");
    }
    foreach (var sql in new[] { "SELECT * FROM copy ORDER BY n", "SELECT * FROM totals ORDER BY rowid" })
      Assert.That(Rows(spilled, sql, sort: false), Is.EqualTo(Rows(reference, sql, sort: false)), sql);
    Assert.That(spillDb.SpillFiles, Is.GreaterThan(0));
    Assert.That(Directory.EnumerateFiles(temp), Is.Empty);
  }

  [Test]
  public void CreateTableAsAndCreateIndexSpill([Values] bool parallel)
  {
    using var referenceDb = Open(0, parallel);
    using var spillDb = Open(Tiny, parallel);
    using var reference = referenceDb.OpenSession();
    using var spilled = spillDb.OpenSession();
    Fill(reference);
    Fill(spilled);
    string[] statements =
    [
      "CREATE TABLE sorted AS SELECT g, count(*) AS c, max(big) AS m FROM t GROUP BY g ORDER BY m DESC",
      "CREATE INDEX t_big ON t (big)",
      "CREATE UNIQUE INDEX t_s_id ON t (s, id)",
      "CREATE INDEX t_g ON t (g DESC, v) WHERE v > 0",
    ];
    foreach (var sql in statements)
    {
      reference.Execute(sql);
      var before = spillDb.SpillFiles;
      spilled.Execute(sql);
      Assert.That(spillDb.SpillFiles, Is.GreaterThan(before), "no spill: " + sql);
      Assert.That(Directory.EnumerateFiles(temp), Is.Empty, "spill files left: " + sql);
    }
    foreach (var sql in new[]
    {
      "SELECT * FROM sorted ORDER BY rowid",
      "SELECT big, id FROM t INDEXED BY t_big ORDER BY big",
      "SELECT s, id FROM t INDEXED BY t_s_id ORDER BY s, id",
      "SELECT g, v, id FROM t INDEXED BY t_g WHERE v > 0 ORDER BY g DESC, v",
      "PRAGMA integrity_check",
    })
      Assert.That(Rows(spilled, sql, sort: false), Is.EqualTo(Rows(reference, sql, sort: false)), sql);
    // Two equal values that land in different runs still fail a unique index, and its runs go.
    foreach (var s in new[] { reference, spilled })
      s.Execute("UPDATE t SET s = 'twin' WHERE id IN (5, 2995)");
    var expected = Assert.Throws<ZoneTreeSqlException>(() => reference.Execute("CREATE UNIQUE INDEX t_s ON t (s)"));
    var e = Assert.Throws<ZoneTreeSqlException>(() => spilled.Execute("CREATE UNIQUE INDEX t_s ON t (s)"));
    Assert.That((e.Code, e.Message), Is.EqualTo((expected.Code, expected.Message)));
    Assert.That(Directory.EnumerateFiles(temp), Is.Empty);
  }

  [Test]
  public void CreateIndexSpillsUnderTheSessionsLimit()
  {
    using var db = Open(0);
    using var s = db.OpenSession();
    s.Execute("CREATE TABLE big (id INTEGER PRIMARY KEY, s TEXT)");
    s.Execute("INSERT INTO big SELECT value, 'key-' || ((value * 7919) % 45000) FROM generate_series(1, 40000)");
    s.QueryMemoryLimit = 256 * 1024;
    var before = db.SpillFiles;
    s.Execute("CREATE INDEX big_s ON big (s)");
    s.Execute("CREATE TABLE copy AS SELECT s, count(*) AS n FROM big GROUP BY s ORDER BY s");
    Assert.That(db.SpillFiles, Is.GreaterThan(before));
    s.QueryMemoryLimit = 0;
    Assert.That(Rows(s, "PRAGMA integrity_check", sort: false), Is.EqualTo(new[] { "ok" }));
    Assert.That(Rows(s, "SELECT count(*), count(DISTINCT s), min(s), max(s) FROM big INDEXED BY big_s WHERE s > ''", sort: false),
        Is.EqualTo(Rows(s, "SELECT count(*), count(DISTINCT s), min(s), max(s) FROM big NOT INDEXED", sort: false)));
    Assert.That(Rows(s, "SELECT count(*), sum(n) FROM copy", sort: false), Is.EqualTo(new[] { "40000|40000" }));
    Assert.That(Directory.EnumerateFiles(temp), Is.Empty);
  }

  [Test]
  public void APreparedStatementSpillsOnEveryExecution()
  {
    using var db = Open(Tiny);
    using var s = db.OpenSession();
    Fill(s);
    using var q = s.Prepare("SELECT g, count(*), max(big) FROM t WHERE v > ?1 GROUP BY g ORDER BY 3 DESC, 1");
    List<string> Run(int v)
    {
      q.Reset();
      q.Bind(1, v);
      var rows = new List<string>();
      while (q.Step())
        rows.Add(q.GetValue(0) + "|" + q.GetValue(1) + "|" + q.GetValue(2));
      return rows;
    }
    var first = Run(100);
    var before = db.SpillFiles;
    Assert.That(Run(500), Has.Count.GreaterThan(0));
    Assert.That(Run(100), Is.EqualTo(first));
    Assert.That(db.SpillFiles, Is.GreaterThan(before));
    Assert.That(Directory.EnumerateFiles(temp), Is.Empty);
  }

  [Test]
  public void ParallelAggregateReleasesPartitionsAndResultsBeforeTheNextBranch([Values] bool spill)
  {
    using var db = Open(0, parallel: true);
    using var s = db.OpenSession();
    s.Execute("CREATE TABLE t(id INTEGER PRIMARY KEY,n INTEGER); INSERT INTO t SELECT value,value%3 FROM generate_series(1,140)");
    var sql = $"""
        SELECT count(*) FROM t GROUP BY {(spill ? "id" : "n")}
        UNION ALL SELECT value FROM (SELECT value FROM generate_series(1,60) ORDER BY value DESC LIMIT 60)
        """;
    var expected = Rows(s, sql, sort: true);
    s.QueryMemoryLimit = 2500;
    Assert.That(Rows(s, sql, sort: true), Is.EqualTo(expected));
    Assert.That(db.SpillFiles > 0, Is.EqualTo(spill));
    Assert.That(Directory.EnumerateFiles(temp), Is.Empty);
  }

  [Test]
  public void ParallelDistinctAggregateEnforcesTheLimitAfterMerging([Values] bool grouped, [Values] bool collated)
  {
    using var db = Open(0, parallel: true);
    using var s = db.OpenSession();
    s.Execute("""
        CREATE TABLE t(id INTEGER PRIMARY KEY, name TEXT COLLATE NOCASE);
        INSERT INTO t SELECT value, repeat('x',40)||value FROM generate_series(1,28);
        """);
    // Each partition fits on its own. The merged DISTINCT set must include
    // the original text as well as each collation key.
    s.QueryMemoryLimit = collated ? 3700 : 1024;
    var key = collated ? "name" : "id";
    var group = grouped ? " GROUP BY id%1" : "";
    var sql = $"SELECT count(*), count(DISTINCT {key}) FROM t{group}";
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Rows(s, sql, sort: false)).Code,
        Is.EqualTo(ZoneTreeSqlErrorCode.NoMem));
    Assert.That(Rows(s, $"SELECT count(*), count(DISTINCT id%4) FROM t{group}", sort: false),
        Is.EqualTo(new[] { "28|4" }));
    s.QueryMemoryLimit = 8192;
    Assert.That(Rows(s, sql, sort: false), Is.EqualTo(new[] { "28|28" }));
  }

  [Test]
  public void ParallelAggregateChargesOnlyMergedGroupsDuringOutput()
  {
    using var db = Open(0, parallel: true);
    using var s = db.OpenSession();
    s.Execute("CREATE TABLE t(id INTEGER PRIMARY KEY,n INTEGER); INSERT INTO t SELECT value,value%3 FROM generate_series(1,140)");
    // Seven partials with three groups each fit. Only three groups survive the merge.
    s.QueryMemoryLimit = 1900;
    Assert.That(Rows(s, "SELECT count(*) AS c FROM t GROUP BY n ORDER BY c LIMIT 3", sort: false),
        Is.EqualTo(new[] { "46", "47", "47" }));
    Assert.That(db.SpillFiles, Is.Zero);
  }

  [Test]
  public void SortedLimitRunsOnceAndCanSkipSerialOrParallelWork([Values] bool parallel)
  {
    using var db = Open(0, parallel);
    using var s = db.OpenSession();
    s.Execute("""
        CREATE TABLE t(id INTEGER PRIMARY KEY,n INTEGER);
        INSERT INTO t SELECT value,value FROM generate_series(1,100);
        INSERT INTO t VALUES (101,-9223372036854775808)
        """);
    var calls = 0;
    db.CreateFunction("take_rows", 1, Types.SqlType.Integer, args =>
    {
      ++calls;
      return args[0];
    });
    using var query = s.Prepare("SELECT n FROM t ORDER BY n DESC LIMIT take_rows(?1) OFFSET ?2");
    foreach (var take in new[] { 0, 1, 0, 2 })
    {
      query.Bind(1, take);
      query.Bind(2, take == 0 ? null : 1);
      for (var i = 0; i < take; ++i)
      {
        Assert.That(query.Step(), Is.True);
        Assert.That(query.GetValue(0).Int64, Is.EqualTo(99 - i));
      }
      Assert.That(query.Step(), Is.False);
      query.Reset();
    }
    Assert.That(calls, Is.EqualTo(4));
    Assert.That(Rows(s, "SELECT n FROM t ORDER BY abs(n) LIMIT 0", sort: false), Is.Empty);
    Assert.Throws<ZoneTreeSqlException>(() => Rows(s, "SELECT n FROM t ORDER BY abs(n) LIMIT 1", sort: false));
  }

  [Test]
  public void ParallelSortReleasesEveryRunBeforeTheNextBranch([Values] bool top)
  {
    using var db = Open(0, parallel: true);
    using var s = db.OpenSession();
    s.Execute("CREATE TABLE t(id INTEGER PRIMARY KEY,n INTEGER); INSERT INTO t SELECT value,141-value FROM generate_series(1,140)");
    var sql = $"""
        SELECT n FROM (SELECT n FROM t ORDER BY n {(top ? "LIMIT 20" : "")})
        UNION ALL SELECT n FROM (SELECT n FROM t ORDER BY n DESC LIMIT 20)
        """;
    var expected = Rows(s, sql, sort: false);
    s.QueryMemoryLimit = 6000;
    Assert.That(Rows(s, sql, sort: false), Is.EqualTo(expected));
  }

  [Test]
  public void ParallelSortsMatchSerial() => Compare(SortQueries, sort: false, parallel: true);

  [Test]
  public void ParallelAggregatesMatchSerial() => Compare(AggregateQueries[..2].Concat(AggregateQueries[4..12]).ToArray(), sort: true, parallel: true);

  [Test]
  public void ParallelJoinsMatchSerial() => Compare(JoinQueries, sort: true, parallel: true, expectSpill: false);

  [Test]
  public void ParallelDistinctAndSetsMatchSerial() => Compare(DistinctAndSetQueries, sort: true, parallel: true, expectSpill: false);

  [Test]
  public void ARealLimitSpillsWhatCanSpillAndFailsTheRestCleanly()
  {
    using var db = Open(0);
    using var s = db.OpenSession();
    Fill(s);
    var expected = Rows(s, "SELECT id, big FROM t ORDER BY big", sort: false);
    var groups = Rows(s, "SELECT g, count(*), sum(v) FROM t GROUP BY g", sort: false);
    var windows = Rows(s, "SELECT id, big, row_number() OVER (PARTITION BY id % 500 ORDER BY big) FROM t", sort: false);
    s.QueryMemoryLimit = 64 * 1024;
    var before = db.SpillFiles;
    Assert.That(Rows(s, "SELECT id, big FROM t ORDER BY big", sort: false), Is.EqualTo(expected));
    Assert.That(Rows(s, "SELECT g, count(*), sum(v) FROM t GROUP BY g", sort: false), Is.EqualTo(groups));
    Assert.That(Rows(s, "SELECT id, big, row_number() OVER (PARTITION BY id % 500 ORDER BY big) FROM t", sort: false), Is.EqualTo(windows));
    Assert.That(db.SpillFiles, Is.GreaterThan(before));
    // A window's partition stays in memory whole: one partition of every row does not fit.
    var e = Assert.Throws<ZoneTreeSqlException>(() => Rows(s, "SELECT id, row_number() OVER (ORDER BY big) FROM t", sort: false));
    Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.NoMem));
    Assert.That((int)e.Code, Is.EqualTo(7));
    Assert.That(e.Message, Is.EqualTo("query memory limit exceeded: 65536 bytes"));
    // So does a materialized CTE, an IN set, and a nested loop's right side.
    foreach (var sql in new[]
    {
      "WITH m AS MATERIALIZED (SELECT big FROM t) SELECT count(*) FROM m",
      "SELECT count(*) FROM t WHERE big IN (SELECT big FROM t WHERE id % 2 = 0)",
      "SELECT count(*) FROM u, t WHERE length(t.big) > u.x * 1000",
    })
    {
      e = Assert.Throws<ZoneTreeSqlException>(() => Rows(s, sql, sort: false), sql);
      Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.NoMem), sql);
    }
    Assert.That(Directory.EnumerateFiles(temp), Is.Empty);
    // The session goes on, and without a limit the same statements run.
    s.QueryMemoryLimit = 0;
    Assert.That(Rows(s, "SELECT count(*) FROM (SELECT id, row_number() OVER (ORDER BY big) FROM t)", sort: false), Is.EqualTo(new[] { "3000" }));
  }

  [Test]
  public void LargerInputsUnderARealLimit()
  {
    using var db = Open(0, parallel: true);
    using var s = db.OpenSession();
    s.Execute("CREATE TABLE big (id INTEGER PRIMARY KEY, g INTEGER, s TEXT, r REAL)");
    s.Execute("INSERT INTO big SELECT value, value % 7919, 'key-' || ((value * 7919) % 45000), (value % 1000) / 7.0 FROM generate_series(1, 60000)");
    string[] queries =
    [
      "SELECT id, s FROM big ORDER BY s, id DESC",
      "SELECT id, g FROM big ORDER BY g DESC LIMIT 120000 OFFSET 100",
      "SELECT s, count(*), sum(id), group_concat(id) FROM big GROUP BY s",
      "SELECT g, s, count(*) FROM big GROUP BY g, s",
      "SELECT DISTINCT g % 3000, s FROM big",
      "SELECT count(*), sum(a.id), sum(b.r) FROM big a JOIN big b ON a.s = b.s",
      "SELECT count(*), sum(a.id) FROM big a LEFT JOIN big b ON a.g = b.id + 3",
      "SELECT s FROM big EXCEPT SELECT s FROM big WHERE id % 3 = 0",
      "SELECT s FROM big INTERSECT SELECT s FROM big WHERE id % 5 = 0",
      "SELECT s, g FROM big UNION SELECT s, g + 1 FROM big",
    ];
    // Parallel aggregates come out in no particular order, and a join that spills runs serially, summing in another order.
    static bool Ordered(string sql) => sql.Contains("ORDER BY", StringComparison.Ordinal);
    var expected = queries.Select(q => Rows(s, q, sort: !Ordered(q), roundReals: true)).ToList();
    s.QueryMemoryLimit = 512 * 1024;
    for (var i = 0; i < queries.Length; ++i)
    {
      var before = db.SpillFiles;
      Assert.That(Rows(s, queries[i], sort: !Ordered(queries[i]), roundReals: true), Is.EqualTo(expected[i]), queries[i]);
      Assert.That(db.SpillFiles, Is.GreaterThan(before), "no spill: " + queries[i]);
    }
    Assert.That(Directory.EnumerateFiles(temp), Is.Empty);
  }

  [Test]
  public void ReturningAndDeletedRowsAreReserved()
  {
    using var db = Open(0);
    using var s = db.OpenSession();
    Fill(s);
    s.Execute("CREATE TABLE copy (id INTEGER PRIMARY KEY, big TEXT)");
    s.QueryMemoryLimit = 32 * 1024;
    var e = Assert.Throws<ZoneTreeSqlException>(() => Rows(s, "INSERT INTO copy SELECT id, big FROM t RETURNING big", sort: false));
    Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.NoMem));
    // A DELETE holds the rows it deletes until its scan ends.
    e = Assert.Throws<ZoneTreeSqlException>(() => s.Execute("DELETE FROM t WHERE id > 10"));
    Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.NoMem));
    s.QueryMemoryLimit = 0;
    Assert.That(Rows(s, "SELECT count(*) FROM copy", sort: false), Is.EqualTo(new[] { "0" }));
    Assert.That(Rows(s, "SELECT count(*) FROM t", sort: false), Is.EqualTo(new[] { "3000" }));
  }

  [Test]
  public void ReturningNullDoesNotChargeThePreviousRowsPayloadAgain()
  {
    using var db = Open(0);
    using var s = db.OpenSession();
    s.Execute("CREATE TABLE t(x TEXT)");
    s.QueryMemoryLimit = 12 * 1024;
    var rows = Rows(s, "INSERT INTO t VALUES(repeat('x',8192)),(NULL) RETURNING x", sort: false);
    Assert.That(rows, Is.EqualTo(new[] { new string('x', 8192), "NULL" }));
    var error = Assert.Throws<ZoneTreeSqlException>(() =>
        Rows(s, "INSERT INTO t VALUES(repeat('x',8192)),(NULL),(repeat('y',8192)) RETURNING x", sort: false));
    Assert.That(error.Code, Is.EqualTo(ZoneTreeSqlErrorCode.NoMem));
    Assert.That(s.ExecuteScalar("SELECT count(*) FROM t"), Is.EqualTo(2));
  }

  [Test]
  public void PragmaAndSessionLimit()
  {
    using var db = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { InMemory = true, QueryMemoryLimit = 1 << 20 });
    using var s = db.OpenSession();
    Assert.That(s.QueryMemoryLimit, Is.EqualTo(1 << 20));
    Assert.That(s.ExecuteScalar("PRAGMA query_memory_limit"), Is.EqualTo(1L << 20));
    s.Execute("PRAGMA query_memory_limit = 268435456");
    Assert.That(s.QueryMemoryLimit, Is.EqualTo(268435456));
    Assert.That(s.ExecuteScalar("PRAGMA query_memory_limit"), Is.EqualTo(268435456L));
    s.Execute("PRAGMA query_memory_limit = 0");
    Assert.That(s.QueryMemoryLimit, Is.Zero);
    var e = Assert.Throws<ZoneTreeSqlException>(() => s.Execute("PRAGMA query_memory_limit = -5"));
    Assert.That(e.Message, Does.Contain("invalid query_memory_limit"));
    Assert.Throws<ArgumentOutOfRangeException>(() => s.QueryMemoryLimit = -1);
    // Another session starts from the database's default.
    using var other = db.OpenSession();
    Assert.That(other.QueryMemoryLimit, Is.EqualTo(1 << 20));
  }

  [Test]
  public void ConnectionStringKeys()
  {
    var builder = new ZoneTreeSqlConnectionStringBuilder($"Data Source=:memory:;Query Memory Limit=65536;Temp Directory={temp}");
    Assert.That(builder.QueryMemoryLimit, Is.EqualTo(65536));
    Assert.That(builder.TempDirectory, Is.EqualTo(temp));
    using var connection = new ZoneTreeSqlConnection(builder.ConnectionString);
    connection.Open();
    Assert.That(connection.NativeSession.QueryMemoryLimit, Is.EqualTo(65536));
    Assert.That(connection.NativeSession.Database.Options.TempDirectory, Is.EqualTo(temp));
    using var command = connection.CreateCommand();
    command.CommandText = "PRAGMA query_memory_limit";
    Assert.That(command.ExecuteScalar(), Is.EqualTo(65536L));
  }

  [Test]
  public void ADirectoryDatabaseSpillsIntoItsTempDirectoryEmptiedAtOpen()
  {
    var directory = Path.Combine(temp, "db");
    var spillDirectory = Path.Combine(directory, "temp");
    using (var db = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { DataDirectory = directory, ForceQueryMemoryLimit = Tiny }))
    {
      Assert.That(Directory.Exists(spillDirectory), Is.False, "created before the first spill");
      using var s = db.OpenSession();
      Fill(s, 1000);
      using var q = s.Prepare("SELECT id FROM t ORDER BY big");
      Assert.That(q.Step(), Is.True);
      Assert.That(Directory.EnumerateFiles(spillDirectory), Is.Not.Empty, "spilling into the database's temp directory");
      q.Reset();
      Assert.That(Directory.EnumerateFiles(spillDirectory), Is.Empty);
    }
    // A crash leaves spill files behind: the next open deletes them.
    var stale = Path.Combine(spillDirectory, "ztsql-1-0.spill");
    File.WriteAllText(stale, "left by a crash");
    using (var db = ZoneTreeSqlDatabase.Open(directory))
      Assert.That(File.Exists(stale), Is.False);
  }

  [Test]
  public void SpillFilesGoAfterSuccessErrorResetAndDispose()
  {
    using var db = Open(Tiny);
    using var s = db.OpenSession();
    Fill(s);
    // Success.
    Assert.That(Rows(s, "SELECT id FROM t ORDER BY big", sort: false), Has.Count.EqualTo(3000));
    Assert.That(Directory.EnumerateFiles(temp), Is.Empty);
    // An error after the sort spilled: the last row's key overflows.
    var before = db.SpillFiles;
    var e = Assert.Throws<ZoneTreeSqlException>(() =>
        Rows(s, "SELECT id FROM t ORDER BY abs(-9223372036854775807 - 1 + CASE WHEN id = 2990 THEN 0 ELSE 1 END), big", sort: false));
    Assert.That(e.Message, Does.Contain("overflow"));
    Assert.That(db.SpillFiles, Is.GreaterThan(before));
    Assert.That(Directory.EnumerateFiles(temp), Is.Empty);
    // A statement reset, and one disposed, in the middle of their rows.
    foreach (var dispose in new[] { false, true })
    {
      var q = s.Prepare("SELECT g, count(*) FROM t GROUP BY g, big");
      Assert.That(q.Step(), Is.True);
      Assert.That(Directory.EnumerateFiles(temp), Is.Not.Empty);
      if (dispose)
        q.Dispose();
      else
      {
        q.Reset();
        q.Dispose();
      }
      Assert.That(Directory.EnumerateFiles(temp), Is.Empty);
    }
  }

  [Test]
  public void SpillFilesGoAfterAnInterrupt()
  {
    using var db = Open(Tiny);
    using var s = db.OpenSession();
    Fill(s, 1500);
    var task = Task.Run(() => s.ExecuteScalar("SELECT count(*) FROM (SELECT a.id, b.big FROM t a, t b ORDER BY b.big, a.id)"));
    var watch = Stopwatch.StartNew();
    // Interrupt once it spilled.
    while (db.SpillFiles == 0 && !task.IsCompleted)
    {
      Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(60)), "no spill");
      Thread.Sleep(5);
    }
    while (!task.IsCompleted)
    {
      Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(60)), "the statement did not stop");
      s.Interrupt();
      ((IAsyncResult)task).AsyncWaitHandle.WaitOne(20);
    }
    var e = Assert.Throws<AggregateException>(task.Wait).InnerException as ZoneTreeSqlException;
    Assert.That(e?.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Interrupt));
    Assert.That(Directory.EnumerateFiles(temp), Is.Empty);
    Assert.That(s.ExecuteScalar("SELECT count(*) FROM t"), Is.EqualTo(1500L));
  }

  [Test]
  public void ASpillDirectoryThatCannotBeCreatedFailsWithIoErr()
  {
    var file = Path.Combine(temp, "not-a-directory");
    File.WriteAllText(file, "");
    using var db = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { InMemory = true, ForceQueryMemoryLimit = Tiny, TempDirectory = Path.Combine(file, "sub") });
    using var s = db.OpenSession();
    Fill(s, 500);
    var e = Assert.Throws<ZoneTreeSqlException>(() => Rows(s, "SELECT id FROM t ORDER BY big", sort: false));
    Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.IoErr));
  }

  [Test]
  public void NoLimitCountsNothing()
  {
    using var db = Open(0);
    using var s = db.OpenSession();
    Fill(s, 500);
    Rows(s, "SELECT g, count(*) FROM t GROUP BY g ORDER BY 2", sort: false);
    Assert.That(db.SpillFiles, Is.Zero);
  }
}
