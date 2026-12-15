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
  public void FilteredResultsFollowTheSessionAndKeepScanOrderAcrossResets()
  {
    const string Sql = "SELECT id, g FROM t WHERE g = ?1";
    using var q = session.Prepare(Sql);
    long[] Read(int group)
    {
      q.Reset();
      q.Bind(1, group);
      var ids = new List<long>();
      while (q.Step())
        ids.Add(q.GetInt64(0));
      return [.. ids];
    }

    const string Range = "SELECT id, g FROM t WHERE g >= 1 AND g < 2";
    session.MaxDegreeOfParallelism = 16;
    Assert.That(ScanLoops(Range), Is.EqualTo(7), "every partition runs even when workers handle multiple partitions");
    session.MaxDegreeOfParallelism = 4;
    var expected = Enumerable.Range(1, RowCount).Where(id => id % 3 == 1).Select(id => (long)id).ToArray();
    session.QueryMemoryLimit = 1 << 20;
    q.Bind(1, 0);
    Assert.That(q.Step(), Is.True);
    Assert.That(Read(1), Is.EqualTo(expected), "reset after one row");
    Assert.That(Read(4), Is.Empty);
    session.QueryMemoryLimit = 64;
    Assert.That(Read(1), Is.EqualTo(expected), "restart serially when the result does not fit");
    session.QueryMemoryLimit = 0;
    session.MaxDegreeOfParallelism = 1;
    Assert.That(ScanLoops(Range), Is.EqualTo(1));
    Assert.That(Read(1), Is.EqualTo(expected));
    session.MaxDegreeOfParallelism = 4;
    Assert.That(Read(1), Is.EqualTo(expected));

    session.Execute("BEGIN IMMEDIATE");
    session.Execute("UPDATE t SET g = 4 WHERE id = 1");
    Assert.That(ScanLoops(Range), Is.EqualTo(1));
    Assert.That(Read(4), Is.EqualTo(new long[] { 1 }), "read the transaction's own write");
    session.Execute("ROLLBACK");
  }

  [Test]
  public void ParallelMergeResetsAfterPartialReadsAndChangingLimits()
  {
    const string Sql = "SELECT id FROM t ORDER BY id % 13 LIMIT ?1 OFFSET ?2";
    Assert.That(ScanLoops("SELECT id FROM t ORDER BY id % 13 LIMIT 100"), Is.GreaterThan(1));
    var sorted = Enumerable.Range(1, RowCount).OrderBy(id => id % 13).Select(id => (long)id).ToArray();
    using var q = session.Prepare(Sql);
    q.Bind(1, 5000);
    q.Bind(2, 0);
    Assert.That(q.Step(), Is.True);
    q.Reset();
    foreach (var (take, skip) in new[] { (1, 9), (0, 0), (4100, 100), (25, RowCount), (100, 0) })
    {
      q.Bind(1, take);
      q.Bind(2, skip);
      var ids = new List<long>();
      while (q.Step())
        ids.Add(q.GetInt64(0));
      Assert.That(ids, Is.EqualTo(sorted.Skip(skip).Take(take)));
      q.Reset();
    }
  }

  [TestCase("INTEGER", "t.g")]
  [TestCase("TEXT", "CAST(t.g AS TEXT)")]
  public void SharedHashTablesRebuildKeysAndRowsAtEachSnapshot(string type, string key)
  {
    session.Execute($"CREATE TABLE labels (k {type}, note TEXT)");
    session.Execute($"INSERT INTO labels VALUES (CAST(1 AS {type}), 'old'), (CAST(1 AS {type}), NULL), (NULL, 'missing')");
    var sql = $"SELECT l.note, count(*), min(t.id) FROM t JOIN labels l ON {key} = l.k GROUP BY l.note";
    Assert.That(ScanLoops(sql), Is.GreaterThan(1));
    using var q = session.Prepare(sql);
    Assert.That(q.Step(), Is.True);
    q.Reset();
    Assert.That(Rows(q), Is.EquivalentTo(new[] { "old|6667|1", "NULL|6667|1" }));

    using var writer = db.OpenSession();
    writer.Execute("DELETE FROM labels");
    Assert.That(Rows(q), Is.Empty);
    writer.Execute($"INSERT INTO labels VALUES (CAST(0 AS {type}), 'new')");
    foreach (var limit in new[] { 0, 1024 * 1024, 0, 0 })
    {
      session.QueryMemoryLimit = limit;
      Assert.That(Rows(q), Is.EqualTo(new[] { "new|6666|3" }));
    }
  }

  [Test]
  public void ParallelTextGroupsGrowAndShrinkAcrossExecutions()
  {
    const string Sql = "SELECT CAST(id % ?1 AS TEXT) AS k, count(*), min(id) FROM t GROUP BY k";
    using var q = session.Prepare(Sql);
    foreach (var groups in new[] { 9, 513, 1, 17 })
    {
      q.Bind(1, groups);
      var expected = Enumerable.Range(1, RowCount).GroupBy(id => id % groups)
          .Select(g => $"{g.Key}|{g.Count()}|{g.Min()}").ToArray();
      Assert.That(Rows(q), Is.EquivalentTo(expected));
    }
  }

  [Test]
  public void ReusedFilteredPartitionsForgetRowsAndNullsAfterPartialReads()
  {
    session.Execute("ALTER TABLE t ADD COLUMN note TEXT DEFAULT 'old'");
    session.Execute("ALTER TABLE t ADD COLUMN data BLOB");
    session.Execute("UPDATE t SET note = NULL, data = X'0102' WHERE g = 1");
    session.Execute("UPDATE t SET note = 'new' WHERE g = 2");
    const string Sql = "SELECT id, note, data FROM t WHERE g = ?1";
    Assert.That(ScanLoops("SELECT id, note, data FROM t WHERE g = 1"), Is.GreaterThan(1));
    using var q = session.Prepare(Sql);
    q.Bind(1, 1);
    Assert.That(q.Step(), Is.True);
    Assert.That(q.IsNull(1), Is.True);
    Assert.That(q.GetBlob(2), Is.EqualTo(new byte[] { 1, 2 }));
    q.Reset();

    // Alternate populated, empty and old-layout rows on the same prepared plan.
    foreach (var group in new[] { 2, 4, 1, 0, 2 })
    {
      q.Bind(1, group);
      var first = group == 0 ? 3 : group;
      var count = 0;
      while (q.Step())
      {
        Assert.That(q.GetInt64(0), Is.EqualTo(first + 3L * count));
        if (group == 1)
        {
          Assert.That(q.IsNull(1), Is.True);
          Assert.That(q.GetBlob(2), Is.EqualTo(new byte[] { 1, 2 }));
        }
        else
        {
          Assert.That(q.GetString(1), Is.EqualTo(group == 0 ? "old" : "new"));
          Assert.That(q.IsNull(2), Is.True);
        }
        ++count;
      }
      Assert.That(count, Is.EqualTo(group == 4 ? 0 : (RowCount - first) / 3 + 1));
      q.Reset();
    }
  }

  [Test]
  public void FilteredResultsKeepTheSnapshotWhenAnotherSessionUpdatesAnOverflowValue()
  {
    session.Execute("ALTER TABLE t ADD COLUMN note TEXT");
    var text = new string('a', 8192);
    session.Execute("UPDATE t SET note = ? WHERE id = 19999", text);
    const string Sql = "SELECT id, note FROM t WHERE g = 1";
    Assert.That(ScanLoops(Sql), Is.GreaterThan(1));
    using var q = session.Prepare(Sql);
    Assert.That(q.Step(), Is.True);
    Assert.That(q.IsNull(1), Is.True);
    using var writer = db.OpenSession();
    writer.Execute("UPDATE t SET note = 'changed' WHERE id = 19999");
    string last = null;
    while (q.Step())
      last = q.GetString(1);
    Assert.That(last, Is.EqualTo(text));
    q.Reset();
    Assert.That(session.ExecuteScalar("SELECT note FROM t WHERE id = 19999"), Is.EqualTo("changed"));
  }

  [Test]
  public void ResultWorkersCountTowardsPlanRetention()
  {
    db.Options.PlanBufferLimit = 256 * 1024;
    using var q = session.Prepare("SELECT id FROM t WHERE g = 1");
    session.MaxDegreeOfParallelism = 1;
    Assert.That(q.Step(), Is.True);
    q.Reset();
    Assert.That(q.HoldsPlan, Is.True);
    session.MaxDegreeOfParallelism = 4;
    Assert.That(q.Step(), Is.True);
    q.Reset();
    Assert.That(q.HoldsPlan, Is.False);
  }

  [Test]
  public void InterruptStopsReadingBufferedPartitions()
  {
    using var q = session.Prepare("SELECT id FROM t WHERE g = 1");
    Assert.That(q.Step(), Is.True);
    session.Interrupt();
    var e = Assert.Throws<ZoneTreeSqlException>(() =>
    {
      while (q.Step())
      {
      }
    });
    Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Interrupt));
    q.Reset();
    Assert.That(q.Step(), Is.True);
  }

  [Test]
  public void AJoinsBuildSideFollowsTheSessionsDegree()
  {
    // The database's option runs serially; a session that raises its degree gathers a build side in parallel.
    using var serialDb = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { InMemory = true, MaxDegreeOfParallelism = 1, ForceParallelPartitions = 7, ParallelScanThreshold = 0 });
    using var s = serialDb.OpenSession();
    s.Execute("CREATE TABLE a (id INTEGER PRIMARY KEY, k INTEGER)");
    s.Execute("CREATE TABLE b (id INTEGER PRIMARY KEY, k INTEGER)");
    s.Execute("INSERT INTO a SELECT value, value % 1000 FROM generate_series(1, 20000)");
    s.Execute("INSERT INTO b SELECT value, value FROM generate_series(1, 5000)");
    const string Sql = "SELECT a.id, b.id FROM a JOIN b ON a.k = b.k";
    long BuildLoops()
    {
      using var q = s.Prepare("EXPLAIN ANALYZE " + Sql);
      long loops = -1;
      while (q.Step())
      {
        var detail = q.GetString(3);
        if (detail.StartsWith("SCAN b", StringComparison.Ordinal))
          loops = long.Parse(Measured().Match(detail).Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
      }
      return loops;
    }
    using var join = s.Prepare(Sql);
    int Count()
    {
      var n = 0;
      while (join.Step())
        ++n;
      join.Reset();
      return n;
    }
    Assert.That((Count(), BuildLoops()), Is.EqualTo((19_980, 1L)));
    s.MaxDegreeOfParallelism = 4;
    Assert.That(BuildLoops(), Is.GreaterThan(1));
    Assert.That(Count(), Is.EqualTo(19_980), "the prepared statement, planned serially");
    s.MaxDegreeOfParallelism = 1;
    Assert.That((Count(), BuildLoops()), Is.EqualTo((19_980, 1L)));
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
