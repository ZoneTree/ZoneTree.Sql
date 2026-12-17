using System.Buffers;
using System.Runtime.CompilerServices;
using ZoneTree.Sql.Storage;
using ZoneTree.Transactional.Versioning;

namespace ZoneTree.Sql.Transactions;

/// <summary>
/// A writer's Bloom filter for one table or unique index. A missing bit
/// proves that an insert cannot conflict with a visible row. A possible match
/// needs the regular pending-map and snapshot lookup. The write itself still
/// participates in conflict detection against concurrent transactions.
/// </summary>
internal sealed class InsertFilter
{
  readonly ulong prefix;
  readonly ulong mask;
  // Two MiB shared across successive loads. A saturated filter remains correct.
  const int Words = 1 << 18;
  readonly ulong[] bits;

  InsertFilter(in StoreKey lower)
  {
    prefix = lower.P0;
    mask = ulong.MaxValue << (64 - 8 * lower.Length);
    bits = ArrayPool<ulong>.Shared.Rent(Words);
    Array.Clear(bits, 0, Words);
  }

  public void Release() => ArrayPool<ulong>.Shared.Return(bits);

  /// <summary>
  /// Start after draining the writer, before any ingest. Include every version,
  /// even uncommitted and deleted ones. The open transaction pins all versions
  /// its snapshot needs. Reading the underlying tree avoids adding an unrelated
  /// range to the transaction's serializable read set.
  /// </summary>
  public static InsertFilter Create(ITransactionalZoneTree<StoreKey, byte[]> tree, int storageId)
  {
    var builder = new KeyBuilder();
    builder.WriteInt64(storageId);
    var lower = builder.ToKey();
    var from = VersionedKey<StoreKey>.Data(in lower, long.MaxValue);
    var storage = tree.Maintenance.ZoneTree;
    builder.AppendPrefixEnd();
    var upper = builder.ToKey();
    var to = VersionedKey<StoreKey>.Data(in upper, long.MaxValue);
    const int limit = 2 * Transaction.WriteBehindThreshold;
    if (storage.Maintenance.CountRecords(in from, in to) > limit)
      return null;
    using var it = storage.CreateIterator(IteratorType.NoRefresh, includeDeletedRecords: true);
    it.Seek(in from);
    var filter = new InsertFilter(in lower);
    var count = 0;
    while (it.Next())
    {
      var version = it.CurrentKey;
      if (!filter.ContainsPrefix(in version.Key))
        break;
      if (++count > limit)
      {
        filter.Release();
        return null;
      }
      filter.TestAndSet(in version.Key);
    }
    return filter;
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  internal bool ContainsPrefix(in StoreKey key) => (key.P0 & mask) == prefix;

  // Four probes in a single word, so a miss needs just one cache line.
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  bool TestAndSet(in StoreKey key)
  {
    var hash = (uint)StoreKeyHasher.Hash(in key) * 0x9E3779B97F4A7C15UL;
    ref var word = ref bits[(int)hash & (Words - 1)];
    var probes = (1UL << (int)(hash >> 40)) | (1UL << (int)(hash >> 46)) |
        (1UL << (int)(hash >> 52)) | (1UL << (int)(hash >> 58));
    var old = word;
    word |= probes;
    return (old & probes) == probes;
  }

  public bool TestAndRecord(in StoreKey key) => !ContainsPrefix(in key) || TestAndSet(in key);

  public void Record(in StoreKey key)
  {
    if (ContainsPrefix(in key))
      TestAndSet(in key);
  }
}

/// <summary>
/// Hands one filter from a load or a series of individual inserts to the next
/// writer. Only its owner touches the bits. A published filter covers exactly
/// one snapshot, including the publishing transaction's own writes.
/// </summary>
internal sealed class InsertFilterCache
{
  readonly Lock gate = new();
  InsertFilter ready;
  long timestamp;
  int writers;
  InsertFilter pending;
  int storage;
  int attempts;
  const int Warmup = 1024;

  public InsertFilter Take(ITransactionalZoneTree<StoreKey, byte[]> tree, long snapshot,
      int storageId, in StoreKey key)
  {
    lock (gate)
    {
      if (ready != null)
      {
        var filter = ready;
        ready = null;
        if (timestamp == snapshot && filter.ContainsPrefix(in key))
          return filter;
        filter.Release();
      }
      // Wait for a stream of individual inserts before paying for the scan.
      // Try only once per run on this prefix, especially if it is already large.
      if (storage != storageId)
      {
        storage = storageId;
        attempts = 0;
      }
      if (writers != 0 || attempts >= Warmup || ++attempts < Warmup)
        return null;
    }
    return InsertFilter.Create(tree, storageId);
  }

  // Every writing commit passes through here, including durable commits
  // waiting for sync. Another writer in the interval can add unseen keys.
  // Discard the candidate on any overlap, even when both commits succeed.
  public void Begin(InsertFilter filter, ITransactionalZoneTree<StoreKey, byte[]> tree, long snapshot)
  {
    lock (gate)
      pending = ++writers == 1 && filter != null && tree.Maintenance.LastCommitTimestamp == snapshot
          ? filter : null;
  }

  public void End(InsertFilter filter, long commit)
  {
    lock (gate)
    {
      --writers;
      if (commit != 0)
      {
        ready?.Release();
        ready = pending;
        timestamp = commit;
        if (ready != null)
          filter = null;
      }
      pending = null;
    }
    filter?.Release();
  }

  public void Clear()
  {
    lock (gate)
    {
      ready?.Release();
      ready = null;
    }
  }
}
