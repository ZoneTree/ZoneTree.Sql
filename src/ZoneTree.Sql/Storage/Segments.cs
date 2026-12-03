using ZoneTree.Transactional.Versioning;

namespace ZoneTree.Sql.Storage;

/// <summary>
/// Record counts and split keys over every segment of the tree, from ZoneTree: the disk segments
/// (the active one and the bottom ones, each a sorted run of records read by position) and the
/// mutable and read-only segments in memory. Rows written and not merged to disk yet count, so
/// a table just loaded is estimated and scanned in parallel before its merges finish.
/// </summary>
/// <remarks>
/// Disk positions and keys come from the segments' sparse arrays in memory, without disk reads;
/// memory segments are read by a walk of their leaves, without locks. A row stored in several
/// segments (written again after its segment moved on), and a version a snapshot still needs,
/// count once each: the counts are estimates.
/// </remarks>
internal static class Segments
{
  static IZoneTreeMaintenance<VersionedKey<StoreKey>, VersionedValue<byte[]>> Maintenance(Store store) =>
      store.Tree.Maintenance.ZoneTree.Maintenance;

  /// <summary>The first record of a key, before its versions, newest first.</summary>
  static VersionedKey<StoreKey> Bound(in StoreKey key) => VersionedKey<StoreKey>.Data(in key, long.MaxValue);

  /// <summary>True when the tree has records, on disk or in memory.</summary>
  public static bool Any(Store store)
  {
    var maintenance = Maintenance(store);
    return maintenance.DiskSegment.Length > 0 || maintenance.BottomSegments.Count > 0 ||
        maintenance.MutableSegment.Length > 0 || maintenance.ReadOnlySegments.Count > 0;
  }

  /// <summary>The stored records with keys in [lower, upper), estimated over every segment.</summary>
  public static long Count(Store store, in StoreKey lower, in StoreKey upper) =>
      Maintenance(store).CountRecords(Bound(in lower), Bound(in upper));

  /// <summary>
  /// The records with keys in [lower, upper) on disk alone, from the sparse arrays: what a count of keys would
  /// read blocks for. Records in memory are cheap to count exactly.
  /// </summary>
  public static long CountOnDisk(Store store, in StoreKey lower, in StoreKey upper) =>
      Maintenance(store).CountDiskRecords(Bound(in lower), Bound(in upper), estimate: true);

  /// <summary>
  /// Keys strictly inside (lower, upper), ascending, that split the stored records of the
  /// range into about <paramref name="parts"/> parts of equal record counts.
  /// </summary>
  public static List<StoreKey> Split(Store store, in StoreKey lower, in StoreKey upper, int parts)
  {
    var splits = new List<StoreKey>(parts);
    foreach (var key in Maintenance(store).GetSplitKeys(Bound(in lower), Bound(in upper), parts))
    {
      // A split between versions of a key starts the key's part at the key.
      var k = key.Key;
      if (key.Kind == VersionedKeyKind.Data &&
          StoreKey.Compare(in k, in lower) > 0 && StoreKey.Compare(in k, in upper) < 0 &&
          (splits.Count == 0 || StoreKey.Compare(in k, splits[^1]) > 0))
        splits.Add(k);
    }
    return splits;
  }
}
