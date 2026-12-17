using ZoneTree.Sql.Catalog;
using ZoneTree.Sql.Expressions;
using ZoneTree.Sql.Parsing;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Execution;

/// <summary>A compiled window function.</summary>
internal sealed class WindowSpecPlan : AggregateInputs
{
  public string Name;
  public AggregateFunction Aggregate;
  public VExpr[] Partition;
  public VExpr[] Order;
  public bool[] Descending;
  public bool[] NullsFirst;
  public Collation[] Collations;
  public Collation[] PartitionCollations;
  public FrameUnit Unit;
  public FrameBoundKind StartKind;
  public VExpr StartOffset;
  public FrameBoundKind EndKind;
  public VExpr EndOffset;
  public FrameExclude? Exclude;
  public SqlType Type;
  public Collation Collation;
}

/// <summary>
/// Evaluates window functions: materializes its input, sorts it by each window's
/// partition and order keys, and appends one column per window function.
/// </summary>
internal sealed partial class WindowOp : Operator
{
  readonly Operator input;

  readonly WindowSpecPlan[] windows;

  readonly int width;

  ColumnStore store;

  int[] outputOrder;

  SqlValue[][] results;

  int position;

  DataChunk output;

  /// <summary>What the materialized input and the results reserved from a memory limit.</summary>
  MemoryHold held;

  // Text and blob results can grow independently of the input. Parallel
  // partitions share this reservation until their results are consumed.
  QueryMemory resultMemory;
  long resultBytes;

  void ReserveResults(long bytes)
  {
    resultMemory.Reserve(bytes);
    Interlocked.Add(ref resultBytes, bytes);
  }

  void ReleaseResults()
  {
    if (resultBytes == 0)
      return;
    resultMemory.Release(resultBytes);
    resultBytes = 0;
  }

  // Only one frame's state is live at a time, alongside the results built
  // so far. Charge growth in batches, remembering peaks even for shrinking frames.
  struct PartitionMemory
  {
    public long Results;
    long peak;
    long reserved;

    public void Observe(WindowOp owner, long stateBytes)
    {
      peak = Math.Max(peak, Results + stateBytes);
      if (peak - reserved >= 64 * 1024)
        Reserve(owner);
    }

    void Reserve(WindowOp owner)
    {
      if (peak <= reserved)
        return;
      owner.ReserveResults(peak - reserved);
      reserved = peak;
    }

    public void Finish(WindowOp owner)
    {
      Reserve(owner);
      var transient = reserved - Results;
      if (transient > 0)
      {
        owner.resultMemory.Release(transient);
        Interlocked.Add(ref owner.resultBytes, -transient);
      }
    }
  }

  public WindowOp(Operator input, WindowSpecPlan[] windows)
  {
    this.input = input;
    this.windows = windows;
    width = input.Types.Length;
    Types = [.. input.Types, .. windows.Select(w => w.Type)];
  }

  public override IEnumerable<Operator> Children => [input];

  protected override void OpenCore(ExecContext context)
  {
    Close();
    resultMemory = context.Memory;
    try
    {
      int[] offsets;
      input.Open(context);
      try
      {
        offsets = ReadInput(context);
      }
      finally
      {
        input.Close();
      }
      if (spill != null)
      {
        MergeRuns(context, context.Memory);
        return;
      }
      position = 0;
      if (store.Count == 0)
      {
        // Frame offsets are runtime expressions. No partition needs them.
        outputOrder = [];
        return;
      }
      // A single window reserved its results with the input rows.
      if (context.Memory != null && windows.Length != 1)
        held.Add(context.Memory, store.Count * (32L * windows.Length + 8));
      results = new SqlValue[windows.Length][];
      for (var w = 0; w < windows.Length; ++w)
      {
        var order = Evaluate(windows[w], offsets[w], context, out results[w]);
        if (w == 0)
          outputOrder = order;
      }
      outputOrder ??= Enumerable.Range(0, store.Count).ToArray();
    }
    catch
    {
      Close();
      throw;
    }
  }

  public override void Close()
  {
    held.Release();
    ReleaseResults();
    resultMemory = null;
    ResetSpill();
    store = null;
    results = null;
    outputOrder = null;
  }

  int[] ReadInput(ExecContext context)
  {
    // The store: input columns, then per window its partition, order, argument and filter values.
    var types = new List<SqlType>(input.Types);
    var offsets = new int[windows.Length];
    for (var w = 0; w < windows.Length; ++w)
    {
      offsets[w] = types.Count;
      var spec = windows[w];
      types.AddRange(spec.Partition.Select(e => e.Type));
      types.AddRange(spec.Order.Select(e => e.Type));
      types.AddRange(spec.Arguments.Select(e => e.Type));
      if (spec.Filter != null)
        types.Add(SqlType.Boolean);
    }
    store = new ColumnStore([.. types]);
    var memory = context.Memory;
    // A single window's input can spill; its result and sort order come with each row.
    var spillable = memory != null && windows.Length == 1;
    var rowBytes = memory == null ? 0 : MemoryEstimate.RowBytes(store.Types) + (spillable ? 40 : 0);
    var hasBytes = memory != null && MemoryEstimate.HasBytes(store.Types);
    var all = memory == null ? null : new Vector[types.Count];
    DataChunk chunk;
    var extra = new Vector[types.Count - width];
    while ((chunk = input.Next(context)) != null)
    {
      if (chunk.Count == 0)
        continue;
      var e = 0;
      foreach (var spec in windows)
      {
        foreach (var x in spec.Partition)
          extra[e++] = Full(x.Evaluate(chunk, context), chunk.Count);
        foreach (var x in spec.Order)
          extra[e++] = Full(x.Evaluate(chunk, context), chunk.Count);
        // Excluded rows still occupy positions in the frame and contribute
        // partition and ordering keys. Only the arguments are conditional.
        var args = extra.AsSpan(e, spec.Arguments.Length);
        var mask = spec.Evaluate(chunk, context, args);
        foreach (var value in args)
          extra[e++] = Full(value, chunk.Count);
        if (mask != null)
          extra[e++] = Full(mask, chunk.Count);
      }
      if (memory != null)
      {
        Array.Copy(chunk.Columns, all, width);
        Array.Copy(extra, 0, all, width, extra.Length);
        var bytes = MemoryEstimate.Rows(all, 0, chunk.Count, rowBytes, hasBytes);
        // Several windows hold their whole input: past the limit the statement fails cleanly.
        if (spillable)
          ReserveOrSpill(context, memory, bytes);
        else
          held.Add(memory, bytes);
      }
      store.Append(chunk, extra);
    }
    return offsets;
  }

  /// <summary>Copies a constant vector into a full one, since the store appends row by row.</summary>
  static Vector Full(Vector v, int count)
  {
    if (!v.IsConstant)
      return v;
    var copy = new Vector(v.Type, Math.Max(count, 1));
    copy.CopyRow(v, 0, 0);
    copy.IsConstant = true;
    copy.Flatten(count);
    return copy;
  }

  int[] Evaluate(WindowSpecPlan spec, int offset, ExecContext context, out SqlValue[] result)
  {
    var n = store.Count;
    result = new SqlValue[n];
    var p = spec.Partition.Length;
    var o = spec.Order.Length;
    var partitionVectors = store.Columns[offset..(offset + p)];
    var orderVectors = store.Columns[(offset + p)..(offset + p + o)];
    var argumentVectors = store.Columns[(offset + p + o)..(offset + p + o + spec.Arguments.Length)];
    var filterVector = spec.Filter == null ? null : store.Columns[offset + p + o + spec.Arguments.Length];
    var partitionComparer = new RowComparer(partitionVectors, new bool[p], Enumerable.Repeat(true, p).ToArray(), spec.PartitionCollations);
    var orderComparer = new RowComparer(orderVectors, spec.Descending, spec.NullsFirst, spec.Collations);
    var startOffset = ReadOffset(spec.StartOffset, spec.Unit, context);
    var endOffset = ReadOffset(spec.EndOffset, spec.Unit, context);
    context.CheckCancellation();
    var degree = ParallelScan.Degree(context);
    if (degree > 1 && (n >= ParallelRows || context.Database.Options.ForceParallelPartitions > 1))
      return EvaluateInParallel(context, spec, partitionVectors, partitionComparer, orderComparer, argumentVectors, filterVector, orderVectors, startOffset, endOffset, result, degree);
    var order = new int[n];
    for (var i = 0; i < n; ++i)
      order[i] = i;
    Array.Sort(order, (a, b) =>
    {
      var c = partitionComparer.Compare(a, b);
      if (c != 0)
        return c;
      c = orderComparer.Compare(a, b);
      return c != 0 ? c : a.CompareTo(b);
    });
    var start = 0;
    while (start < n)
    {
      var end = start + 1;
      while (end < n && partitionComparer.Compare(order[start], order[end]) == 0)
        ++end;
      EvaluatePartition(context, spec, order, start, end, orderComparer, argumentVectors, filterVector, orderVectors, startOffset, endOffset, result);
      start = end;
    }
    return order;
  }

  /// <summary>Rows below which a window is computed on one thread.</summary>
  const int ParallelRows = 65_536;

  /// <summary>
  /// The window over partitions computed in parallel. Rows are grouped by their partition
  /// key, the partitions put in key order, and each partition sorted and computed on its
  /// own thread. The order is the serial one: partitions by key, rows by the window's
  /// order, then by input position.
  /// </summary>
  int[] EvaluateInParallel(ExecContext context, WindowSpecPlan spec, Vector[] partitionVectors, RowComparer partitionComparer, RowComparer orderComparer,
      Vector[] args, Vector filter, Vector[] orderVectors, FrameOffset startOffset, FrameOffset endOffset, SqlValue[] result, int degree)
  {
    var n = store.Count;
    var groups = new GroupTable(partitionVectors.Select(v => v.Type).ToArray(), spec.PartitionCollations);
    var groupOf = new int[Math.Max(n, 1)];
    groups.Assign(partitionVectors, n, groupOf);
    var groupCount = n == 0 ? 0 : groups.Count;
    var first = new int[groupCount];
    Array.Fill(first, -1);
    for (var i = 0; i < n; ++i)
    {
      if (first[groupOf[i]] < 0)
        first[groupOf[i]] = i;
    }
    var sorted = Enumerable.Range(0, groupCount).ToArray();
    Array.Sort(sorted, (a, b) =>
    {
      var c = partitionComparer.Compare(first[a], first[b]);
      return c != 0 ? c : first[a].CompareTo(first[b]);
    });
    // Groups the comparer finds equal (as 0.0 and -0.0) form one partition.
    var partitionOf = new int[groupCount];
    var partitions = 0;
    for (var k = 0; k < sorted.Length; ++k)
    {
      if (k > 0 && partitionComparer.Compare(first[sorted[k - 1]], first[sorted[k]]) != 0)
        ++partitions;
      partitionOf[sorted[k]] = partitions;
    }
    if (groupCount > 0)
      ++partitions;
    var starts = new int[partitions + 1];
    for (var i = 0; i < n; ++i)
      ++starts[partitionOf[groupOf[i]] + 1];
    for (var q = 0; q < partitions; ++q)
      starts[q + 1] += starts[q];
    var order = new int[n];
    var fill = (int[])starts.Clone();
    for (var i = 0; i < n; ++i)
      order[fill[partitionOf[groupOf[i]]]++] = i;
    int Compare(int a, int b)
    {
      var c = orderComparer.Compare(a, b);
      return c != 0 ? c : a.CompareTo(b);
    }
    ParallelScan.ForEach(degree, partitions, q =>
    {
      context.CheckCancellation();
      var ps = starts[q];
      var pe = starts[q + 1];
      ParallelSort.Sort(order, ps, pe - ps, Compare, Math.Max(1, degree / partitions));
      EvaluatePartition(context, spec, order, ps, pe, orderComparer, args, filter, orderVectors, startOffset, endOffset, result);
    });
    return order;
  }

  void EvaluatePartition(ExecContext context, WindowSpecPlan spec, int[] order, int ps, int pe, RowComparer orderComparer, Vector[] args, Vector filter,
      Vector[] orderVectors, FrameOffset startOffset, FrameOffset endOffset, SqlValue[] result)
  {
    context.CheckCancellation();
    var count = pe - ps;
    switch (spec.Name)
    {
      case "row_number":
        for (var i = 0; i < count; ++i)
          result[order[ps + i]] = SqlValue.Integer(i + 1);
        return;
      case "ntile":
        {
          if (count == 0)
            return;
          var buckets = args[0].Get(order[ps]);
          if (buckets.IsNull || buckets.Int64 <= 0)
            throw ZoneTreeSqlException.Error("argument of ntile must be a positive integer");
          var k = Math.Min(buckets.Int64, count);
          var size = count / k;
          var extra = count % k;
          for (var i = 0; i < count; ++i)
          {
            long bucket = i < (size + 1) * extra ? i / (size + 1) : extra + (i - (size + 1) * extra) / size;
            result[order[ps + i]] = SqlValue.Integer(bucket + 1);
          }
          return;
        }
      case "lag":
      case "lead":
        {
          var forward = spec.Name == "lead";
          for (var i = 0; i < count; ++i)
          {
            var row = order[ps + i];
            var off = args.Length > 1 ? args[1].Get(row) : SqlValue.Integer(1);
            var target = off.IsNull ? -1 : forward ? i + off.Int64 : i - off.Int64;
            if (target >= 0 && target < count)
              result[row] = args[0].Get(order[ps + (int)target]);
            else
              result[row] = args.Length > 2 ? args[2].Get(row) : SqlValue.NullOf(spec.Type);
          }
          return;
        }
    }

    // Peer groups: rows with equal order keys.
    var groupOf = new int[count];
    var groupStart = new List<int>();
    for (var i = 0; i < count; ++i)
    {
      if ((i + 1) % DataChunk.DefaultCapacity == 0)
        context.CheckCancellation();
      if (i == 0 || orderComparer.Compare(order[ps + i - 1], order[ps + i]) != 0)
        groupStart.Add(i);
      groupOf[i] = groupStart.Count - 1;
    }
    groupStart.Add(count);
    int PeerStart(int i) => groupStart[groupOf[i]];
    int PeerEnd(int i) => groupStart[groupOf[i] + 1];
    switch (spec.Name)
    {
      case "rank":
        for (var i = 0; i < count; ++i)
          result[order[ps + i]] = SqlValue.Integer(PeerStart(i) + 1);
        return;
      case "dense_rank":
        for (var i = 0; i < count; ++i)
          result[order[ps + i]] = SqlValue.Integer(groupOf[i] + 1);
        return;
      case "percent_rank":
        for (var i = 0; i < count; ++i)
          result[order[ps + i]] = SqlValue.Real(count <= 1 ? 0 : (double)PeerStart(i) / (count - 1));
        return;
      case "cume_dist":
        for (var i = 0; i < count; ++i)
          result[order[ps + i]] = SqlValue.Real((double)PeerEnd(i) / count);
        return;
    }
    // Value functions can index the frame directly, without aggregate buffers.
    var exclude = spec.Exclude.GetValueOrDefault();
    if (spec.Name is "first_value" or "last_value" or "nth_value")
    {
      var last = spec.Name == "last_value";
      var nth = spec.Name == "nth_value";
      for (var i = 0; i < count; ++i)
      {
        if ((i + 1) % DataChunk.DefaultCapacity == 0)
          context.CheckCancellation();
        var (fs, fe) = Frame(spec, i, count, groupOf, groupStart, orderVectors, order, ps, startOffset, endOffset);
        var members = FrameMembers(exclude, i, fs, fe, PeerStart(i), PeerEnd(i));
        var row = order[ps + i];
        long position = last ? members.Count : 1;
        // With an explicit EXCLUDE, SQLite validates the position only
        // when there is a row left to feed to nth_value.
        if (nth && (members.Count > 0 || !spec.Exclude.HasValue))
        {
          var value = args[1].Get(row);
          if (value.IsNull || value.Int64 <= 0)
            throw ZoneTreeSqlException.Error("second argument to nth_value must be a positive integer");
          position = value.Int64;
        }
        result[row] = members.Count == 0 || position > members.Count
            ? SqlValue.NullOf(spec.Type)
            : args[0].Get(order[ps + members[(int)position - 1]]);
      }
      return;
    }

    // Aggregate windows.
    var single = new int[1];
    var vectors = args.Select(a => new Vector(a.Type, 1)).ToArray();
    var incremental = spec.StartKind == FrameBoundKind.UnboundedPreceding && exclude == FrameExclude.NoOthers;
    var trackBytes = resultMemory != null && spec.Type.Physical() == PhysicalType.Bytes;
    var usage = new PartitionMemory();
    AggregateState state = null;
    // A single output row can visit the whole partition. Count input
    // visits across frames as well as result callbacks on empty frames.
    var pending = 0;
    void CheckBatch()
    {
      context.CheckCancellation();
      pending = 0;
      if (trackBytes)
        usage.Observe(this, state.HeldBytes);
    }

    var previousStart = -1;
    var previousEnd = 0;
    for (var i = 0; i < count; ++i)
    {
      var (fs, fe) = Frame(spec, i, count, groupOf, groupStart, orderVectors, order, ps, startOffset, endOffset);
      var row = order[ps + i];
      // These built-ins return an immutable snapshot. Peers with identical
      // frames can share its bytes. Application callbacks still run per row.
      if (exclude == FrameExclude.NoOthers && fs == previousStart && fe == previousEnd &&
          state is GroupConcatState or JsonGroupState)
      {
        result[row] = result[order[ps + i - 1]];
        continue;
      }
      if (!incremental || state == null || fe < previousEnd)
      {
        state = spec.Aggregate.CreateState(spec.Collation);
        state.EnsureGroups(1);
        previousEnd = 0;
      }
      if (exclude == FrameExclude.NoOthers)
      {
        for (var k = incremental ? previousEnd : fs; k < fe; ++k)
        {
          Add(state, order[ps + k], args, vectors, filter, single);
          if (++pending == DataChunk.DefaultCapacity)
            CheckBatch();
        }
      }
      else
      {
        var members = FrameMembers(exclude, i, fs, fe, PeerStart(i), PeerEnd(i));
        for (var k = 0; k < members.Count; ++k)
        {
          Add(state, order[ps + members[k]], args, vectors, filter, single);
          if (++pending == DataChunk.DefaultCapacity)
            CheckBatch();
        }
      }
      previousStart = fs;
      previousEnd = fe;
      result[row] = state.Result(0);
      if (++pending == DataChunk.DefaultCapacity)
        CheckBatch();
      // MIN, MAX and ANY_VALUE reference payloads already held by the input.
      if (trackBytes && state is not (MinMaxValueState or AnyValueState))
      {
        if (!result[row].IsNull)
          usage.Results += result[row].Bytes.Length;
        usage.Observe(this, state.HeldBytes);
      }
    }
    context.CheckCancellation();
    if (trackBytes)
      usage.Finish(this);
  }

  static void Add(AggregateState state, int row, Vector[] args, Vector[] vectors, Vector filter, int[] single)
  {
    if (filter != null && (filter.IsNull(row) || filter.I64[row] == 0))
      return;
    for (var a = 0; a < args.Length; ++a)
    {
      vectors[a].HasNulls = false;
      vectors[a].Nulls[0] = 0;
      vectors[a].CopyRow(args[a], row, 0);
    }
    state.Update(single, vectors, 1);
  }

  // Split once per window. Exact keys can be near the limit of their type,
  // while a REAL ordering key uses floating-point arithmetic throughout.
  readonly record struct FrameOffset(Int128 Whole, decimal Fraction, double Real, bool HasFraction = false);

  static FrameOffset ReadOffset(VExpr expression, FrameUnit unit, ExecContext context)
  {
    if (expression == null)
      return default;
    var value = expression.Evaluate(DataChunk.OneRow, context).Get(0);
    if (value.IsNull || Comparison.ToDouble(value) < 0)
      throw ZoneTreeSqlException.Error(unit == FrameUnit.Range
          ? "RANGE offset must be a non-negative number"
          : "frame offset must be a non-negative integer");
    if (value.Type == SqlType.Integer)
      return new(value.Int64, 0, value.Int64);
    if (value.Type == SqlType.Decimal)
    {
      var whole = decimal.Truncate(value.DecimalValue);
      return new((Int128)whole, value.DecimalValue - whole, (double)value.DecimalValue, whole != value.DecimalValue);
    }
    // For integral keys a REAL offset only needs to distinguish an exact
    // boundary from one between two integers. Any larger gap spans all keys.
    var real = value.Double;
    var integral = Math.Floor(real);
    return new((Int128)Math.Min(integral, (double)ulong.MaxValue), 0, real, integral != real);
  }

  /// <summary>The frame of row i, as a half-open range of partition positions.</summary>
  static (int Start, int End) Frame(WindowSpecPlan spec, int i, int count, int[] groupOf, List<int> groupStart,
      Vector[] orderVectors, int[] order, int ps, in FrameOffset startOffset, in FrameOffset endOffset)
  {
    int start, end;
    switch (spec.Unit)
    {
      case FrameUnit.Rows:
        start = Bound(spec.StartKind, i, (long)startOffset.Whole, count, true);
        end = Bound(spec.EndKind, i, (long)endOffset.Whole, count, false);
        break;
      case FrameUnit.Groups:
        {
          var g = groupOf[i];
          var groups = groupStart.Count - 1;
          start = groupStart[Bound(spec.StartKind, g, (long)startOffset.Whole, groups, true)];
          end = groupStart[Bound(spec.EndKind, g, (long)endOffset.Whole, groups, false)];
          break;
        }
      default:
        {
          // RANGE: CURRENT ROW means the peer group; offsets apply to the single ORDER BY value.
          start = spec.StartKind switch
          {
            FrameBoundKind.UnboundedPreceding => 0,
            FrameBoundKind.CurrentRow => groupStart[groupOf[i]],
            FrameBoundKind.UnboundedFollowing => count,
            _ => RangeBound(spec, i, count, orderVectors[0], order, ps, startOffset, groupStart[groupOf[i]], true),
          };
          end = spec.EndKind switch
          {
            FrameBoundKind.UnboundedFollowing => count,
            FrameBoundKind.CurrentRow => groupStart[groupOf[i] + 1],
            FrameBoundKind.UnboundedPreceding => 0,
            _ => RangeBound(spec, i, count, orderVectors[0], order, ps, endOffset, groupStart[groupOf[i] + 1], false),
          };
          break;
        }
    }
    return (start, Math.Max(start, end));
  }

  // Both ROWS and GROUPS use half-open boundaries. Limit the displacement
  // before adding it, since even long.MaxValue is a valid offset.
  static int Bound(FrameBoundKind kind, int i, long offset, int count, bool isStart)
  {
    var at = isStart ? i : i + 1;
    return kind switch
    {
      FrameBoundKind.UnboundedPreceding => 0,
      FrameBoundKind.Preceding => at - (int)Math.Min(offset, at),
      FrameBoundKind.CurrentRow => at,
      FrameBoundKind.Following => at + (int)Math.Min(offset, count - at),
      _ => count,
    };
  }

  static int RangeBound(WindowSpecPlan spec, int i, int count, Vector v, int[] order, int ps, in FrameOffset offset, int peer, bool isStart)
  {
    var current = order[ps + i];
    if (offset.Real == 0 || v.IsNull(current) || v.Type.Physical() is PhysicalType.Bytes or PhysicalType.Guid)
      return peer;

    var descending = spec.Descending[0];
    var preceding = (isStart ? spec.StartKind : spec.EndKind) == FrameBoundKind.Preceding;
    var subtract = preceding != descending;
    // A shifted integer may exceed Int64. For DECIMAL keep the fractional
    // part separate so adding a large integral offset cannot round it away.
    // For PRECEDING shift the candidate, for FOLLOWING shift the current
    // value. Subtracting from the other side rounds differently for REAL.
    var step = descending ? -offset.Real : offset.Real;
    var real = v.F64 == null ? 0 : preceding ? v.F64[current] : v.F64[current] + step;
    var target = subtract ? -offset.Whole : offset.Whole;
    decimal fraction = 0;
    if (v.I64 != null)
      target += v.I64[current];
    else if (v.Dec != null)
    {
      var whole = decimal.Floor(v.Dec[current]);
      target += (Int128)whole;
      fraction = v.Dec[current] - whole + (subtract ? -offset.Fraction : offset.Fraction);
      if (fraction < 0)
      {
        --target;
        ++fraction;
      }
      else if (fraction >= 1)
      {
        ++target;
        --fraction;
      }
    }

    // Lower bound for the start and upper bound for the exclusive end.
    var lo = 0;
    var hi = count;
    while (lo < hi)
    {
      var mid = lo + (hi - lo) / 2;
      var row = order[ps + mid];
      if (v.IsNull(row))
      {
        if (spec.NullsFirst[0])
          lo = mid + 1;
        else
          hi = mid;
        continue;
      }
      int cmp;
      if (v.I64 != null)
      {
        cmp = ((Int128)v.I64[row]).CompareTo(target);
        if (cmp == 0 && offset.HasFraction)
          cmp = subtract ? 1 : -1;
      }
      else if (v.F64 != null)
        cmp = (preceding ? v.F64[row] + step : v.F64[row]).CompareTo(real);
      else
      {
        var integral = decimal.Floor(v.Dec[row]);
        cmp = ((Int128)integral).CompareTo(target);
        if (cmp == 0)
          cmp = (v.Dec[row] - integral).CompareTo(fraction);
      }
      if (descending)
        cmp = -cmp;
      if (cmp < 0 || (!isStart && cmp == 0))
        lo = mid + 1;
      else
        hi = mid;
    }
    return lo;
  }

  // EXCLUDE removes one contiguous range, with the current row kept
  // inside it for EXCLUDE TIES. Index either side without building a list.
  readonly record struct FramePositions(int Start, int LeftEnd, int Current, int RightStart, int End)
  {
    public int Count => LeftEnd - Start + (Current >= 0 ? 1 : 0) + (End - RightStart);

    public int this[int index]
    {
      get
      {
        if (index < LeftEnd - Start)
          return Start + index;
        index -= LeftEnd - Start;
        if (Current >= 0)
        {
          if (index == 0)
            return Current;
          --index;
        }
        return RightStart + index;
      }
    }
  }

  static FramePositions FrameMembers(FrameExclude exclude, int i, int fs, int fe, int peerStart, int peerEnd)
  {
    if (exclude == FrameExclude.NoOthers)
      return new(fs, fe, -1, fe, fe);
    var from = exclude == FrameExclude.CurrentRow ? i : peerStart;
    var to = exclude == FrameExclude.CurrentRow ? i + 1 : peerEnd;
    var keep = exclude == FrameExclude.Ties && fs <= i && i < fe;
    return new(fs, Math.Clamp(from, fs, fe), keep ? i : -1, Math.Clamp(to, fs, fe), fe);
  }

  protected override DataChunk NextCore(ExecContext context)
  {
    if (spill != null)
      return NextSpilled(context);
    if (position >= outputOrder.Length)
      return null;
    var n = Math.Min(DataChunk.DefaultCapacity, outputOrder.Length - position);
    output ??= NewChunk(Types);
    ResetNulls(output);
    var span = outputOrder.AsSpan(position, n);
    for (var c = 0; c < width; ++c)
      output.Columns[c].Gather(store.Columns[c], span);
    for (var w = 0; w < windows.Length; ++w)
    {
      var vector = output.Columns[width + w];
      for (var r = 0; r < n; ++r)
        vector.Set(r, in results[w][span[r]]);
    }
    output.Count = n;
    position += n;
    return output;
  }

  public override string Describe() => $"WINDOW ({windows.Length} functions)";
}
