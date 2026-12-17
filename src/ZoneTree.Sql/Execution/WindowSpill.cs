using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Execution;

/// <summary>
/// One window function under a memory limit: past the budget its input sorts externally by
/// partition and order, as SortOp's runs do, and the partitions come off the merge one at a
/// time, each computed in memory.
/// </summary>
/// <remarks>
/// The merge breaks ties by run, so each partition's rows come in the window's order and
/// then input order, and partitions in key order: the in-memory window's output order. A
/// single partition stays in memory whole, and past the limit fails the statement cleanly.
/// Several window functions hold their whole input and only reserve it.
/// </remarks>
internal sealed partial class WindowOp
{
  sealed class WindowSpill(SpillWriter writer) : IDisposable
  {
    public readonly SpillWriter Writer = writer;

    public readonly List<SpillStream> Runs = [];

    public RunMerger Merger;

    /// <summary>Compares the partition keys of two rows.</summary>
    public KeyOrder SamePartition;

    public DataChunk Staging;

    public int StagingPosition;

    public bool Done;

    /// <summary>The partition being computed or returned, and its results.</summary>
    public ColumnStore Partition;

    public SqlValue[] Results;

    public int Emitted;

    public int[] Range = [];

    public FrameOffset StartOffset;

    public FrameOffset EndOffset;

    public QueryMemory Memory;

    public MemoryHold Hold;

    public void Dispose() => Writer.Dispose();
  }

  WindowSpill spill;

  QueryMemory spillMemory;

  long spillReserved;

  void ResetSpill()
  {
    spill?.Hold.Release();
    spill?.Dispose();
    spill = null;
    spillMemory?.Release(spillReserved);
    spillMemory = null;
    spillReserved = 0;
  }

  /// <summary>The stored rows in the window's order: partition keys, order keys, then input position.</summary>
  int[] SortedRows()
  {
    var spec = windows[0];
    var p = spec.Partition.Length;
    var o = spec.Order.Length;
    var partitionComparer = new RowComparer(store.Columns[width..(width + p)], new bool[p], Enumerable.Repeat(true, p).ToArray(), spec.PartitionCollations);
    var orderComparer = new RowComparer(store.Columns[(width + p)..(width + p + o)], spec.Descending, spec.NullsFirst, spec.Collations);
    var sorted = new int[store.Count];
    for (var i = 0; i < sorted.Length; ++i)
      sorted[i] = i;
    Array.Sort(sorted, (a, b) =>
    {
      var c = partitionComparer.Compare(a, b);
      if (c != 0)
        return c;
      c = orderComparer.Compare(a, b);
      return c != 0 ? c : a.CompareTo(b);
    });
    return sorted;
  }

  /// <summary>Sorts the stored rows and writes them as the next run; their reservation is returned.</summary>
  void WriteRun(ExecContext context, QueryMemory memory)
  {
    context.CheckCancellation();
    spill ??= new WindowSpill(new SpillWriter(memory, store.Types));
    var sorted = SortedRows();
    var stream = spill.Writer.NewStream();
    spill.Writer.Write(stream, store.Columns, sorted, 0, sorted.Length);
    spill.Runs.Add(stream);
    foreach (var v in store.Columns)
    {
      if (v.Bytes != null)
        Array.Clear(v.Bytes, 0, store.Count);
    }
    store.Clear();
    memory.Release(spillReserved);
    spillReserved = 0;
  }

  /// <summary>Reserves a chunk of input; past the budget, the stored rows sort and go to disk as a run first.</summary>
  void ReserveOrSpill(ExecContext context, QueryMemory memory, long bytes)
  {
    spillMemory = memory;
    if (memory.TryReserve(bytes))
    {
      spillReserved += bytes;
      return;
    }
    // Without partition keys the rows must fit together even after a merge.
    if (windows[0].Partition.Length == 0 && memory.Limit > 0 && spillReserved + bytes > memory.Limit)
      throw memory.Exceeded();
    if (store.Count > 0)
    {
      WriteRun(context, memory);
      if (memory.TryReserve(bytes))
      {
        spillReserved += bytes;
        return;
      }
    }
    // The chunk itself is over budget. Even if it is the entire input,
    // send it through the merge so each partition is checked separately.
    spill ??= new WindowSpill(new SpillWriter(memory, store.Types));
    memory.ForceReserve(bytes);
    spillReserved += bytes;
  }

  /// <summary>
  /// After the input: every run merged in the window's order. The last rows go to disk too,
  /// so the partitions have the budget.
  /// </summary>
  void MergeRuns(ExecContext context, QueryMemory memory)
  {
    if (store.Count > 0)
      WriteRun(context, memory);
    var spec = windows[0];
    var p = spec.Partition.Length;
    var startOffset = ReadOffset(spec.StartOffset, spec.Unit, context);
    var endOffset = ReadOffset(spec.EndOffset, spec.Unit, context);
    var order = new KeyOrder(width, [.. new bool[p], .. spec.Descending], [.. Enumerable.Repeat(true, p), .. spec.NullsFirst],
        [.. spec.PartitionCollations, .. spec.Collations]);
    var sources = spill.Runs.Select(r => (MergeSource)new StreamSource(spill.Writer, r)).ToList();
    sources = RunMerger.Reduce(sources, order, spill.Writer, RunMerger.FanIn(memory, spill.Writer), context);
    spill.Merger = new RunMerger(sources, order);
    spill.SamePartition = new KeyOrder(width, new bool[p], Enumerable.Repeat(true, p).ToArray(), spec.PartitionCollations);
    spill.Staging = new DataChunk(store.Types);
    spill.Partition = new ColumnStore(store.Types);
    spill.StartOffset = startOffset;
    spill.EndOffset = endOffset;
    spill.Memory = memory;
  }

  DataChunk NextSpilled(ExecContext context)
  {
    var s = spill;
    while (true)
    {
      if (s.Results != null)
      {
        var part = s.Partition;
        if (s.Emitted < part.Count)
        {
          var n = Math.Min(DataChunk.DefaultCapacity, part.Count - s.Emitted);
          if (s.Range.Length < n)
            s.Range = new int[DataChunk.DefaultCapacity];
          for (var i = 0; i < n; ++i)
            s.Range[i] = s.Emitted + i;
          var rows = s.Range.AsSpan(0, n);
          output ??= NewChunk(Types);
          ResetNulls(output);
          for (var c = 0; c < width; ++c)
            output.Columns[c].Gather(part.Columns[c], rows);
          var vector = output.Columns[width];
          for (var r = 0; r < n; ++r)
            vector.Set(r, in s.Results[s.Emitted + r]);
          output.Count = n;
          s.Emitted += n;
          return output;
        }
        // The partition is out: its buffer takes the next one.
        foreach (var v in part.Columns)
        {
          if (v.Bytes != null)
            Array.Clear(v.Bytes, 0, part.Count);
        }
        part.Clear();
        s.Results = null;
        ReleaseResults();
        s.Emitted = 0;
        s.Hold.Release();
      }
      if (!NextPartition(context, s))
        return null;
    }
  }

  /// <summary>Reads the next partition off the merge and computes the window over it; false at the end.</summary>
  bool NextPartition(ExecContext context, WindowSpill s)
  {
    var part = s.Partition;
    var rowBytes = MemoryEstimate.RowBytes(store.Types) + 40;
    var hasBytes = MemoryEstimate.HasBytes(store.Types);
    while (true)
    {
      if (s.StagingPosition >= s.Staging.Count)
      {
        if (s.Done)
          break;
        context.CheckCancellation();
        ResetNulls(s.Staging);
        s.StagingPosition = 0;
        if (s.Merger.Fill(s.Staging, store.Types.Length, DataChunk.DefaultCapacity) == 0)
        {
          s.Done = true;
          break;
        }
      }
      var columns = s.Staging.Columns;
      var start = s.StagingPosition;
      var first = part.Count > 0 ? part.Columns : columns;
      var firstRow = part.Count > 0 ? 0 : start;
      var end = start;
      while (end < s.Staging.Count && s.SamePartition.Compare(columns, end, first, firstRow) == 0)
        ++end;
      if (end > start)
      {
        // A partition stays in memory whole: past the limit the statement fails cleanly.
        s.Hold.Add(s.Memory, MemoryEstimate.Rows(columns, start, end - start, rowBytes, hasBytes));
        for (var r = start; r < end; ++r)
          part.AppendRow(s.Staging, r);
        s.StagingPosition = end;
      }
      if (end < s.Staging.Count)
        break;
    }
    if (part.Count == 0)
      return false;
    var spec = windows[0];
    var p = spec.Partition.Length;
    var o = spec.Order.Length;
    var a = spec.Arguments.Length;
    var count = part.Count;
    var order = new int[count];
    for (var i = 0; i < count; ++i)
      order[i] = i;
    var orderVectors = part.Columns[(width + p)..(width + p + o)];
    var args = part.Columns[(width + p + o)..(width + p + o + a)];
    var filter = spec.Filter == null ? null : part.Columns[width + p + o + a];
    var orderComparer = new RowComparer(orderVectors, spec.Descending, spec.NullsFirst, spec.Collations);
    s.Results = new SqlValue[count];
    EvaluatePartition(context, spec, order, 0, count, orderComparer, args, filter, orderVectors, s.StartOffset, s.EndOffset, s.Results);
    return true;
  }
}
