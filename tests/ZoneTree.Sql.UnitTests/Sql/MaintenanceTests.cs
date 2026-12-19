namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>
/// <see cref="ZoneTreeSqlMaintenance"/> runs ZoneTree's maintainer operations: evictions and merges move the
/// records without losing any, the counts follow them, and the waits end with the merges.
/// </summary>
public sealed class MaintenanceTests
{
  string root;

  [SetUp]
  public void SetUp() => root = Path.Combine(Path.GetTempPath(), "ztsql-maintenance-" + Guid.NewGuid().ToString("N"));

  [TearDown]
  public void TearDown()
  {
    if (Directory.Exists(root))
      Directory.Delete(root, true);
  }

  ZoneTreeSqlDatabase Open(int mutableSegmentMaxItemCount = 1_000_000, int? diskSegmentMaxItemCount = null)
  {
    var options = new ZoneTreeSqlOptions
    {
      DataDirectory = root,
      MaintainerOptions = { EnablePeriodicCompaction = false },
      MutableSegmentMaxItemCount = mutableSegmentMaxItemCount,
    };
    if (diskSegmentMaxItemCount is { } small)
    {
      // Small disk segments, below ZoneTree's safe minimum, keep the bottom segments cheap to build.
      options.DiskSegmentMaxItemCount = small;
      options.AllowUnsafeOptionValues = true;
    }
    return ZoneTreeSqlDatabase.Open(options);
  }

  static void Insert(ZoneTreeSqlSession s, int from, int to) =>
      s.Execute($"INSERT INTO t SELECT value, 'v' || value FROM generate_series({from}, {to})");

  [Test]
  public void EvictionMovesTheMemorySegmentsToDiskAndTheWaitEndsWithTheMerge()
  {
    using var db = Open();
    using var s = db.OpenSession();
    s.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT NOT NULL)");
    Insert(s, 1, 2000);
    var m = db.Maintenance;
    Assert.That(m.InMemoryRecordCount, Is.GreaterThanOrEqualTo(2000));
    Assert.That(m.DiskSegmentRecordCount, Is.Zero);

    m.EvictToDisk();
    m.WaitForBackgroundThreads();
    Assert.That(m.IsMerging, Is.False);
    Assert.That(m.InMemoryRecordCount, Is.Zero);
    Assert.That(m.ReadOnlySegmentCount, Is.Zero);
    Assert.That(m.DiskSegmentRecordCount, Is.GreaterThanOrEqualTo(2000));
    Assert.That(s.ExecuteScalar("SELECT count(*) FROM t"), Is.EqualTo(2000L));
  }

  [Test]
  public async Task TheAsyncWaitEndsWithTheMerge()
  {
    using var db = Open();
    using var s = db.OpenSession();
    s.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT NOT NULL)");
    Insert(s, 1, 2000);
    db.Maintenance.EvictToDisk();
    await db.Maintenance.WaitForBackgroundThreadsAsync();
    Assert.That(db.Maintenance.IsMerging, Is.False);
    Assert.That(db.Maintenance.InMemoryRecordCount, Is.Zero);
  }

  // Each eviction merges into a disk segment over the limit, which joins the bottom segments, newest first.
  [Test]
  public void BottomSegmentsMergeByIndexAndAllAtOnce()
  {
    using var db = Open(diskSegmentMaxItemCount: 1000);
    using var s = db.OpenSession();
    s.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT NOT NULL)");
    var m = db.Maintenance;
    for (var round = 0; round < 3; ++round)
    {
      Insert(s, round * 1500 + 1, (round + 1) * 1500);
      m.EvictToDisk();
      m.WaitForBackgroundThreads();
    }
    var counts = m.BottomSegmentRecordCounts;
    Assert.That(counts, Has.Count.EqualTo(3));
    Assert.That(counts, Has.All.GreaterThanOrEqualTo(1500));

    // The two newest merge; the oldest stays as it was.
    m.StartBottomSegmentsMerge(0, 1);
    m.WaitForBackgroundThreads();
    var merged = m.BottomSegmentRecordCounts;
    Assert.That(merged, Has.Count.EqualTo(2));
    Assert.That(merged[0], Is.GreaterThanOrEqualTo(3000).And.LessThanOrEqualTo(counts[0] + counts[1]));
    Assert.That(merged[1], Is.EqualTo(counts[2]));

    m.MergeAllBottomSegments();
    Assert.That(m.BottomSegmentRecordCounts, Has.Count.EqualTo(1));
    Assert.That(s.ExecuteScalar("SELECT count(*) FROM t"), Is.EqualTo(4500L));
    Assert.That(s.ExecuteScalar("SELECT v FROM t WHERE id = 2222"), Is.EqualTo("v2222"));
    Assert.That(s.ExecuteScalar("PRAGMA integrity_check"), Is.EqualTo("ok"));
  }

  [Test]
  public void ABottomSegmentsMergeTakesTwoSegmentsOrMore()
  {
    using var db = Open();
    Assert.Throws<ArgumentOutOfRangeException>(() => db.Maintenance.StartBottomSegmentsMerge(-1, 2));
    Assert.Throws<ArgumentOutOfRangeException>(() => db.Maintenance.StartBottomSegmentsMerge(2, 2));
    Assert.Throws<ArgumentOutOfRangeException>(() => db.Maintenance.StartBottomSegmentsMerge(3, 1));
  }

  // A stopped merge leaves its read-only segments; the next merge takes them.
  [Test]
  public void AMergeStartedAfterAStopTakesTheReadOnlySegmentsLeft()
  {
    using var db = Open(mutableSegmentMaxItemCount: 1000);
    using var s = db.OpenSession();
    s.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT NOT NULL)");
    for (var round = 0; round < 20; ++round)
      Insert(s, round * 1000 + 1, (round + 1) * 1000);
    var m = db.Maintenance;
    m.TryCancelBackgroundThreads();
    m.WaitForBackgroundThreads();

    m.StartMerge();
    m.WaitForBackgroundThreads();
    Assert.That(m.ReadOnlySegmentCount, Is.Zero);
    Assert.That(s.ExecuteScalar("SELECT count(*) FROM t"), Is.EqualTo(20_000L));
  }

  [Test]
  public void AReadOnlyDatabaseRefusesTheOperationsThatWrite()
  {
    using (var db = Open())
    using (var s = db.OpenSession())
      s.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT NOT NULL)");
    using var readOnly = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { DataDirectory = root, ReadOnly = true });
    var m = readOnly.Maintenance;
    Assert.That(Assert.Throws<ZoneTreeSqlException>(m.EvictToDisk).Code, Is.EqualTo(ZoneTreeSqlErrorCode.ReadOnly));
    Assert.That(Assert.Throws<ZoneTreeSqlException>(m.StartMerge).Code, Is.EqualTo(ZoneTreeSqlErrorCode.ReadOnly));
    Assert.That(Assert.Throws<ZoneTreeSqlException>(m.MergeAllBottomSegments).Code, Is.EqualTo(ZoneTreeSqlErrorCode.ReadOnly));
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => m.StartBottomSegmentsMerge()).Code, Is.EqualTo(ZoneTreeSqlErrorCode.ReadOnly));
    m.WaitForBackgroundThreads();
    Assert.That(m.IsMerging, Is.False);
  }

  [Test]
  public void AClosedDatabaseRefusesTheOperations()
  {
    var db = Open();
    var m = db.Maintenance;
    db.Dispose();
    Assert.Throws<ObjectDisposedException>(m.EvictToDisk);
    Assert.Throws<ObjectDisposedException>(m.WaitForBackgroundThreads);
    Assert.Throws<ObjectDisposedException>(m.TryCancelBackgroundThreads);
  }

  [Test]
  public void AConnectionHasItsDatabasesMaintenance()
  {
    using var connection = new ZoneTreeSqlConnection($"Data Source={root};Pooling=False");
    Assert.Throws<InvalidOperationException>(() => _ = connection.Maintenance);
    connection.Open();
    Assert.That(connection.Maintenance, Is.SameAs(connection.NativeSession.Database.Maintenance));
    connection.Maintenance.WaitForBackgroundThreads();
  }
}
