using System.Text.RegularExpressions;

namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>
/// EXPLAIN ANALYZE runs the statement and lists its plan as EXPLAIN does, each operator with the rows it
/// returned, how often it opened and its time, then the planning and execution times.
/// </summary>
public sealed partial class ExplainAnalyzeTests
{
  const int RowCount = 10_000;

  sealed record PlanRow(long Id, long Parent, string Detail);

  [GeneratedRegex(@"\(rows=(\d+) loops=(\d+) time=[\d.]+ ms\)$")]
  private static partial Regex Measured();

  static ZoneTreeSqlDatabase Open(bool parallel) => ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions
  {
    InMemory = true,
    MaxDegreeOfParallelism = parallel ? 4 : 1,
    ForceParallelPartitions = parallel ? 7 : 0,
  });

  static ZoneTreeSqlSession Load(ZoneTreeSqlDatabase db)
  {
    var s = db.OpenSession();
    s.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, g INTEGER NOT NULL, v INTEGER NOT NULL)");
    s.Execute($"INSERT INTO t SELECT value, value % 10, value % 977 FROM generate_series(1, {RowCount})");
    return s;
  }

  static List<PlanRow> Plan(ZoneTreeSqlSession s, string sql, params object[] arguments)
  {
    using var q = s.Prepare(sql);
    for (var i = 0; i < arguments.Length; ++i)
      q.Bind(i + 1, arguments[i]);
    return Rows(q);
  }

  static List<PlanRow> Rows(ZoneTreeSqlStatement q)
  {
    var rows = new List<PlanRow>();
    while (q.Step())
      rows.Add(new PlanRow(q.GetInt64(0), q.GetInt64(1), q.GetValue(3).ToString()));
    q.Reset();
    return rows;
  }

  static (long Rows, long Loops) Measure(PlanRow row)
  {
    var m = Measured().Match(row.Detail);
    Assert.That(m.Success, Is.True, row.Detail);
    return (long.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture),
        long.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture));
  }

  static PlanRow Find(List<PlanRow> plan, string start) =>
      plan.Single(r => r.Detail.StartsWith(start, StringComparison.Ordinal));

  [Test]
  public void ShowsTheRowsEachOperatorReturned()
  {
    using var db = Open(parallel: false);
    using var s = Load(db);
    var matching = (long)s.ExecuteScalar("SELECT count(*) FROM t WHERE v < 100");
    var plan = Plan(s, "EXPLAIN ANALYZE SELECT g, count(*) FROM t WHERE v < 100 GROUP BY g");
    Assert.That(Measure(Find(plan, "SCAN t")), Is.EqualTo((RowCount, 1L)));
    Assert.That(Measure(Find(plan, "FILTER")).Rows, Is.EqualTo(matching));
    Assert.That(Measure(plan[0]).Rows, Is.EqualTo(10));
    // Every operator under its parent, then the two times at the top level.
    Assert.That(plan[^2].Detail, Does.Match(@"^Planning time: [\d.]+ ms$"));
    Assert.That(plan[^1].Detail, Does.Match(@"^Execution time: [\d.]+ ms \(10 rows\)$"));
    Assert.That(plan[^1].Parent, Is.Zero);
    Assert.That(plan.Take(plan.Count - 2).Skip(1).All(r => r.Parent > 0), Is.True);
  }

  [Test]
  public void StoredComparisonsFilterBeforeKeyDecoding()
  {
    using var db = Open(parallel: false);
    using var s = Load(db);
    var plan = Plan(s, "EXPLAIN ANALYZE SELECT id FROM t WHERE g = ? AND ? < v", 7, 800);
    var matches = (long)s.ExecuteScalar("SELECT count(*) FROM t WHERE g = 7 AND v > 800");
    Assert.That(Measure(Find(plan, "SCAN t WITH EARLY FILTER")).Rows, Is.EqualTo(matches));
    Assert.That(plan.Any(r => r.Detail.StartsWith("FILTER", StringComparison.Ordinal)), Is.False);
    Assert.That(Measure(plan[0]).Rows, Is.EqualTo(matches));

    foreach (var filter in new[] { "g = 7 OR v > 800", "g = 7 AND v + 1 > 800", "g IS NOT 7" })
    {
      var ordinary = Plan(s, "EXPLAIN ANALYZE SELECT id FROM t WHERE " + filter);
      Assert.That(Measure(Find(ordinary, "SCAN t")).Rows, Is.EqualTo(RowCount), filter);
    }
  }

  [Test]
  public void OnlySelectiveFullScansGatherQueryResults()
  {
    using var db = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { InMemory = true, MaxDegreeOfParallelism = 4 });
    using var s = Load(db);
    const string Sql = "SELECT id, v FROM t WHERE g = 7 AND v > 500";
    var plan = Plan(s, "EXPLAIN ANALYZE " + Sql);
    Assert.That(plan[0].Detail, Does.StartWith("GATHER"));
    Assert.That(Measure(Find(plan, "SCAN t")).Loops, Is.GreaterThan(1));
    Assert.That(Measure(plan[0]).Rows, Is.EqualTo(s.ExecuteScalar("SELECT count(*) FROM t WHERE g = 7 AND v > 500")));
    foreach (var sql in new[]
    {
      Sql + " LIMIT 1",
      "SELECT id FROM t WHERE g <> 2",
      "SELECT id + 1 FROM t WHERE g = 7",
      "SELECT id FROM t WHERE g = 7 AND v IN (SELECT v FROM t WHERE id = 1)",
      "SELECT id FROM t WHERE id BETWEEN 10 AND 20 AND g = 7",
    })
      Assert.That(Plan(s, "EXPLAIN " + sql).Any(r => r.Detail.StartsWith("GATHER", StringComparison.Ordinal)), Is.False, sql);

    db.Options.ParallelScanThreshold = 100_000;
    Assert.That(Measure(Find(Plan(s, "EXPLAIN ANALYZE " + Sql), "SCAN t")).Loops, Is.EqualTo(1));
    s.Execute("CREATE INDEX t_g ON t(g)");
    db.Options.ParallelScanThreshold = 0;
    Assert.That(Plan(s, "EXPLAIN " + Sql)[0].Detail, Does.Not.StartWith("GATHER"));
  }

  [Test]
  public void AResultThatOutgrowsTheEstimateStreamsWithoutLosingRows()
  {
    using var db = Open(parallel: true);
    using var s = db.OpenSession();
    s.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, g INTEGER, note TEXT)");
    s.Execute("INSERT INTO t SELECT value, 1, repeat('x', 128) FROM generate_series(1, 10000)");
    const string Sql = "SELECT id, note FROM t WHERE g = 1";
    var plan = Plan(s, "EXPLAIN ANALYZE " + Sql);
    Assert.That(plan[0].Detail, Does.StartWith("GATHER (serial)"));
    Assert.That(Measure(plan[0]).Rows, Is.EqualTo(10_000));
    using var q = s.Prepare(Sql);
    var ids = new List<long>();
    while (q.Step())
      ids.Add(q.GetInt64(0));
    Assert.That(ids, Is.EqualTo(Enumerable.Range(1, 10_000).Select(id => (long)id)));
  }

  [Test]
  public void TopNPrunesOnlyDirectColumnScans()
  {
    using var db = Open(parallel: false);
    using var s = Load(db);
    var direct = Plan(s, "EXPLAIN ANALYZE SELECT id FROM t ORDER BY v DESC, id LIMIT 10");
    Assert.That(Measure(Find(direct, "SCAN t")).Rows, Is.LessThan(RowCount));
    Assert.That(Measure(direct[0]).Rows, Is.EqualTo(10));
    // Computed results and secondary sort expressions must still run for every input.
    foreach (var sql in new[]
    {
      "SELECT id + 1 FROM t ORDER BY v DESC LIMIT 10",
      "SELECT id FROM t ORDER BY v DESC, g + 1 LIMIT 10",
    })
      Assert.That(Measure(Find(Plan(s, "EXPLAIN ANALYZE " + sql), "SCAN t")).Rows, Is.EqualTo(RowCount), sql);
  }

  [Test]
  public void ParallelWorkersAddUpUnderTheSerialPlan()
  {
    using var db = Open(parallel: true);
    using var s = Load(db);
    var plan = Plan(s, "EXPLAIN ANALYZE SELECT g, count(*) FROM t WHERE v < 100 GROUP BY g");
    // Each partition opens its worker's scan: together they read the table once.
    var (rows, loops) = Measure(Find(plan, "SCAN t"));
    Assert.That(rows, Is.EqualTo(RowCount));
    Assert.That(loops, Is.GreaterThan(1));
    Assert.That(Measure(plan[0]).Rows, Is.EqualTo(10));
  }

  [Test]
  public void RunsDmlAndCountsItsChanges()
  {
    using var db = Open(parallel: false);
    using var s = Load(db);
    var plan = Plan(s, "EXPLAIN ANALYZE UPDATE t SET v = -1 WHERE g = 3");
    Assert.That(plan[^1].Detail, Does.EndWith("(1000 rows changed)"));
    Assert.That(s.ExecuteScalar("SELECT count(*) FROM t WHERE v = -1"), Is.EqualTo(1000L));
    // In a transaction, its changes roll back with it.
    s.Execute("BEGIN");
    plan = Plan(s, "EXPLAIN ANALYZE DELETE FROM t WHERE g = 1");
    Assert.That(plan[^1].Detail, Does.EndWith("(1000 rows changed)"));
    Assert.That(s.ExecuteScalar("SELECT count(*) FROM t"), Is.EqualTo(9000L));
    s.Execute("ROLLBACK");
    Assert.That(s.ExecuteScalar("SELECT count(*) FROM t"), Is.EqualTo((long)RowCount));
  }

  [Test]
  public void AnOperatorThatNeverRanSaysSo()
  {
    using var db = Open(parallel: false);
    using var s = Load(db);
    // DELETE without a WHERE swaps the table's storage and never runs its scan.
    var plan = Plan(s, "EXPLAIN ANALYZE DELETE FROM t");
    Assert.That(Find(plan, "SCAN t").Detail, Does.EndWith("(never executed)"));
    Assert.That(plan[^1].Detail, Does.EndWith($"({RowCount} rows changed)"));
    Assert.That(s.ExecuteScalar("SELECT count(*) FROM t"), Is.EqualTo(0L));
  }

  [Test]
  public void BindsParametersAndMeasuresEachRunAfresh()
  {
    using var db = Open(parallel: false);
    using var s = Load(db);
    using var q = s.Prepare("EXPLAIN ANALYZE SELECT count(*) FROM t WHERE g = ?1");
    for (var run = 0; run < 2; ++run)
    {
      q.Bind(1, 5);
      var plan = Rows(q);
      // A plan of its own each run: the counts never carry over.
      Assert.That(Measure(Find(plan, "SCAN t")), Is.EqualTo((RowCount, 1L)));
      Assert.That(Measure(Find(plan, "FILTER")).Rows, Is.EqualTo(1000));
    }
    // The same query runs as usual afterwards.
    Assert.That(s.ExecuteScalar("SELECT count(*) FROM t WHERE g = ?1", 5), Is.EqualTo(1000L));
  }

  [Test]
  public void ExplainWithoutAnalyzeNeitherRunsNorMeasures()
  {
    using var db = Open(parallel: false);
    using var s = Load(db);
    var plan = Plan(s, "EXPLAIN DELETE FROM t WHERE g = 1");
    Assert.That(plan.Select(r => r.Detail), Has.None.Contains("rows=").And.None.Contains("never executed").And.None.StartsWith("Execution time"));
    Assert.That(s.ExecuteScalar("SELECT count(*) FROM t"), Is.EqualTo((long)RowCount));
  }
}
