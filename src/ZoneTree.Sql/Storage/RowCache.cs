using System.Numerics;
using System.Runtime.CompilerServices;

namespace ZoneTree.Sql.Storage;

/// <summary>
/// Caches the values that read-only transactions fetch by key.
/// </summary>
/// <remarks>
/// A point read of a cached block still costs about 500 ns in ZoneTree: it visits the
/// segments, searches the sparse array, then the block (docs/perf.md). Hot rows are
/// served from here instead, like RocksDB's row cache.
///
/// The cache is a 2-way set-associative table without locks. Each bucket records the
/// newest commit timestamp of a write to any of its keys and the number of writers
/// committing to it. An entry holds the value read at a snapshot and that snapshot.
///
/// A snapshot sees exactly the commits at or before its timestamp, since ZoneTree publishes
/// commits in order and a snapshot is the last published commit. An entry read at snapshot
/// R is the newest version as of R. It stays correct for a snapshot S at or after R as
/// long as no commit in (R, S] wrote its key. A writer raises its buckets' writer counts
/// before its commit point and lowers them after it records its commit timestamp T. So a
/// reader of snapshot S at or after T, which began after the commit point, sees either a
/// writer count above zero or the timestamp T. Either way an entry read before T misses.
/// An entry is used only when no writer is committing to its bucket, R is not before the
/// bucket's last commit, and R is not after S.
///
/// A transaction that writes many keys marks the whole cache instead of each bucket.
/// A key is admitted on its second miss in a bucket, so a scan of cold keys does not
/// allocate entries or push out hot ones.
///
/// A miss costs about 150 ns, mostly the bucket's cache line, and a hit saves 500 ns
/// or more: below a hit rate of about 15% the cache costs more than it saves. Every
/// 16th read of a thread samples the hit rate. Below 10%, the other reads bypass the
/// cache; above 20%, they use it again. The sampled reads keep admitting hot keys, so
/// a workload that turns hot turns the cache back on.
/// </remarks>
internal sealed class RowCache
{
  sealed class Entry(StoreKey key, byte[] value, long snapshot)
  {
    public readonly StoreKey Key = key;
    public readonly byte[] Value = value;
    public readonly long Snapshot = snapshot;
  }

  /// <summary>
  /// Two ways with their key tags, so a lookup reads an entry only when its tag matches:
  /// a miss costs one cache line.
  /// </summary>
  struct Bucket
  {
    public Entry First;
    public Entry Second;
    public long LastCommit;
    public int Writers;
    public uint Seen;
    public uint FirstTag;
    public uint SecondTag;
  }

  /// <summary>A transaction that writes more keys marks the whole cache.</summary>
  public const int MaximumTrackedWrites = 1024;

  readonly Bucket[] buckets;

  public readonly UniqueRowidHints UniqueRowids;
  public readonly Execution.RangeCache Ranges;
  public readonly Transactions.CommitCache Commits = new();

  readonly int shift;

  int allWriters;

  long allLastCommit;

  // A disk record carries the writer's id, while a snapshot uses its commit
  // timestamp. Publish the pair together, only after a successful large write.
  internal sealed record BulkCommit(long Writer, long Timestamp);

  volatile BulkCommit bulk;

  public BulkCommit LastBulkCommit => bulk;

  const int SampleMask = 15;

  const int SamplesPerDecision = 1024;

  [ThreadStatic]
  static uint readTick;

  volatile bool bypass;

  // High 32 bits count hits, low 32 bits count lookups. A reader records
  // both at once, so a reset cannot separate a hit from its lookup.
  const long SampleHit = 1L << 32;
  long samples;

  /// <summary>
  /// Decides how a read uses the cache: false skips it; sample tells whether the read
  /// counts toward the hit rate.
  /// </summary>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public bool ShouldUse(out bool sample)
  {
    sample = (++readTick & SampleMask) == 0;
    return sample || !bypass;
  }

  /// <summary>Records a sampled lookup.</summary>
  public void Record(bool hit)
  {
    var counts = Interlocked.Add(ref samples, hit ? SampleHit + 1 : 1);
    if ((uint)counts != SamplesPerDecision)
      return;
    // Only the reader crossing the threshold resets the counters. Include
    // any further samples that arrived before the exchange.
    counts = Interlocked.Exchange(ref samples, 0);
    var rate = (double)(counts >> 32) / (uint)counts;
    if (rate < 0.10)
      bypass = true;
    else if (rate > 0.20)
      bypass = false;
  }

  /// <summary>True while the sampled hit rate is too low for the cache to pay.</summary>
  public bool IsBypassed => bypass;

  public RowCache(int capacity)
  {
    UniqueRowids = new UniqueRowidHints(capacity);
    if (capacity >= Execution.RangeCache.MinimumRows)
      Ranges = new Execution.RangeCache(capacity);
    var count = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(capacity / 2, 16));
    buckets = new Bucket[count];
    shift = 64 - BitOperations.Log2((uint)count);
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  static ulong Hash(in StoreKey key)
  {
    ulong h;
    if (key.Long == null)
      h = key.P0 * 0x9E3779B97F4A7C15UL ^ key.P1;
    else
    {
      var c = new HashCode();
      c.AddBytes(key.Long);
      h = (ulong)(uint)c.ToHashCode() * 0x9E3779B97F4A7C15UL;
    }
    h ^= h >> 31;
    return h * 0xBF58476D1CE4E5B9UL;
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public static int WriteHash(in StoreKey key) => (int)(Hash(in key) >> 32);

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  int BucketOf(int hash) => (int)((uint)hash >> (shift - 32));

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  static uint Tag(ulong hash) => (uint)hash | 1;

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public bool TryGet(in StoreKey key, long snapshot, out byte[] value, out ulong hash)
  {
    hash = Hash(in key);
    ref var bucket = ref buckets[(int)(hash >> shift)];
    var tag = Tag(hash);
    // A tag can be stale against its entry while another thread replaces the way: the
    // key comparison decides.
    Entry entry = null;
    if (Volatile.Read(ref bucket.FirstTag) == tag)
      entry = Volatile.Read(ref bucket.First);
    if (entry == null || StoreKey.Compare(in entry.Key, in key) != 0)
    {
      entry = Volatile.Read(ref bucket.SecondTag) == tag ? Volatile.Read(ref bucket.Second) : null;
      if (entry == null || StoreKey.Compare(in entry.Key, in key) != 0)
      {
        value = null;
        return false;
      }
    }
    // The writer counts are read before the commit timestamps: a writer records its
    // timestamp before it lowers its count.
    if (entry.Snapshot > snapshot ||
        Volatile.Read(ref bucket.Writers) != 0 ||
        Volatile.Read(ref allWriters) != 0 ||
        entry.Snapshot < Volatile.Read(ref bucket.LastCommit) ||
        entry.Snapshot < Volatile.Read(ref allLastCommit))
    {
      value = null;
      return false;
    }
    value = entry.Value;
    return true;
  }

  /// <summary>Offers a value read after a miss, using the hash from that lookup.</summary>
  public void Add(in StoreKey key, byte[] value, long snapshot, ulong hash)
  {
    ref var bucket = ref buckets[(int)(hash >> shift)];
    if (snapshot < Volatile.Read(ref bucket.LastCommit) || snapshot < Volatile.Read(ref allLastCommit))
      return;
    var tag = Tag(hash);
    if (bucket.FirstTag == tag)
    {
      var first = bucket.First;
      if (first != null && StoreKey.Compare(in first.Key, in key) == 0)
      {
        Volatile.Write(ref bucket.First, new Entry(key, value, snapshot));
        return;
      }
    }
    if (bucket.SecondTag == tag)
    {
      var second = bucket.Second;
      if (second != null && StoreKey.Compare(in second.Key, in key) == 0)
      {
        Volatile.Write(ref bucket.Second, new Entry(key, value, snapshot));
        return;
      }
    }
    if (bucket.Seen != tag)
    {
      bucket.Seen = tag;
      return;
    }
    // The newest admission takes the first way; the older one moves to the second.
    // Each way's entry is written before its tag, and lookups compare keys anyway.
    Volatile.Write(ref bucket.Second, bucket.First);
    Volatile.Write(ref bucket.SecondTag, bucket.FirstTag);
    Volatile.Write(ref bucket.First, new Entry(key, value, snapshot));
    Volatile.Write(ref bucket.FirstTag, tag);
  }

  /// <summary>Called before a commit point, with the hashes of keys needing invalidation.</summary>
  public void BeginCommit(ReadOnlySpan<int> written, bool all)
  {
    if (all)
    {
      Interlocked.Increment(ref allWriters);
      return;
    }
    foreach (var hash in written)
      Interlocked.Increment(ref buckets[BucketOf(hash)].Writers);
  }

  /// <summary>Called after the commit, with its timestamp, or 0 if it did not commit.</summary>
  public void EndCommit(ReadOnlySpan<int> written, bool all, long commitTimestamp, long writer)
  {
    if (all)
    {
      if (commitTimestamp > 0)
        RaiseTo(ref allLastCommit, commitTimestamp);
      Interlocked.Decrement(ref allWriters);
      if (commitTimestamp > 0)
        bulk = new BulkCommit(writer, commitTimestamp);
      return;
    }
    foreach (var hash in written)
    {
      ref var bucket = ref buckets[BucketOf(hash)];
      if (commitTimestamp > 0)
        RaiseTo(ref bucket.LastCommit, commitTimestamp);
      Interlocked.Decrement(ref bucket.Writers);
    }
  }

  static void RaiseTo(ref long location, long value)
  {
    var current = Volatile.Read(ref location);
    while (current < value)
    {
      var seen = Interlocked.CompareExchange(ref location, value, current);
      if (seen == current)
        return;
      current = seen;
    }
  }
}
