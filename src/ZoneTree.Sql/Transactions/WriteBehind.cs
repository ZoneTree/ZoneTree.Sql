using System.Buffers;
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
/// <para>
/// A worker applies a batch with ZoneTree's batched writes: its WAL appends a batch under one
/// lock acquisition, and its memory segment writes the keys of one B+tree leaf under one
/// leaf lock. So the worker sorts the batch by key first, which puts ascending keys, such as
/// a table's new rows, next to each other. The writes of a key in one transaction replace one
/// stored version, so only the last write of a key in the batch is applied.
/// </para>
/// </remarks>
internal sealed class WriteBehind
{
  sealed class Generation
  {
    // Sized for a full generation: growing it would rehash on the statement thread.
    public readonly Dictionary<StoreKey, byte[]> Values = new(GenerationSize, StoreKeyEquality.Instance);
    public int Outstanding;
  }

  readonly struct Write(StoreKey key, byte[] value, Generation generation)
  {
    public readonly StoreKey Key = key;
    public readonly byte[] Value = value;
    public readonly Generation Generation = generation;
  }

  readonly struct Batch(WriteBehind owner, Write[] items, int count)
  {
    public readonly WriteBehind Owner = owner;
    public readonly Write[] Items = items;
    public readonly int Count = count;
  }

  const int GenerationSize = 16_384;

  const int BatchSize = 256;

  const int MaximumLiveGenerations = 16;

  /// <summary>
  /// A worker's queue of batches. The worker sleeps on the signal only when the queue
  /// is empty, and says so in Sleeping, so handing over a batch to a busy worker is a
  /// lock-free enqueue.
  /// </summary>
  sealed class Worker
  {
    public readonly ConcurrentQueue<Batch> Queue = new();
    public readonly SemaphoreSlim Signal = new(0);
    public int Sleeping;

    // The worker's scratch space for applying a batch.
    public readonly int[] Order = new int[BatchSize];
    public readonly StoreKey[] SortKeys = new StoreKey[BatchSize];
    public readonly StoreKey[] Keys = new StoreKey[BatchSize];
    public readonly byte[][] Values = new byte[BatchSize][];
    public readonly StoreKey[] Deleted = new StoreKey[BatchSize];
  }

  /// <summary>Orders a batch's writes by key, and the writes of a key by their order in the batch.</summary>
  readonly struct ByKey(StoreKey[] keys) : IComparer<int>
  {
    public int Compare(int x, int y)
    {
      var order = StoreKey.Compare(in keys[x], in keys[y]);
      return order != 0 ? order : x.CompareTo(y);
    }
  }

  static readonly Worker[] queues;

  static readonly int workers = Math.Clamp(Environment.ProcessorCount / 2, 2, 8);

  readonly ITransaction<StoreKey, byte[]> writer;

  readonly Write[][] buffers = new Write[workers][];

  readonly int[] fill = new int[workers];

  readonly List<Generation> live = [];
  readonly Stack<Generation> spare = new();

  Generation current = new();

  int outstanding;

  public InsertFilter Filter;

  public bool CheckedFilter;

  // The SQL thread is the only user, even while workers finish their batches.
  public void ReleaseFilter()
  {
    Filter?.Release();
    Filter = null;
  }

  Exception failure;

  static WriteBehind()
  {
    queues = new Worker[workers];
    for (var i = 0; i < workers; ++i)
    {
      var queue = new Worker();
      queues[i] = queue;
      var thread = new Thread(() => Work(queue)) { IsBackground = true, Name = "ZoneTree.Sql write-behind " + i };
      thread.Start();
    }
  }

  public WriteBehind(ITransaction<StoreKey, byte[]> writer) => this.writer = writer;

  static void Work(Worker worker)
  {
    var spin = new SpinWait();
    while (true)
    {
      if (!worker.Queue.TryDequeue(out var batch))
      {
        // A busy statement hands over the next batch soon: spin a little before sleeping.
        if (!spin.NextSpinWillYield)
        {
          spin.SpinOnce();
          continue;
        }
        spin.Reset();
        // Set before checking the queue: a batch handed over after the check sees the
        // flag and signals. When a producer took the flag, its signal must be consumed.
        Interlocked.Exchange(ref worker.Sleeping, 1);
        if (worker.Queue.IsEmpty || Interlocked.Exchange(ref worker.Sleeping, 0) == 0)
          worker.Signal.Wait();
        continue;
      }
      spin.Reset();
      Apply(worker, batch);
    }
  }

  static void Apply(Worker worker, Batch batch)
  {
    var owner = batch.Owner;
    var count = batch.Count;
    if (owner.failure == null)
    {
      try
      {
        var items = batch.Items;
        var order = worker.Order.AsSpan(0, count);
        var sortKeys = worker.SortKeys;
        for (var i = 0; i < count; ++i)
        {
          order[i] = i;
          sortKeys[i] = items[i].Key;
        }
        order.Sort(new ByKey(sortKeys));
        var keys = worker.Keys;
        var values = worker.Values;
        var deleted = worker.Deleted;
        int upserts = 0, deletes = 0;
        for (var i = 0; i < count; ++i)
        {
          // The last write of a key is the last of its run in the order.
          if (i + 1 < count && StoreKey.Compare(in sortKeys[order[i]], in sortKeys[order[i + 1]]) == 0)
            continue;
          ref readonly var item = ref items[order[i]];
          if (item.Value == null)
            deleted[deletes++] = item.Key;
          else
          {
            keys[upserts] = item.Key;
            values[upserts++] = item.Value;
          }
        }
        try
        {
          if (upserts > 0)
            owner.writer.UpsertMany(keys.AsSpan(0, upserts), values.AsSpan(0, upserts));
          if (deletes > 0)
            owner.writer.DeleteMany(deleted.AsSpan(0, deletes));
        }
        finally
        {
          // The scratch space keeps no references to the transaction's keys and values.
          Array.Clear(sortKeys, 0, count);
          Array.Clear(keys, 0, upserts);
          Array.Clear(values, 0, upserts);
          Array.Clear(deleted, 0, deletes);
        }
      }
      catch (Exception e)
      {
        Interlocked.CompareExchange(ref owner.failure, e, null);
      }
    }
    // The writes of a batch are in the order of their generations.
    var generation = batch.Items[0].Generation;
    var applied = 0;
    for (var i = 0; i < count; ++i)
    {
      var next = batch.Items[i].Generation;
      if (next != generation)
      {
        Interlocked.Add(ref generation.Outstanding, -applied);
        generation = next;
        applied = 0;
      }
      ++applied;
    }
    Interlocked.Add(ref generation.Outstanding, -applied);
    // The worker is the last reader, including when a previous batch failed.
    ArrayPool<Write>.Shared.Return(batch.Items, clearArray: true);
    Interlocked.Add(ref owner.outstanding, -count);
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  static int Route(in StoreKey key)
  {
    var h = key.P0 * 0x9E3779B97F4A7C15UL ^ key.P1;
    return (int)((h >> 32) % (uint)workers);
  }

  /// <summary>Null deletes the key. An empty array is a value, including a pending DROP record.</summary>
  public void Put(in StoreKey key, byte[] value)
  {
    if (failure != null)
      Rethrow();
    current.Values[key] = value;
    Interlocked.Increment(ref current.Outstanding);
    var w = Route(in key);
    var buffer = buffers[w] ??= ArrayPool<Write>.Shared.Rent(BatchSize);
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
    var worker = queues[w];
    worker.Queue.Enqueue(new Batch(this, buffers[w], n));
    buffers[w] = null;
    fill[w] = 0;
    if (Volatile.Read(ref worker.Sleeping) == 1 && Interlocked.Exchange(ref worker.Sleeping, 0) == 1)
      worker.Signal.Release();
  }

  void Seal()
  {
    live.Add(current);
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
    current = spare.TryPop(out var next) ? next : new Generation();
  }

  void Prune()
  {
    while (live.Count > 0 && Volatile.Read(ref live[0].Outstanding) == 0)
    {
      // Only the transaction thread touches the maps. A sealed generation
      // cannot receive more writes, and every worker has finished with it.
      var generation = live[0];
      live.RemoveAt(0);
      generation.Values.Clear();
      spare.Push(generation);
    }
  }

  /// <summary>
  /// The pending value of a key: true when the key has a pending write, with found
  /// telling whether it holds a value or a deletion.
  /// </summary>
  public bool TryGetPending(in StoreKey key, out byte[] value, out bool found)
  {
    if (current.Values.TryGetValue(key, out value) || TryLive(in key, out value))
    {
      found = value != null;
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
    Prune();
    // No worker still owns a write. Reuse the pending map across scans and
    // index batches instead of allocating 16,384 slots on every drain.
    current.Values.Clear();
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
