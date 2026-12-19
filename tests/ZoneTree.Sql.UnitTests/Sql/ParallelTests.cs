using System.Globalization;

namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>
/// Runs aggregates with scans forced into partitions and compares them with serial runs
/// over the same data.
/// </summary>
public sealed class ParallelAggregateTests
{
  static readonly string[] Queries =
  [
    "SELECT count(*), count(v), sum(v), avg(v), min(v), max(v), total(r), sum(r), avg(r), min(r), max(r) FROM t",
    "SELECT min(s), max(s), min(s COLLATE NOCASE), count(DISTINCT s), count(DISTINCT s COLLATE NOCASE) FROM t",
    "SELECT g, count(*), sum(v), avg(r), max(s) FROM t GROUP BY g",
    "SELECT s COLLATE NOCASE, count(*) FROM t GROUP BY s COLLATE NOCASE",
    "SELECT g, v % 7, count(DISTINCT s), sum(r) FROM t GROUP BY g, v % 7",
    "SELECT g, count(*) FILTER (WHERE v > 50), sum(v) FILTER (WHERE s LIKE 'a%') FROM t GROUP BY g",
    "SELECT g, count(*) FROM t WHERE v BETWEEN 10 AND 900 GROUP BY g HAVING count(*) > 3",
    "SELECT count(*), sum(v) FROM t WHERE id > 100 AND id <= 1500",
    "SELECT count(*), max(v) FROM t WHERE v < 0",
    "SELECT g, count(*) FROM t WHERE v < 0 GROUP BY g",
    "SELECT d, count(*), sum(v) FROM t GROUP BY d",
    "SELECT any_value(g) IS NOT NULL, count(DISTINCT g) FROM t",
    "SELECT g, v, s, max(id) FILTER (WHERE id % 2 = 1) FROM t GROUP BY g",
    "SELECT min(id), v, s FROM t",
    "SELECT MAX(+70) - 96, min(7), sum(2), count(3), avg(1.5) FROM t WHERE NOT v + g IS NULL",
    "SELECT g, MAX(+70), sum(2) FROM t GROUP BY g",
    "SELECT g, count(*) FROM t WHERE v > 100 AND EXISTS (SELECT 1 FROM t t2 WHERE t2.g = t.g AND t2.v > t.v) GROUP BY g",
    "SELECT count(*), sum(v) FROM t WHERE v > (SELECT avg(v) FROM t t2 WHERE t2.g = t.g)",
    "SELECT sum((WITH a AS (SELECT t.id AS v) SELECT v FROM a)) FROM t",
    "SELECT g, count(*) FROM t WHERE NOT EXISTS (SELECT 1 FROM t t2 WHERE t2.s = t.s AND t2.id < t.id) GROUP BY g",
    "SELECT count(*) FROM t WHERE g IN (SELECT g FROM t t2 WHERE t2.v < 50) AND v > (SELECT avg(v) FROM t)",
  ];

  static ZoneTreeSqlDatabase Open(bool parallel) => ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions
  {
    InMemory = true,
    MaxDegreeOfParallelism = parallel ? 4 : 1,
    ForceParallelPartitions = parallel ? 7 : 0,
  });

  static void Fill(ZoneTreeSqlSession s)
  {
    s.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, g INTEGER, v INTEGER, r REAL, s TEXT, d DECIMAL)");
    var random = new Random(5);
    var words = new[] { "apple", "Apple", "APPLE", "banana", "cherry", "avocado", "Banana" };
    s.Execute("BEGIN");
    for (var i = 1; i <= 2000; ++i)
    {
      object g = random.Next(10) == 0 ? null : random.Next(12);
      object v = random.Next(15) == 0 ? null : random.Next(1000);
      object r = random.Next(15) == 0 ? null : random.NextDouble() * 100 - 20;
      object w = random.Next(20) == 0 ? null : words[random.Next(words.Length)] + random.Next(3);
      object d = random.Next(9) == 0 ? null : (decimal)random.Next(100) / 4;
      s.Execute("INSERT INTO t VALUES (?, ?, ?, ?, ?, ?)", i, g, v, r, w, d);
    }
    s.Execute("COMMIT");
  }

  static readonly string[] SortQueries =
  [
    "SELECT id, g, v FROM t ORDER BY g",
    "SELECT id, v, r FROM t ORDER BY v DESC, r",
    "SELECT id, s FROM t ORDER BY s COLLATE NOCASE NULLS LAST, id DESC",
    "SELECT id, g FROM t ORDER BY g NULLS FIRST LIMIT 30",
    "SELECT id, v FROM t ORDER BY v LIMIT 25 OFFSET 40",
    "SELECT id, r FROM t WHERE v > 100 ORDER BY r DESC LIMIT 10",
    "SELECT id, v % 10 AS m FROM t WHERE id <= 1500 ORDER BY m, v",
    "SELECT id FROM t ORDER BY v, id LIMIT 9223372036854775806 OFFSET 2",
    "SELECT id FROM t ORDER BY g LIMIT 0",
    "SELECT id FROM t ORDER BY d LIMIT 5 OFFSET 5000",
    "SELECT id, v FROM t WHERE NOT EXISTS (SELECT 1 FROM t t2 WHERE t2.v = t.v AND t2.id < t.id) ORDER BY v, id LIMIT 30",
    "SELECT id, (SELECT count(*) FROM t t2 WHERE t2.g = t.g) AS c FROM t WHERE id % 7 = 0 ORDER BY c DESC, id",
  ];

  static List<string> Rows(ZoneTreeSqlSession s, string sql, bool sort = true)
  {
    var rows = new List<string>();
    using var q = s.Prepare(sql);
    while (q.Step())
    {
      var cells = new string[q.ColumnCount];
      for (var c = 0; c < cells.Length; ++c)
      {
        var v = q.GetValue(c);
        // Parallel sums add in another order: compare reals to 9 significant digits.
        cells[c] = v.IsNull ? "NULL" : v.Type == Types.SqlType.Real ? v.Double.ToString("G9", CultureInfo.InvariantCulture) : v.ToString();
      }
      rows.Add(string.Join("|", cells));
    }
    if (sort)
      rows.Sort(StringComparer.Ordinal);
    return rows;
  }

  [TestCase(false)]
  [TestCase(true)]
  public void LeadingKeyGroupsSpanChunksAndPartitionBoundaries(bool parallel)
  {
    using var db = Open(parallel);
    using var s = db.OpenSession();
    s.Execute("CREATE TABLE history (account INTEGER, seq INTEGER, v INTEGER, PRIMARY KEY(account DESC, seq))");
    s.Execute("INSERT INTO history SELECT 0, value, value FROM generate_series(1,18000)");
    s.Execute("INSERT INTO history VALUES (-5,1,NULL), (9,1,7), (9,2,2), (-5,2,NULL)");
    const string sql = "SELECT account, count(*), sum(v), min(v), max(v) FROM history GROUP BY account ORDER BY account";
    string[] expected = ["-5|2|NULL|NULL|NULL", "0|18000|162009000|1|18000", "9|2|9|2|7"];
    Assert.That(string.Join('\n', Rows(s, "EXPLAIN ANALYZE " + sql)), Does.Contain("ORDERED AGGREGATE"));
    Assert.That(Rows(s, sql, false), Is.EqualTo(expected));
    Assert.That(string.Join('\n', Rows(s, "EXPLAIN SELECT seq, max(v) FROM history GROUP BY seq")), Does.Contain("HASH AGGREGATE"));

    s.QueryMemoryLimit = 1024 * 1024;
    Assert.That(string.Join('\n', Rows(s, "EXPLAIN ANALYZE " + sql)), Does.Contain("HASH AGGREGATE"));
    Assert.That(Rows(s, sql, false), Is.EqualTo(expected));
    s.QueryMemoryLimit = 0;
    Assert.That(Rows(s, sql, false), Is.EqualTo(expected));
  }

  [Test]
  public void ParallelDistinctRebuildsTheIntegerIndexAfterEachMerge()
  {
    using var db = Open(true);
    using var s = db.OpenSession();
    s.Execute("""
        CREATE TABLE t(id INTEGER PRIMARY KEY, k INTEGER);
        INSERT INTO t SELECT value, CASE WHEN value%5=0 THEN NULL ELSE (value-1)%4096 END
        FROM generate_series(1,8192)
        """);
    // Each key occurs twice, with at least one non-null occurrence. Reuse
    // the same partition tables for very different numbers of groups.
    using var q = s.Prepare("SELECT count(DISTINCT k%?1) FROM t");
    foreach (var modulus in new[] { 4096, 1, 73, 4096 })
    {
      q.Bind(1, modulus);
      Assert.That(q.Step(), Is.True);
      Assert.That(q.GetInt64(0), Is.EqualTo(modulus));
      Assert.That(q.Step(), Is.False);
      q.Reset();
    }
  }

  [Test]
  public void CorrelatedReaderCannotMaterializeASharedCteOnWorkers()
  {
    using var db = Open(true);
    using var s = db.OpenSession();
    s.Execute("CREATE TABLE t(id INTEGER PRIMARY KEY); INSERT INTO t SELECT value FROM generate_series(1,2000)");
    var workerReads = 0;
    db.CreateFunction("read_id", 1, Types.SqlType.Integer, values =>
    {
      if (Execution.ParallelScan.InWorker)
        Interlocked.Increment(ref workerReads);
      return values[0];
    });
    const string sql = "WITH a AS (SELECT 1 AS x) SELECT sum((SELECT x FROM a WHERE x <= read_id(t.id))) FROM t";
    Assert.That(Rows(s, sql), Is.EqualTo(new[] { "2000" }));
    Assert.That(workerReads, Is.Zero);
    Assert.That(Rows(s, """
        WITH a AS (SELECT id FROM t WHERE id <= 4)
        SELECT sum((SELECT sum(a.id) FROM a WHERE a.id <= t.id)) FROM t
        """), Is.EqualTo(new[] { "19980" }));
  }

  [Test]
  public void PartitionWorkersShareConditionalSubqueriesOnlyWhenNeeded()
  {
    using var db = Open(true);
    using var s = db.OpenSession();
    s.Execute("CREATE TABLE t(id INTEGER PRIMARY KEY); INSERT INTO t SELECT value FROM generate_series(1,2000)");
    var calls = 0;
    var onWorker = false;
    db.CreateFunction("observe", 1, Types.SqlType.Integer, values =>
    {
      Interlocked.Increment(ref calls);
      onWorker = Execution.ParallelScan.InWorker;
      return values[0];
    });
    const string sql = """
        SELECT sum(CASE WHEN id>0 THEN 1 ELSE (SELECT abs(-9223372036854775808)) END),
               sum(coalesce(id,(SELECT abs(-9223372036854775808)))),
               sum(iif(id>0, 1, (SELECT observe(1)))),
               sum(ifnull(id,(SELECT observe(2)))),
               sum(CASE WHEN id%2=0 THEN (SELECT observe(3)) ELSE 0 END)
        FROM t
        """;
    Assert.That(Rows(s, sql), Is.EqualTo(new[] { "2000|2001000|2000|2001000|3000" }));
    Assert.That(calls, Is.EqualTo(1));
    Assert.That(onWorker, Is.True);
    Assert.That(Rows(s, sql), Is.EqualTo(new[] { "2000|2001000|2000|2001000|3000" }));
    Assert.That(calls, Is.EqualTo(2));
  }

  [Test]
  public void RepeatedOrderedAggregatesResetMergedPartitionsAfterPartialReads()
  {
    using var db = Open(true);
    using var s = db.OpenSession();
    s.Execute("CREATE TABLE lines (order_id INTEGER, seq INTEGER, amount DECIMAL(10,2), PRIMARY KEY(order_id, seq))");
    s.Execute("INSERT INTO lines SELECT 1, value, 1.25 FROM generate_series(1,18000)");
    s.Execute("INSERT INTO lines VALUES (2,1,3.75)");
    using var q = s.Prepare("SELECT order_id, count(amount), sum(amount) FROM lines GROUP BY order_id ORDER BY order_id");
    Assert.That(q.Step(), Is.True);
    Assert.That(q.GetDecimal(2), Is.EqualTo(22500m));
    q.Reset();
    s.Execute("UPDATE lines SET amount = NULL WHERE seq = 1");

    // Reuse the same partitions, switch to budgeted grouping, then return to ordered grouping.
    foreach (var limit in new[] { 0, 0, 1024 * 1024, 0, 0 })
    {
      s.QueryMemoryLimit = limit;
      Assert.That(q.Step(), Is.True);
      Assert.That(q.GetInt64(0), Is.EqualTo(1));
      Assert.That(q.GetInt64(1), Is.EqualTo(17999));
      Assert.That(q.GetDecimal(2), Is.EqualTo(22498.75m));
      Assert.That(q.Step(), Is.True);
      Assert.That(q.GetInt64(0), Is.EqualTo(2));
      Assert.That(q.GetInt64(1), Is.Zero);
      Assert.That(q.GetValue(2).IsNull, Is.True);
      Assert.That(q.Step(), Is.False);
      q.Reset();
    }
  }

  [TestCase(false)]
  [TestCase(true)]
  public void RepeatedHashAggregatesForgetNullKeysAndNumericValues(bool parallel)
  {
    using var db = Open(parallel);
    using var s = db.OpenSession();
    s.Execute("CREATE TABLE lines (id INTEGER PRIMARY KEY, g INTEGER, v INTEGER, r REAL)");
    s.Execute("INSERT INTO lines SELECT value, NULL, 3, 0.5 FROM generate_series(1,2000)");
    using var q = s.Prepare("SELECT g, sum(v), sum(r), total(r), avg(r) FROM lines GROUP BY g");
    Assert.That(q.Step(), Is.True);
    Assert.That(q.GetValue(0).IsNull, Is.True);
    Assert.That(q.GetInt64(1), Is.EqualTo(6000));
    Assert.That(q.GetDouble(2), Is.EqualTo(1000));
    q.Reset();
    s.Execute("UPDATE lines SET g = 7, v = -1, r = -0.25");
    Assert.That(q.Step(), Is.True);
    Assert.That(q.GetInt64(0), Is.EqualTo(7));
    Assert.That(q.GetInt64(1), Is.EqualTo(-2000));
    Assert.That(q.GetDouble(2), Is.EqualTo(-500));
    Assert.That(q.GetDouble(3), Is.EqualTo(-500));
    Assert.That(q.GetDouble(4), Is.EqualTo(-0.25));
    Assert.That(q.Step(), Is.False);
    q.Reset();
    s.Execute("UPDATE lines SET g = NULL, v = NULL, r = NULL");
    Assert.That(q.Step(), Is.True);
    Assert.That(q.GetValue(0).IsNull, Is.True);
    Assert.That(q.GetValue(1).IsNull, Is.True);
    Assert.That(q.GetValue(2).IsNull, Is.True);
    Assert.That(q.GetDouble(3), Is.Zero);
    Assert.That(q.GetValue(4).IsNull, Is.True);
    Assert.That(q.Step(), Is.False);
  }

  [Test]
  public void PreparedExtremaForgetPreviousValuesAndEmptyGroups()
  {
    using var db = Open(false);
    using var s = db.OpenSession();
    s.Execute("CREATE TABLE history (account INTEGER, seq INTEGER, v INTEGER, PRIMARY KEY(account, seq))");
    s.Execute("INSERT INTO history VALUES (1,1,8),(1,2,3),(2,1,4)");
    using var q = s.Prepare("SELECT account, count(v), max(v), min(CAST(v AS REAL)) FROM history GROUP BY account ORDER BY account");
    Assert.That(q.Step(), Is.True);
    Assert.That(q.GetValue(2).Int64, Is.EqualTo(8));
    q.Reset();
    s.Execute("UPDATE history SET v = NULL WHERE seq = 1");
    Assert.That(q.Step(), Is.True);
    Assert.That(q.GetValue(1).Int64, Is.EqualTo(1));
    Assert.That(q.GetValue(2).Int64, Is.EqualTo(3));
    Assert.That(q.GetValue(3).Double, Is.EqualTo(3));
    Assert.That(q.Step(), Is.True);
    Assert.That(q.GetValue(1).Int64, Is.Zero);
    Assert.That(q.GetValue(2).IsNull, Is.True);
    Assert.That(q.GetValue(3).IsNull, Is.True);
    Assert.That(q.Step(), Is.False);
  }

  static readonly string[] WindowQueries =
  [
    "SELECT id, row_number() OVER (PARTITION BY g ORDER BY v) FROM t",
    "SELECT id, rank() OVER (PARTITION BY s COLLATE NOCASE ORDER BY g), dense_rank() OVER (PARTITION BY s COLLATE NOCASE ORDER BY g) FROM t",
    "SELECT id, sum(v) OVER (PARTITION BY g ORDER BY id ROWS BETWEEN 2 PRECEDING AND CURRENT ROW) FROM t",
    "SELECT id, lag(v) OVER (ORDER BY r), lead(v, 2, -1) OVER (ORDER BY r) FROM t",
    "SELECT id, ntile(4) OVER (PARTITION BY g ORDER BY v DESC), first_value(s) OVER (PARTITION BY g ORDER BY v) FROM t",
    "SELECT id, count(*) OVER (PARTITION BY z), row_number() OVER (PARTITION BY z ORDER BY id) FROM t",
    "SELECT id, avg(r) OVER (PARTITION BY g), max(s) OVER (PARTITION BY g ORDER BY v RANGE BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW) FROM t",
    "SELECT id, count(*) OVER (PARTITION BY g ORDER BY r DESC RANGE BETWEEN 2.5 PRECEDING AND 0.25 FOLLOWING) FROM t",
  ];

  [Test]
  public void ParallelWindowsMatchSerial()
  {
    using var serialDb = Open(false);
    using var parallelDb = Open(true);
    using var serial = serialDb.OpenSession();
    using var parallel = parallelDb.OpenSession();
    foreach (var s in new[] { serial, parallel })
    {
      Fill(s);
      s.Execute("ALTER TABLE t ADD COLUMN z REAL");
      s.Execute("UPDATE t SET z = CASE id % 3 WHEN 0 THEN 0.0 WHEN 1 THEN -0.0 ELSE NULL END");
    }
    foreach (var sql in WindowQueries)
      Assert.That(Rows(parallel, sql, sort: false), Is.EqualTo(Rows(serial, sql, sort: false)), sql);
  }

  [Test]
  public void ParallelSortsMatchSerialIncludingTies()
  {
    using var serialDb = Open(false);
    using var parallelDb = Open(true);
    using var serial = serialDb.OpenSession();
    using var parallel = parallelDb.OpenSession();
    Fill(serial);
    Fill(parallel);
    foreach (var sql in SortQueries)
      Assert.That(Rows(parallel, sql, sort: false), Is.EqualTo(Rows(serial, sql, sort: false)), sql);
  }

  [Test]
  public void ParallelTopNPreservesTiesAcrossBatchesAndPartitions()
  {
    using var db = Open(true);
    using var s = db.OpenSession();
    s.Execute("CREATE TABLE scores (id INTEGER PRIMARY KEY, score INTEGER)");
    s.Execute("INSERT INTO scores SELECT value, value % 87 FROM generate_series(1,35000)");
    const string sql = "SELECT id FROM scores ORDER BY score DESC, id DESC LIMIT 100 OFFSET 5";
    var expected = Enumerable.Range(1, 35000).OrderByDescending(i => i % 87).ThenByDescending(i => i)
        .Skip(5).Take(100).Select(i => i.ToString(CultureInfo.InvariantCulture)).ToArray();
    Assert.That(Rows(s, sql, sort: false), Is.EqualTo(expected));
  }

  [Test]
  public void ParallelAggregatesMatchSerial()
  {
    using var serialDb = Open(false);
    using var parallelDb = Open(true);
    using var serial = serialDb.OpenSession();
    using var parallel = parallelDb.OpenSession();
    Fill(serial);
    Fill(parallel);
    foreach (var sql in Queries)
      Assert.That(Rows(parallel, sql), Is.EqualTo(Rows(serial, sql)), sql);
  }

  [Test]
  public void WritingTransactionsAggregateSerially()
  {
    using var db = Open(true);
    using var s = db.OpenSession();
    Fill(s);
    s.Execute("BEGIN");
    s.Execute("INSERT INTO t (id, g, v) VALUES (5000, 1, 7)");
    Assert.That(Rows(s, "SELECT count(*) FROM t"), Is.EqualTo(new[] { "2001" }));
    s.Execute("ROLLBACK");
    Assert.That(Rows(s, "SELECT count(*) FROM t"), Is.EqualTo(new[] { "2000" }));
  }

  [Test]
  public void EmptyTable()
  {
    using var db = Open(true);
    using var s = db.OpenSession();
    s.Execute("CREATE TABLE e (id INTEGER PRIMARY KEY, v INTEGER)");
    Assert.That(Rows(s, "SELECT count(*), sum(v) FROM e"), Is.EqualTo(new[] { "0|NULL" }));
    Assert.That(Rows(s, "SELECT v, count(*) FROM e GROUP BY v"), Is.Empty);
  }
}

/// <summary>
/// Joins on a file database whose tables have stored-record estimates, so hash joins
/// build on the smaller side, serially and with parallel probes, against an in-memory
/// database where no estimate changes the plan.
/// </summary>
public sealed class JoinEstimateTests
{
  static readonly string[] Queries =
  [
    "SELECT d.region, count(*), sum(f.amount) FROM facts f JOIN dims d ON d.id = f.dim WHERE d.weight > 50 GROUP BY d.region",
    "SELECT f.id, d.region FROM facts f JOIN dims d ON d.id = f.dim AND d.weight < f.qty ORDER BY f.id",
    "SELECT f.id, d.region, c.name FROM facts f JOIN dims d ON d.id = f.dim JOIN cats c ON c.id = f.cat WHERE c.name <> 'c3' ORDER BY f.id DESC LIMIT 50",
    "SELECT c.name, d.region, count(*), max(f.qty) FROM dims d, facts f, cats c WHERE f.dim = d.id AND f.cat = c.id GROUP BY c.name, d.region",
    "SELECT d.region, count(f.id) FROM dims d LEFT JOIN facts f ON f.dim = d.id GROUP BY d.region",
  ];

  static void Fill(ZoneTreeSqlSession s)
  {
    s.Execute("CREATE TABLE facts (id INTEGER PRIMARY KEY, dim INTEGER, cat INTEGER, qty INTEGER, amount REAL)");
    s.Execute("CREATE TABLE dims (id INTEGER PRIMARY KEY, region TEXT, weight INTEGER)");
    s.Execute("CREATE TABLE cats (id INTEGER PRIMARY KEY, name TEXT)");
    var r = new Random(3);
    s.Execute("BEGIN");
    for (var i = 1; i <= 120; ++i)
      s.Execute("INSERT INTO dims VALUES (?, ?, ?)", i, "r" + r.Next(6), r.Next(100));
    for (var i = 1; i <= 8; ++i)
      s.Execute("INSERT INTO cats VALUES (?, ?)", i, "c" + i);
    for (var i = 1; i <= 6000; ++i)
      s.Execute("INSERT INTO facts VALUES (?, ?, ?, ?, ?)", i, r.Next(1, 130), r.Next(1, 9), r.Next(100), Math.Round(r.NextDouble() * 100, 2));
    s.Execute("COMMIT");
  }

  static List<string> Rows(ZoneTreeSqlSession s, string sql)
  {
    var rows = new List<string>();
    using var q = s.Prepare(sql);
    while (q.Step())
      rows.Add(string.Join("|", Enumerable.Range(0, q.ColumnCount).Select(c =>
      {
        var v = q.GetValue(c);
        return v.IsNull ? "NULL" : v.Type == Types.SqlType.Real ? v.Double.ToString("G9", System.Globalization.CultureInfo.InvariantCulture) : v.ToString();
      })));
    if (!sql.Contains("ORDER BY"))
      rows.Sort(StringComparer.Ordinal);
    return rows;
  }

  [TestCase(false)]
  [TestCase(true)]
  public void JoinsMatchWithEstimates(bool parallel)
  {
    var directory = Path.Combine(Path.GetTempPath(), "ztsql-join-" + Guid.NewGuid().ToString("N"));
    try
    {
      using var reference = ZoneTreeSqlDatabase.OpenInMemory();
      using var referenceSession = reference.OpenSession();
      Fill(referenceSession);
      using (var db = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { DataDirectory = directory }))
      using (var s = db.OpenSession())
        Fill(s);
      using var file = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions
      {
        DataDirectory = directory,
        MaxDegreeOfParallelism = parallel ? 4 : 1,
        ForceParallelPartitions = parallel ? 5 : 0,
      });
      file.Checkpoint();
      using var session = file.OpenSession();
      foreach (var sql in Queries)
        Assert.That(Rows(session, sql), Is.EqualTo(Rows(referenceSession, sql)), sql);
    }
    finally
    {
      if (Directory.Exists(directory))
        Directory.Delete(directory, true);
    }
  }
}

public sealed class ParallelSortHelperTests
{
  [TestCase(1)]
  [TestCase(3)]
  [TestCase(8)]
  public void ChunkedSortEqualsArraySort(int degree)
  {
    var random = new Random(degree);
    var keys = Enumerable.Range(0, 300_000).Select(_ => random.Next(1000)).ToArray();
    int Compare(int a, int b)
    {
      var c = keys[a].CompareTo(keys[b]);
      return c != 0 ? c : a.CompareTo(b);
    }
    var items = Enumerable.Range(0, keys.Length).Reverse().ToArray();
    var expected = (int[])items.Clone();
    Array.Sort(expected, 5, expected.Length - 10, Comparer<int>.Create(Compare));
    Execution.ParallelSort.Sort(items, 5, items.Length - 10, Compare, degree);
    Assert.That(items, Is.EqualTo(expected));
  }
}

/// <summary>
/// Joins planned from ANALYZE statistics (cost-based order, index joins) against the same
/// joins planned without them.
/// </summary>
public sealed class AnalyzedJoinTests
{
  static readonly string[] Queries =
  [
    "SELECT d.region, count(*), sum(f.amount) FROM facts f JOIN dims d ON d.id = f.dim WHERE d.weight > 50 GROUP BY d.region",
    "SELECT f.id, d.region FROM facts f JOIN dims d ON d.id = f.dim WHERE d.id = 7 ORDER BY f.id",
    "SELECT f.id, c.name FROM cats c JOIN facts f ON f.cat = c.id WHERE c.name = 'c3' ORDER BY f.id",
    "SELECT c.name, d.region, count(*), max(f.qty) FROM dims d, facts f, cats c WHERE f.dim = d.id AND f.cat = c.id AND d.weight < 10 GROUP BY c.name, d.region",
    "SELECT f.id, l.n FROM facts f JOIN lines l ON l.fact = f.id WHERE f.qty = 3 ORDER BY f.id, l.n",
    "SELECT f.id, l.n FROM facts f JOIN lines l ON l.fact = f.id AND l.n = f.cat WHERE f.dim < 5 ORDER BY f.id, l.n",
    "SELECT count(*) FROM lines l JOIN facts f ON f.id = l.fact JOIN dims d ON d.id = f.dim WHERE d.region = 'r2' AND l.n > 1",
    "SELECT d.id, count(f.id) FROM dims d LEFT JOIN facts f ON f.dim = d.id WHERE d.weight > 90 GROUP BY d.id",
  ];

  static void Fill(ZoneTreeSqlSession s)
  {
    s.Execute("CREATE TABLE facts (id INTEGER PRIMARY KEY, dim INTEGER, cat INTEGER, qty INTEGER, amount REAL)");
    s.Execute("CREATE TABLE dims (id INTEGER PRIMARY KEY, region TEXT, weight INTEGER)");
    s.Execute("CREATE TABLE cats (id INTEGER PRIMARY KEY, name TEXT)");
    s.Execute("CREATE TABLE lines (fact INTEGER NOT NULL, n INTEGER NOT NULL, v INTEGER, PRIMARY KEY (fact, n))");
    s.Execute("CREATE INDEX facts_dim ON facts (dim)");
    s.Execute("CREATE INDEX facts_cat ON facts (cat, qty)");
    var r = new Random(9);
    s.Execute("BEGIN");
    for (var i = 1; i <= 120; ++i)
      s.Execute("INSERT INTO dims VALUES (?, ?, ?)", i, "r" + r.Next(6), r.Next(100));
    for (var i = 1; i <= 8; ++i)
      s.Execute("INSERT INTO cats VALUES (?, ?)", i, "c" + i);
    for (var i = 1; i <= 3000; ++i)
    {
      s.Execute("INSERT INTO facts VALUES (?, ?, ?, ?, ?)", i, r.Next(10) == 0 ? null : r.Next(1, 130), r.Next(1, 9), r.Next(20), Math.Round(r.NextDouble() * 100, 2));
      for (var n = 1; n <= r.Next(0, 4); ++n)
        s.Execute("INSERT INTO lines VALUES (?, ?, ?)", i, n, r.Next(100));
    }
    s.Execute("COMMIT");
  }

  static List<string> Rows(ZoneTreeSqlSession s, string sql)
  {
    var rows = new List<string>();
    using var q = s.Prepare(sql);
    while (q.Step())
      rows.Add(string.Join("|", Enumerable.Range(0, q.ColumnCount).Select(c =>
      {
        var v = q.GetValue(c);
        return v.IsNull ? "NULL" : v.Type == Types.SqlType.Real ? v.Double.ToString("G9", System.Globalization.CultureInfo.InvariantCulture) : v.ToString();
      })));
    if (!sql.Contains("ORDER BY"))
      rows.Sort(StringComparer.Ordinal);
    return rows;
  }

  static string Plan(ZoneTreeSqlSession s, string sql)
  {
    using var q = s.Prepare("EXPLAIN QUERY PLAN " + sql);
    var lines = new List<string>();
    while (q.Step())
      lines.Add(q.GetValue(3).ToString());
    return string.Join("\n", lines);
  }

  [TestCase(1)]
  [TestCase(4)]
  public void LeftJoinFiltersBeforeProjectingTheBuildRows(int workers)
  {
    using var db = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions
    {
      InMemory = true, MaxDegreeOfParallelism = workers, ForceParallelPartitions = 3, ParallelScanThreshold = 0,
    });
    using var s = db.OpenSession();
    s.Execute("CREATE TABLE customers (id INTEGER PRIMARY KEY)");
    s.Execute("CREATE TABLE orders (id INTEGER PRIMARY KEY, unused REAL, customer INTEGER, note TEXT)");
    s.Execute("INSERT INTO customers VALUES (1), (2), (3)");
    s.Execute("INSERT INTO orders VALUES (1, 0, 1, 'a'), (2, 0, 1, 'b'), (3, 0, 2, 'special requests'), (4, 0, NULL, 'c')");
    s.Execute("ANALYZE");
    const string sql = """
        SELECT n, count(*) FROM (
          SELECT c.id, count(o.id) AS n FROM customers c LEFT JOIN orders o
          ON c.id = o.customer AND o.note NOT LIKE '%special%requests%'
          GROUP BY c.id
        ) counts GROUP BY n ORDER BY n
        """;
    const string rows = """
        SELECT c.id, o.id FROM customers c LEFT JOIN orders o
        ON c.id = o.customer AND o.note NOT LIKE '%special%requests%' ORDER BY c.id, o.id
        """;
    // The counts aggregate the orders first (Planner.AggregateFirst). A plain join projects the filtered orders.
    Assert.That(Plan(s, sql), Does.Contain("HASH JOIN LEFT (1 keys)\nSCAN customers\nHASH AGGREGATE"));
    Assert.That(Plan(s, rows), Does.Contain("PROJECT (2 columns)\nFILTER\nSCAN orders"));
    Assert.That(Rows(s, sql), Is.EqualTo(new[] { "0|2", "2|1" }));
    Assert.That(Rows(s, rows), Is.EqualTo(new[] { "1|1", "1|2", "2|NULL", "3|NULL" }));
    s.Execute("UPDATE orders SET note = 'allowed' WHERE id = 3");
    Assert.That(Rows(s, sql), Is.EqualTo(new[] { "0|1", "1|1", "2|1" }));
    Assert.That(Rows(s, rows), Is.EqualTo(new[] { "1|1", "1|2", "2|3", "3|NULL" }));
  }

  [Test]
  public void LeftJoinPreservesBuildOrdinalsForPredicatesAndOuterReferences()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var s = db.OpenSession();
    s.Execute("CREATE TABLE a (id INTEGER PRIMARY KEY, label TEXT, limit_value INTEGER)");
    s.Execute("CREATE TABLE b (unused TEXT, k INTEGER, label TEXT, v INTEGER, active INTEGER, flag INTEGER, ref INTEGER)");
    s.Execute("INSERT INTO a VALUES (1,'one',5), (2,'two',8), (3,'three',1)");
    s.Execute("INSERT INTO b VALUES ('a',0,'ONE',6,1,1,3), ('b',0,'ONE',4,1,1,1), ('c',1,'TWO',9,1,0,2)");
    const string sql = """
        SELECT a.id, (SELECT x.label FROM a x WHERE x.id = b.ref)
        FROM a LEFT JOIN b ON a.id = b.k + 1 AND a.label = lower(b.label)
          AND b.v > a.limit_value AND b.active = 1
        WHERE b.flag = 1 OR b.flag IS NULL ORDER BY a.id
        """;
    Assert.That(Rows(s, sql), Is.EqualTo(new[] { "1|three", "3|NULL" }));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void AnalyzedJoinsMatch(bool parallel)
  {
    using var reference = ZoneTreeSqlDatabase.OpenInMemory();
    using var plain = reference.OpenSession();
    Fill(plain);
    using var db = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { InMemory = true, MaxDegreeOfParallelism = parallel ? 4 : 1, ForceParallelPartitions = parallel ? 5 : 0, ParallelScanThreshold = parallel ? 0 : 100_000 });
    using var analyzed = db.OpenSession();
    Fill(analyzed);
    analyzed.Execute("ANALYZE");
    var indexJoins = 0;
    foreach (var sql in Queries)
    {
      Assert.That(Rows(analyzed, sql), Is.EqualTo(Rows(plain, sql)), sql);
      if (Plan(analyzed, sql).Contains("INDEX JOIN"))
        ++indexJoins;
    }
    Assert.That(indexJoins, Is.GreaterThanOrEqualTo(2), "selective joins use index joins");
  }

  [Test]
  public void AnalyzeRecordsStatistics()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var s = db.OpenSession();
    Fill(s);
    s.Execute("ANALYZE facts");
    var stats = db.Statistics(db.Catalog.Tables["facts"]);
    Assert.That(stats.Rows, Is.EqualTo(3000));
    var dim = db.Catalog.Tables["facts"].Columns.Single(c => c.Name == "dim");
    var cat = db.Catalog.Tables["facts"].Columns.Single(c => c.Name == "cat");
    Assert.That(stats.Columns[cat.ColumnId].Distinct, Is.EqualTo(8));
    Assert.That(stats.Columns[dim.ColumnId].Distinct, Is.InRange(124, 132));
    Assert.That(stats.Columns[dim.ColumnId].Nulls, Is.InRange(200, 400));
    Assert.That(() => s.Execute("ANALYZE nope"), Throws.TypeOf<ZoneTreeSqlException>());
    s.Execute("ANALYZE facts_dim");
    s.Execute("ANALYZE main");
  }
}
