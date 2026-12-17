using System.Numerics;
using ZoneTree.Sql.Storage;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Execution;

/// <summary>
/// First batches of frequently read key ranges. Only the scan's stored
/// columns are cached. Filters, projections and LIMIT still run each time.
/// A batch belongs to one read-only snapshot, including its index entries.
/// Writers always use their own iterators and register their reads normally.
/// </summary>
internal sealed class RangeCache
{
  public const int MaxRows = 128;
  const int MaxBytes = 8192;
  const int Ways = 8;
  public const int MinimumRows = Ways * MaxRows;

  // Only a repeated miss at the same snapshot admits a range. Keep a
  // wider history than the pages so nearby hot ranges can warm together.
  readonly long[] seen;
  readonly int[] next;
  readonly Page[] pages;

  public RangeCache(int rows)
  {
    var count = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Clamp(rows / MinimumRows, 1, 64));
    next = new int[count];
    pages = new Page[count * Ways];
    seen = new long[pages.Length * 2];
  }

  internal readonly struct Key(long snapshot, RowLayout layout, bool reverse,
      (StoreKey Lower, StoreKey Upper) range, ulong columns)
  {
    public readonly long Snapshot = snapshot;
    public readonly RowLayout Layout = layout;
    public readonly bool Reverse = reverse;
    public readonly StoreKey Lower = range.Lower;
    public readonly StoreKey Upper = range.Upper;
    public readonly ulong Columns = columns;

    public bool Matches(in Key other) =>
        Snapshot == other.Snapshot && Layout == other.Layout && Reverse == other.Reverse &&
        Columns == other.Columns && StoreKey.Compare(in Lower, in other.Lower) == 0 &&
        StoreKey.Compare(in Upper, in other.Upper) == 0;
  }

  sealed class Page(in Key key, int count, StoreKey last, Vector[] columns)
  {
    public readonly Key Key = key;
    public readonly int Count = count;
    public readonly StoreKey Last = last;
    public readonly Vector[] Columns = columns;
  }

  // Pages are immutable after publication. A racing replacement can
  // cost a miss, but never changes a batch being copied by a reader.
  public bool TryRead(in Key key, int count, DataChunk output, out StoreKey last, out int admit)
  {
    last = default;
    admit = -1;
    if (key.Lower.Length > MaxBytes || key.Upper.Length > MaxBytes)
      return false;
    var hash = HashCode.Combine(key.Snapshot, key.Reverse, key.Columns,
        StoreKeyHasher.Hash(in key.Lower), StoreKeyHasher.Hash(in key.Upper));
    var bucket = hash & (next.Length - 1);
    var start = bucket * Ways;
    for (var i = start; i < start + Ways; ++i)
    {
      var page = Volatile.Read(ref pages[i]);
      if (page == null)
        break;
      if (!key.Matches(in page.Key))
        continue;
      // An exhausted range can satisfy any larger request. Otherwise
      // its continuation key must follow exactly the rows we return.
      if (page.Count != count && !(page.Last.IsDefault && page.Count < count))
        continue;
      var mask = key.Columns;
      foreach (var column in page.Columns)
      {
        Copy(column, output.Columns[BitOperations.TrailingZeroCount(mask)], page.Count);
        mask &= mask - 1;
      }
      output.Count = page.Count;
      last = page.Last;
      return true;
    }
    // Two tags per slot avoid two ranges permanently displacing each
    // other. Collisions affect admission only. Every hit checks the full key.
    var tag = HashCode.Combine(hash, count) | 1;
    ref var history = ref seen[(hash >> 16) & (seen.Length - 1)];
    var recent = Volatile.Read(ref history);
    if ((int)recent == tag || (int)(recent >> 32) == tag)
      admit = bucket;
    else
      Volatile.Write(ref history, (recent << 32) | (uint)tag);
    return false;
  }

  // Copy into scan-owned vectors. Operators above a scan may mutate
  // them, so even concurrent readers never share mutable output batches.
  static void Copy(Vector from, Vector to, int count)
  {
    if (from.HasNulls)
    {
      from.Nulls.AsSpan(0, count).CopyTo(to.Nulls);
      to.HasNulls = true;
    }
    if (from.I64 != null)
      from.I64.AsSpan(0, count).CopyTo(to.I64);
    else if (from.Bytes != null)
      from.Bytes.AsSpan(0, count).CopyTo(to.Bytes);
    else if (from.F64 != null)
      from.F64.AsSpan(0, count).CopyTo(to.F64);
    else if (from.Dec != null)
      from.Dec.AsSpan(0, count).CopyTo(to.Dec);
    else
      from.Guids.AsSpan(0, count).CopyTo(to.Guids);
  }

  public void Add(int bucket, in Key key, DataChunk chunk, in StoreKey last)
  {
    var n = chunk.Count;
    var width = BitOperations.PopCount(key.Columns);
    // Include array and vector overhead. Keep only the selected slices
    // of variable columns so a tiny text value cannot retain a huge row.
    long bytes = 256L + key.Lower.Length + key.Upper.Length + last.Length + width * (192 + 17 * n);
    if (bytes > MaxBytes)
      return;
    var variable = 0;
    for (var mask = key.Columns; mask != 0; mask &= mask - 1)
    {
      var column = chunk.Columns[BitOperations.TrailingZeroCount(mask)];
      if (column.Bytes == null)
        continue;
      for (var r = 0; r < n; ++r)
      {
        if (column.IsNull(r))
          continue;
        ref var value = ref column.Bytes[r];
        if (Overflow.IsReference(in value) || bytes + variable + value.Length > MaxBytes)
          return;
        variable += value.Length;
      }
    }
    var data = variable == 0 ? Array.Empty<byte>() : new byte[variable];
    var columns = new Vector[width];
    var offset = 0;
    var c = 0;
    for (var mask = key.Columns; mask != 0; mask &= mask - 1)
    {
      var from = chunk.Columns[BitOperations.TrailingZeroCount(mask)];
      var to = columns[c++] = new Vector(from.Type, n);
      Copy(from, to, n);
      if (to.Bytes == null)
        continue;
      for (var r = 0; r < n; ++r)
      {
        var span = to.IsNull(r) ? default : to.Bytes[r].Span;
        span.CopyTo(data.AsSpan(offset));
        to.Bytes[r] = new BytesRef(data, offset, span.Length);
        offset += span.Length;
      }
    }
    var slot = bucket * Ways + ((Interlocked.Increment(ref next[bucket]) - 1) & (Ways - 1));
    Volatile.Write(ref pages[slot], new Page(in key, n, last, columns));
  }
}
