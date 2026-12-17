using System.Numerics;
using System.Runtime.CompilerServices;
using ZoneTree.Sql.Catalog;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Storage;

/// <summary>
/// Shortcuts the index read of a unique text lookup on a rowid table. One word
/// suggests a rowid for a hash. Only a snapshot read of the row and a comparison
/// of the full text can establish a match. Stale hints, including those from
/// rolled-back writes, are harmless. A miss never establishes absence.
/// </summary>
internal sealed class UniqueRowidHints(int capacity)
{
  const int Ways = 8;

  // Eight words per bucket. Start small and bound the whole database's hints
  // by its row cache size. Keep neither the strings nor the rows alive.
  readonly int limit = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Clamp(capacity, 1, 1 << 20)) * 16;

  volatile ulong[] slots = [];

  int used;

  public static int Column(TableDef table, IndexDef index)
  {
    if (table.IsRowidTable && index is { Unique: true, Where: null,
        Columns: [{ Ordinal: >= 0 and var ordinal, Collation: Collation.Binary }] } &&
        ordinal < table.Columns.Length && table.Columns[ordinal] is { Type: SqlType.Text, NotNull: true } &&
        table.LayoutPositionOfOrdinal[ordinal] >= 0)
      return ordinal;
    return -1;
  }

  public static uint Hash(int storageId, ReadOnlySpan<byte> text)
  {
    var code = new HashCode();
    code.Add(storageId);
    code.AddBytes(text);
    return (uint)code.ToHashCode();
  }

  public static ulong ForRow(TableDef table, IndexDef index, SqlValue[] row, int threshold)
  {
    var ordinal = Column(table, index);
    if (ordinal >= 0 && !row[ordinal].IsNull && !RowLayout.IsOutOfRow(row[ordinal].Bytes, threshold))
      return Pack(Hash(index.StorageId, row[ordinal].Span), row[table.Columns.Length].Int64);
    return 0;
  }

  public void Remember(TableDef table, IndexDef index, SqlValue[] row, int threshold) =>
      Add(ForRow(table, index, row, threshold));

  static int First(uint hash, int mask) => (int)hash & mask;

  static int Second(uint hash, int mask) => (int)BitOperations.RotateRight(hash, 16) & mask;

  public uint Find(uint hash)
  {
    var entries = slots;
    if (entries.Length == 0)
      return 0;
    var mask = entries.Length - Ways;
    var i = Locate(entries, First(hash, mask), hash);
    if (i < 0)
      i = Locate(entries, Second(hash, mask), hash);
    return i < 0 ? 0 : (uint)Volatile.Read(ref entries[i]);
  }

  // An entry only goes into its other bucket when the first is full.
  // No slot ever becomes empty before the next resize.
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  static int Locate(ulong[] entries, int start, uint hash)
  {
    for (var i = start; i < start + Ways; ++i)
    {
      var word = Volatile.Read(ref entries[i]);
      if (word == 0 || (uint)(word >> 32) == hash)
        return i;
    }
    return -1;
  }

  // Reserve zero for misses and keep the hash and rowid in one atomic word.
  static ulong Pack(uint hash, long rowid) =>
      rowid is > 0 and <= uint.MaxValue ? ((ulong)hash << 32) | (uint)rowid : 0;

  public void Add(uint hash, long rowid) => Add(Pack(hash, rowid));

  public void Add(ulong word)
  {
    if (word == 0)
      return;
    var entries = slots;
    if (entries.Length == 0)
      entries = Grow(entries);
    if (Put(entries, word) && entries.Length < limit &&
        Interlocked.Increment(ref used) >= entries.Length / 2)
      Grow(entries);
  }

  static bool Put(ulong[] entries, ulong word)
  {
    var mask = entries.Length - Ways;
    var hash = (uint)(word >> 32);
    var start = First(hash, mask);
    var i = Locate(entries, start, hash);
    if (i < 0)
    {
      start = Second(hash, mask);
      i = Locate(entries, start, hash);
    }
    // Both buckets full. Move a displaced hint to its other bucket, with a
    // fixed work limit even when the working set outgrows the whole cache.
    for (var moves = 0; i < 0 && moves < 4; ++moves)
    {
      i = start + ((int)(hash + moves) & (Ways - 1));
      var displaced = Volatile.Read(ref entries[i]);
      Volatile.Write(ref entries[i], word);
      word = displaced;
      hash = (uint)(word >> 32);
      var first = First(hash, mask);
      start = start == first ? Second(hash, mask) : first;
      i = Locate(entries, start, hash);
    }
    if (i < 0)
      return false;
    var empty = Volatile.Read(ref entries[i]) == 0;
    Volatile.Write(ref entries[i], word);
    return empty;
  }

  // A concurrent insert can land in the old array during a resize. Losing
  // that hint costs one ordinary index read. Readers never wait for a resize.
  ulong[] Grow(ulong[] previous)
  {
    lock (this)
    {
      if (slots != previous)
        return slots;
      var next = new ulong[Math.Min(limit, Math.Max(256, previous.Length * 2))];
      for (var i = 0; i < previous.Length; ++i)
      {
        var word = Volatile.Read(ref previous[i]);
        if (word != 0)
          Put(next, word);
      }
      return slots = next;
    }
  }
}
