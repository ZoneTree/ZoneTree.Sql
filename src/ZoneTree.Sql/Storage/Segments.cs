using ZoneTree.Segments;
using ZoneTree.Transactional.Versioning;

namespace ZoneTree.Sql.Storage;

/// <summary>
/// For dense rowids one seek gives the offset from a rowid to its disk position.
/// A point operator keeps just the offset, never a segment or its buffers.
/// </summary>
/// <remarks>
/// Used at the commit timestamp of a known writer, or for a key proved
/// unchanged since that commit. Check that the active disk segment was the newest source after
/// the commit (no memory records), so even repeated writes of the same key by
/// that writer have reached it. The segment is immutable. Check the entire
/// versioned key on every read and leave all other cases to the MVCC reader.
/// </remarks>
internal sealed class RowidProbe(TableCodec codec)
{
  long segmentId;
  long timestamp;
  long offset;
  bool enabled;

  public bool DisabledFor(long commitTimestamp) => timestamp == commitTimestamp && !enabled;

  public static IDiskSegment<VersionedKey<StoreKey>, VersionedValue<byte[]>> TryLease(
      IZoneTreeMaintenance<VersionedKey<StoreKey>, VersionedValue<byte[]>> storage)
  {
    var segment = storage.DiskSegment;
    if (segment.Length == 0 || storage.InMemoryRecordCount != 0 || !ReferenceEquals(segment, storage.DiskSegment))
      return null;
    return TryAttach(storage, segment);
  }

  internal static IDiskSegment<VersionedKey<StoreKey>, VersionedValue<byte[]>> TryAttach(
      IZoneTreeMaintenance<VersionedKey<StoreKey>, VersionedValue<byte[]>> storage,
      IDiskSegment<VersionedKey<StoreKey>, VersionedValue<byte[]>> segment)
  {
    try
    {
      segment.AttachIterator();
      return segment;
    }
    catch (InvalidOperationException) when (!ReferenceEquals(segment, storage.DiskSegment))
    {
      // Replaced between taking the segment and acquiring the lease.
      return null;
    }
  }

  public bool TryRead(IDiskSegment<VersionedKey<StoreKey>, VersionedValue<byte[]>> segment,
      RowCache.BulkCommit commit, in StoreKey key, out byte[] value)
  {
    value = null;
    var first = timestamp != commit.Timestamp || segmentId != segment.SegmentId;
    if (!first && !enabled)
      return false;
    var rowid = codec.LeadingInteger(in key);
    VersionedKey<StoreKey> found;
    VersionedValue<byte[]> record;
    if (first)
    {
      var target = VersionedKey<StoreKey>.Data(in key, commit.Writer);
      var position = segment.SeekEntry(in target, out found, out record);
      offset = unchecked(position - rowid);
      timestamp = commit.Timestamp;
      segmentId = segment.SegmentId;
      enabled = true;
    }
    else
    {
      var position = unchecked(rowid + offset);
      if ((ulong)position >= (ulong)segment.Length)
        return false;
      segment.GetEntry(position, out found, out record);
    }
    if (found.Kind != VersionedKeyKind.Data || found.Version != commit.Writer ||
        StoreKey.Compare(in found.Key, in key) != 0 || record.Kind != VersionedValueKind.Value)
    {
      // Gaps or multiple versions can break the mapping. Stop speculating.
      enabled = false;
      return false;
    }
    value = record.Value;
    return true;
  }
}

/// <summary>
/// A point read or write can fetch an unchanged row from a settled load. Remember
/// later writes in a 128 KiB bitmap, including deletes and writes still
/// committing. A collision or a replaced segment costs an ordinary lookup.
/// The weak reference holds neither a lease nor the old segment alive.
/// </summary>
internal sealed class SettledRows(RowCache.BulkCommit commit,
    IDiskSegment<VersionedKey<StoreKey>, VersionedValue<byte[]>> segment)
{
  readonly WeakReference<IDiskSegment<VersionedKey<StoreKey>, VersionedValue<byte[]>>> source = new(segment);
  readonly int[] changed = new int[1 << 15];

  public bool Matches(RowCache.BulkCommit load, IDiskSegment<VersionedKey<StoreKey>, VersionedValue<byte[]>> active) =>
      ReferenceEquals(commit, load) && source.TryGetTarget(out var original) && ReferenceEquals(active, original);

  // Writers are serialized by CommitCache for this short step before publication.
  public void Mark(ReadOnlySpan<int> hashes)
  {
    foreach (var hash in hashes)
    {
      ref var word = ref changed[(hash >> 5) & (changed.Length - 1)];
      Volatile.Write(ref word, word | (1 << hash));
    }
  }

  public bool TryRead(ITransactionalZoneTree<StoreKey, byte[]> tree, long snapshot,
      RowidProbe probe, in StoreKey key, out byte[] value)
  {
    value = null;
    if (snapshot < commit.Timestamp || probe.DisabledFor(commit.Timestamp))
      return false;
    var hash = RowCache.WriteHash(in key);
    if ((Volatile.Read(ref changed[(hash >> 5) & (changed.Length - 1)]) & (1 << hash)) != 0 ||
        !source.TryGetTarget(out var current))
      return false;
    var storage = tree.Maintenance.ZoneTree.Maintenance;
    if (!ReferenceEquals(current, storage.DiskSegment) || RowidProbe.TryAttach(storage, current) == null)
      return false;
    try
    {
      return probe.TryRead(current, commit, in key, out value);
    }
    finally
    {
      current.DetachIterator();
    }
  }
}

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
