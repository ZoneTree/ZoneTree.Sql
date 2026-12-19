using System.Reflection;
using ZoneTree.Options;

namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>
/// ZoneTree's options keep ZoneTree's names and defaults in <see cref="ZoneTreeSqlOptions"/>: they reach the trees
/// and their maintainers as set, copies of the options are deep, and the maintainer's settings are checked.
/// </summary>
public sealed class ZoneTreeOptionsTests
{
  string root;

  [SetUp]
  public void SetUp() => root = Path.Combine(Path.GetTempPath(), "ztsql-options-" + Guid.NewGuid().ToString("N"));

  [TearDown]
  public void TearDown()
  {
    if (Directory.Exists(root))
      Directory.Delete(root, true);
  }

  [Test]
  public void TheOptionsReachTheTreesAndTheirMaintainers()
  {
    var options = new ZoneTreeSqlOptions
    {
      DataDirectory = root,
      MutableSegmentMaxItemCount = 5_000,
      DiskSegmentMaxItemCount = 50_000,
      DiskSegmentOptions = new()
      {
        Mode = DiskSegmentMode.SingleDiskSegment,
        CompressionMethod = CompressionMethod.None,
        CompressionBlockSize = 2 << 20,
        MaximumRecordCount = 4_000,
        MinimumRecordCount = 2_000,
        KeyCacheSize = 77,
        ValueCacheSize = 88,
        MaterializedEntryCacheSize = 99,
        SearchHintPrefetchSize = 5,
        KeyCacheRecordLifetime = TimeSpan.FromSeconds(3),
        ValueCacheRecordLifetime = TimeSpan.FromSeconds(4),
        DefaultSparseArrayStepSize = 128,
      },
      MaintainerOptions = new()
      {
        MergeThreshold = 7,
        MaximumReadOnlySegmentCount = 9,
        MinimumBottomSegmentsToMerge = 5,
        BottomSegmentsSizeRatio = 3,
        EnableInactiveCacheCleanup = false,
        BlockCacheLifetime = TimeSpan.FromMinutes(2),
        InactiveBlockCacheCleanupInterval = TimeSpan.FromSeconds(45),
        PeriodicCompactionInterval = TimeSpan.FromMinutes(3),
      },
    };
    using var db = ZoneTreeSqlDatabase.Open(options);
    var tree = db.Store.Tree.Maintenance.ZoneTree.Maintenance.CloneOptions();
    Assert.That((tree.MutableSegmentMaxItemCount, tree.DiskSegmentMaxItemCount), Is.EqualTo((5_000, 50_000)));
    AssertSameProperties(tree.DiskSegmentOptions, options.DiskSegmentOptions);
    Assert.That(tree.DiskSegmentOptions, Is.Not.SameAs(options.DiskSegmentOptions), "The tree has a copy of its own.");

    foreach (var maintainer in new[] { db.Store.DataMaintainer, db.Store.SystemMaintainer })
    {
      Assert.That((maintainer.MergeThreshold, maintainer.MaximumReadOnlySegmentCount,
          maintainer.MinimumBottomSegmentsToMerge, maintainer.BottomSegmentsSizeRatio), Is.EqualTo((7, 9, 5, 3.0)));
      Assert.That((maintainer.EnableInactiveCacheCleanup, maintainer.BlockCacheLifetime, maintainer.InactiveBlockCacheCleanupInterval),
          Is.EqualTo((false, TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(45))));
      Assert.That((maintainer.EnablePeriodicCompaction, maintainer.PeriodicCompactionInterval), Is.EqualTo((true, TimeSpan.FromMinutes(3))));
    }

    using var s = db.OpenSession();
    s.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");
    s.Execute("INSERT INTO t SELECT value, 'v' || value FROM generate_series(1, 12000)");
    db.Checkpoint();
    Assert.That(s.ExecuteScalar("SELECT count(*) FROM t"), Is.EqualTo(12_000L));
  }

  // A ZoneTree of its own gives ZoneTree's defaults: a change of them shows here.
  [Test]
  public void TheDefaultsAreZoneTreesExceptTheSparseStepAndPeriodicCompaction()
  {
    var options = new ZoneTreeSqlOptions();
    Assert.That(options.MutableSegmentMaxItemCount, Is.EqualTo(DefaultValues.MutableSegmentMaxItemCount));
    Assert.That(options.DiskSegmentMaxItemCount, Is.EqualTo(DefaultValues.DiskSegmentMaxItemCount));
    var zoneTreeDefaults = new DiskSegmentOptions { DefaultSparseArrayStepSize = 64 };
    AssertSameProperties(options.DiskSegmentOptions, zoneTreeDefaults);
    Assert.That(new DiskSegmentOptions().DefaultSparseArrayStepSize, Is.EqualTo(1024), "ZoneTree's step, which ours replaces.");

    Directory.CreateDirectory(root);
    using var tree = new ZoneTreeFactory<int, int>().SetDataDirectory(root).OpenOrCreate();
    using var zoneTreeMaintainer = tree.CreateMaintainer();
    var ours = options.MaintainerOptions;
    Assert.That((ours.MergeThreshold, ours.MaximumReadOnlySegmentCount, ours.MinimumBottomSegmentsToMerge, ours.BottomSegmentsSizeRatio),
        Is.EqualTo((zoneTreeMaintainer.MergeThreshold, zoneTreeMaintainer.MaximumReadOnlySegmentCount,
            zoneTreeMaintainer.MinimumBottomSegmentsToMerge, zoneTreeMaintainer.BottomSegmentsSizeRatio)));
    Assert.That((ours.EnableInactiveCacheCleanup, ours.BlockCacheLifetime, ours.InactiveBlockCacheCleanupInterval),
        Is.EqualTo((zoneTreeMaintainer.EnableInactiveCacheCleanup, zoneTreeMaintainer.BlockCacheLifetime,
            zoneTreeMaintainer.InactiveBlockCacheCleanupInterval)));
    Assert.That(ours.PeriodicCompactionInterval, Is.EqualTo(zoneTreeMaintainer.PeriodicCompactionInterval));
    Assert.That((ours.EnablePeriodicCompaction, zoneTreeMaintainer.EnablePeriodicCompaction), Is.EqualTo((true, false)),
        "Periodic compaction is on, unlike in ZoneTree.");
  }

  // Every property, so one that ZoneTree adds and the copy misses fails here.
  [Test]
  public void ACopyOfTheOptionsCopiesEveryZoneTreeSettingDeeply()
  {
    var options = new ZoneTreeSqlOptions();
    foreach (var property in Settable(typeof(DiskSegmentOptions)))
      property.SetValue(options.DiskSegmentOptions, Changed(property.GetValue(options.DiskSegmentOptions)));
    foreach (var property in Settable(typeof(ZoneTreeSqlMaintainerOptions)))
      property.SetValue(options.MaintainerOptions, Changed(property.GetValue(options.MaintainerOptions)));

    var copy = options.Clone();
    Assert.That(copy.DiskSegmentOptions, Is.Not.SameAs(options.DiskSegmentOptions));
    Assert.That(copy.MaintainerOptions, Is.Not.SameAs(options.MaintainerOptions));
    AssertSameProperties(copy.DiskSegmentOptions, options.DiskSegmentOptions);
    AssertSameProperties(copy.MaintainerOptions, options.MaintainerOptions);
    copy.DiskSegmentOptions.KeyCacheSize = 1;
    copy.MaintainerOptions.MergeThreshold = 1;
    Assert.That((options.DiskSegmentOptions.KeyCacheSize, options.MaintainerOptions.MergeThreshold), Is.Not.EqualTo((1, 1)));
  }

  [Test]
  public void TheMaintainerSettingsAreChecked()
  {
    void Refused<T>(Action<ZoneTreeSqlOptions> set) where T : Exception
    {
      var options = new ZoneTreeSqlOptions { DataDirectory = root };
      set(options);
      Assert.Throws<T>(() => ZoneTreeSqlDatabase.Open(options).Dispose());
    }
    Refused<ArgumentException>(o => o.DiskSegmentOptions = null);
    Refused<ArgumentException>(o => o.MaintainerOptions = null);
    Refused<ArgumentOutOfRangeException>(o => o.MaintainerOptions.PeriodicCompactionInterval = TimeSpan.Zero);
    Refused<ArgumentOutOfRangeException>(o => o.MaintainerOptions.PeriodicCompactionInterval = TimeSpan.FromMilliseconds(int.MaxValue + 1L));
    Refused<ArgumentOutOfRangeException>(o => o.MaintainerOptions.InactiveBlockCacheCleanupInterval = TimeSpan.Zero);
    Refused<ArgumentOutOfRangeException>(o => o.MaintainerOptions.BlockCacheLifetime = TimeSpan.FromSeconds(-1));
    Refused<ArgumentOutOfRangeException>(o => o.MaintainerOptions.BottomSegmentsSizeRatio = 0);
    Refused<ArgumentOutOfRangeException>(o => o.MaintainerOptions.MergeThreshold = -1);
    // ZoneTree checks its own options as the trees open.
    Refused<ZoneTree.Exceptions.InvalidOptionValueException>(o => o.DiskSegmentMaxItemCount = 1000);

    // A timer that is off needs no interval.
    var off = new ZoneTreeSqlOptions { DataDirectory = root };
    off.MaintainerOptions.EnablePeriodicCompaction = false;
    off.MaintainerOptions.PeriodicCompactionInterval = TimeSpan.Zero;
    off.MaintainerOptions.EnableInactiveCacheCleanup = false;
    off.MaintainerOptions.InactiveBlockCacheCleanupInterval = TimeSpan.Zero;
    using var db = ZoneTreeSqlDatabase.Open(off);
    Assert.That(db.Store.DataMaintainer.EnablePeriodicCompaction, Is.False);
  }

  static IEnumerable<PropertyInfo> Settable(Type type) =>
      type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(x => x.CanRead && x.CanWrite);

  static object Changed(object value) => value switch
  {
    int i => i + 7,
    double d => d + 7,
    bool b => !b,
    TimeSpan t => t + TimeSpan.FromSeconds(7),
    DiskSegmentMode m => m == DiskSegmentMode.SingleDiskSegment ? DiskSegmentMode.MultiPartDiskSegment : DiskSegmentMode.SingleDiskSegment,
    CompressionMethod c => c == CompressionMethod.None ? CompressionMethod.Zstd : CompressionMethod.None,
    _ => throw new AssertionException($"Unknown option type {value?.GetType()}: teach the test to change it."),
  };

  static void AssertSameProperties<T>(T actual, T expected)
  {
    foreach (var property in Settable(typeof(T)))
      Assert.That(property.GetValue(actual), Is.EqualTo(property.GetValue(expected)), property.Name);
  }
}
