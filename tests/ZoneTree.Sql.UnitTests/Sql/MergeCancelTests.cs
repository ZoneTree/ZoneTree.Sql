namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>
/// Running merges can be stopped, as ztsql does when Ctrl+C interrupts a close that waits for one: the database
/// closes with every row, and later merges run as usual.
/// </summary>
public sealed class MergeCancelTests
{
  static ZoneTreeSqlDatabase Open(string root) =>
      ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { DataDirectory = root, MutableSegmentMaxItemCount = 5_000 });

  /// <summary>Many small memory segments, so merges run while the rows go in.</summary>
  static void Load(ZoneTreeSqlSession s)
  {
    s.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT NOT NULL)");
    s.Execute("CREATE INDEX t_v ON t (v)");
    for (var round = 0; round < 20; ++round)
      s.Execute($"INSERT INTO t SELECT value, 'v' || value FROM generate_series({round * 10_000 + 1}, {(round + 1) * 10_000})");
  }

  [Test]
  public void ClosingAfterStoppingMergesKeepsEveryRow()
  {
    var root = Path.Combine(Path.GetTempPath(), "ztsql-mergecancel-" + Guid.NewGuid().ToString("N"));
    try
    {
      using (var db = Open(root))
      using (var s = db.OpenSession())
      {
        Load(s);
        db.Maintenance.TryCancelBackgroundThreads();
      }
      using (var db = Open(root))
      using (var s = db.OpenSession())
      {
        Assert.That(s.ExecuteScalar("SELECT count(*) FROM t"), Is.EqualTo(200_000L));
        Assert.That(s.ExecuteScalar("SELECT count(*) FROM t WHERE v = 'v123456'"), Is.EqualTo(1L));
        Assert.That(s.ExecuteScalar("PRAGMA integrity_check"), Is.EqualTo("ok"));
      }
    }
    finally
    {
      if (Directory.Exists(root))
        Directory.Delete(root, true);
    }
  }

  [Test]
  public void MergesRunAgainAfterAStop()
  {
    var root = Path.Combine(Path.GetTempPath(), "ztsql-mergecancel-" + Guid.NewGuid().ToString("N"));
    try
    {
      using var db = Open(root);
      using var s = db.OpenSession();
      Load(s);
      db.Maintenance.TryCancelBackgroundThreads();
      // A checkpoint starts new merges and waits for them: the stop does not stick.
      db.Checkpoint();
      Assert.That(db.Maintenance.IsMerging, Is.False);
      var maintenance = db.Store.Tree.Maintenance.ZoneTree.Maintenance;
      Assert.That(maintenance.DiskSegment.Length + maintenance.BottomSegments.Sum(x => x.Length), Is.GreaterThanOrEqualTo(400_000));
      Assert.That(maintenance.ReadOnlySegments, Is.Empty);
    }
    finally
    {
      if (Directory.Exists(root))
        Directory.Delete(root, true);
    }
  }
}
