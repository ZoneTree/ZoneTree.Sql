namespace ZoneTree.Sql;

/// <summary>
/// The settings of ZoneTree's maintainer, which merges a database's segments and cleans its caches in the
/// background. The properties keep the names, the meaning and the defaults of ZoneTree's IMaintainer, whose
/// documentation applies, except that periodic compaction is on. They apply to both trees of a database: the data
/// tree and the small system tree.
/// </summary>
public sealed class ZoneTreeSqlMaintainerOptions
{
  /// <summary>
  /// The record count in read-only segments that, once exceeded, starts a merge when the mutable segment moves
  /// forward. ZoneTree's default, 0, merges at every move.
  /// </summary>
  public int MergeThreshold { get; set; }

  /// <summary>
  /// The read-only segment count that, once exceeded, starts a merge when the mutable segment moves forward,
  /// whatever <see cref="MergeThreshold"/> is. ZoneTree's default is 64.
  /// </summary>
  public int MaximumReadOnlySegmentCount { get; set; } = 64;

  /// <summary>
  /// The number of bottom segments at which they merge in the background, size-tiered: from the newest bottom
  /// segment, each older one joins while it holds at most <see cref="BottomSegmentsSizeRatio"/> times the records
  /// joined so far, and the joined segments merge into one once at least this many joined. A value below 2 turns
  /// these merges off. ZoneTree's default is 4.
  /// </summary>
  public int MinimumBottomSegmentsToMerge { get; set; } = 4;

  /// <summary>
  /// The size ratio of the bottom segments merge policy: an older bottom segment joins a merge while it holds at
  /// most this many times the records of the newer segments joined before it. ZoneTree's default is 2.
  /// </summary>
  public double BottomSegmentsSizeRatio { get; set; } = 2;

  /// <summary>
  /// Releases, every <see cref="InactiveBlockCacheCleanupInterval"/>, the disk blocks unread for
  /// <see cref="BlockCacheLifetime"/> and the cached records past their lifetimes
  /// (<c>DiskSegmentOptions.KeyCacheRecordLifetime</c>, <c>ValueCacheRecordLifetime</c>). On by default.
  /// </summary>
  public bool EnableInactiveCacheCleanup { get; set; } = true;

  /// <summary>How long an unread disk block stays cached. ZoneTree's default is 1 minute.</summary>
  public TimeSpan BlockCacheLifetime { get; set; } = TimeSpan.FromMinutes(1);

  /// <summary>How often the inactive caches are cleaned. ZoneTree's default is 30 seconds.</summary>
  public TimeSpan InactiveBlockCacheCleanupInterval { get; set; } = TimeSpan.FromSeconds(30);

  /// <summary>
  /// Moves the records in memory to disk every <see cref="PeriodicCompactionInterval"/>, with ZoneTree's
  /// <c>EvictToDisk</c>, as a checkpoint does without waiting for it. The mutable segment moves forward at
  /// <see cref="ZoneTreeSqlOptions.MutableSegmentMaxItemCount"/> records, so a database that writes fewer would
  /// otherwise keep them in memory, and in the WAL that an open replays, until it closes. On by default, unlike in
  /// ZoneTree; it runs only for a writable database on disk: a read-only one holds nothing in memory, and an
  /// in-memory one has no disk to move to. <c>PRAGMA wal_checkpoint</c> runs one at once.
  /// </summary>
  public bool EnablePeriodicCompaction { get; set; } = true;

  /// <summary>The time between periodic compactions. ZoneTree's default is 60 minutes.</summary>
  public TimeSpan PeriodicCompactionInterval { get; set; } = TimeSpan.FromMinutes(60);

  /// <summary>A copy of these settings.</summary>
  internal ZoneTreeSqlMaintainerOptions Clone() => (ZoneTreeSqlMaintainerOptions)MemberwiseClone();

  /// <summary>
  /// Refuses values the maintainer cannot run with: its timers would fail in the background, where nothing reports
  /// it. The intervals of enabled timers are from a millisecond to <see cref="int.MaxValue"/> milliseconds.
  /// </summary>
  internal void Validate()
  {
    static void Positive(TimeSpan value, string name)
    {
      if (value < TimeSpan.FromMilliseconds(1) || value.TotalMilliseconds > int.MaxValue)
        throw new ArgumentOutOfRangeException(name, value, $"MaintainerOptions.{name} is from 1 to int.MaxValue milliseconds.");
    }
    static void NotNegative(double value, string name)
    {
      if (!(value >= 0))
        throw new ArgumentOutOfRangeException(name, value, $"MaintainerOptions.{name} cannot be negative.");
    }
    NotNegative(MergeThreshold, nameof(MergeThreshold));
    NotNegative(MaximumReadOnlySegmentCount, nameof(MaximumReadOnlySegmentCount));
    NotNegative(MinimumBottomSegmentsToMerge, nameof(MinimumBottomSegmentsToMerge));
    if (!(BottomSegmentsSizeRatio > 0) || double.IsInfinity(BottomSegmentsSizeRatio))
      throw new ArgumentOutOfRangeException(nameof(BottomSegmentsSizeRatio), BottomSegmentsSizeRatio,
          "MaintainerOptions.BottomSegmentsSizeRatio is a positive number.");
    if (BlockCacheLifetime < TimeSpan.Zero)
      throw new ArgumentOutOfRangeException(nameof(BlockCacheLifetime), BlockCacheLifetime,
          "MaintainerOptions.BlockCacheLifetime cannot be negative.");
    if (EnableInactiveCacheCleanup)
      Positive(InactiveBlockCacheCleanupInterval, nameof(InactiveBlockCacheCleanupInterval));
    if (EnablePeriodicCompaction)
      Positive(PeriodicCompactionInterval, nameof(PeriodicCompactionInterval));
  }
}
