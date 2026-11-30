using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using ZoneTree.Sql.Storage;
using ZoneTree.Transactional;

namespace ZoneTree.Sql.Transactions;

/// <summary>
/// Applies a large transaction's writes on background threads.
/// </summary>
/// <remarks>
/// A write into ZoneTree's MVCC tree costs about 900 ns in a large tree, most of it the
/// tree insert and WAL append (docs/perf.md). A bulk load issues several per row, so the
/// caller hands them to workers and goes on. Writes are routed to a worker by key hash, so
/// the writes of one key are applied in order. Until they are applied, the transaction's
/// own reads of those keys come from the pending maps, newest first; anything that reads
/// ranges (iterators), and commit, rollback and undo, wait for the workers first.
/// </remarks>
internal sealed class WriteBehind
{
  sealed class Generation
  {
    public readonly Dictionary<StoreKey, byte[]> Values = new(StoreKeyEquality.Instance);
    public int Outstanding;
    public bool Sealed;
  }

  readonly struct Write(StoreKey key, byte[] value, Generation generation)
  {
    public readonly StoreKey Key = key;
    public readonly byte[] Value = value;
    public readonly Generation Generation = generation;
  }

  sealed class Batch(ITransaction<StoreKey, byte[]> writer, WriteBehind owner, Write[] items, int count)
  {
    public readonly ITransaction<StoreKey, byte[]> Writer = writer;
    public readonly WriteBehind Owner = owner;
    public readonly Write[] Items = items;
    public readonly int Count = count;
  }

  /// <summary>Marks a pending deletion.</summary>
  public static readonly byte[] Tombstone = [];

  const int GenerationSize = 16_384;

  const int BatchSize = 256;

  const int MaximumLiveGenerations = 16;

  static readonly BlockingCollection<Batch>[] queues;

  static readonly int workers = Math.Clamp(Environment.ProcessorCount / 2, 2, 8);

  readonly ITransaction<StoreKey, byte[]> writer;

  readonly Write[][] buffers = new Write[workers][];

  readonly int[] fill = new int[workers];

  readonly List<Generation> live = [];

  Generation current = new();

  int outstanding;

  Exception failure;

  static WriteBehind()
  {
    queues = new BlockingCollection<Batch>[workers];
    for (var i = 0; i < workers; ++i)
    {
      var queue = new BlockingCollection<Batch>(new ConcurrentQueue<Batch>());
      queues[i] = queue;
      var thread = new Thread(() => Work(queue)) { IsBackground = true, Name = "ZoneTree.Sql write-behind " + i };
      thread.Start();
    }
  }

  public WriteBehind(ITransaction<StoreKey, byte[]> writer)
  {
    this.writer = writer;
    for (var i = 0; i < workers; ++i)
      buffers[i] = new Write[BatchSize];
  }

  static void Work(BlockingCollection<Batch> queue)
  {
    foreach (var batch in queue.GetConsumingEnumerable())
    {
      var owner = batch.Owner;
      for (var i = 0; i < batch.Count; ++i)
      {
        ref readonly var item = ref batch.Items[i];
        if (owner.failure == null)
        {
          try
          {
            var key = item.Key;
            if (ReferenceEquals(item.Value, Tombstone))
              batch.Writer.Delete(in key);
            else
            {
              var value = item.Value;
              batch.Writer.Upsert(in key, in value);
            }
          }
          catch (Exception e)
          {
            Interlocked.CompareExchange(ref owner.failure, e, null);
          }
        }
        Interlocked.Decrement(ref item.Generation.Outstanding);
      }
      Interlocked.Add(ref owner.outstanding, -batch.Count);
    }
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  static int Route(in StoreKey key)
  {
    var h = key.P0 * 0x9E3779B97F4A7C15UL ^ key.P1;
    return (int)((h >> 32) % (uint)workers);
  }

  public void Put(in StoreKey key, byte[] value)
  {
    if (failure != null)
      Rethrow();
    current.Values[key] = value;
    Interlocked.Increment(ref current.Outstanding);
    var w = Route(in key);
    var buffer = buffers[w];
    buffer[fill[w]++] = new Write(key, value, current);
    if (fill[w] == BatchSize)
      Flush(w);
    if (current.Values.Count >= GenerationSize)
      Seal();
  }

  void Flush(int w)
  {
    var n = fill[w];
    if (n == 0)
      return;
    Interlocked.Add(ref outstanding, n);
    queues[w].Add(new Batch(writer, this, buffers[w], n));
    buffers[w] = new Write[BatchSize];
    fill[w] = 0;
  }

  void Seal()
  {
    current.Sealed = true;
    live.Add(current);
    current = new Generation();
    Prune();
    // Backpressure: the workers are behind; wait for the oldest generation.
    while (live.Count > MaximumLiveGenerations)
    {
      for (var w = 0; w < workers; ++w)
        Flush(w);
      var spin = new SpinWait();
      while (Volatile.Read(ref live[0].Outstanding) > 0)
        spin.SpinOnce();
      Prune();
    }
  }

  void Prune()
  {
    while (live.Count > 0 && Volatile.Read(ref live[0].Outstanding) == 0)
      live.RemoveAt(0);
  }

  /// <summary>
  /// The pending value of a key: true when the key has a pending write, with found
  /// telling whether it holds a value or a deletion.
  /// </summary>
  public bool TryGetPending(in StoreKey key, out byte[] value, out bool found)
  {
    if (current.Values.TryGetValue(key, out value) || TryLive(in key, out value))
    {
      found = !ReferenceEquals(value, Tombstone);
      if (!found)
        value = null;
      return true;
    }
    found = false;
    return false;
  }

  bool TryLive(in StoreKey key, out byte[] value)
  {
    for (var i = live.Count - 1; i >= 0; --i)
    {
      if (live[i].Values.TryGetValue(key, out value))
        return true;
    }
    value = null;
    return false;
  }

  /// <summary>Waits until every write handed over so far is applied.</summary>
  public void Drain()
  {
    for (var w = 0; w < workers; ++w)
      Flush(w);
    var spin = new SpinWait();
    while (Volatile.Read(ref outstanding) > 0)
      spin.SpinOnce();
    live.Clear();
    current = new Generation();
    if (failure != null)
      Rethrow();
  }

  void Rethrow() => System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
}

/// <summary>Equality of store keys by their bytes.</summary>
internal sealed class StoreKeyEquality : IEqualityComparer<StoreKey>
{
  public static readonly StoreKeyEquality Instance = new();

  public bool Equals(StoreKey x, StoreKey y) => StoreKey.Compare(in x, in y) == 0;

  public int GetHashCode(StoreKey key)
  {
    if (key.Long == null)
      return HashCode.Combine(key.P0, key.P1);
    var h = new HashCode();
    h.AddBytes(key.Long);
    return h.ToHashCode();
  }
}
