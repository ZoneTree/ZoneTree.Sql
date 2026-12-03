using System.Globalization;
using System.Text;
using ZoneTree.Sql.Expressions;

namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>
/// Runs queries over data with NULLs, boundary values, -0.0 and infinities, with the SIMD
/// kernels forced off and on, serially and with scans forced into partitions, and requires
/// the same rows, values and errors from every run. The table spans two full chunks and a
/// partial one, and small tables give short chunks.
/// </summary>
public sealed class SimdQueryTests
{
  static readonly string[] Queries =
  [
    // Comparisons against constants and columns, both orders.
    "SELECT count(*) FROM t WHERE i < 5",
    "SELECT count(*) FROM t WHERE 5 > i",
    "SELECT count(*) FROM t WHERE i <= j",
    "SELECT count(*) FROM t WHERE i = j",
    "SELECT count(*) FROM t WHERE i <> 3",
    "SELECT count(*) FROM t WHERE i >= -2",
    "SELECT id FROM t WHERE i > j ORDER BY id LIMIT 40",
    "SELECT count(*) FROM t WHERE r < 0.5",
    "SELECT count(*) FROM t WHERE r = s",
    "SELECT count(*) FROM t WHERE r >= -0.0",
    "SELECT count(*) FROM t WHERE r = 0.0",
    "SELECT count(*) FROM t WHERE 1.5 <= r",
    "SELECT count(*) FROM t WHERE r IS s",
    "SELECT count(*) FROM t WHERE r IS NOT s",
    "SELECT count(*) FROM t WHERE i IS j",
    "SELECT count(*) FROM t WHERE i IS NOT 3",
    "SELECT count(*) FROM t WHERE d < '2020-03-01'",
    "SELECT count(*) FROM t WHERE ts >= '2020-01-15 12:00:00'",
    "SELECT count(*) FROM t WHERE b",
    "SELECT count(*) FROM t WHERE NOT b",
    "SELECT count(*) FROM t WHERE b = j > 0",
    // Logic and NULL tests.
    "SELECT count(*) FROM t WHERE i < 5 AND r > 0",
    "SELECT count(*) FROM t WHERE i < 5 OR r > 0",
    "SELECT count(*) FROM t WHERE NOT (i < 5)",
    "SELECT count(*) FROM t WHERE NOT (i < 5 AND r > 0) OR j IS NULL",
    "SELECT count(*) FROM t WHERE i IS NULL",
    "SELECT count(*) FROM t WHERE r IS NOT NULL AND s IS NULL",
    "SELECT count(*) FROM t WHERE i",
    "SELECT (i < 5) AND (r > 0), (i < 5) OR (r > 0), NOT (j > 2), i IS NULL, r IS NOT NULL FROM t WHERE id % 97 = 0 ORDER BY id",
    // Ranges and lists.
    "SELECT count(*) FROM t WHERE i BETWEEN -3 AND 4",
    "SELECT count(*) FROM t WHERE i NOT BETWEEN -3 AND 4",
    "SELECT count(*) FROM t WHERE i > -3 AND i < 4",
    "SELECT count(*) FROM t WHERE i >= -3 AND i < 4",
    "SELECT count(*) FROM t WHERE r BETWEEN -0.0 AND 2.5",
    "SELECT count(*) FROM t WHERE r > 0 AND r <= 1e300",
    "SELECT count(*) FROM t WHERE i BETWEEN 4 AND -3",
    "SELECT count(*) FROM t WHERE i BETWEEN ?1 AND ?2",
    "SELECT count(*) FROM t WHERE i IN (1, 2, 3)",
    "SELECT count(*) FROM t WHERE i NOT IN (1, 2, 3)",
    "SELECT count(*) FROM t WHERE i IN (1, NULL)",
    "SELECT count(*) FROM t WHERE i NOT IN (1, NULL)",
    "SELECT count(*) FROM t WHERE (i IN (1, NULL)) IS NULL",
    "SELECT count(*) FROM t WHERE i IN (?1, ?2, 0)",
    "SELECT count(*) FROM t WHERE i IN (0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, -1, -2)",
    "SELECT count(*) FROM t WHERE i NOT IN (0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, -1, -2)",
    "SELECT i IN (1, 2, 3), i NOT IN (2, NULL) FROM t WHERE id % 89 = 0 ORDER BY id",
    // Arithmetic, with NULLs and constants.
    "SELECT id, j + k, j - k, j * k, j & k, j | k, j / k, j % k, 3 - j, j * 2 FROM t WHERE id % 53 = 0 ORDER BY id",
    "SELECT sum(j + k), sum(j - k), sum(j * k), sum(j & k), sum(j | k), sum(2 * j), sum(k - 1) FROM t",
    "SELECT id, r + s, r - s, r * s, r / s, r - 1.5, 2.0 * r, r / 0.0, s / r FROM t WHERE id % 41 = 0 ORDER BY id",
    "SELECT sum(r + s), sum(r * s), sum(r / s), total(r - s) FROM t WHERE r < 1e300 AND r > -1e300",
    "SELECT sum(i + 1) FROM t",
    "SELECT sum(i - j) FROM t",
    "SELECT sum(i * j) FROM t",
    "SELECT max(i * 2) FROM t WHERE i < 1000000 AND i > -1000000",
    "SELECT count(r + s) FROM t",
    // Aggregates over the ungrouped kernels.
    "SELECT count(*), count(i), count(r), count(j) FROM t",
    "SELECT sum(j), sum(k), avg(j), total(j), min(j), max(j), min(k), max(k) FROM t",
    "SELECT sum(i) FROM t",
    "SELECT sum(i) FROM t WHERE i > -1000000000 AND i < 1000000000",
    "SELECT min(i), max(i), count(i) FROM t",
    "SELECT avg(i), total(i), avg(k), total(k) FROM t",
    "SELECT count(*) FROM t WHERE i < 2.5 OR k > -0.5",
    "SELECT id, i * 1.0, k / 2.0 FROM t WHERE id % 61 = 0 ORDER BY id",
    "SELECT sum(r), avg(r), total(r), min(r), max(r) FROM t WHERE r > -1e300 AND r < 1e300",
    "SELECT sum(r), avg(r), total(r), min(r), max(r) FROM t",
    "SELECT sum(s), avg(s), min(s), max(s), total(s) FROM t",
    "SELECT min(r), max(r) FROM t WHERE r <= 0",
    "SELECT min(r), max(r) FROM t WHERE r >= 0",
    "SELECT min(d), max(d), min(ts), max(ts), min(b), max(b) FROM t",
    "SELECT sum(j), avg(s), count(*) FROM t WHERE id <= 37",
    "SELECT sum(j), avg(s), count(*) FROM t WHERE id <= 2048",
    "SELECT sum(j), avg(s), min(s), max(r) FROM t WHERE i IS NULL",
    "SELECT g, count(*), sum(j), avg(r), min(s), max(k) FROM t GROUP BY g ORDER BY g",
    "SELECT g, sum(r), avg(s), min(r), max(r) FROM t WHERE r BETWEEN -1e300 AND 1e300 GROUP BY g ORDER BY g",
    "SELECT count(*), sum(v) FROM small WHERE v > 1",
    "SELECT sum(v), avg(w), min(w), max(v), total(w) FROM small",
    "SELECT v + 1, w * 2, v < 3, w IS NULL FROM small ORDER BY v",
    // LIKE: case-insensitive by default, with and without ASCII letters in the literal.
    "SELECT count(*) FROM t WHERE name LIKE '%ab%'",
    "SELECT count(*) FROM t WHERE name LIKE '%AB%'",
    "SELECT count(*) FROM t WHERE name LIKE 'ab%'",
    "SELECT count(*) FROM t WHERE name LIKE '%cd'",
    "SELECT count(*) FROM t WHERE name LIKE 'abcd'",
    "SELECT count(*) FROM t WHERE name LIKE '%-1%'",
    "SELECT count(*) FROM t WHERE name LIKE '%é%'",
    "SELECT count(*) FROM t WHERE name LIKE '%@%'",
    "SELECT count(*) FROM t WHERE name NOT LIKE '%b-%'",
    "SELECT count(*) FROM t WHERE name GLOB '*ab*'",
  ];

  static ZoneTreeSqlDatabase Open(bool parallel) => ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions
  {
    InMemory = true,
    MaxDegreeOfParallelism = parallel ? 4 : 1,
    ForceParallelPartitions = parallel ? 5 : 0,
  });

  static void Fill(ZoneTreeSqlSession s)
  {
    s.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, g INTEGER, i INTEGER, j INTEGER, k INTEGER, r REAL, s REAL, b BOOLEAN, d DATE, ts TIMESTAMP, name TEXT)");
    s.Execute("CREATE TABLE small (v INTEGER, w REAL)");
    var random = new Random(31);
    long[] edges = [long.MinValue, long.MaxValue, long.MinValue + 1, long.MaxValue - 1, 0, 1, -1, int.MaxValue, int.MinValue, 1L << 48, -(1L << 48), 1L << 62];
    double[] doubleEdges = [0.0, -0.0, double.PositiveInfinity, double.NegativeInfinity, double.MaxValue, -double.MaxValue, 1e300, double.Epsilon, 0.5, -0.5];
    s.Execute("BEGIN");
    for (var id = 1; id <= 2 * 2048 + 37; ++id)
    {
      object g = random.Next(9) == 0 ? null : random.Next(6);
      object i = random.Next(12) == 0 ? null : random.Next(6) == 0 ? edges[random.Next(edges.Length)] : random.Next(-6, 12);
      object j = random.Next(10) == 0 ? null : random.Next(-1000, 1000);
      object k = random.Next(15) == 0 ? null : random.Next(-50, 50);
      object r = random.Next(10) == 0 ? null : random.Next(8) == 0 ? doubleEdges[random.Next(doubleEdges.Length)] : (random.NextDouble() - 0.4) * 10;
      object sv = random.Next(7) == 0 ? null : random.Next(4) == 0 ? 0.0 : Math.Round((random.NextDouble() - 0.5) * 8, 1);
      object b = random.Next(8) == 0 ? null : random.Next(2) == 0;
      object d = random.Next(11) == 0 ? null : new DateOnly(2020, 1, 1).AddDays(random.Next(120));
      object ts = random.Next(11) == 0 ? null : new DateTime(2020, 1, 1).AddMinutes(random.Next(60 * 24 * 60));
      object name = random.Next(13) == 0 ? null : Name(random);
      s.Execute("INSERT INTO t VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)", id, g, i, j, k, r, sv, b, d, ts, name);
    }
    s.Execute("INSERT INTO small VALUES (1, 0.5), (2, -0.0), (NULL, 2.5), (3, NULL), (5, 0.0)");
    s.Execute("COMMIT");
  }

  static string Name(Random random)
  {
    string[] parts = ["ab", "AB", "aB", "cd", "CD", "-1", "-", "é", "É", "@", "[", "`", "{", "x", "Long text that spans a vector "];
    var sb = new StringBuilder();
    for (var p = random.Next(6); p >= 0; --p)
      sb.Append(parts[random.Next(parts.Length)]);
    return sb.ToString();
  }

  static string Run(ZoneTreeSqlSession s, string sql)
  {
    try
    {
      var sb = new StringBuilder();
      using var q = s.Prepare(sql);
      if (sql.Contains("?1", StringComparison.Ordinal))
      {
        q.Bind(1, -3L);
        q.Bind(2, 4L);
      }
      while (q.Step())
      {
        for (var c = 0; c < q.ColumnCount; ++c)
        {
          var v = q.GetValue(c);
          sb.Append(v.IsNull ? "NULL" : v.Type == Types.SqlType.Real ? v.Double.ToString("R", CultureInfo.InvariantCulture) : v.ToString());
          sb.Append('|');
        }
        sb.Append('\n');
      }
      return sb.ToString();
    }
    catch (ZoneTreeSqlException e)
    {
      return "error: " + e.Message;
    }
  }

  static List<string> RunAll(ZoneTreeSqlSession s, bool forceScalar)
  {
    Kernels.ForceScalar = forceScalar;
    try
    {
      return Queries.Select(q => Run(s, q)).ToList();
    }
    finally
    {
      Kernels.ForceScalar = false;
    }
  }

  [TestCase(false)]
  [TestCase(true)]
  public void SameResultsWithAndWithoutSimd(bool parallel)
  {
    using var db = Open(parallel);
    using var s = db.OpenSession();
    Fill(s);
    var scalar = RunAll(s, true);
    var vector = RunAll(s, false);
    for (var q = 0; q < Queries.Length; ++q)
      Assert.That(vector[q], Is.EqualTo(scalar[q]), Queries[q]);
    // The data reaches the paths it is meant to: overflow errors, NULL results and empty lists.
    Assert.That(scalar[Array.IndexOf(Queries, "SELECT sum(i) FROM t")], Does.StartWith("error: integer overflow"));
    Assert.That(scalar[Array.IndexOf(Queries, "SELECT sum(i * j) FROM t")], Does.StartWith("error: integer overflow"));
    Assert.That(scalar[Array.IndexOf(Queries, "SELECT count(*) FROM t WHERE i BETWEEN 4 AND -3")], Is.EqualTo("0|\n"));
  }

  /// <summary>
  /// Fused ranges and integer IN lists against expansions that take the general paths: a
  /// column with + 0 is not a column, and IN is the OR of equalities in three-valued logic.
  /// </summary>
  static readonly (string Fused, string Expanded)[] Equivalences =
  [
    ("name LIKE '%ab%'", "instr(lower(name), 'ab') > 0"),
    ("name LIKE '%aBc%'", "instr(lower(name), 'abc') > 0"),
    ("name LIKE 'ab%'", "substr(lower(name), 1, 2) = 'ab'"),
    ("name LIKE '%cd'", "substr(lower(name), -2) = 'cd'"),
    ("name LIKE 'abcd'", "lower(name) = 'abcd'"),
    ("name LIKE '%-1%'", "instr(name, '-1') > 0"),
    ("name LIKE '%a long text that spans a vector x%'", "instr(lower(name), 'a long text that spans a vector x') > 0"),
    ("i BETWEEN -3 AND 4", "(i + 0) BETWEEN -3 AND 4"),
    ("i NOT BETWEEN -3 AND 4", "(i + 0) NOT BETWEEN -3 AND 4"),
    ("i > -3 AND i < 4", "(i + 0) > -3 AND (i + 0) < 4"),
    ("4 > i AND -3 <= i", "(i + 0) < 4 AND (i + 0) >= -3"),
    ("i > -3 AND i <= 4", "(i + 0) > -3 AND (i + 0) <= 4"),
    ("-3 < i AND 4 >= i", "(i + 0) > -3 AND (i + 0) <= 4"),
    ("i >= 4 AND i <= -3", "(i + 0) >= 4 AND (i + 0) <= -3"),
    ("i BETWEEN NULL AND 4", "(i + 0) BETWEEN NULL AND 4"),
    ("i BETWEEN -3 AND NULL", "(i + 0) BETWEEN -3 AND NULL"),
    ("i BETWEEN ?1 AND ?2", "(i + 0) BETWEEN ?1 AND ?2"),
    ("i BETWEEN -9223372036854775808 AND 9223372036854775807", "i IS NOT NULL OR NULL"),
    ("r BETWEEN -0.0 AND 2.5", "(r + 0.0) BETWEEN -0.0 AND 2.5"),
    ("r > 0.0 AND r < 1e308", "(r + 0.0) > 0.0 AND (r + 0.0) < 1e308"),
    ("d BETWEEN '2020-02-01' AND '2020-03-01'", "NOT (d < '2020-02-01' OR d > '2020-03-01')"),
    ("ts > '2020-01-10' AND ts <= '2020-02-10'", "NOT (ts <= '2020-01-10' OR ts > '2020-02-10')"),
    ("i IN (1, 2, 3)", "i = 1 OR i = 2 OR i = 3"),
    ("i NOT IN (1, 2, 3)", "NOT (i = 1 OR i = 2 OR i = 3)"),
    ("i IN (1, NULL)", "i = 1 OR i = NULL"),
    ("i NOT IN (2, NULL)", "NOT (i = 2 OR i = NULL)"),
    ("i IN (?1, ?2)", "i = ?1 OR i = ?2"),
    ("j IN (1, 1, -999, 999)", "j = 1 OR j = -999 OR j = 999"),
    ("i IN (9223372036854775807, -9223372036854775808)", "i = 9223372036854775807 OR i = -9223372036854775808"),
    ("i IN (0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, -1, -2)",
        "i = 0 OR i = 1 OR i = 2 OR i = 3 OR i = 4 OR i = 5 OR i = 6 OR i = 7 OR i = 8 OR i = 9 OR i = 10 OR i = 11 OR i = 12 OR i = 13 OR i = 14 OR i = 15 OR i = 16 OR i = 17 OR i = -1 OR i = -2"),
    ("i NOT IN (0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, -1, NULL)",
        "NOT (i = 0 OR i = 1 OR i = 2 OR i = 3 OR i = 4 OR i = 5 OR i = 6 OR i = 7 OR i = 8 OR i = 9 OR i = 10 OR i = 11 OR i = 12 OR i = 13 OR i = 14 OR i = 15 OR i = 16 OR i = 17 OR i = -1 OR i = NULL)"),
  ];

  [TestCase(false)]
  [TestCase(true)]
  public void FusedRangesAndListsMatchTheirExpansions(bool forceScalar)
  {
    using var db = Open(false);
    using var s = db.OpenSession();
    Fill(s);
    Kernels.ForceScalar = forceScalar;
    try
    {
      foreach (var (fused, expanded) in Equivalences)
      {
        var sql = $"SELECT count(*), count(*) FILTER (WHERE ({fused}) IS NULL), count(*) FILTER (WHERE {fused}) FROM t WHERE ({fused}) IS NOT ({expanded})";
        Assert.That(Run(s, sql), Does.StartWith("0|0|0|"), fused);
        var counts = Run(s, $"SELECT count(*) FILTER (WHERE {fused}), count(*) FILTER (WHERE ({fused}) IS NULL) FROM t");
        Assert.That(counts, Is.EqualTo(Run(s, $"SELECT count(*) FILTER (WHERE {expanded}), count(*) FILTER (WHERE ({expanded}) IS NULL) FROM t")), fused);
      }
    }
    finally
    {
      Kernels.ForceScalar = false;
    }
  }

  [Test]
  public void SameResultsSerialAndParallel()
  {
    using var serialDb = Open(false);
    using var serial = serialDb.OpenSession();
    Fill(serial);
    using var parallelDb = Open(true);
    using var parallel = parallelDb.OpenSession();
    Fill(parallel);
    foreach (var sql in Queries)
    {
      // Double sums depend on how rows fall into chunks and partitions: compare those with
      // a relative tolerance, everything else exactly.
      var a = Run(serial, sql);
      var b = Run(parallel, sql);
      if (sql.Contains("sum(r", StringComparison.Ordinal) || sql.Contains("avg(", StringComparison.Ordinal) ||
          sql.Contains("total(", StringComparison.Ordinal) || sql.Contains("sum(s", StringComparison.Ordinal))
        AssertClose(a, b, sql);
      else
        Assert.That(b, Is.EqualTo(a), sql);
    }
  }

  static void AssertClose(string a, string b, string sql)
  {
    var x = a.Split('|', '\n');
    var y = b.Split('|', '\n');
    Assert.That(y, Has.Length.EqualTo(x.Length), sql);
    for (var i = 0; i < x.Length; ++i)
    {
      if (double.TryParse(x[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var p) &&
          double.TryParse(y[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var q) && double.IsFinite(p))
        Assert.That(q, Is.EqualTo(p).Within(Math.Abs(p) * 1e-12 + 1e-12), sql);
      else
        Assert.That(y[i], Is.EqualTo(x[i]), sql);
    }
  }
}
