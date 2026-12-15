using ZoneTree.Sql.Catalog;
using ZoneTree.Sql.Expressions;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Execution;

/// <summary>An order of rows that may live in different chunks: what a merge of runs compares by.</summary>
internal abstract class RowOrder
{
  public abstract int Compare(Vector[] a, int ra, Vector[] b, int rb);
}

/// <summary>A sort's order: its key columns from an offset, with directions, NULL placement and collations.</summary>
internal sealed class KeyOrder(int offset, bool[] descending, bool[] nullsFirst, Collation[] collations) : RowOrder
{
  public override int Compare(Vector[] a, int ra, Vector[] b, int rb)
  {
    for (var k = 0; k < descending.Length; ++k)
    {
      var va = a[offset + k];
      var vb = b[offset + k];
      var an = va.IsNull(ra);
      var bn = vb.IsNull(rb);
      int c;
      if (an || bn)
      {
        if (an && bn)
          continue;
        // NULL placement does not flip with DESC, as in RowComparer.
        return an ? (nullsFirst[k] ? -1 : 1) : (nullsFirst[k] ? 1 : -1);
      }
      var ia = va.IsConstant ? 0 : ra;
      var ib = vb.IsConstant ? 0 : rb;
      switch (va.Type.Physical())
      {
        case PhysicalType.Int64:
          c = va.I64[ia].CompareTo(vb.I64[ib]);
          break;
        case PhysicalType.Double:
          c = va.F64[ia].CompareTo(vb.F64[ib]);
          break;
        case PhysicalType.Decimal:
          c = va.Dec[ia].CompareTo(vb.Dec[ib]);
          break;
        case PhysicalType.Guid:
          c = Comparison.CompareGuid(va.Guids[ia], vb.Guids[ib]);
          break;
        default:
          c = va.Type == SqlType.Text
              ? Comparison.CompareText(va.Bytes[ia].Span, vb.Bytes[ib].Span, collations[k])
              : va.Bytes[ia].Span.SequenceCompareTo(vb.Bytes[ib].Span);
          break;
      }
      if (c != 0)
        return descending[k] ? -c : c;
    }
    return 0;
  }
}

/// <summary>Ascending by one integer column: the first-seen sequence numbers that keep a spilled hash operator's output in its in-memory order.</summary>
internal sealed class SequenceOrder(int column) : RowOrder
{
  public override int Compare(Vector[] a, int ra, Vector[] b, int rb) => a[column].I64[ra].CompareTo(b[column].I64[rb]);
}

/// <summary>One sorted input of a merge, positioned on its current row.</summary>
internal abstract class MergeSource
{
  public Vector[] Columns;

  public int Row;

  /// <summary>Moves to the next row; false at the end.</summary>
  public abstract bool MoveNext();

  public virtual void Release()
  {
  }
}

/// <summary>A run written to a spill file, read a block at a time.</summary>
internal sealed class StreamSource(SpillWriter writer, SpillStream stream) : MergeSource
{
  int block = -1;

  int count;

  public override bool MoveNext()
  {
    if (++Row < count)
      return true;
    while (++block < stream.Blocks.Count)
    {
      var chunk = writer.Read(stream, block);
      if (chunk.Count == 0)
        continue;
      Columns = chunk.Columns;
      count = chunk.Count;
      Row = 0;
      return true;
    }
    Columns = null;
    return false;
  }
}

/// <summary>A run in memory: rows of a store in the order an array gives.</summary>
internal sealed class StoreSource(ColumnStore store, int[] order, int count) : MergeSource
{
  int position = -1;

  public override bool MoveNext()
  {
    if (++position >= count)
    {
      Columns = null;
      return false;
    }
    Columns = store.Columns;
    Row = order == null ? position : order[position];
    return true;
  }
}

/// <summary>
/// Merges sorted runs k ways through a heap. Ties go to the earlier run, so runs that hold
/// consecutive parts of the input, each sorted stably, merge into the stable order of the whole.
/// </summary>
internal sealed class RunMerger
{
  readonly List<MergeSource> sources;

  readonly RowOrder order;

  readonly int[] heap;

  int size;

  public RunMerger(List<MergeSource> sources, RowOrder order)
  {
    this.sources = sources;
    this.order = order;
    heap = new int[sources.Count];
    for (var s = 0; s < sources.Count; ++s)
    {
      if (sources[s].MoveNext())
        heap[size++] = s;
    }
    for (var i = size / 2 - 1; i >= 0; --i)
      Down(i);
  }

  bool Less(int a, int b)
  {
    var sa = sources[a];
    var sb = sources[b];
    var c = order.Compare(sa.Columns, sa.Row, sb.Columns, sb.Row);
    return c != 0 ? c < 0 : a < b;
  }

  void Down(int i)
  {
    while (true)
    {
      var l = 2 * i + 1;
      if (l >= size)
        return;
      var m = l + 1 < size && Less(heap[l + 1], heap[l]) ? l + 1 : l;
      if (!Less(heap[m], heap[i]))
        return;
      (heap[i], heap[m]) = (heap[m], heap[i]);
      i = m;
    }
  }

  /// <summary>Skips up to count rows; returns how many it skipped.</summary>
  public long Skip(long count)
  {
    long skipped = 0;
    while (skipped < count && size > 0)
    {
      Advance();
      ++skipped;
    }
    return skipped;
  }

  void Advance()
  {
    var s = heap[0];
    if (!sources[s].MoveNext())
    {
      sources[s].Release();
      heap[0] = heap[--size];
    }
    Down(0);
  }

  /// <summary>Copies the next rows, up to max, into the first width columns of output; returns their count.</summary>
  public int Fill(DataChunk output, int width, int max)
  {
    var n = 0;
    while (n < max && size > 0)
    {
      var source = sources[heap[0]];
      for (var c = 0; c < width; ++c)
        output.Columns[c].CopyRow(source.Columns[c], source.Row, n);
      ++n;
      Advance();
    }
    output.Count = n;
    return n;
  }

  /// <summary>
  /// Merges sources until at most fanIn remain: consecutive groups of fanIn runs merge into
  /// one written run, which keeps the merge stable.
  /// </summary>
  public static List<MergeSource> Reduce(List<MergeSource> sources, RowOrder order, SpillWriter writer, int fanIn, ExecContext context)
  {
    var types = writer.Types;
    while (sources.Count > fanIn)
    {
      var next = new List<MergeSource>();
      for (var start = 0; start < sources.Count; start += fanIn)
      {
        var group = sources.GetRange(start, Math.Min(fanIn, sources.Count - start));
        if (group.Count == 1)
        {
          next.Add(group[0]);
          continue;
        }
        context.CheckCancellation();
        var merger = new RunMerger(group, order);
        var stream = writer.NewStream();
        var chunk = new DataChunk(types, writer.BlockRows);
        while (merger.Fill(chunk, types.Length, writer.BlockRows) > 0)
        {
          writer.Write(stream, chunk.Columns, null, 0, chunk.Count);
          ResetNulls(chunk);
        }
        next.Add(new StreamSource(writer, stream));
      }
      sources = next;
    }
    return sources;
  }

  internal static void ResetNulls(DataChunk chunk)
  {
    foreach (var v in chunk.Columns)
    {
      if (v.HasNulls)
      {
        Array.Clear(v.Nulls);
        v.HasNulls = false;
      }
      v.IsConstant = false;
    }
  }

  /// <summary>Runs one merge reads at once: a block buffer each, within a quarter of the budget.</summary>
  public static int FanIn(QueryMemory memory, SpillWriter writer) =>
      (int)Math.Clamp(memory.SpillLimit / 4 / Math.Max(1, writer.BlockBytes), 2, 128);
}

/// <summary>
/// The output of a merge of runs, chunk by chunk, with an optional count of rows to skip
/// and to return; owns the spill files the runs live in.
/// </summary>
internal sealed class MergedOutput(RunMerger merger, int width, SqlType[] types, IDisposable owned) : IDisposable
{
  DataChunk output;

  long remaining = long.MaxValue;

  long skip;

  public void Bound(long skipRows, long take)
  {
    skip = skipRows;
    remaining = take;
  }

  public DataChunk Next(ExecContext context)
  {
    if (skip > 0)
    {
      context.CheckCancellation();
      merger.Skip(skip);
      skip = 0;
    }
    if (remaining <= 0)
      return null;
    context.CheckCancellation();
    var count = (int)Math.Min(DataChunk.DefaultCapacity, remaining);
    output ??= new DataChunk(types, count);
    RunMerger.ResetNulls(output);
    var n = merger.Fill(output, width, count);
    if (n == 0)
      return null;
    remaining -= n;
    return output;
  }

  public void Dispose() => owned?.Dispose();
}

/// <summary>Disposes several spill owners as one.</summary>
internal sealed class Disposables : IDisposable
{
  readonly List<IDisposable> items = [];

  public void Add(IDisposable item)
  {
    if (item != null)
      items.Add(item);
  }

  public void Dispose()
  {
    foreach (var item in items)
      item.Dispose();
    items.Clear();
  }
}
