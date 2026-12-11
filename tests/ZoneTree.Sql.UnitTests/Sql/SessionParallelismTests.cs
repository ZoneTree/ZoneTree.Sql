using System.Text.RegularExpressions;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>
/// A session's degree of parallelism (ZoneTreeSqlSession.MaxDegreeOfParallelism, PRAGMA threads): read at each
/// execution, so 1 runs a prepared parallel aggregate serially, with the same results.
/// </summary>
public sealed partial class SessionParallelismTests
{
  const int RowCount = 20_000;

  ZoneTreeSqlDatabase db;

  ZoneTreeSqlSession session;

  /// <summary>Calls of the merge of a user aggregate: partitions' states merge only in a parallel aggregate.</summary>
  int merges;

  [GeneratedRegex(@"\(rows=(\d+) loops=(\d+) time=")]
  private static partial Regex Measured();

  [SetUp]
  public void Open()
  {
    db = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { InMemory = true, MaxDegreeOfParallelism = 4, ForceParallelPartitions = 7 });
    db.CreateAggregate<long>("total2", 1, SqlType.Integer, () => 0, (t, args) => t + args[0].Int64, t => SqlValue.Integer(t),
        (a, b) =>
        {
          Interlocked.Increment(ref merges);
          return a + b;
        });
    session = db.OpenSession();
    session.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, g INTEGER NOT NULL)");
    session.Execute($"INSERT INTO t SELECT value, value % 3 FROM generate_series(1, {RowCount})");
  }

  [TearDown]
  public void Close()
  {
    session.Dispose();
    db.Dispose();
  }

  static List<string> Rows(ZoneTreeSqlStatement q)
  {
    var rows = new List<string>();
    while (q.Step())
      rows.Add($"{q.GetValue(0)}|{q.GetValue(1)}|{q.GetValue(2)}");
    q.Reset();
    return rows;
  }

  /// <summary>How often EXPLAIN ANALYZE says the table's scan opened: once serially, once per partition in parallel.</summary>
  long ScanLoops(string sql)
  {
    using var q = session.Prepare("EXPLAIN ANALYZE " + sql);
    long loops = -1;
    while (q.Step())
    {
      var detail = q.GetString(3);
      if (detail.StartsWith("SCAN t", StringComparison.Ordinal))
        loops = long.Parse(Measured().Match(detail).Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
    }
    return loops;
  }

  [Test]
  public void DegreeOneRunsAPreparedAggregateSeriallyWithTheSameResults()
  {
    const string Sql = "SELECT g, total2(id), sum(id) FROM t GROUP BY g ORDER BY g";
    var expected = new[] { "0|66663333|66663333", "1|66670000|66670000", "2|66676667|66676667" };
    using var q = session.Prepare(Sql);
    Assert.That(session.MaxDegreeOfParallelism, Is.EqualTo(4), "the database's");
    Assert.That(Rows(q), Is.EqualTo(expected));
    Assert.That(merges, Is.GreaterThan(0), "parallel");
    Assert.That(ScanLoops(Sql), Is.GreaterThan(1));

    // The plan the statement keeps reads the degree when it runs.
    session.Execute("PRAGMA threads = 0");
    Assert.That(session.MaxDegreeOfParallelism, Is.EqualTo(1));
    merges = 0;
    Assert.That(Rows(q), Is.EqualTo(expected));
    Assert.That(merges, Is.Zero, "serial");
    Assert.That(ScanLoops(Sql), Is.EqualTo(1));

    session.MaxDegreeOfParallelism = 2;
    Assert.That(Rows(q), Is.EqualTo(expected));
    Assert.That(merges, Is.GreaterThan(0), "parallel again");
  }

  [Test]
  public void EachSessionHasItsOwnDegree()
  {
    using var other = db.OpenSession();
    session.MaxDegreeOfParallelism = 1;
    Assert.That(other.MaxDegreeOfParallelism, Is.EqualTo(4));
    using var q = other.Prepare("SELECT g, total2(id), sum(id) FROM t GROUP BY g ORDER BY g");
    var parallel = Rows(q);
    Assert.That(parallel, Has.Count.EqualTo(3));
    Assert.That(merges, Is.GreaterThan(0));
    merges = 0;
    using var serial = session.Prepare("SELECT g, total2(id), sum(id) FROM t GROUP BY g ORDER BY g");
    Assert.That(Rows(serial), Is.EqualTo(parallel));
    Assert.That(merges, Is.Zero);
  }

  [Test]
  public void FollowsTheDatabasesOptionUntilSet()
  {
    Assert.That(Query(session, "PRAGMA threads"), Is.EqualTo("3"));
    db.Options.MaxDegreeOfParallelism = 6;
    Assert.That(session.MaxDegreeOfParallelism, Is.EqualTo(6));
    Assert.That(Query(session, "PRAGMA threads = 1"), Is.EqualTo("1"));
    db.Options.MaxDegreeOfParallelism = 8;
    Assert.That(session.MaxDegreeOfParallelism, Is.EqualTo(2), "set: the session's own");
    session.Reset();
    Assert.That(session.MaxDegreeOfParallelism, Is.EqualTo(8), "reset: the database's again");
  }

  [Test]
  public void RefusesInvalidValues()
  {
    Assert.That(() => session.MaxDegreeOfParallelism = 0, Throws.TypeOf<ArgumentOutOfRangeException>());
    Assert.That(() => session.MaxDegreeOfParallelism = 1025, Throws.TypeOf<ArgumentOutOfRangeException>());
    foreach (var value in new[] { "-1", "x", "1024", "100000", "2147483647" })
    {
      var e = Assert.Throws<ZoneTreeSqlException>(() => session.Execute($"PRAGMA threads = '{value}'"));
      Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Error), value);
    }
    Assert.That(session.MaxDegreeOfParallelism, Is.EqualTo(4));
    // The degree goes up to 1,024, as the database's option reads.
    Assert.That(Query(session, "PRAGMA threads = 1023"), Is.EqualTo("1023"));
    session.MaxDegreeOfParallelism = 1024;
    session.Reset();
    db.Options.MaxDegreeOfParallelism = 5000;
    Assert.That((session.MaxDegreeOfParallelism, Query(session, "PRAGMA threads")), Is.EqualTo((1024, "1023")));
    db.Options.MaxDegreeOfParallelism = 0;
    Assert.That((session.MaxDegreeOfParallelism, Query(session, "PRAGMA threads")), Is.EqualTo((1, "0")));
    db.Options.MaxDegreeOfParallelism = 4;
  }

  [Test]
  public void TheEnginesOwnParallelWorkFollowsTheSession()
  {
    // CREATE INDEX, ANALYZE and the truncate's count read the session's degree; their results do not depend on it.
    session.MaxDegreeOfParallelism = 1;
    session.Execute("CREATE INDEX t_g ON t (g)");
    session.Execute("ANALYZE t");
    Assert.That(session.ExecuteScalar("SELECT count(*) FROM t WHERE g = 1"), Is.EqualTo((long)RowCount / 3 + 1));
    Assert.That(session.Execute("DELETE FROM t"), Is.EqualTo(RowCount));
    Assert.That(Query(session, "PRAGMA integrity_check"), Is.EqualTo("ok"));
  }

  /// <summary>Runs a statement and returns its rows, newline-separated, columns joined by '|'.</summary>
  static string Query(ZoneTreeSqlSession session, string sql)
  {
    using var q = session.Prepare(sql);
    var rows = new List<string>();
    while (q.Step())
      rows.Add(string.Join("|", Enumerable.Range(0, q.ColumnCount).Select(c => q.GetValue(c).ToString())));
    return string.Join("\n", rows);
  }
}
