using ZoneTree.Transactional.Versioning;

namespace ZoneTree.Sql.Storage;

/// <summary>
/// Record counts and split keys over the disk segments of the tree, from ZoneTree: the active
/// disk segment and the bottom ones, each a sorted run of records read by position. A segment
/// grows into the bottom layer once a merge makes it larger than ZoneTree's disk segment
/// limit (20M records), and ZoneTree's maintainer merges the bottom layer size-tiered.
/// </summary>
/// <remarks>
/// Positions and keys come from the segments' sparse arrays in memory, without disk reads.
/// Records in memory segments are not counted. A row stored in several segments (written
/// again after its segment moved to the bottom layer), and a version a snapshot still needs,
/// count once each: the counts are estimates.
/// </remarks>
internal static class Segments
{
  static IZoneTreeMaintenance<VersionedKey<StoreKey>, VersionedValue<byte[]>> Maintenance(Store store) =>
      store.Tree.Maintenance.ZoneTree.Maintenance;

  /// <summary>The first record of a key, before its versions, newest first.</summary>
  static VersionedKey<StoreKey> Bound(in StoreKey key) => VersionedKey<StoreKey>.Data(in key, long.MaxValue);

  /// <summary>True when the tree has records on disk.</summary>
  public static bool Any(Store store)
  {
    var maintenance = Maintenance(store);
    return maintenance.DiskSegment.Length > 0 || maintenance.BottomSegments.Count > 0;
  }

  /// <summary>The stored records with keys in [lower, upper), estimated over every disk segment.</summary>
  public static long Count(Store store, in StoreKey lower, in StoreKey upper) =>
      Maintenance(store).CountDiskRecords(Bound(in lower), Bound(in upper), estimate: true);

  /// <summary>
  /// Keys strictly inside (lower, upper), ascending, that split the stored records of the
  /// range into about <paramref name="parts"/> parts of equal record counts.
  /// </summary>
  public static List<StoreKey> Split(Store store, in StoreKey lower, in StoreKey upper, int parts)
  {
    var splits = new List<StoreKey>(parts);
    foreach (var key in Maintenance(store).GetDiskSplitKeys(Bound(in lower), Bound(in upper), parts))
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
