namespace ZoneTree.Sql.Execution;

/// <summary>
/// The external sort: under a memory limit, a sort that outgrows its budget writes sorted
/// runs to disk and merges them k ways.
/// </summary>
/// <remarks>
/// Each run holds consecutive input rows sorted stably (ties by input position), and the
/// merge breaks ties by run, so the output is exactly the in-memory sort's, ties included.
/// The last run stays in memory and joins the merge from there. Top-N with a limit up to
/// 100,000 rows keeps its heap in memory and only reserves it.
/// </remarks>
internal sealed partial class SortOp
{
  /// <summary>The runs a sort wrote to one spill file.</summary>
  internal sealed class SortSpill : IDisposable
  {
    public SpillWriter Writer;

    public readonly List<SpillStream> Runs = [];

    public void Dispose() => Writer.Dispose();
  }

  /// <summary>The merge of the sort's runs; null while the sort fits in memory.</summary>
  MergedOutput spilled;

  /// <summary>The runs the last fill wrote, before Open or SortRun takes them.</summary>
  SortSpill runs;

  /// <summary>What the last fill reserved for the rows it keeps in memory.</summary>
  QueryMemory chargedMemory;

  long charged;

  MemoryHold topHold;

  long topVariable;

  /// <summary>The order a merge of this sort's runs compares by: the key columns after the input's.</summary>
  public KeyOrder MergeOrder() => new(Types.Length, descending, nullsFirst, collations);

  /// <summary>Drops the previous execution's spill state and returns what it reserved.</summary>
  void ResetSpill()
  {
    spilled?.Dispose();
    spilled = null;
    runs?.Dispose();
    runs = null;
    chargedMemory?.Release(charged);
    chargedMemory = null;
    charged = 0;
    topHold.Release();
    topVariable = 0;
  }

  /// <summary>Reserves a top-N heap's rows after a chunk: it stays in memory, so past the limit the statement fails.</summary>
  void ChargeTopN(ExecContext context, DataChunk chunk)
  {
    if (context.Memory is not { } memory)
      return;
    var width = MemoryEstimate.RowBytes(store.Types) + 12;
    if (MemoryEstimate.HasBytes(store.Types) && chunk.Count > 0)
      topVariable = Math.Max(topVariable, MemoryEstimate.VariableBytes(chunk.Columns, 0, chunk.Count) / chunk.Count);
    topHold.Grow(memory, store.Count * (width + topVariable));
  }

  /// <summary>
  /// Fill under a budget: rows go to the store while the budget allows; past it, the store is
  /// sorted and written as a run, and filling goes on. Leaves order over the rows in memory.
  /// </summary>
  void FillBudgeted(ExecContext context, QueryMemory memory, Vector[] keyVectors, RowComparer comparer)
  {
    var width = Types.Length;
    var types = store.Types;
    // A row's values, and its slot in the order array.
    var rowBytes = MemoryEstimate.RowBytes(types) + 4;
    var hasBytes = MemoryEstimate.HasBytes(types);
    var columns = new Vector[types.Length];
    var view = new DataChunk(columns, 0);
    SortSpill spill = null;
    long reserved = 0;
    DataChunk chunk;
    while ((chunk = input.Next(context)) != null)
    {
      var n = chunk.Count;
      if (n == 0)
        continue;
      for (var k = 0; k < keys.Length; ++k)
        keyVectors[k] = keys[k].Evaluate(chunk, context);
      Array.Copy(chunk.Columns, columns, width);
      Array.Copy(keyVectors, 0, columns, width, keys.Length);
      view.Count = n;
      var start = 0;
      while (start < n)
      {
        var count = n - start;
        var bytes = MemoryEstimate.Rows(columns, start, count, rowBytes, hasBytes);
        if (!memory.TryReserve(bytes))
        {
          if (store.Count > 0)
          {
            spill ??= new SortSpill { Writer = new SpillWriter(memory, types) };
            WriteRun(spill, comparer, context);
            memory.Release(reserved);
            reserved = 0;
            continue;
          }
          // Not even an empty sort holds these rows: take what fits, at least one.
          count = (int)Math.Clamp(count * Math.Max(0, memory.Available) / Math.Max(1, bytes), 1, count);
          bytes = MemoryEstimate.Rows(columns, start, count, rowBytes, hasBytes);
          memory.ForceReserve(bytes);
        }
        reserved += bytes;
        if (start == 0 && count == n)
          store.Append(view);
        else
        {
          for (var r = start; r < start + count; ++r)
            store.AppendRow(view, r);
        }
        start += count;
      }
    }
    order = SortedOrder(comparer);
    chargedMemory = memory;
    charged = reserved;
    runs = spill;
  }

  /// <summary>The store's rows in sort order; ties keep their input order.</summary>
  int[] SortedOrder(RowComparer comparer)
  {
    var sorted = new int[store.Count];
    for (var i = 0; i < sorted.Length; ++i)
      sorted[i] = i;
    Array.Sort(sorted, (a, b) =>
    {
      var c = comparer.Compare(a, b);
      return c != 0 ? c : a.CompareTo(b);
    });
    return sorted;
  }

  /// <summary>Sorts the store, writes it as the next run and empties it.</summary>
  void WriteRun(SortSpill spill, RowComparer comparer, ExecContext context)
  {
    context.CheckCancellation();
    var sorted = SortedOrder(comparer);
    var stream = spill.Writer.NewStream();
    spill.Writer.Write(stream, store.Columns, sorted, 0, sorted.Length);
    spill.Runs.Add(stream);
    // References into input rows must not keep them alive once the rows are on disk.
    foreach (var v in store.Columns)
    {
      if (v.Bytes != null)
        Array.Clear(v.Bytes, 0, store.Count);
    }
    store.Clear();
  }

  /// <summary>After a fill that spilled: the merge of its runs and the rows still in memory, bounded by OFFSET and LIMIT.</summary>
  void MergeRuns(ExecContext context, QueryMemory memory, long skip, long take)
  {
    var spill = runs;
    runs = null;
    var mergeOrder = MergeOrder();
    var sources = new List<MergeSource>();
    foreach (var run in spill.Runs)
      sources.Add(new StreamSource(spill.Writer, run));
    sources.Add(new StoreSource(store, order, order.Length));
    sources = RunMerger.Reduce(sources, mergeOrder, spill.Writer, RunMerger.FanIn(memory, spill.Writer), context);
    spilled = new MergedOutput(new RunMerger(sources, mergeOrder), Types.Length, Types, spill);
    spilled.Bound(skip, take);
  }
}

/// <summary>Merges parallel partitions' sorted runs under a memory limit, from memory and disk alike.</summary>
internal sealed partial class ParallelSortOp
{
  MergedOutput spilled;

  /// <summary>
  /// The runs of every partition, merged without first copying them into one store:
  /// partition by partition in key order, each partition's runs in input order, so a merge
  /// that breaks ties by run is the serial stable sort.
  /// </summary>
  void MergeBudgeted(ExecContext context, QueryMemory memory, SortOp.Run[] partitionRuns, long skip, long take)
  {
    var owned = new Disposables();
    var sources = new List<MergeSource>();
    foreach (var run in partitionRuns)
    {
      if (run.Spill != null)
      {
        owned.Add(run.Spill);
        foreach (var stream in run.Spill.Runs)
          sources.Add(new StreamSource(run.Spill.Writer, stream));
      }
      if (run.Count > 0)
        sources.Add(new StoreSource(run.Store, run.Order, run.Count));
    }
    var writer = new SpillWriter(memory, serial.NewStore().Types);
    owned.Add(writer);
    var order = serial.MergeOrder();
    sources = RunMerger.Reduce(sources, order, writer, RunMerger.FanIn(memory, writer), context);
    spilled = new MergedOutput(new RunMerger(sources, order), Types.Length, Types, owned);
    spilled.Bound(skip, take);
  }
}
