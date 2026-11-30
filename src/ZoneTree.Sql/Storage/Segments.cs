using ZoneTree.Segments;
using ZoneTree.Transactional.Versioning;

namespace ZoneTree.Sql.Storage;

/// <summary>
/// The disk segments of the tree: the active one and the bottom ones, each a sorted run of
/// records that can be read by position. A segment grows into the bottom layer once a
/// merge makes it larger than ZoneTree's disk segment limit (20M records).
/// </summary>
internal static class Segments
{
  /// <summary>The non-empty disk segments, newest first.</summary>
  public static List<IDiskSegment<VersionedKey<StoreKey>, VersionedValue<byte[]>>> Of(Store store)
  {
    var maintenance = store.Tree.Maintenance.ZoneTree.Maintenance;
    var result = new List<IDiskSegment<VersionedKey<StoreKey>, VersionedValue<byte[]>>>();
    if (maintenance.DiskSegment is { Length: > 0 } active)
      result.Add(active);
    foreach (var bottom in maintenance.BottomSegments)
    {
      if (bottom.Length > 0)
        result.Add(bottom);
    }
    return result;
  }

  /// <summary>The first position at or after a key in a segment.</summary>
  public static long Position(IDiskSegment<VersionedKey<StoreKey>, VersionedValue<byte[]>> segment, in StoreKey key) =>
      segment.GetFirstGreaterOrEqualPosition(VersionedKey<StoreKey>.Data(in key, long.MaxValue));

  /// <summary>
  /// The stored records with keys in [lower, upper), over every disk segment. A key
  /// stored in several segments counts in each; records in memory are not counted.
  /// </summary>
  public static long Count(Store store, in StoreKey lower, in StoreKey upper)
  {
    long records = 0;
    foreach (var segment in Of(store))
      records += Position(segment, in upper) - Position(segment, in lower);
    return records;
  }
}
