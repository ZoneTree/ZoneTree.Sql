using System.Diagnostics;
using ZoneTree.Sql.Catalog;
using ZoneTree.Sql.Expressions;
using ZoneTree.Sql.Parsing;
using ZoneTree.Sql.Planning;
using ZoneTree.Sql.Storage;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Execution;

/// <summary>
/// A physical operator: pulls chunks from its inputs and returns chunks.
/// </summary>
internal abstract class Operator
{
  public SqlType[] Types { get; protected set; }

  /// <summary>Output columns read by the plan, in their original slots. Null means keep all columns.</summary>
  public virtual bool[] Needed => null;

  /// <summary>
  /// What EXPLAIN ANALYZE measured of the operator, while it runs a plan with
  /// <see cref="ExecContext.Profiling"/>; null otherwise, and for an operator it never opened.
  /// </summary>
  public OperatorProfile Profile { get; set; }

  /// <summary>
  /// Set by the planner on every <see cref="StackCheckInterval"/>-th level of a plan: running a plan recurses as
  /// deeply as the plan nests, so such an operator checks the thread's stack before it opens and before it makes a
  /// chunk (SqlDepth). A plan that runs inside another, a subquery's or a CTE's, checks it where it starts.
  /// </summary>
  public bool ChecksStack;

  /// <summary>How many levels of a plan run between two checks of the stack (<see cref="ChecksStack"/>).</summary>
  public const int StackCheckInterval = 16;

  /// <summary>Prepares a new run; may be called again to restart (correlated subqueries).</summary>
  public void Open(ExecContext context)
  {
    if (ChecksStack)
      SqlDepth.EnsureStack();
    if (!context.Profiling)
    {
      OpenCore(context);
      return;
    }
    var profile = Profile ??= new OperatorProfile();
    var start = Stopwatch.GetTimestamp();
    try
    {
      OpenCore(context);
    }
    finally
    {
      ++profile.Loops;
      profile.Ticks += Stopwatch.GetTimestamp() - start;
    }
  }

  /// <summary>The next chunk, or null at the end. The chunk stays valid until the next call.</summary>
  /// <remarks>Outside EXPLAIN ANALYZE, measuring costs one check per chunk.</remarks>
  public DataChunk Next(ExecContext context)
  {
    if (ChecksStack)
      SqlDepth.EnsureStack();
    var profile = Profile;
    if (profile == null)
      return NextCore(context);
    var start = Stopwatch.GetTimestamp();
    var chunk = NextCore(context);
    profile.Ticks += Stopwatch.GetTimestamp() - start;
    if (chunk != null)
      profile.Rows += chunk.Count;
    return chunk;
  }

  /// <summary>
  /// Records under EXPLAIN ANALYZE a run of the operator that a parallel worker starts outside
  /// <see cref="Open"/> and <see cref="Next"/>, from start, a Stopwatch timestamp, with the rows it made.
  /// </summary>
  protected void Measured(ExecContext context, long start, long rows)
  {
    if (!context.Profiling)
      return;
    var profile = Profile ??= new OperatorProfile();
    ++profile.Loops;
    profile.Rows += rows;
    profile.Ticks += Stopwatch.GetTimestamp() - start;
  }

  /// <summary>The operator's own <see cref="Open"/>.</summary>
  protected abstract void OpenCore(ExecContext context);

  /// <summary>The operator's own <see cref="Next"/>.</summary>
  protected abstract DataChunk NextCore(ExecContext context);

  /// <summary>
  /// Adds what EXPLAIN ANALYZE measured of a copy of this operator, built from the same plan for a parallel
  /// worker, to this one, through both trees, and clears the copy's, which its next run measures afresh.
  /// </summary>
  public void AddProfile(Operator copy)
  {
    if (copy.Profile is { } measured)
    {
      (Profile ??= new OperatorProfile()).Add(measured);
      copy.Profile = null;
    }
    using var mine = Children.GetEnumerator();
    using var theirs = copy.Children.GetEnumerator();
    while (mine.MoveNext() && theirs.MoveNext())
      mine.Current.AddProfile(theirs.Current);
  }

  public virtual void Close()
  {
  }

  /// <summary>
  /// Tells the operator how many rows its consumer may need, before Open. Scans size
  /// their first batch by it, so a LIMIT 50 does not read 2,048 rows.
  /// </summary>
  public virtual void SetLimitHint(long rows)
  {
  }

  /// <summary>For EXPLAIN.</summary>
  public abstract string Describe();

  public virtual IEnumerable<Operator> Children => [];

  protected static DataChunk NewChunk(SqlType[] types, int capacity = DataChunk.DefaultCapacity) => new(types, capacity);

  /// <summary>Reuses a join batch, growing all columns together when a later probe finds more rows.</summary>
  protected DataChunk RentJoinOutput(Stack<DataChunk> free, int rows)
  {
    if (!free.TryPop(out var chunk))
      return NewChunk(Types, Math.Max(64, rows));
    // The old batch is consumed. Grow without copying its rows.
    if (chunk.Columns.Length > 0 && chunk.Columns[0].Capacity < rows)
      return NewChunk(Types, Math.Max(rows, Math.Min(chunk.Columns[0].Capacity * 2, DataChunk.DefaultCapacity)));
    ResetNulls(chunk);
    chunk.Count = 0;
    return chunk;
  }

  protected static void ResetNulls(DataChunk chunk)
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
}

internal sealed class ValuesOp : Operator
{
  readonly VExpr[][] rows;

  public VExpr[][] Rows => rows;

  DataChunk chunk;

  int position;

  int hint;

  public ValuesOp(VExpr[][] rows, SqlType[] types)
  {
    this.rows = rows;
    Types = types;
  }

  public override void SetLimitHint(long count) => hint = (int)Math.Min(count, rows.Length);

  protected override void OpenCore(ExecContext context) => position = 0;

  // Only an adjacent LIMIT can skip rows without first evaluating them.
  public void Skip(long count) => position = (int)Math.Min(count, rows.Length);

  protected override DataChunk NextCore(ExecContext context)
  {
    if (position == rows.Length)
      return null;
    if (position > 0)
      context.CheckCancellation();
    // A filter above VALUES may ask for more rows after the initial hint.
    var end = position < hint ? hint : rows.Length;
    var count = Math.Min(end - position, DataChunk.DefaultCapacity);
    chunk ??= NewChunk(Types, count);
    ResetNulls(chunk);
    foreach (var c in chunk.Columns)
      c.EnsureCapacity(count);
    for (var r = 0; r < count; ++r)
    {
      var row = rows[position + r];
      for (var c = 0; c < Types.Length; ++c)
        chunk.Columns[c].Set(r, row[c].EvaluateRow(DataChunk.OneRow, 0, context));
    }
    position += count;
    chunk.Count = count;
    return chunk;
  }

  public override string Describe() => $"VALUES ({rows.Length} rows)";
}

internal sealed class FilterOp : Operator
{
  readonly Operator input;

  readonly VExpr predicate;

  DataChunk output;

  int[] selection = new int[DataChunk.DefaultCapacity];

  public FilterOp(Operator input, VExpr predicate)
  {
    this.input = input;
    this.predicate = predicate;
    Types = input.Types;
  }

  public Operator Input => input;

  public override IEnumerable<Operator> Children => [input];

  protected override void OpenCore(ExecContext context) => input.Open(context);

  public override void Close() => input.Close();

  public override void SetLimitHint(long rows) => input.SetLimitHint(rows);

  protected override DataChunk NextCore(ExecContext context)
  {
    while (true)
    {
      var chunk = input.Next(context);
      if (chunk == null)
        return null;
      var n = chunk.Count;
      if (n == 0)
        continue;
      var mask = predicate.Evaluate(chunk, context);
      if (mask.IsConstant)
      {
        if (!mask.IsNull(0) && mask.I64[0] != 0)
          return chunk;
        continue;
      }
      if (selection.Length < n)
        selection = new int[n];
      var count = Kernels.SelectTrue(mask.I64.AsSpan(0, n), VectorKernels.Nulls(mask, n), selection);
      if (count == 0)
        continue;
      if (count == n)
        return chunk;
      output ??= NewChunk(Types, Math.Max(n, DataChunk.DefaultCapacity));
      var sel = selection.AsSpan(0, count);
      for (var c = 0; c < chunk.Columns.Length; ++c)
        output.Columns[c].Gather(chunk.Columns[c], sel);
      output.Count = count;
      GatherRowRefs(chunk, output, sel);
      return output;
    }
  }

  internal static void GatherRowRefs(DataChunk from, DataChunk to, ReadOnlySpan<int> selection)
  {
    if (from.RowKeys == null)
    {
      to.RowKeys = null;
      to.RowValues = null;
      return;
    }
    if (to.RowKeys == null || to.RowKeys.Length < selection.Length)
    {
      to.RowKeys = new StoreKey[Math.Max(selection.Length, DataChunk.DefaultCapacity)];
      to.RowValues = new byte[to.RowKeys.Length][];
    }
    for (var i = 0; i < selection.Length; ++i)
    {
      to.RowKeys[i] = from.RowKeys[selection[i]];
      to.RowValues[i] = from.RowValues[selection[i]];
    }
  }

  public override string Describe() => "FILTER";
}

internal sealed class ProjectOp : Operator
{
  Operator input;

  readonly VExpr[] expressions;

  readonly DataChunk output;

  Vector[] expandedConstants;

  public ProjectOp(Operator input, VExpr[] expressions, SqlType[] types)
  {
    this.input = input;
    this.expressions = expressions;
    Types = types;
    output = new DataChunk(new Vector[expressions.Length], 0);
    // The scan reads its predicates directly from storage. For a plain projection
    // it need only decode the returned columns. This operator just aliases them.
    if (input is TableScanOp { Comparisons: not null } scan && expressions.All(e => e is VColumn))
    {
      var projected = new bool[scan.Types.Length];
      foreach (VColumn column in expressions)
        projected[column.Index] = true;
      scan.SetColumns(projected);
    }
  }

  /// <summary>A projection of column references can be skipped when only the row count matters.</summary>
  public Operator ColumnSource => expressions.All(e => e is VColumn) ? input : null;

  // During planning, put the limit below computed select items so skipped
  // rows cannot invoke callbacks or fail conversions. Stop at any operator
  // that may change the order or number of rows, including DISTINCT.
  static ProjectOp LastProjectionToLimit(Operator root, bool skipValues = false)
  {
    ProjectOp last = null;
    for (var node = root; node is ProjectOp project; node = project.input)
      if (skipValues && project.input is ValuesOp ||
          Array.Exists(project.expressions, static e => e is not (VColumn or VConstant)))
        last = project;
    return last;
  }

  public static Operator WithLimit(Operator root, VExpr limit, VExpr offset)
  {
    var last = LastProjectionToLimit(root, skipValues: offset != null);
    if (last == null)
      return new LimitOp(root, limit, offset);
    last.input = new LimitOp(last.input, limit, offset);
    return root;
  }

  // The scalar reader takes one row itself. A hint alone cannot prevent
  // a filter or join from returning a larger batch to a computed projection.
  public static void LimitScalar(Operator root)
  {
    var last = LastProjectionToLimit(root);
    if (last == null || last.input is ValuesOp { Rows.Length: 1 })
      root.SetLimitHint(1);
    else
      last.input = new LimitOp(last.input, new VConstant(SqlValue.Integer(1), SqlType.Integer), null);
  }

  /// <summary>Maps a projected column to a scan only when skipping a row skips no expressions.</summary>
  public TableScanOp DirectScan(ref int column)
  {
    if (input is not TableScanOp scan || expressions.Any(e => e is not VColumn))
      return null;
    column = ((VColumn)expressions[column]).Index;
    return scan;
  }

  public override IEnumerable<Operator> Children => [input];

  public override void SetLimitHint(long rows) => input.SetLimitHint(rows);

  protected override void OpenCore(ExecContext context) => input.Open(context);

  public override void Close() => input.Close();

  protected override DataChunk NextCore(ExecContext context)
  {
    var chunk = input.Next(context);
    if (chunk == null)
      return null;
    for (var i = 0; i < expressions.Length; ++i)
    {
      var v = expressions[i].Evaluate(chunk, context);
      if (v.IsConstant && chunk.Count > 1)
      {
        // CASE and COALESCE can return an input column in one batch and a
        // constant in the next. Only expand into vectors owned by this operator.
        expandedConstants ??= new Vector[expressions.Length];
        ref var copy = ref expandedConstants[i];
        if (copy == null || copy.Type != v.Type)
          copy = new Vector(v.Type, Math.Max(chunk.Count, DataChunk.DefaultCapacity));
        copy.IsConstant = true;
        copy.HasNulls = false;
        copy.CopyRow(v, 0, 0);
        copy.Flatten(chunk.Count);
        v = copy;
      }
      output.Columns[i] = v;
    }
    output.Count = chunk.Count;
    return output;
  }

  public override string Describe() => $"PROJECT ({expressions.Length} columns)";
}

internal sealed class TrimOp : Operator
{
  readonly Operator input;

  readonly DataChunk output;

  public TrimOp(Operator input, int count)
  {
    this.input = input;
    Types = input.Types[..count];
    output = new DataChunk(new Vector[count], 0);
  }

  public override IEnumerable<Operator> Children => [input];

  public override void SetLimitHint(long rows) => input.SetLimitHint(rows);

  protected override void OpenCore(ExecContext context) => input.Open(context);

  public override void Close() => input.Close();

  protected override DataChunk NextCore(ExecContext context)
  {
    var chunk = input.Next(context);
    if (chunk == null)
      return null;
    Array.Copy(chunk.Columns, output.Columns, output.Columns.Length);
    output.Count = chunk.Count;
    return output;
  }

  public override string Describe() => "TRIM";
}

internal sealed class LimitOp : Operator
{
  readonly Operator input;

  bool inputOpen;

  readonly VExpr limit;

  readonly VExpr offset;

  long remaining;

  long toSkip;

  DataChunk output;
  DataChunk prefix;

  public LimitOp(Operator input, VExpr limit, VExpr offset)
  {
    this.input = input;
    this.limit = limit;
    this.offset = offset;
    Types = input.Types;
  }

  public override IEnumerable<Operator> Children => [input];

  // LIMIT and OFFSET are nonnegative here. Their sum need not fit in Int64.
  internal static long End(long take, long skip) =>
      take >= long.MaxValue - skip ? long.MaxValue : take + skip;

  static long Evaluate(VExpr e, ExecContext context, long fallback)
  {
    if (e == null)
      return fallback;
    var v = e.EvaluateRow(DataChunk.OneRow, 0, context);
    if (v.IsNull)
      throw ZoneTreeSqlException.Error("datatype mismatch");
    return v.Int64;
  }

  internal static (long Take, long Skip) Bounds(VExpr limit, VExpr offset, ExecContext context)
  {
    var take = Evaluate(limit, context, long.MaxValue);
    // LIMIT 0 ends the query before even the OFFSET expression runs.
    if (take == 0)
      return (0, 0);
    return (take < 0 ? long.MaxValue : take, Math.Max(0, Evaluate(offset, context, 0)));
  }

  protected override void OpenCore(ExecContext context)
  {
    Close();
    (remaining, toSkip) = Bounds(limit, offset, context);
    if (remaining == 0)
      return;
    if (remaining != long.MaxValue)
      input.SetLimitHint(End(remaining, toSkip));
    inputOpen = true;
    input.Open(context);
    if (toSkip > 0 && input is ValuesOp values)
    {
      values.Skip(toSkip);
      toSkip = 0;
    }
  }

  public override void Close()
  {
    if (!inputOpen)
      return;
    inputOpen = false;
    input.Close();
  }

  protected override DataChunk NextCore(ExecContext context)
  {
    while (remaining > 0)
    {
      var chunk = input.Next(context);
      if (chunk == null)
        return null;
      var n = chunk.Count;
      var start = 0;
      if (toSkip > 0)
      {
        if (toSkip >= n)
        {
          toSkip -= n;
          continue;
        }
        start = (int)toSkip;
        toSkip = 0;
      }
      var take = (int)Math.Min(remaining, n - start);
      remaining -= take;
      if (start == 0)
      {
        if (take == n)
          return chunk;
        // A prefix can borrow all vectors, even from a wide input below a projection.
        prefix ??= new DataChunk(chunk.Columns, take);
        prefix.Columns = chunk.Columns;
        prefix.Count = take;
        prefix.RowKeys = chunk.RowKeys;
        prefix.RowValues = chunk.RowValues;
        return prefix;
      }
      output ??= new DataChunk(new Vector[Types.Length], 0);
      Span<int> selection = take <= 2048 ? stackalloc int[take] : new int[take];
      for (var i = 0; i < take; ++i)
        selection[i] = start + i;
      output.Gather(chunk, selection);
      FilterOp.GatherRowRefs(chunk, output, selection);
      return output;
    }
    return null;
  }

  public override string Describe() => "LIMIT";
}

/// <summary>Sorts its whole input; with a limit, keeps only the best rows in a heap.</summary>
internal sealed partial class SortOp : Operator
{
  readonly Operator input;

  readonly VExpr[] keys;

  readonly bool[] descending;

  readonly bool[] nullsFirst;

  readonly Collation[] collations;

  readonly VExpr limit;

  readonly VExpr offset;

  readonly TableScanOp topScan;

  readonly int topSlot;

  ColumnStore store;

  int[] order;

  int position;

  int end;

  DataChunk output;

  public SortOp(Operator input, VExpr[] keys, bool[] descending, bool[] nullsFirst, Collation[] collations, VExpr limit = null, VExpr offset = null)
  {
    this.input = input;
    this.keys = keys;
    this.descending = descending;
    this.nullsFirst = nullsFirst;
    this.collations = collations;
    this.limit = limit;
    this.offset = offset;
    Types = input.Types;
    // A direct column sort can reject rows on the first key before decoding
    // the rest of the row. Each parallel run owns its own scan and heap.
    if (limit != null && keys.Length > 0 && keys[0].Type.Physical() == PhysicalType.Int64 &&
        keys.All(k => k is VColumn))
    {
      var column = ((VColumn)keys[0]).Index;
      var scan = input is ProjectOp project ? project.DirectScan(ref column) : input as TableScanOp;
      if (scan != null && column < scan.Table.Columns.Length && scan.Table.LayoutPositionOfOrdinal[column] >= 0)
      {
        topScan = scan;
        topSlot = scan.Table.LayoutPositionOfOrdinal[column];
      }
    }
  }

  public override IEnumerable<Operator> Children => [input];

  public Operator Input => input;

  /// <summary>The input's columns, then the sort keys: the layout of a sorted run.</summary>
  ColumnStore NewStore(long keep) =>
      new([.. Types, .. keys.Select(k => k.Type)], (int)Math.Clamp(keep, 1, 1024));

  /// <summary>The rows LIMIT returns and OFFSET skips; take is long.MaxValue without a limit.</summary>
  public (long Take, long Skip) Bounds(ExecContext context) => LimitOp.Bounds(limit, offset, context);

  (long Take, long Skip)? suppliedBounds;

  // The parallel wrapper evaluates LIMIT before planning scan ranges.
  // Reuse it if this execution falls back to the serial pipeline.
  public void OpenWithBounds(ExecContext context, (long Take, long Skip) bounds)
  {
    suppliedBounds = bounds;
    try { Open(context); }
    finally { suppliedBounds = null; }
  }

  /// <summary>
  /// One partition's rows in sort order: the first count slots of order in store, after the
  /// runs in Spill when the sort spilled to disk.
  /// </summary>
  internal readonly record struct Run(ColumnStore Store, int[] Order, int Count, SortSpill Spill, long Reserved);

  /// <summary>Sorts the input, opened for one range, keeping its first keep rows.</summary>
  public Run SortRun(ExecContext context, long keep)
  {
    var start = Stopwatch.GetTimestamp();
    try
    {
      input.Open(context);
      try
      {
        store = NewStore(keep);
        Fill(context, keep);
      }
      finally
      {
        input.Close();
      }
      // The run, its spill and what it reserved belong to the caller now.
      var run = new Run(store, order, (int)Math.Min(keep, order.Length), runs, charged);
      runs = null;
      chargedMemory = null;
      charged = 0;
      Measured(context, start, run.Count);
      return run;
    }
    finally
    {
      ResetSpill();
      store = null;
      order = null;
    }
  }

  protected override void OpenCore(ExecContext context)
  {
    Close();
    var (take, skip) = suppliedBounds ?? Bounds(context);
    if (take == 0)
    {
      position = end = 0;
      order = [];
      return;
    }
    var keep = LimitOp.End(take, skip);
    try
    {
      input.Open(context);
      try
      {
        store ??= NewStore(keep);
        Fill(context, keep);
      }
      finally
      {
        input.Close();
      }
      if (runs != null)
      {
        MergeRuns(context, context.Memory, skip, take);
        return;
      }
      position = (int)Math.Min(skip, order.Length);
      end = (int)Math.Min(order.Length, keep);
    }
    catch
    {
      Close();
      throw;
    }
  }

  /// <summary>Reads the input into the store and orders it, keeping the first heapSize rows.</summary>
  void Fill(ExecContext context, long heapSize)
  {
    var width = Types.Length;
    var keyVectors = new Vector[keys.Length];
    var comparer = new RowComparer(store.Columns[width..], descending, nullsFirst, collations);
    if (heapSize <= 100_000)
    {
      TopN(context, (int)heapSize, keyVectors, comparer);
      return;
    }
    if (context.Memory is { } memory)
    {
      FillBudgeted(context, memory, keyVectors, comparer);
      return;
    }
    DataChunk chunk;
    while ((chunk = input.Next(context)) != null)
    {
      if (chunk.Count == 0)
        continue;
      for (var k = 0; k < keys.Length; ++k)
        keyVectors[k] = keys[k].Evaluate(chunk, context);
      store.Append(chunk, keyVectors);
    }
    order = comparer.StableOrder(store.Count);
  }

  void TopN(ExecContext context, int n, Vector[] keyVectors, RowComparer comparer)
  {
    chargedMemory = context.Memory;
    var width = chargedMemory == null ? 0 : MemoryEstimate.RowBytes(store.Types) + 12;
    var trackBytes = chargedMemory != null && MemoryEstimate.HasBytes(store.Types);
    long payload = 0;
    // A max-heap over store slots by sort order: the worst kept row is at the top.
    // Sequence numbers keep the sort stable among rows admitted to the heap.
    var heap = new List<int>(n);
    var sequence = new List<long>(Math.Min(n, 1024));
    long seq = 0;
    int Cmp(int a, int b)
    {
      var c = comparer.Compare(a, b);
      return c != 0 ? c : sequence[a].CompareTo(sequence[b]);
    }
    Comparison<int> compare = Cmp;
    DataChunk chunk;
    while ((chunk = input.Next(context)) != null)
    {
      if (chunk.Count == 0)
        continue;
      for (var k = 0; k < keys.Length; ++k)
        keyVectors[k] = keys[k].Evaluate(chunk, context);
      for (var r = 0; r < chunk.Count; ++r)
      {
        if (heap.Count < n)
        {
          var slot = store.Count;
          store.AppendRow(chunk, r, keyVectors);
          if (trackBytes)
            payload += SlotBytes(slot);
          sequence.Add(seq++);
          heap.Add(slot);
          SiftUp(heap, heap.Count - 1, compare);
          continue;
        }
        // A tie loses: the incoming row is later than every row already kept.
        var top = heap[0];
        if (comparer.Compare(keyVectors, r, top) < 0)
        {
          if (trackBytes)
            payload -= SlotBytes(top);
          store.SetRow(top, chunk, r, keyVectors);
          if (trackBytes)
            payload += SlotBytes(top);
          sequence[top] = seq++;
          SiftDown(heap, 0, compare);
        }
      }
      if (topScan != null && heap.Count == n)
      {
        var firstKey = store.Columns[Types.Length];
        if (!firstKey.IsNull(heap[0]))
          topScan.SetTopBound(topSlot, firstKey.I64[heap[0]], descending[0]);
      }
      if (chargedMemory != null)
        ChargeTopN(store.Count * width + payload);
    }
    order = heap.ToArray();
    Array.Sort(order, compare);
  }

  static void SiftUp(List<int> heap, int i, Comparison<int> cmp)
  {
    while (i > 0)
    {
      var parent = (i - 1) / 2;
      if (cmp(heap[i], heap[parent]) <= 0)
        break;
      (heap[i], heap[parent]) = (heap[parent], heap[i]);
      i = parent;
    }
  }

  static void SiftDown(List<int> heap, int i, Comparison<int> cmp)
  {
    var n = heap.Count;
    while (true)
    {
      var l = 2 * i + 1;
      var r = l + 1;
      var largest = i;
      if (l < n && cmp(heap[l], heap[largest]) > 0)
        largest = l;
      if (r < n && cmp(heap[r], heap[largest]) > 0)
        largest = r;
      if (largest == i)
        return;
      (heap[i], heap[largest]) = (heap[largest], heap[i]);
      i = largest;
    }
  }

  protected override DataChunk NextCore(ExecContext context)
  {
    if (spilled != null)
      return spilled.Next(context);
    var stop = Math.Min(end, order.Length);
    if (position >= stop)
      return null;
    var n = Math.Min(DataChunk.DefaultCapacity, stop - position);
    output ??= NewChunk(Types);
    store.Gather(order.AsSpan(position, n), output, Types.Length);
    position += n;
    return output;
  }

  public override void Close()
  {
    ResetSpill();
    order = null;
    store?.Clear(clearReferences: true);
  }

  public override string Describe() => limit == null ? "SORT" : "TOP-N SORT";
}

/// <summary>Assigns group ids to rows by their key values.</summary>
internal sealed partial class GroupTable
{
  readonly SqlType[] keyTypes;

  readonly Collation[] collations;

  readonly bool singleInt64;

  // Integer keys already live in Keys. Index them by group id + 1 so an empty
  // slot is zero and the index never needs its own copy of the keys.
  int[] slots = [];

  int slotShift;

  int nullGroup = -1;

  readonly Dictionary<ByteKey, int> byteGroups = new(ByteKeyComparer.Instance);

  readonly KeyBuilder builder = new();

  byte[] collateScratch;

  public readonly ColumnStore Keys;

  public int Count;

  public GroupTable(SqlType[] keyTypes, Collation[] collations, int capacity = 1024)
  {
    this.keyTypes = keyTypes;
    this.collations = collations;
    singleInt64 = keyTypes.Length == 1 && keyTypes[0].Physical() == PhysicalType.Int64;
    Keys = new ColumnStore(keyTypes, capacity);
  }

  // Only integer keys (or no key) hold no references to input rows or encoded keys.
  public long ResetForReuse()
  {
    if (keyTypes.Length != 0 && !singleInt64)
      return -1;
    Clear();
    return singleInt64 ? 9L * Keys.Columns[0].Capacity + sizeof(int) * (long)slots.Length : 0;
  }

  public void Clear(bool clearReferences = false)
  {
    Array.Clear(slots);
    byteGroups.Clear();
    nullGroup = -1;
    Count = 0;
    Keys.Clear(clearReferences);
  }

  // New groups are numbered in input order. Reuse the consumed id
  // slots as the selection, including when later groups spilled.
  public static int SelectNewGroups(Span<int> ids, int next)
  {
    var count = 0;
    for (var i = 0; i < ids.Length; ++i)
    {
      if (ids[i] == next)
      {
        ids[count++] = i;
        ++next;
      }
    }
    return count;
  }

  const ulong HashMultiplier = 0x9E3779B97F4A7C15UL;

  int FindSlot(long key)
  {
    var mask = slots.Length - 1;
    // Take the high bits of the product. Dense keys spread across the table,
    // independently of the middle bits used to partition the parallel merge.
    var slot = (int)(((ulong)key * HashMultiplier) >> slotShift);
    var keys = Keys.Columns[0].I64;
    while (slots[slot] != 0 && keys[slots[slot] - 1] != key)
      slot = (slot + 1) & mask;
    return slot;
  }

  void GrowIndex()
  {
    slots = new int[Math.Max(16, checked(slots.Length * 2))];
    slotShift = 64 - System.Numerics.BitOperations.Log2((uint)slots.Length);
    var keys = Keys.Columns[0].I64;
    for (var g = 0; g < Count; ++g)
      if (g != nullGroup)
        slots[FindSlot(keys[g])] = g + 1;
  }

  /// <summary>Consecutive equal, non-null primary key values form one group, even across chunks.</summary>
  public void AssignOrdered(Vector column, int count, int[] groups)
  {
    var keys = Keys.Columns[0];
    var g = Count - 1;
    var last = g >= 0 ? keys.I64[g] : 0;
    for (var i = 0; i < count; ++i)
    {
      var key = column.I64[i];
      if (g < 0 || key != last)
      {
        ++g;
        keys.EnsureCapacity(g + 1);
        keys.I64[g] = last = key;
      }
      groups[i] = g;
    }
    Keys.Count = Count = g + 1;
  }

  /// <summary>Fills groups[i] with the group id of each row.</summary>
  public void Assign(Vector[] keyVectors, int count, int[] groups) => Assign(keyVectors, 0, count, groups);

  /// <summary>Assigns group ids for input rows in [start, end).</summary>
  public void Assign(Vector[] keyVectors, int start, int end, int[] groups)
  {
    if (keyVectors.Length == 0)
    {
      if (Count == 0)
      {
        Count = 1;
        Keys.Count = 1;
      }
      Array.Clear(groups, start, end - start);
      return;
    }
    if (singleInt64)
    {
      var keys = Keys.Columns[0];
      var v = keyVectors[0];
      if (slots.Length == 0)
        GrowIndex();
      var flat = !v.HasNulls && !v.IsConstant;
      for (var i = start; i < end; ++i)
      {
        if (v.IsNull(i))
        {
          if (nullGroup < 0)
          {
            nullGroup = Count++;
            keys.EnsureCapacity(Count);
            keys.SetNull(nullGroup);
          }
          groups[i] = nullGroup;
          continue;
        }
        var key = v.I64[v.IsConstant ? 0 : i];
        var slot = FindSlot(key);
        var g = slots[slot] - 1;
        if (g < 0)
        {
          // Keep the table at most three quarters full. Grow only on a miss.
          if (Count >= slots.Length - slots.Length / 4)
          {
            GrowIndex();
            slot = FindSlot(key);
          }
          g = Count++;
          keys.EnsureCapacity(Count);
          keys.I64[g] = key;
          slots[slot] = g + 1;
        }
        groups[i] = g;
        // Consecutive equal keys share the lookup even when the input as a
        // whole is unordered. The index still handles later runs.
        if (flat)
          while (i + 1 < end && v.I64[i + 1] == key)
            groups[++i] = g;
      }
      Keys.Count = Count;
      return;
    }
    var lookup = byteGroups.GetAlternateLookup<ReadOnlySpan<byte>>();
    for (var i = start; i < end; ++i)
    {
      EncodeKey(keyVectors, i);
      if (!lookup.TryGetValue(builder.Span, out var g))
      {
        g = Count++;
        lookup[builder.Span] = g;
        Keys.AppendRow(keyVectors, i);
      }
      groups[i] = g;
    }
  }

  /// <summary>Encodes row i's key the way groups are told apart: collated text, typed values.</summary>
  void EncodeKey(Vector[] keyVectors, int i)
  {
    builder.Clear();
    for (var k = 0; k < keyVectors.Length; ++k)
    {
      var value = keyVectors[k].Get(i);
      if (keyTypes[k] == SqlType.Text && collations[k] != Collation.Binary && !value.IsNull)
        builder.WriteText(Comparison.Collate(value.Span, collations[k], ref collateScratch));
      else if (value.IsNull)
        builder.WriteNull();
      else
        builder.Write(in value, keyTypes[k] == SqlType.Null ? value.Type : keyTypes[k], false);
    }
  }

  /// <summary>
  /// Splits the group ids among a power-of-two count of buckets by key hash. Groups
  /// that are equal in two tables fall in the same bucket.
  /// </summary>
  public int[][] Buckets(int buckets)
  {
    var counts = new int[buckets];
    var bucketOf = new int[Count];
    var mask = (uint)buckets - 1;
    var keys = Keys.Columns;
    for (var g = 0; g < Count; ++g)
    {
      ulong h;
      if (keys.Length == 0)
        h = 0;
      else if (singleInt64)
        h = keys[0].IsNull(g) ? 0x51ED27UL : (ulong)keys[0].I64[g];
      else
      {
        EncodeKey(keys, g);
        var c = new HashCode();
        c.AddBytes(builder.Span);
        h = (ulong)(uint)c.ToHashCode();
      }
      h *= HashMultiplier;
      var b = (int)((uint)(h >> 32) & mask);
      bucketOf[g] = b;
      ++counts[b];
    }
    // Allocate each bucket once. Filling backwards keeps the input order.
    var members = new int[buckets][];
    for (var b = 0; b < buckets; ++b)
      members[b] = counts[b] == 0 ? [] : new int[counts[b]];
    for (var g = Count - 1; g >= 0; --g)
    {
      var b = bucketOf[g];
      members[b][--counts[b]] = g;
    }
    return members;
  }
}

/// <summary>Evaluates aggregate arguments on rows selected by FILTER, preserving their input positions.</summary>
internal abstract class AggregateInputs
{
  /// <summary>Value arguments followed by any local aggregate ordering keys.</summary>
  public VExpr[] Arguments;
  public VExpr Filter;

  int[] selection;
  DataChunk subset;
  Vector[] scattered;

  public Vector Evaluate(DataChunk input, ExecContext context, Span<Vector> args)
  {
    var mask = Filter?.Evaluate(input, context);
    if (mask != null && Array.Exists(Arguments, static e => e is not (VColumn or VConstant)) &&
        EvaluateSelected(input, context, args, mask))
      return mask;
    for (var i = 0; i < args.Length; ++i)
      args[i] = Arguments[i].Evaluate(input, context);
    return mask;
  }

  // FILTER must guard computed arguments and sort keys that can throw on
  // excluded rows. Spilling needs the values in their original row slots.
  bool EvaluateSelected(DataChunk input, ExecContext context, Span<Vector> args, Vector mask)
  {
    var count = 0;
    if (mask.IsConstant)
    {
      if (!mask.IsNull(0) && mask.I64[0] != 0)
        return false;
    }
    else
    {
      if (selection == null || selection.Length < input.Count)
        selection = new int[input.Count];
      count = Kernels.SelectTrue(mask.I64.AsSpan(0, input.Count), VectorKernels.Nulls(mask, input.Count), selection);
      if (count == input.Count)
        return false;
      if (count > 0)
      {
        subset ??= new DataChunk(new Vector[input.ColumnCount], 0);
        subset.Gather(input, selection.AsSpan(0, count));
      }
    }
    scattered ??= new Vector[args.Length];
    for (var i = 0; i < args.Length; ++i)
    {
      var expression = Arguments[i];
      if (expression is VColumn or VConstant)
      {
        args[i] = expression.Evaluate(input, context);
        continue;
      }
      var output = scattered[i] ??= new Vector(expression.Type, input.Count);
      args[i] = output;
      output.EnsureCapacity(input.Count);
      output.HasNulls = true;
      Array.Fill(output.Nulls, (byte)1, 0, input.Count);
      if (count == 0) continue;
      var values = expression.Evaluate(subset, context);
      for (var r = 0; r < count; ++r)
        output.CopyRow(values, r, selection[r]);
    }
    return true;
  }
}

internal sealed partial class HashAggregateOp : Operator
{
  readonly Operator input;

  readonly VExpr[] groupBy;

  readonly AggregateSpec[] aggregates;

  readonly bool ungrouped;

  GroupTable groups;

  AggregateState[] states;

  bool active;

  int position;

  DataChunk output;

  readonly SqlType[] groupTypes;

  readonly Collation[] groupCollations;

  /// <summary>The groups and aggregate states over part of the input.</summary>
  internal sealed class Partial
  {
    public GroupTable Groups;
    public AggregateState[] States;
    public long Reserved;
    /// <summary>The rows of groups that did not fit the budget, by partition; null when none spilled.</summary>
    public SpillPartitions Spill;
  }

  public Operator Input => input;

  public int GroupByCount => groupBy.Length;

  public bool Ungrouped => ungrouped;

  readonly bool orderedKey;

  public bool Ordered { get; private set; }

  // A budgeted run may spill, which needs the hash table even for ordered keys.
  public void SelectGrouping(ExecContext context) => Ordered = orderedKey && context.Memory == null;

  public GroupTable NewGroupTable() => new(groupTypes, groupCollations);

  // A parallel hash aggregate needs a table per partition and per merge bucket.
  // Most can start small. Ordered groups can have one key per input row.
  public GroupTable NewPartitionGroups() => orderedKey ? NewGroupTable() : new(groupTypes, groupCollations, 16);

  readonly int extremum = -1;
  readonly int[] bareColumns;

  public AggregateState[] NewStates()
  {
    var result = new AggregateState[aggregates.Length];
    for (var i = 0; i < result.Length; ++i)
    {
      var a = aggregates[i];
      if (i == extremum)
        continue;
      var state = a.Function.CreateState(a.Collation);
      if (a.Order != null)
        state = new OrderedAggregateState(state, a.Arguments.Select(x => x.Type).ToArray(), a.Order);
      // DISTINCT keeps the first occurrence of each argument tuple before sorting.
      result[i] = a.Distinct ? new DistinctState(state, a.Arguments.Take(a.ArgumentCollations.Length).Select(x => x.Type).ToArray(), a.ArgumentCollations, a.Function.TaggedArgument) : state;
    }
    if (extremum >= 0)
    {
      var a = aggregates[extremum];
      var payload = new AnyValueState[bareColumns.Length];
      for (var j = 0; j < payload.Length; ++j)
        payload[j] = (AnyValueState)result[bareColumns[j]];
      // Duplicate keys cannot change the extremum. Keep the first winning row.
      AggregateState state = new ExtremumRowState(a.Function.Name.Equals("max", StringComparison.OrdinalIgnoreCase),
          a.Collation, a.Function.ReturnType, payload);
      result[extremum] = a.Order == null ? state : new OrderedAggregateState(state, a.Arguments.Select(x => x.Type).ToArray(), a.Order);
    }
    return result;
  }

  /// <summary>Aggregates one range into its own partial, optionally cleared after the last execution.</summary>
  public Partial AggregatePartial(ExecContext context, Partial partial)
  {
    var start = Stopwatch.GetTimestamp();
    input.Open(context);
    try
    {
      try
      {
        partial ??= new Partial { Groups = NewPartitionGroups(), States = NewStates() };
        groups = partial.Groups;
        states = partial.States;
        Consume(context);
      }
      finally
      {
        input.Close();
      }
      // The partial, its spill and what it reserved belong to the caller now.
      partial.Spill = spill;
      partial.Reserved = charged;
      spill = null;
      chargedMemory = null;
      charged = 0;
      Measured(context, start, groups.Count);
      return partial;
    }
    finally
    {
      ResetSpill();
      groups = null;
      states = null;
    }
  }

  internal sealed class AggregateSpec : AggregateInputs
  {
    public AggregateFunction Function;
    public AggregateOrder Order;
    public bool Distinct;
    public Collation Collation;
    /// <summary>The arguments' collations: DISTINCT tells text apart by them.</summary>
    public Collation[] ArgumentCollations;
  }

  public HashAggregateOp(Operator input, VExpr[] groupBy, AggregateSpec[] aggregates, SqlType[] types, Collation[] groupCollations)
  {
    this.input = input;
    this.groupBy = groupBy;
    this.aggregates = aggregates;
    if (aggregates.Length > 1 && Array.Exists(aggregates, static a => a.Function.IsBareColumn))
    {
      var index = Array.FindIndex(aggregates, static a => a.Function.IsExtremum);
      if (index >= 0 && Array.FindLastIndex(aggregates, static a => a.Function.IsExtremum) == index)
      {
        extremum = index;
        var columns = new List<int>();
        for (var i = 0; i < aggregates.Length; ++i)
          if (aggregates[i].Function.IsBareColumn)
            columns.Add(i);
        bareColumns = columns.ToArray();
        // Keep the original any_value as a fallback for fully filtered groups.
        var spec = aggregates[index];
        var args = new VExpr[spec.Arguments.Length + bareColumns.Length];
        args[0] = spec.Arguments[0];
        for (var j = 0; j < bareColumns.Length; ++j)
          args[j + 1] = aggregates[bareColumns[j]].Arguments[0];
        spec.Arguments.AsSpan(1).CopyTo(args.AsSpan(bareColumns.Length + 1));
        spec.Arguments = args;
      }
    }
    ungrouped = groupBy.Length == 0;
    Types = types;
    groupTypes = groupBy.Select(g => g.Type).ToArray();
    this.groupCollations = groupCollations;
    Ordered = orderedKey = groupBy is [VColumn column] && column.Type.Physical() == PhysicalType.Int64 &&
        input is TableScanOp { Forward: true } scan && scan.Table.Key[0].Ordinal == column.Index;
    groups = new GroupTable(groupTypes, groupCollations);
  }

  public override IEnumerable<Operator> Children => [input];

  protected override void OpenCore(ExecContext context)
  {
    Close();
    input.Open(context);
    active = true;
    try
    {
      try
      {
        groups ??= NewGroupTable();
        if (context.Memory != null || states == null)
          states = NewStates();
        Consume(context);
        position = 0;
      }
      finally
      {
        input.Close();
      }
    }
    catch
    {
      Close();
      throw;
    }
  }

  /// <summary>Copies of constant arguments expanded to a chunk's rows, by aggregate and argument.</summary>
  Vector[][] expanded;

  // Each worker owns a pipeline. Its temporary row-to-group mapping never escapes Consume.
  int[] groupIds;

  void Consume(ExecContext context)
  {
    SelectGrouping(context);
    if (context.Memory is { } memory)
    {
      ConsumeBudgeted(context, memory);
      return;
    }
    groupIds ??= new int[DataChunk.DefaultCapacity];
    var keyVectors = new Vector[groupBy.Length];
    var argumentVectors = aggregates.Select(a => new Vector[a.Arguments.Length]).ToArray();
    int[] filteredGroups = null;
    Vector[][] filteredArguments = null;
    if (ungrouped)
    {
      groups.Assign(keyVectors, 0, groupIds);
      foreach (var s in states)
        s.EnsureGroups(1);
    }
    DataChunk chunk;
    while ((chunk = input.Next(context)) != null)
    {
      var n = chunk.Count;
      if (n == 0)
        continue;
      if (groupIds.Length < n)
        groupIds = new int[n];
      for (var k = 0; k < groupBy.Length; ++k)
        keyVectors[k] = groupBy[k].Evaluate(chunk, context);
      if (Ordered)
        groups.AssignOrdered(keyVectors[0], n, groupIds);
      else
        groups.Assign(keyVectors, n, groupIds);
      for (var a = 0; a < aggregates.Length; ++a)
      {
        var spec = aggregates[a];
        var args = argumentVectors[a];
        var mask = spec.Evaluate(chunk, context, args);
        states[a].EnsureGroups(groups.Count);
        if (mask == null)
        {
          // A constant argument is the expression's own vector: expand a copy.
          for (var i = 0; i < args.Length; ++i)
          {
            var v = args[i];
            if (!v.IsConstant)
              continue;
            expanded ??= aggregates.Select(x => new Vector[x.Arguments.Length]).ToArray();
            var e = expanded[a][i] ??= new Vector(v.Type, DataChunk.DefaultCapacity);
            e.EnsureCapacity(n);
            for (var r = 0; r < n; ++r)
              e.CopyRow(v, 0, r);
            args[i] = e;
          }
          if (ungrouped)
            states[a].UpdateUngrouped(groupIds, args, n);
          else
            states[a].Update(groupIds, args, n);
          continue;
        }
        filteredGroups ??= new int[DataChunk.DefaultCapacity];
        if (filteredGroups.Length < n)
          filteredGroups = new int[n];
        filteredArguments ??= aggregates.Select(x => x.Arguments.Select(y => new Vector(y.Type, DataChunk.DefaultCapacity)).ToArray()).ToArray();
        var selection = new List<int>();
        for (var i = 0; i < n; ++i)
        {
          if (!mask.IsNull(i) && mask.I64[mask.IsConstant ? 0 : i] != 0)
            selection.Add(i);
        }
        var sel = selection.ToArray();
        for (var i = 0; i < sel.Length; ++i)
          filteredGroups[i] = groupIds[sel[i]];
        var filtered = filteredArguments[a];
        for (var i = 0; i < args.Length; ++i)
          filtered[i].Gather(args[i], sel);
        states[a].Update(filteredGroups, filtered, sel.Length);
      }
    }
    foreach (var state in states)
      state.Finish(context);
  }

  protected override DataChunk NextCore(ExecContext context)
  {
    if (position >= groups.Count)
      return spill != null || spilledOutput != null ? NextSpilled(context) : null;
    output ??= NewChunk(Types);
    ResetNulls(output);
    var n = Math.Min(DataChunk.DefaultCapacity, groups.Count - position);
    for (var r = 0; r < n; ++r)
    {
      var g = position + r;
      if (!ungrouped)
        groups.Keys.CopyRowTo(g, output, r);
      for (var a = 0; a < states.Length; ++a)
      {
        var v = states[a].Result(g);
        output.Columns[groupBy.Length + a].Set(r, in v);
      }
    }
    output.Count = n;
    position += n;
    return output;
  }

  public override void Close()
  {
    if (!active)
      return;
    active = false;
    if (states != null && (chargedMemory != null || !Array.TrueForAll(states, static s => s.ResetForReuse() >= 0)))
      states = null;
    groups?.Clear(clearReferences: true);
    ResetSpill();
  }

  public override string Describe() => ungrouped ? "AGGREGATE" :
      Ordered ? "ORDERED AGGREGATE (1 key)" : $"HASH AGGREGATE ({groupBy.Length} keys)";
}

/// <summary>Removes duplicate rows, streaming the first occurrence of each.</summary>
internal sealed partial class DistinctOp : Operator
{
  readonly Operator input;

  bool inputOpen;

  readonly Collation[] collations;

  GroupTable seen;

  DataChunk output;

  int[] groups = new int[DataChunk.DefaultCapacity];

  public DistinctOp(Operator input, Collation[] collations)
  {
    this.input = input;
    this.collations = collations;
    Types = input.Types;
  }

  public override IEnumerable<Operator> Children => [input];

  protected override void OpenCore(ExecContext context)
  {
    Close();
    inputOpen = true;
    input.Open(context);
    seen ??= new GroupTable(Types, collations);
  }

  protected override DataChunk NextCore(ExecContext context)
  {
    if (context.Memory is { } memory)
      return NextBudgeted(context, memory);
    while (true)
    {
      var chunk = input.Next(context);
      if (chunk == null)
        return null;
      var n = chunk.Count;
      if (n == 0)
        continue;
      if (groups.Length < n)
        groups = new int[n];
      var before = seen.Count;
      seen.Assign(chunk.Columns, n, groups);
      if (seen.Count == before)
        continue;
      return FirstOccurrences(chunk, groups, before);
    }
  }

  DataChunk FirstOccurrences(DataChunk chunk, int[] ids, int next)
  {
    var count = GroupTable.SelectNewGroups(ids.AsSpan(0, chunk.Count), next);
    output ??= NewChunk(Types);
    output.Gather(chunk, ids.AsSpan(0, count));
    return output;
  }

  public override void Close()
  {
    try
    {
      if (inputOpen)
      {
        inputOpen = false;
        input.Close();
      }
    }
    finally
    {
      ResetSpill();
      if (seen?.Count > 0)
        seen.Clear(clearReferences: true);
    }
  }

  public override string Describe() => "DISTINCT";
}

/// <summary>
/// A hash join on equality keys, with an optional residual condition over the joined row.
/// The right side is built into a hash table; the left side streams.
/// </summary>
internal sealed partial class HashJoinOp : Operator
{
  readonly Operator left;

  readonly Operator right;

  readonly VExpr[] leftKeys;

  readonly VExpr[] rightKeys;

  readonly VExpr residual;

  readonly Parsing.JoinKind kind;

  readonly int leftWidth;

  // The build key expressions use the projected positions. Restore the original
  // positions before evaluating the residual or passing matches to the parent.
  readonly int[] buildColumns;

  public sealed class BuildProjection(SqlType[] types, int[] columns)
  {
    public readonly SqlType[] OriginalTypes = types;
    public readonly int[] Columns = columns;

    readonly SqlType[] projected = columns.Select(i => types[i]).ToArray();
    readonly VColumn[] expressions = columns.Select(i => new VColumn(i) { Type = types[i] }).ToArray();

    public Operator Apply(Operator input) => new ProjectOp(input, expressions, projected);
  }

  ColumnStore build;

  Dictionary<long, int> longHeads = [];

  Dictionary<ByteKey, int> byteHeads = new(ByteKeyComparer.Instance);

  int[] next = [];

  /// <summary>The right side's rows and their key chains, read-only once built.</summary>
  internal sealed class Table
  {
    public ColumnStore Rows;
    public Dictionary<long, int> LongHeads;
    public Dictionary<ByteKey, int> ByteHeads;
    public int[] Next;
    /// <summary>What a shared table reserved from a memory limit, returned when it is unshared.</summary>
    public QueryMemory Memory;
    public long Charged;

    // The vectors, hash entries and row links remain allocated after a reset.
    // Clearing the keys and byte slices releases all references to stored rows.
    public long BufferBytes =>
        Rows.Columns.Sum(c => (long)c.Capacity * MemoryEstimate.Width(c.Type)) +
        4L * Next.Length + 32L * LongHeads.EnsureCapacity(0) + 40L * ByteHeads.EnsureCapacity(0);

    public void Clear()
    {
      Rows.Clear(clearReferences: true);
      LongHeads.Clear();
      ByteHeads.Clear();
    }
  }

  Table shared;

  // Only the pipeline that builds a shared table may keep its empty buffers.
  Table reusable;

  /// <summary>False while the fields hold a shared table, which this join must not change.</summary>
  bool ownsTable;

  public Operator Left => left;

  public Parsing.JoinKind Kind => kind;

  /// <summary>Probes a table another join built, instead of building one: parallel probes share one.</summary>
  public void Share(Table table) => shared = table;

  public void Unshare()
  {
    shared = null;
    if (ownsTable)
      return;
    build = null;
    longHeads = null;
    byteHeads = null;
    next = [];
    prober = null;
  }

  public void ReturnTable(Table table, ref long remaining)
  {
    if (table.Memory != null)
    {
      table.Memory.Release(table.Charged);
      return;
    }
    var bytes = table.BufferBytes;
    if (bytes > remaining)
      return;
    remaining -= bytes;
    table.Clear();
    reusable = table;
  }

  /// <summary>
  /// The right side reads no outer rows: re-opened in the same execution, while the
  /// transaction writes nothing, the join keeps the table it built.
  /// </summary>
  public bool InvariantBuild { get; init; }

  long builtExecution = -1;

  Transactions.Transaction builtTransaction;

  long builtVersion;

  /// <summary>Builds the right side's table, to share; null when a memory limit has no room for it.</summary>
  public Table BuildTable(ExecContext context)
  {
    var table = reusable;
    reusable = null;
    var memory = context.Memory;
    if (memory != null || table == null)
      table = NewTable(right.Types);
    try
    {
      if (!Build(context, table, false, ref table.Charged))
        return null;
      table.Memory = memory;
      return table;
    }
    finally
    {
      // Only a completed table transfers its reservation to the workers.
      if (memory != null && table.Memory == null)
        memory.Release(table.Charged);
    }
  }

  bool[] rightMatched;

  readonly bool singleInt64;

  readonly KeyBuilder builder = new();

  readonly Collation[] keyCollations;

  byte[] collateScratch;

  DataChunk output;

  readonly Queue<DataChunk> pending = new();

  readonly Stack<DataChunk> free = new();

  bool leftDone;

  bool unmatchedEmitted;

  bool leftOpen;

  public HashJoinOp(Operator left, Operator right, VExpr[] leftKeys, VExpr[] rightKeys, Collation[] keyCollations, VExpr residual, Parsing.JoinKind kind,
      BuildProjection projection = null)
  {
    this.left = left;
    this.right = right;
    this.leftKeys = leftKeys;
    this.rightKeys = rightKeys;
    this.keyCollations = keyCollations;
    this.residual = residual;
    this.kind = kind;
    leftWidth = left.Types.Length;
    buildColumns = projection?.Columns;
    Types = [.. left.Types, .. projection?.OriginalTypes ?? right.Types];
    singleInt64 = leftKeys.Length == 1 && leftKeys[0].Type.Physical() == PhysicalType.Int64 && rightKeys[0].Type.Physical() == PhysicalType.Int64;
  }

  public override IEnumerable<Operator> Children => [left, right];

  bool EncodeKey(Vector[] keys, int row)
  {
    builder.Clear();
    for (var k = 0; k < keys.Length; ++k)
    {
      var v = keys[k].Get(row);
      if (v.IsNull)
        return false;
      if (v.Type == SqlType.Text && keyCollations[k] != Collation.Binary)
        builder.WriteText(Comparison.Collate(v.Span, keyCollations[k], ref collateScratch));
      else
        builder.Write(in v, v.Type, false);
    }
    return true;
  }

  protected override void OpenCore(ExecContext context)
  {
    Close();
    try
    {
      if (context.Memory is { } memory)
        OpenBudgeted(context, memory);
      else
        OpenInMemory(context);
    }
    catch
    {
      cachedBuild = false;
      builtExecution = -1;
      Close();
      throw;
    }
  }

  void OpenInMemory(ExecContext context)
  {
    budgeted = false;
    if (shared != null)
    {
      build = shared.Rows;
      longHeads = shared.LongHeads;
      byteHeads = shared.ByteHeads;
      next = shared.Next;
      ownsTable = false;
    }
    else if (InvariantBuild && ownsTable && build != null && builtExecution == context.ExecutionId &&
        ReferenceEquals(builtTransaction, context.Transaction) && builtVersion == (context.Transaction?.WriteVersion ?? 0))
    {
      // The table built earlier in this execution is still valid.
    }
    else
    {
      if (build == null || !ownsTable || build.Columns.Length != right.Types.Length)
      {
        build = new ColumnStore(right.Types);
        longHeads = [];
        byteHeads = new(ByteKeyComparer.Instance);
        next = [];
        ownsTable = true;
      }
      build.Clear();
      longHeads.Clear();
      byteHeads.Clear();
      var own = new Table { Rows = build, LongHeads = longHeads, ByteHeads = byteHeads, Next = next };
      Build(context, own, false, ref buildReserved);
      next = own.Next;
      builtExecution = context.ExecutionId;
      builtTransaction = context.Transaction;
      builtVersion = context.Transaction?.WriteVersion ?? 0;
    }
    rightMatched = kind is Parsing.JoinKind.Right or Parsing.JoinKind.Full ? new bool[build.Count] : null;
    leftOpen = true;
    left.Open(context);
    leftDone = false;
    unmatchedEmitted = false;
    pending.Clear();
  }

  /// <summary>
  /// Reads the build input once. Store the keys as well for a serial join that
  /// may need to partition. A shared table that doesn't fit falls back to serial.
  /// </summary>
  bool Build(ExecContext context, Table table, bool withKeys, ref long reserved)
  {
    var memory = context.Memory;
    var types = table.Rows.Types;
    var rowBytes = memory == null ? 0 : MemoryEstimate.RowBytes(types) + 44;
    var hasBytes = memory != null && MemoryEstimate.HasBytes(types);
    var keyVectors = new Vector[rightKeys.Length];
    try
    {
      right.Open(context);
      DataChunk chunk;
      while ((chunk = right.Next(context)) != null)
      {
        var n = chunk.Count;
        if (n == 0)
          continue;
        for (var k = 0; k < rightKeys.Length; ++k)
          keyVectors[k] = rightKeys[k].Evaluate(chunk, context);
        var start = table.Rows.Count;
        table.Rows.Append(chunk, withKeys ? keyVectors : null);
        var encoded = Chain(table, keyVectors, start, n);
        if (memory == null)
          continue;
        var bytes = encoded + MemoryEstimate.Rows(chunk.Columns, 0, n, rowBytes, hasBytes);
        // A direct column's byte slices are already held by the input rows.
        // Computed keys can retain new payloads in the extra spill columns.
        if (withKeys && hasBytes)
          for (var k = 0; k < keyVectors.Length; ++k)
            if (rightKeys[k] is not VColumn && keyVectors[k].Type.Physical() == PhysicalType.Bytes)
              bytes += MemoryEstimate.VariableBytes(keyVectors.AsSpan(k, 1), 0, n);
        if (memory.TryReserve(bytes))
        {
          reserved += bytes;
          continue;
        }
        if (withKeys)
        {
          memory.ForceReserve(bytes);
          reserved += bytes;
          grace = new GraceJoin(this, memory);
          grace.PartitionBuild(context, table);
        }
        return false;
      }
      return true;
    }
    finally
    {
      right.Close();
    }
  }

  void Flush(ref DataChunk current)
  {
    if (current != null && current.Count > 0)
    {
      pending.Enqueue(current);
      current = null;
    }
  }

  protected override DataChunk NextCore(ExecContext context)
  {
    if (budgeted)
      return NextBudgeted(context);
    if (output != null)
    {
      free.Push(output);
      output = null;
    }
    while (pending.Count == 0)
    {
      if (leftDone)
      {
        if (rightMatched != null && !unmatchedEmitted)
        {
          unmatchedEmitted = true;
          EmitUnmatchedRight();
          continue;
        }
        return null;
      }
      var chunk = left.Next(context);
      if (chunk == null)
      {
        leftDone = true;
        continue;
      }
      if (chunk.Count > 0)
        Probe(chunk, context);
    }
    output = pending.Dequeue();
    return output;
  }

  // Only the output vectors escape Probe. Every batch can reuse the same
  // row indices, including when a single probe has many batches of matches.
  int[] pairLeft;

  int[] pairRight;

  int[] selection;

  // Scans and index joins keep the original column numbering even when
  // they only populate a few columns.
  static void GatherMatches(Operator source, Vector[] columns, ReadOnlySpan<int> rows, DataChunk output, int offset, int[] positions = null)
  {
    if (positions != null)
    {
      for (var i = 0; i < positions.Length; ++i)
        output.Columns[offset + positions[i]].Gather(columns[i], rows);
      return;
    }
    var needed = source.Needed;
    for (var col = 0; col < source.Types.Length; ++col)
      if (needed == null || needed[col])
        output.Columns[offset + col].Gather(columns[col], rows);
  }

  void Probe(DataChunk chunk, ExecContext context)
  {
    var n = chunk.Count;
    var keys = new Vector[leftKeys.Length];
    for (var k = 0; k < leftKeys.Length; ++k)
      keys[k] = leftKeys[k].Evaluate(chunk, context);
    var lookup = byteHeads.GetAlternateLookup<ReadOnlySpan<byte>>();
    var leftMatched = kind is Parsing.JoinKind.Left or Parsing.JoinKind.Full ? new bool[n] : null;
    DataChunk current = null;
    pairLeft ??= new int[DataChunk.DefaultCapacity];
    pairRight ??= new int[DataChunk.DefaultCapacity];
    var count = 0;
    void EmitPairs()
    {
      if (count == 0)
        return;
      context.CheckCancellation();
      var c = RentJoinOutput(free, count);
      var leftRows = pairLeft.AsSpan(0, count);
      var rightRows = pairRight.AsSpan(0, count);
      GatherMatches(left, chunk.Columns, leftRows, c, 0);
      GatherMatches(right, build.Columns, rightRows, c, leftWidth, buildColumns);
      c.Count = count;
      if (residual != null)
      {
        var mask = residual.Evaluate(c, context);
        selection ??= new int[DataChunk.DefaultCapacity];
        var kept = 0;
        for (var p = 0; p < count; ++p)
        {
          if (!mask.IsNull(p) && mask.I64[mask.IsConstant ? 0 : p] != 0)
          {
            selection[kept++] = p;
            Mark(p);
          }
        }
        if (kept < count)
        {
          var filtered = RentJoinOutput(free, kept);
          var sel = selection.AsSpan(0, kept);
          for (var col = 0; col < Types.Length; ++col)
            filtered.Columns[col].Gather(c.Columns[col], sel);
          filtered.Count = kept;
          free.Push(c);
          c = filtered;
        }
      }
      else if (leftMatched != null || rightMatched != null)
        for (var p = 0; p < count; ++p)
          Mark(p);
      if (c.Count > 0)
        pending.Enqueue(c);
      else
        free.Push(c);
      count = 0;

      void Mark(int p)
      {
        if (leftMatched != null)
          leftMatched[pairLeft[p]] = true;
        if (rightMatched != null)
          rightMatched[pairRight[p]] = true;
      }
    }
    for (var r = 0; r < n; ++r)
    {
      int head;
      if (singleInt64)
      {
        var v = keys[0];
        if (v.IsNull(r) || !longHeads.TryGetValue(v.I64[v.IsConstant ? 0 : r], out head))
          continue;
      }
      else
      {
        if (!EncodeKey(keys, r) || !lookup.TryGetValue(builder.Span, out head))
          continue;
      }
      for (var m = head; m >= 0; m = next[m])
      {
        pairLeft[count] = r;
        pairRight[count] = m;
        if (++count == DataChunk.DefaultCapacity)
          EmitPairs();
      }
    }
    EmitPairs();
    if (leftMatched != null)
    {
      for (var r = 0; r < n; ++r)
      {
        if (leftMatched[r])
          continue;
        current ??= RentJoinOutput(free, Math.Min(n - r, DataChunk.DefaultCapacity));
        var p = current.Count;
        for (var col = 0; col < leftWidth; ++col)
          current.Columns[col].CopyRow(chunk.Columns[col], r, p);
        for (var col = leftWidth; col < Types.Length; ++col)
          current.Columns[col].SetNull(p);
        current.Count = p + 1;
        if (current.Count == DataChunk.DefaultCapacity)
          Flush(ref current);
      }
      Flush(ref current);
    }
  }

  void EmitUnmatchedRight()
  {
    DataChunk current = null;
    for (var r = 0; r < build.Count; ++r)
    {
      if (rightMatched[r])
        continue;
      current ??= RentJoinOutput(free, Math.Min(build.Count - r, DataChunk.DefaultCapacity));
      var p = current.Count;
      for (var col = 0; col < leftWidth; ++col)
        current.Columns[col].SetNull(p);
      build.CopyRowTo(r, current, p, leftWidth);
      current.Count = p + 1;
      if (current.Count == DataChunk.DefaultCapacity)
        Flush(ref current);
    }
    Flush(ref current);
  }

  public override void Close()
  {
    if (leftOpen)
    {
      leftOpen = false;
      left.Close();
    }
    rightMatched = null;
    if (budgeted)
    {
      ResetSpill();
      if (!cachedBuild)
        ReleaseBuild();
    }
  }

  public override string Describe() => $"HASH JOIN {kind.ToString().ToUpperInvariant()} ({leftKeys.Length} keys)";
}

/// <summary>
/// A nested-loop join: the right side is materialized, and every pair is tested.
/// </summary>
internal sealed class NestedLoopJoinOp : Operator
{
  readonly Operator left;

  readonly Operator right;

  readonly VExpr condition;

  readonly Parsing.JoinKind kind;

  readonly int leftWidth;

  ColumnStore build;

  bool[] rightMatched;

  bool[] leftMatched;

  DataChunk probe;

  int leftRow, rightRow, unmatchedRow;

  long limitHint = long.MaxValue;

  long remainingHint;

  DataChunk output;

  bool leftDone;

  /// <summary>What the materialized right side reserved from a memory limit.</summary>
  MemoryHold held;

  bool leftOpen;

  public NestedLoopJoinOp(Operator left, Operator right, VExpr condition, Parsing.JoinKind kind)
  {
    this.left = left;
    this.right = right;
    this.condition = condition;
    this.kind = kind;
    leftWidth = left.Types.Length;
    Types = [.. left.Types, .. right.Types];
  }

  public override IEnumerable<Operator> Children => [left, right];

  protected override void OpenCore(ExecContext context)
  {
    Close();
    try
    {
      right.Open(context);
      try
      {
        build ??= new ColumnStore(right.Types);
        var memory = context.Memory;
        var width = memory == null ? 0 : MemoryEstimate.RowBytes(right.Types);
        var hasBytes = memory != null && MemoryEstimate.HasBytes(right.Types);
        DataChunk chunk;
        while ((chunk = right.Next(context)) != null)
        {
          if (memory != null)
            held.Add(memory, MemoryEstimate.Rows(chunk.Columns, 0, chunk.Count, width, hasBytes));
          build.Append(chunk);
        }
      }
      finally
      {
        right.Close();
      }
      rightMatched = kind is Parsing.JoinKind.Right or Parsing.JoinKind.Full ? new bool[build.Count] : null;
      leftOpen = true;
      left.Open(context);
      leftDone = false;
      // Scalar subqueries set the hint once when their plan is compiled.
      remainingHint = limitHint;
    }
    catch
    {
      Close();
      throw;
    }
  }

  public override void SetLimitHint(long rows) => limitHint = Math.Max(1, rows);

  protected override DataChunk NextCore(ExecContext context)
  {
    var target = (int)Math.Min(remainingHint, DataChunk.DefaultCapacity);
    while (true)
    {
      context.CheckCancellation();
      if (leftDone)
      {
        if (rightMatched == null || unmatchedRow == build.Count)
          return null;
        EmitUnmatched(target, rightMatched, build.Count, false);
        if (output.Count == 0)
          return null;
        break;
      }
      if (probe == null)
      {
        probe = left.Next(context);
        unmatchedRow = 0;
        if (probe == null)
        {
          leftDone = true;
          continue;
        }
        leftRow = rightRow = 0;
        if (kind is Parsing.JoinKind.Left or Parsing.JoinKind.Full)
        {
          if (leftMatched == null || leftMatched.Length < probe.Count)
            leftMatched = new bool[probe.Count];
          else
            Array.Clear(leftMatched, 0, probe.Count);
        }
      }
      if (leftRow < probe.Count && build.Count > 0)
      {
        EvaluatePairs(context, target);
        if (output.Count > 0)
          break;
        continue;
      }
      // Preserve the join's order: all matches of this input chunk, then
      // its unmatched left rows. Unmatched right rows follow the last chunk.
      if (leftMatched != null && unmatchedRow < probe.Count)
      {
        EmitUnmatched(target, leftMatched, probe.Count, true);
        if (output.Count > 0)
          break;
      }
      probe = null;
    }
    remainingHint = remainingHint == output.Count ? long.MaxValue : remainingHint - output.Count;
    return output;
  }

  void PrepareOutput(int target)
  {
    if (output == null)
      output = NewChunk(Types, Math.Max(64, target));
    else if (output.ColumnCount > 0 && output.Columns[0].Capacity < target)
      output = NewChunk(Types, Math.Max(target, Math.Min(DataChunk.DefaultCapacity, output.Columns[0].Capacity * 2)));
    else
    {
      output.ResetDeferred();
      ResetNulls(output);
    }
    output.Count = 0;
  }

  void EvaluatePairs(ExecContext context, int target)
  {
    // Resume exactly where the last batch stopped, even within a single
    // left row. The mask below walks the same positions without index lists.
    var firstLeft = leftRow;
    var firstRight = rightRow;
    var count = (int)Math.Min(target, (long)(probe.Count - leftRow) * build.Count - rightRow);
    PrepareOutput(count);
    for (var p = 0; p < count; ++p)
    {
      for (var col = 0; col < leftWidth; ++col)
        output.Columns[col].CopyRow(probe.Columns[col], leftRow, p);
      build.CopyRowTo(rightRow, output, p, leftWidth);
      if (++rightRow == build.Count)
      {
        rightRow = 0;
        ++leftRow;
      }
    }
    output.Count = count;
    if (condition == null && leftMatched == null && rightMatched == null)
      return;
    var mask = condition?.Evaluate(output, context);
    var kept = 0;
    for (var p = 0; p < count; ++p)
    {
      if (mask == null || !mask.IsNull(p) && mask.I64[mask.IsConstant ? 0 : p] != 0)
      {
        if (leftMatched != null)
          leftMatched[firstLeft] = true;
        if (rightMatched != null)
          rightMatched[firstRight] = true;
        // Only overwrite earlier, already tested positions.
        if (kept != p)
          foreach (var column in output.Columns)
            column.CopyRow(column, p, kept);
        ++kept;
      }
      if (++firstRight == build.Count)
      {
        firstRight = 0;
        ++firstLeft;
      }
    }
    output.Count = kept;
    if (kept != count)
      output.ResetDeferred();
  }

  void EmitUnmatched(int target, bool[] matched, int count, bool fromLeft)
  {
    PrepareOutput(Math.Min(target, count - unmatchedRow));
    while (unmatchedRow < count && output.Count < target)
    {
      var row = unmatchedRow++;
      if (matched[row])
        continue;
      var p = output.Count++;
      if (fromLeft)
      {
        for (var col = 0; col < leftWidth; ++col)
          output.Columns[col].CopyRow(probe.Columns[col], row, p);
        for (var col = leftWidth; col < Types.Length; ++col)
          output.Columns[col].SetNull(p);
      }
      else
      {
        for (var col = 0; col < leftWidth; ++col)
          output.Columns[col].SetNull(p);
        build.CopyRowTo(row, output, p, leftWidth);
      }
    }
  }

  public override void Close()
  {
    try
    {
      if (leftOpen)
      {
        leftOpen = false;
        left.Close();
      }
    }
    finally
    {
      probe = null;
      rightMatched = null;
      build?.Clear(clearReferences: true);
      held.Release();
    }
  }

  public override string Describe() => $"NESTED LOOP JOIN {kind.ToString().ToUpperInvariant()}";
}

/// <summary>UNION [ALL], INTERSECT and EXCEPT.</summary>
internal sealed partial class SetOperationOp : Operator
{
  readonly Operator left;

  readonly Operator right;

  readonly Parsing.CompoundOperator op;

  readonly Collation[] collations;

  GroupTable seen;

  GroupTable rightRows;

  bool leftOpen;
  bool rightOpen;

  DataChunk output;

  int[] groups = [];

  int[] membership = [];

  public SetOperationOp(Operator left, Operator right, Parsing.CompoundOperator op, Collation[] collations)
  {
    this.left = left;
    this.right = right;
    this.op = op;
    this.collations = collations;
    Types = left.Types;
  }

  public override IEnumerable<Operator> Children => [left, right];

  protected override void OpenCore(ExecContext context)
  {
    Close();
    leftOpen = true;
    left.Open(context);
    if (op == Parsing.CompoundOperator.UnionAll)
      return;
    seen ??= new GroupTable(Types, collations);
    if (context.Memory is { } memory)
    {
      OpenBudgeted(context, memory);
      return;
    }
    if (op is Parsing.CompoundOperator.Intersect or Parsing.CompoundOperator.Except)
    {
      rightRows ??= new GroupTable(Types, collations);
      OpenRight(context);
      DataChunk chunk;
      while ((chunk = right.Next(context)) != null)
      {
        if (chunk.Count == 0)
          continue;
        if (groups.Length < chunk.Count)
          groups = new int[Math.Max(chunk.Count, DataChunk.DefaultCapacity)];
        rightRows.Assign(chunk.Columns, chunk.Count, groups);
      }
      CloseRight();
    }
  }

  protected override DataChunk NextCore(ExecContext context)
  {
    if (op != Parsing.CompoundOperator.UnionAll && context.Memory is { } memory)
      return NextBudgeted(context, memory);
    while (true)
    {
      var chunk = NextInput(context);
      if (chunk == null)
        return null;
      var n = chunk.Count;
      if (n == 0)
        continue;
      if (op == Parsing.CompoundOperator.UnionAll)
        return chunk;
      if (groups.Length < n)
        groups = new int[Math.Max(n, DataChunk.DefaultCapacity)];
      var nextNew = seen.Count;
      seen.Assign(chunk.Columns, n, groups);
      if (seen.Count == nextNew)
        continue;
      // The right side can have much larger VALUES batches. Probe it without
      // adding left keys, sizing the lookup independently of the group ids.
      var check = Membership;
      if (check)
        ProbeRight(rightRows, chunk.Columns, n);
      var keep = op == Parsing.CompoundOperator.Intersect;
      var count = 0;
      for (var i = 0; i < n; ++i)
      {
        if (groups[i] != nextNew)
          continue;
        ++nextNew;
        if (!check || (membership[i] >= 0) == keep)
          groups[count++] = i; // reuse the consumed prefix for the selection
      }
      if (count == 0)
        continue;
      output ??= NewChunk(Types);
      output.Gather(chunk, groups.AsSpan(0, count));
      return output;
    }
  }

  void OpenRight(ExecContext context)
  {
    rightOpen = true;
    right.Open(context);
  }

  void CloseLeft()
  {
    if (!leftOpen)
      return;
    leftOpen = false;
    left.Close();
  }

  void CloseRight()
  {
    if (!rightOpen)
      return;
    rightOpen = false;
    right.Close();
  }

  // LIMIT, EXISTS or a stopped reader may leave either input partially read.
  // A failure while building the membership set can leave both open.
  public override void Close()
  {
    try { CloseLeft(); }
    finally
    {
      try { CloseRight(); }
      finally
      {
        ResetSpill();
        if (seen?.Count > 0)
          seen.Clear(clearReferences: true);
        if (rightRows?.Count > 0)
          rightRows.Clear(clearReferences: true);
      }
    }
  }

  DataChunk NextInput(ExecContext context)
  {
    if (leftOpen)
    {
      var chunk = left.Next(context);
      if (chunk != null)
        return chunk;
      CloseLeft();
      if (!Membership)
        OpenRight(context);
    }
    if (!rightOpen)
      return null;
    var next = right.Next(context);
    if (next == null)
      CloseRight();
    return next;
  }

  public override string Describe() => op.ToString().ToUpperInvariant();
}

/// <summary>Reads a materialized common table expression.</summary>
internal sealed class CteScanOp : Operator
{
  readonly LogicalCteRef reference;

  readonly int[] slots;

  readonly Planner planner;

  ColumnStore rows;

  int position;

  DataChunk output;

  public CteScanOp(LogicalCteRef reference, Planner planner, bool[] needed)
  {
    this.reference = reference;
    this.planner = planner;
    Types = reference.Types;
    // Forwarded columns keep their physical ordinals. Only materialize the
    // slots the readers use, then gather back into those same ordinals.
    if (needed != null && Array.IndexOf(needed, false) >= 0)
    {
      slots = new int[needed.Count(static used => used)];
      var n = 0;
      for (var i = 0; i < needed.Length; ++i)
        if (needed[i])
          slots[n++] = i;
    }
  }

  protected override void OpenCore(ExecContext context)
  {
    rows = planner.MaterializeCte(reference, context, slots);
    position = 0;
  }

  protected override DataChunk NextCore(ExecContext context)
  {
    if (position >= rows.Count)
      return null;
    context.CheckCancellation();
    var n = Math.Min(DataChunk.DefaultCapacity, rows.Count - position);
    output ??= NewChunk(Types);
    Span<int> sel = stackalloc int[n];
    for (var i = 0; i < n; ++i)
      sel[i] = position + i;
    if (slots == null)
      rows.Gather(sel, output, Types.Length);
    else
    {
      for (var i = 0; i < slots.Length; ++i)
        output.Columns[slots[i]].Gather(rows.Columns[i], sel);
      output.Count = n;
    }
    position += n;
    return output;
  }

  public override string Describe() => $"CTE SCAN {reference.Cte.Name}";
}

/// <summary>Reads the working table of a recursive CTE inside its recursive part.</summary>
internal sealed class WorkingTableScanOp : Operator
{
  readonly CteDefinition cte;

  int position;

  DataChunk output;

  public WorkingTableScanOp(CteDefinition cte, SqlType[] types)
  {
    this.cte = cte;
    Types = types;
  }

  protected override void OpenCore(ExecContext context) => position = 0;

  protected override DataChunk NextCore(ExecContext context)
  {
    var rows = RecursiveCteOp.WorkingTable(context, cte);
    if (rows == null || position >= rows.Count)
      return null;
    context.CheckCancellation();
    var n = Math.Min(DataChunk.DefaultCapacity, rows.Count - position);
    output ??= NewChunk(Types);
    Span<int> sel = stackalloc int[n];
    for (var i = 0; i < n; ++i)
      sel[i] = position + i;
    rows.Gather(sel, output, Types.Length);
    position += n;
    return output;
  }

  public override string Describe() => $"WORKING TABLE {cte.Name}";
}

/// <summary>
/// WITH RECURSIVE: runs the initial part, then the recursive part over the rows the
/// previous step produced, until a step produces none. Rows stream out as they are made,
/// so a LIMIT above stops the recursion. The CTE's own LIMIT and OFFSET apply as in SQLite:
/// OFFSET's rows are skipped from the result but still recur, and once LIMIT rows are in the
/// result the recursion stops; a negative LIMIT sets no bound.
/// </summary>
internal sealed class RecursiveCteOp : Operator
{
  readonly CteDefinition cte;

  readonly Operator initial;

  readonly Operator recursive;

  readonly VExpr limit;

  readonly VExpr offset;

  // The rows the result takes yet, and those it skips yet, for this execution.
  long remaining;

  long toSkip;

  long limitHint;

  long remainingHint;

  GroupTable seen;

  // The previous step feeds the active input. Its output can be read
  // immediately, but only a complete step becomes the next working table.
  ColumnStore previous;
  ColumnStore step;
  Operator input;

  int position;

  int[] groups = [];

  DataChunk output;

  MemoryHold previousMemory;
  MemoryHold stepMemory;
  MemoryHold seenMemory;

  public RecursiveCteOp(CteDefinition cte, Operator initial, Operator recursive, VExpr limit = null, VExpr offset = null)
  {
    this.cte = cte;
    this.initial = initial;
    this.recursive = recursive;
    this.limit = limit;
    this.offset = offset;
    Types = cte.Columns.Select(c => c.Type).ToArray();
  }

  public static ColumnStore WorkingTable(ExecContext context, CteDefinition cte) =>
      context.WorkingTables.TryGetValue(cte, out var rows) ? rows : null;

  public override IEnumerable<Operator> Children => [initial, recursive];

  public override void SetLimitHint(long rows) => limitHint = rows;

  protected override void OpenCore(ExecContext context)
  {
    if (previous != null || step != null)
      Close();
    remainingHint = limitHint;
    (remaining, toSkip) = LimitOp.Bounds(limit, offset, context);
    if (remaining > 0 && cte.RecursiveCollations != null)
      seen ??= new GroupTable(Types, cte.RecursiveCollations);
    position = 0;
  }

  // Charge each batch before asking for another. UNION retains one key
  // for every row added to the step, with the same variable-width values.
  void Charge(QueryMemory memory, int before)
  {
    var count = step.Count - before;
    var bytes = count * MemoryEstimate.RowBytes(Types) + MemoryEstimate.VariableBytes(step.Columns, before, count);
    stepMemory.Add(memory, bytes);
    if (seen != null)
      seenMemory.Add(memory, bytes + 56L * count);
  }

  void Add(DataChunk chunk)
  {
    var count = (int)Math.Min(chunk.Count, LimitOp.End(remaining, toSkip));
    if (seen == null)
    {
      step.Append(chunk.Columns, count);
      return;
    }
    if (groups.Length < chunk.Count)
      groups = new int[Math.Max(DataChunk.DefaultCapacity, chunk.Count)];
    // UNION counts only new keys. If duplicates leave room, continue
    // in the same chunk without retaining keys past the limit.
    var end = step.Count + (long)count;
    var nextNew = seen.Count;
    var i = 0;
    while (i < chunk.Count && step.Count < end)
    {
      var stop = i + (int)Math.Min(chunk.Count - i, end - step.Count);
      seen.Assign(chunk.Columns, i, stop, groups);
      for (; i < stop; ++i)
      {
        if (groups[i] == nextNew)
        {
          step.AppendRow(chunk, i);
          ++nextNew;
        }
      }
    }
  }

  DataChunk ReadBatch(ExecContext context)
  {
    if (previous != null)
      context.WorkingTables[cte] = previous;
    try
    {
      if (input == null)
      {
        step ??= new ColumnStore(Types, Math.Clamp(previous?.Count ?? 1, 1, DataChunk.DefaultCapacity));
        input = previous == null ? initial : recursive;
        var hint = LimitOp.End(remainingHint > 0 ? Math.Min(remainingHint, remaining) : remaining, toSkip);
        if (hint < long.MaxValue)
          input.SetLimitHint(hint);
        input.Open(context);
      }
      return input.Next(context);
    }
    finally
    {
      if (previous != null)
        context.WorkingTables.Remove(cte);
    }
  }

  void CloseInput()
  {
    var active = input;
    input = null;
    previous = null;
    previousMemory.Release();
    active?.Close();
  }

  protected override DataChunk NextCore(ExecContext context)
  {
    while (true)
    {
      if (step != null && position < step.Count)
      {
        var n = Math.Min(DataChunk.DefaultCapacity, step.Count - position);
        output ??= NewChunk(Types);
        // The batch's group ids are no longer needed.
        if (groups.Length < n)
          groups = new int[Math.Max(n, groups.Length * 2)];
        for (var i = 0; i < n; ++i)
          groups[i] = position + i;
        step.Gather(groups.AsSpan(0, n), output, Types.Length);
        position += n;
        return output;
      }
      if (remaining == 0)
        return null;
      context.CheckCancellation();
      var chunk = ReadBatch(context);
      if (chunk == null)
      {
        var buffer = previous;
        CloseInput();
        if (step.Count == 0)
        {
          remaining = 0;
          return null;
        }
        // Reuse the two buffers across steps without retaining old values.
        buffer?.Clear(clearReferences: true);
        previous = step;
        step = buffer;
        previousMemory = stepMemory;
        stepMemory = default;
        position = 0;
        continue;
      }
      if (chunk.Count == 0)
        continue;
      var before = step.Count;
      Add(chunk);
      if (context.Memory is { } memory && step.Count != before)
        Charge(memory, before);
      // OFFSET rows feed the next step even though the reader skips them.
      var skipped = (int)Math.Min(toSkip, step.Count - before);
      toSkip -= skipped;
      position = before + skipped;
      var taken = step.Count - position;
      remaining -= taken;
      remainingHint = Math.Max(0, remainingHint - taken);
      if (remaining == 0)
        CloseInput();
    }
  }

  public override void Close()
  {
    step = null;
    seen?.Clear(clearReferences: true);
    stepMemory.Release();
    seenMemory.Release();
    CloseInput();
  }

  public override string Describe() => $"RECURSIVE CTE {cte.Name}";
}

internal sealed class GenerateSeriesOp : Operator
{
  readonly VExpr[] arguments;

  long limitHint = long.MaxValue;

  long remainingHint;

  long current;

  long stop;

  long step;

  bool done;

  DataChunk output;

  public GenerateSeriesOp(VExpr[] arguments)
  {
    this.arguments = arguments;
    Types = [SqlType.Integer];
  }

  public override void SetLimitHint(long rows) => limitHint = Math.Max(1, rows);

  protected override void OpenCore(ExecContext context)
  {
    remainingHint = limitHint;
    var start = arguments[0].Evaluate(DataChunk.OneRow, context);
    var end = arguments.Length > 1 ? arguments[1].Evaluate(DataChunk.OneRow, context) : null;
    var stride = arguments.Length > 2 ? arguments[2].Evaluate(DataChunk.OneRow, context) : null;
    // A NULL slot can still contain the previous lateral row's integer.
    done = start.IsNull(0) || end?.IsNull(0) == true || stride?.IsNull(0) == true;
    if (done)
      return;
    current = start.I64[0];
    stop = end?.I64[0] ?? long.MaxValue;
    step = stride?.I64[0] ?? 1;
    done = step == 0;
  }

  protected override DataChunk NextCore(ExecContext context)
  {
    if (done)
      return null;
    context.CheckCancellation();
    var target = (int)Math.Min(remainingHint, DataChunk.DefaultCapacity);
    output ??= NewChunk(Types, Math.Max(64, target));
    output.Columns[0].EnsureCapacity(target);
    var n = 0;
    var values = output.Columns[0].I64;
    while (n < target)
    {
      if (step > 0 ? current > stop : current < stop)
      {
        done = true;
        break;
      }
      values[n++] = current;
      var nextValue = current + step;
      if ((step > 0 && nextValue < current) || (step < 0 && nextValue > current))
      {
        done = true;
        break;
      }
      current = nextValue;
    }
    // A filter may need further batches even after we reach the hinted row.
    remainingHint = remainingHint == n ? long.MaxValue : remainingHint - n;
    output.Count = n;
    return n == 0 ? null : output;
  }

  public override string Describe() => "GENERATE_SERIES";
}
