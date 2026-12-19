using ZoneTree.Sql.Catalog;
using ZoneTree.Sql.Expressions;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Execution;

/// <summary>
/// A growable columnar buffer of rows: materialized inputs of sorts, joins and CTEs.
/// </summary>
internal sealed class ColumnStore
{
  public readonly SqlType[] Types;

  public readonly Vector[] Columns;

  public int Count;

  public ColumnStore(SqlType[] types, int capacity = 1024)
  {
    Types = types;
    Columns = new Vector[types.Length];
    for (var i = 0; i < types.Length; ++i)
      Columns[i] = new Vector(types[i], capacity);
  }

  void Ensure(int count)
  {
    foreach (var c in Columns)
      c.EnsureCapacity(count);
  }

  /// <summary>Makes room for count rows in all, when the rows to come are known: the columns grow once, to that size.</summary>
  public void Reserve(int count)
  {
    foreach (var c in Columns)
    {
      if (c.Capacity < count)
        c.Resize(count);
    }
  }

  public void Clear(bool clearReferences = false)
  {
    foreach (var c in Columns)
    {
      if (clearReferences && c.Bytes != null)
        Array.Clear(c.Bytes, 0, Count);
      if (c.HasNulls)
      {
        Array.Clear(c.Nulls);
        c.HasNulls = false;
      }
    }
    Count = 0;
  }

  /// <summary>Appends the rows of a chunk; extra holds more vectors appended as further columns.</summary>
  public void Append(DataChunk chunk, Vector[] extra = null) => Append(chunk.Columns, chunk.Count, extra);

  public void Append(Vector[] columns, int n, Vector[] extra = null) => Append(columns, 0, n, extra);

  /// <summary>Appends n rows of the vectors, from row start on.</summary>
  public void Append(Vector[] columns, int start, int n, Vector[] extra = null)
  {
    if (n == 0)
      return;
    Ensure(Count + n);
    var width = columns.Length;
    for (var c = 0; c < Columns.Length; ++c)
    {
      var source = c < width ? columns[c] : extra[c - width];
      AppendVector(Columns[c], source, start, n);
    }
    Count += n;
  }

  void AppendVector(Vector target, Vector source, int start, int n)
  {
    if (source.IsConstant)
    {
      for (var r = 0; r < n; ++r)
        target.CopyRow(source, 0, Count + r);
      return;
    }
    switch (target.Type.Physical())
    {
      case PhysicalType.Int64:
        Array.Copy(source.I64, start, target.I64, Count, n);
        break;
      case PhysicalType.Double:
        Array.Copy(source.F64, start, target.F64, Count, n);
        break;
      case PhysicalType.Decimal:
        Array.Copy(source.Dec, start, target.Dec, Count, n);
        break;
      case PhysicalType.Guid:
        Array.Copy(source.Guids, start, target.Guids, Count, n);
        break;
      default:
        Array.Copy(source.Bytes, start, target.Bytes, Count, n);
        break;
    }
    if (source.HasNulls)
    {
      Array.Copy(source.Nulls, start, target.Nulls, Count, n);
      target.HasNulls = true;
    }
    else if (target.HasNulls)
      Array.Clear(target.Nulls, Count, n);
  }

  public void AppendRow(DataChunk chunk, int row, Vector[] extra = null) => AppendRow(chunk.Columns, row, extra);

  public void AppendRow(Vector[] columns, int row, Vector[] extra = null)
  {
    Ensure(Count + 1);
    var width = columns.Length;
    for (var c = 0; c < Columns.Length; ++c)
    {
      var source = c < width ? columns[c] : extra[c - width];
      Columns[c].CopyRow(source, row, Count);
    }
    ++Count;
  }

  /// <summary>Overwrites one stored row with a row of a chunk.</summary>
  public void SetRow(int slot, DataChunk chunk, int row, Vector[] extra = null)
  {
    var width = chunk.Columns.Length;
    for (var c = 0; c < Columns.Length; ++c)
    {
      var source = c < width ? chunk.Columns[c] : extra[c - width];
      Columns[c].CopyRow(source, row, slot);
    }
  }

  /// <summary>Copies stored rows by index into a chunk's first columns.</summary>
  public void Gather(ReadOnlySpan<int> rows, DataChunk target, int columnCount)
  {
    for (var c = 0; c < columnCount; ++c)
      target.Columns[c].Gather(Columns[c], rows);
    target.Count = rows.Length;
  }

  /// <summary>Copies stored rows [start, start + count) to rows [0, count) of a chunk's first columns.</summary>
  public void CopyRowsTo(int start, int count, DataChunk target)
  {
    for (var c = 0; c < Columns.Length; ++c)
      target.Columns[c].CopyRange(Columns[c], start, count);
  }

  public void CopyRowTo(int row, DataChunk target, int targetRow, int targetColumnOffset = 0, int columnCount = -1)
  {
    var n = columnCount < 0 ? Columns.Length : columnCount;
    for (var c = 0; c < n; ++c)
      target.Columns[targetColumnOffset + c].CopyRow(Columns[c], row, targetRow);
  }
}

/// <summary>
/// Rows held in blocks that never move: when a block is full, the next one starts, twice as large up to a
/// batch. Holding rows costs their size and part of one block, without the copies and the discarded arrays
/// of a buffer that grows. A block is a batch a reader can take as it is.
/// </summary>
internal sealed class RowBlocks(SqlType[] types)
{
  const int FirstBlock = 256;

  readonly List<ColumnStore> blocks = [];

  readonly List<int> capacities = [];

  /// <summary>Blocks holding rows; the blocks after them are empty and kept for reuse.</summary>
  public int BlockCount { get; private set; }

  public int Count { get; private set; }

  public ColumnStore Block(int index) => blocks[index];

  /// <summary>The rows the blocks can hold, used or not.</summary>
  public long Capacity { get; private set; }

  public void Append(DataChunk chunk)
  {
    var start = 0;
    while (start < chunk.Count)
    {
      if (BlockCount == 0 || blocks[BlockCount - 1].Count == capacities[BlockCount - 1])
      {
        if (BlockCount == blocks.Count)
        {
          // A first chunk sizes the first block, so a batch of rows fills one block.
          var size = (int)Math.Min(DataChunk.DefaultCapacity, System.Numerics.BitOperations.RoundUpToPowerOf2(
              (uint)Math.Max(FirstBlock, Math.Max(Count, chunk.Count - start))));
          blocks.Add(new ColumnStore(types, size));
          capacities.Add(size);
          Capacity += size;
        }
        ++BlockCount;
      }
      var block = blocks[BlockCount - 1];
      var n = Math.Min(chunk.Count - start, capacities[BlockCount - 1] - block.Count);
      block.Append(chunk.Columns, start, n);
      start += n;
      Count += n;
    }
  }

  /// <summary>Empties the blocks and keeps them for the rows of a later run.</summary>
  public void Clear(bool clearReferences)
  {
    for (var b = 0; b < BlockCount; ++b)
      blocks[b].Clear(clearReferences);
    BlockCount = 0;
    Count = 0;
  }
}

/// <summary>
/// Compares rows of a store by sort keys.
/// </summary>
internal sealed class RowComparer
{
  readonly Vector[] keys;

  readonly bool[] descending;

  readonly bool[] nullsFirst;

  readonly Collation[] collations;

  public RowComparer(Vector[] keys, bool[] descending, bool[] nullsFirst, Collation[] collations)
  {
    this.keys = keys;
    this.descending = descending;
    this.nullsFirst = nullsFirst;
    this.collations = collations;
  }

  public int Compare(int a, int b) => Compare(keys, a, b);

  public int[] StableOrder(int count)
  {
    var order = new int[count];
    for (var i = 0; i < count; ++i)
      order[i] = i;
    Array.Sort(order, (a, b) =>
    {
      var c = Compare(a, b);
      return c != 0 ? c : a.CompareTo(b);
    });
    return order;
  }

  /// <summary>Compares a row of incoming sort keys with a row already in the store.</summary>
  public int Compare(Vector[] input, int row, int b)
  {
    for (var k = 0; k < keys.Length; ++k)
    {
      var source = input[k];
      var a = source.IsConstant ? 0 : row;
      var v = keys[k];
      var an = source.HasNulls && source.Nulls[a] != 0;
      var bn = v.HasNulls && v.Nulls[b] != 0;
      int c;
      if (an || bn)
      {
        if (an && bn)
          continue;
        // NULL placement does not flip with DESC: it is given separately.
        c = an ? (nullsFirst[k] ? -1 : 1) : (nullsFirst[k] ? 1 : -1);
        return c;
      }
      switch (v.Type.Physical())
      {
        case PhysicalType.Int64:
          c = source.I64[a].CompareTo(v.I64[b]);
          break;
        case PhysicalType.Double:
          c = source.F64[a].CompareTo(v.F64[b]);
          break;
        case PhysicalType.Decimal:
          c = source.Dec[a].CompareTo(v.Dec[b]);
          break;
        case PhysicalType.Guid:
          c = Comparison.CompareGuid(source.Guids[a], v.Guids[b]);
          break;
        default:
          c = v.Type == SqlType.Text
              ? Comparison.CompareText(source.Bytes[a].Span, v.Bytes[b].Span, collations[k])
              : source.Bytes[a].Span.SequenceCompareTo(v.Bytes[b].Span);
          break;
      }
      if (c != 0)
        return descending[k] ? -c : c;
    }
    return 0;
  }
}
