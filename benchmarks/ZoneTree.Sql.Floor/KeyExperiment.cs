using System.Buffers.Binary;
using System.Diagnostics;
using ZoneTree;
using ZoneTree.Comparers;
using ZoneTree.Composite;
using ZoneTree.Options;
using ZoneTree.Serializers;

/// <summary>
/// A key with its first 15 bytes inline, so comparisons inside B+tree leaves do not
/// dereference a heap array. The low byte of P1 holds the length, or 0xFF when the key
/// is longer than 15 bytes and Bytes holds all of it.
/// </summary>
public readonly struct InlineKey
{
  public readonly ulong P0;
  public readonly ulong P1;
  public readonly byte[] Bytes;

  public InlineKey(ReadOnlySpan<byte> key)
  {
    Span<byte> buffer = stackalloc byte[16];
    buffer.Clear();
    var n = Math.Min(key.Length, 15);
    key[..n].CopyTo(buffer);
    P0 = BinaryPrimitives.ReadUInt64BigEndian(buffer);
    var p1 = BinaryPrimitives.ReadUInt64BigEndian(buffer[8..]);
    if (key.Length <= 15)
    {
      P1 = p1 | (uint)key.Length;
      Bytes = null;
    }
    else
    {
      P1 = p1 | 0xFF;
      Bytes = key.ToArray();
    }
  }
}

public sealed class InlineKeyComparer : IRefComparer<InlineKey>
{
  public int Compare(in InlineKey x, in InlineKey y)
  {
    if (x.P0 != y.P0)
      return x.P0 < y.P0 ? -1 : 1;
    if (x.P1 != y.P1)
      return x.P1 < y.P1 ? -1 : 1;
    if (x.Bytes == null)
      return 0;
    return x.Bytes.AsSpan(15).SequenceCompareTo(y.Bytes.AsSpan(15));
  }
}

public sealed class InlineKeyHasher : ZoneTree.Hashers.IKeyHasher<InlineKey>
{
  public int GetHashCode(in InlineKey key)
  {
    var h = HashCode.Combine(key.P0, key.P1);
    return key.Bytes == null ? h : HashCode.Combine(h, key.Bytes.Length);
  }
}

public sealed class InlineKeySerializer : ISerializer<InlineKey>
{
  public InlineKey Deserialize(Memory<byte> bytes) => new(bytes.Span);

  public Memory<byte> Serialize(in InlineKey entry)
  {
    var buffer = new byte[GetMaxByteCount(entry)];
    var n = Serialize(entry, buffer);
    return buffer.AsMemory(0, n);
  }

  public int GetMaxByteCount(in InlineKey entry) => entry.Bytes?.Length ?? 15;

  public int Serialize(in InlineKey entry, Span<byte> destination)
  {
    if (entry.Bytes != null)
    {
      entry.Bytes.CopyTo(destination);
      return entry.Bytes.Length;
    }
    var len = (int)(entry.P1 & 0xFF);
    Span<byte> buffer = stackalloc byte[16];
    BinaryPrimitives.WriteUInt64BigEndian(buffer, entry.P0);
    BinaryPrimitives.WriteUInt64BigEndian(buffer[8..], entry.P1);
    buffer[..len].CopyTo(destination);
    return len;
  }
}

public static class KeyExperiment
{
  static void Report(string name, long ops, TimeSpan time)
  {
    Console.WriteLine($"{name,-56} {ops / time.TotalSeconds,14:N0}/s {time.TotalNanoseconds / ops,10:N1} ns/op");
  }

  public static void Run(string root, int rows)
  {
    var value = new byte[100];
    var ids = new long[rows];
    var r = new Random(11);
    for (var i = 0; i < rows; ++i)
      ids[i] = r.NextInt64(1, rows + 1);

    // Plain tree, byte[] keys.
    {
      using var tree = new ZoneTreeFactory<byte[], byte[]>()
          .SetDataDirectory(Path.Combine(root, "plain-bytes"))
          .ConfigureWriteAheadLogOptions(x => x.Mode = WriteAheadLogMode.None)
          .OpenOrCreate();
      for (var i = 1; i <= rows; ++i)
        tree.Upsert(CompositeKey.Create(1L, (long)i), value);
      var keys = ids.Select(x => CompositeKey.Create(1L, x)).ToArray();
      var sw = Stopwatch.StartNew();
      for (var i = 0; i < rows; ++i)
        tree.TryGet(keys[i], out _);
      Report("plain ZoneTree<byte[]> TryGet, random", rows, sw.Elapsed);
      var seq = Enumerable.Range(1, rows).Select(x => CompositeKey.Create(1L, (long)x)).ToArray();
      sw.Restart();
      for (var i = 0; i < rows; ++i)
        tree.TryGet(seq[i], out _);
      Report("plain ZoneTree<byte[]> TryGet, sequential", rows, sw.Elapsed);
      sw.Restart();
      using (var it = tree.CreateIterator(IteratorType.NoRefresh))
        while (it.Next()) { }
      Report("plain ZoneTree<byte[]> scan", rows, sw.Elapsed);
    }

    // Plain tree, long keys.
    {
      using var tree = new ZoneTreeFactory<long, byte[]>()
          .SetDataDirectory(Path.Combine(root, "plain-long"))
          .ConfigureWriteAheadLogOptions(x => x.Mode = WriteAheadLogMode.None)
          .OpenOrCreate();
      for (var i = 1; i <= rows; ++i)
        tree.Upsert(i, value);
      var sw = Stopwatch.StartNew();
      for (var i = 0; i < rows; ++i)
        tree.TryGet(ids[i], out _);
      Report("plain ZoneTree<long> TryGet, random", rows, sw.Elapsed);
      sw.Restart();
      using (var it = tree.CreateIterator(IteratorType.NoRefresh))
        while (it.Next()) { }
      Report("plain ZoneTree<long> scan", rows, sw.Elapsed);
    }

    // Plain tree, inline keys.
    {
      using var tree = new ZoneTreeFactory<InlineKey, byte[]>()
          .SetDataDirectory(Path.Combine(root, "plain-inline"))
          .SetComparer(new InlineKeyComparer())
          .SetKeyHasher(new InlineKeyHasher())
          .SetKeySerializer(new InlineKeySerializer())
          .ConfigureWriteAheadLogOptions(x => x.Mode = WriteAheadLogMode.None)
          .OpenOrCreate();
      for (var i = 1; i <= rows; ++i)
        tree.Upsert(new InlineKey(CompositeKey.Create(1L, (long)i)), value);
      var keys = ids.Select(x => new InlineKey(CompositeKey.Create(1L, x))).ToArray();
      var sw = Stopwatch.StartNew();
      for (var i = 0; i < rows; ++i)
        tree.TryGet(keys[i], out _);
      Report("plain ZoneTree<InlineKey> TryGet, random", rows, sw.Elapsed);
    }

    // MVCC, byte[] keys, sequential reads.
    {
      using var tree = new ZoneTreeFactory<byte[], byte[]>()
          .SetDataDirectory(Path.Combine(root, "mvcc-bytes"))
          .ConfigureWriteAheadLogOptions(x => { x.Mode = WriteAheadLogMode.Shared; x.CompressionMethod = CompressionMethod.None; })
          .OpenOrCreateTransactional();
      using (var tx = tree.BeginTransaction())
      {
        for (var i = 1; i <= rows; ++i)
          tx.Upsert(CompositeKey.Create(1L, (long)i), value);
        tx.Commit();
      }
      var keys = ids.Select(x => CompositeKey.Create(1L, x)).ToArray();
      var seq = Enumerable.Range(1, rows).Select(x => CompositeKey.Create(1L, (long)x)).ToArray();
      var sw = Stopwatch.StartNew();
      for (var i = 0; i < rows; ++i)
      {
        using var rt = tree.BeginReadOnlyTransaction();
        rt.TryGet(keys[i], out _);
      }
      Report("MVCC<byte[]> TryGet, random", rows, sw.Elapsed);
      sw.Restart();
      for (var i = 0; i < rows; ++i)
      {
        using var rt = tree.BeginReadOnlyTransaction();
        rt.TryGet(seq[i], out _);
      }
      Report("MVCC<byte[]> TryGet, sequential", rows, sw.Elapsed);
      using (var rt = tree.BeginReadOnlyTransaction())
      {
        sw.Restart();
        for (var i = 0; i < rows; ++i)
          rt.TryGet(keys[i], out _);
        Report("MVCC<byte[]> TryGet, random, one shared txn", rows, sw.Elapsed);
      }
    }

    // MVCC, inline keys.
    {
      using var tree = new ZoneTreeFactory<InlineKey, byte[]>()
          .SetDataDirectory(Path.Combine(root, "mvcc-inline"))
          .SetComparer(new InlineKeyComparer())
          .SetKeyHasher(new InlineKeyHasher())
          .SetKeySerializer(new InlineKeySerializer())
          .ConfigureWriteAheadLogOptions(x => { x.Mode = WriteAheadLogMode.Shared; x.CompressionMethod = CompressionMethod.None; })
          .OpenOrCreateTransactional();
      using (var tx = tree.BeginTransaction())
      {
        for (var i = 1; i <= rows; ++i)
          tx.Upsert(new InlineKey(CompositeKey.Create(1L, (long)i)), value);
        tx.Commit();
      }
      var keys = ids.Select(x => new InlineKey(CompositeKey.Create(1L, x))).ToArray();
      var sw = Stopwatch.StartNew();
      for (var i = 0; i < rows; ++i)
      {
        using var rt = tree.BeginReadOnlyTransaction();
        rt.TryGet(keys[i], out _);
      }
      Report("MVCC<InlineKey> TryGet, random", rows, sw.Elapsed);
      sw.Restart();
      using (var rt = tree.BeginReadOnlyTransaction())
      {
        using var it = rt.CreateIterator();
        while (it.Next()) { }
      }
      Report("MVCC<InlineKey> scan, read-only", rows, sw.Elapsed);
      sw.Restart();
      for (var i = 1; i <= rows; ++i)
      {
        using var tx = tree.BeginTransaction(ZoneTree.Transactional.TransactionIsolationLevel.Snapshot);
        tx.Upsert(new InlineKey(CompositeKey.Create(2L, (long)i)), value);
        tx.TryCommit();
      }
      Report("MVCC<InlineKey> autocommit insert", rows, sw.Elapsed);
    }
  }
}
