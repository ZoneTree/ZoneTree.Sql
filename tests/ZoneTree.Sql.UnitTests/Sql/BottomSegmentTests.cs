using ZoneTree.Sql.Storage;

namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>
/// Databases larger than one disk segment: ZoneTree moves segments past its limit into a
/// bottom layer and merges it size-tiered. Parallel scans split, and the planner counts
/// rows, over all of them.
/// </summary>
public sealed class BottomSegmentTests
{
  static string Query(ZoneTreeSqlSession s, string sql)
  {
    using var q = s.Prepare(sql);
    var rows = new List<string>();
    while (q.Step())
      rows.Add(string.Join("|", Enumerable.Range(0, q.ColumnCount).Select(c => q.GetValue(c).IsNull ? "NULL" : q.GetValue(c).ToString())));
    return string.Join("\n", rows);
  }

  [Test]
  public void ScansAndCountsAcrossBottomSegments()
  {
    var root = Path.Combine(Path.GetTempPath(), "ztsql-bottom-" + Guid.NewGuid().ToString("N"));
    try
    {
      var options = new ZoneTreeSqlOptions
      {
        DataDirectory = root,
        DiskSegmentMaxItemCount = 10_000,
        MutableSegmentMaxItemCount = 8_000,
        ParallelScanThreshold = 1_000,
      };
      var db = ZoneTreeSqlDatabase.Open(options);
      var s = db.OpenSession();
      s.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, g INTEGER, v INTEGER)");
      for (var batch = 0; batch < 12; ++batch)
      {
        s.Execute("INSERT INTO t SELECT value, value % 7, value * 2 FROM generate_series(?, ?)", batch * 10_000 + 1, (batch + 1) * 10_000);
        db.Checkpoint();
      }
      var maintenance = db.Store.Tree.Maintenance.ZoneTree.Maintenance;
      Assert.That(maintenance.BottomSegments.Count, Is.GreaterThan(0), "the data spans bottom segments");
      // ZoneTree's maintainer merged them size-tiered: never four of about one size left.
      Assert.That(maintenance.BottomSegments.Count, Is.LessThanOrEqualTo(4));
      var b = new KeyBuilder();
      b.WriteInt64(db.Catalog.Tables["t"].StorageId);
      var lower = b.ToKey();
      b.AppendPrefixEnd();
      var upper = b.ToKey();
      // Counted from the sparse arrays: each bound is off by less than half a step (64).
      Assert.That(global::ZoneTree.Sql.Storage.Segments.Count(db.Store, in lower, in upper), Is.EqualTo(120_000).Within(1).Percent);
      var splits = global::ZoneTree.Sql.Execution.RangeSplitter.Split(new global::ZoneTree.Sql.Execution.ExecContext { Database = db }, lower, upper, 8);
      // Seven partitions of at least 16,384 records, balanced over all the segments.
      Assert.That(splits, Has.Count.EqualTo(6));
      var bounds = new List<global::ZoneTree.Sql.Storage.StoreKey> { lower };
      bounds.AddRange(splits);
      bounds.Add(upper);
      for (var i = 0; i + 1 < bounds.Count; ++i)
      {
        var (from, to) = (bounds[i], bounds[i + 1]);
        Assert.That(global::ZoneTree.Sql.Storage.Segments.Count(db.Store, in from, in to), Is.InRange(120_000 / 7 * 3 / 4, 120_000 / 7 * 5 / 4));
      }
      // A parallel aggregate and a parallel sort see every row once.
      Assert.That(Query(s, "SELECT g, count(*), sum(v) FROM t GROUP BY g ORDER BY g"), Is.EqualTo(string.Join("\n",
          Enumerable.Range(0, 7).Select(g => $"{g}|{Enumerable.Range(1, 120_000).Count(x => x % 7 == g)}|{Enumerable.Range(1, 120_000).Where(x => x % 7 == g).Sum(x => 2L * x)}"))));
      Assert.That(Query(s, "SELECT id FROM t ORDER BY v DESC LIMIT 3"), Is.EqualTo("120000\n119999\n119998"));
      // VACUUM merges the bottom layer into one segment.
      s.Execute("VACUUM");
      Assert.That(maintenance.BottomSegments.Count, Is.LessThanOrEqualTo(1));
      Assert.That(Query(s, "SELECT count(*), sum(v) FROM t"), Is.EqualTo($"120000|{Enumerable.Range(1, 120_000).Sum(x => 2L * x)}"));
      // The merged layout survives reopening.
      s.Dispose();
      db.Dispose();
      db = ZoneTreeSqlDatabase.Open(options);
      s = db.OpenSession();
      Assert.That(db.Store.Tree.Maintenance.ZoneTree.Maintenance.BottomSegments.Count, Is.LessThanOrEqualTo(1));
      Assert.That(Query(s, "SELECT count(*), sum(v) FROM t"), Is.EqualTo($"120000|{Enumerable.Range(1, 120_000).Sum(x => 2L * x)}"));
      s.Dispose();
      db.Dispose();
    }
    finally
    {
      if (Directory.Exists(root))
        Directory.Delete(root, true);
    }
  }
}
