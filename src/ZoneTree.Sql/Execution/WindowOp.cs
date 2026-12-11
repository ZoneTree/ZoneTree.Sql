using ZoneTree.Sql.Catalog;
using ZoneTree.Sql.Expressions;
using ZoneTree.Sql.Parsing;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Execution;

/// <summary>A compiled window function.</summary>
internal sealed class WindowSpecPlan
{
  public string Name;
  public AggregateFunction Aggregate;
  public VExpr[] Arguments;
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
  public FrameExclude Exclude;
  public VExpr Filter;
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

  static readonly DataChunk Empty = new(Array.Empty<SqlType>(), 1);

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
    input.Open(context);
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
    held.Release();
    ResetSpill();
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
        foreach (var x in spec.Arguments)
          extra[e++] = Full(x.Evaluate(chunk, context), chunk.Count);
        if (spec.Filter != null)
          extra[e++] = Full(spec.Filter.Evaluate(chunk, context), chunk.Count);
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
    input.Close();
    if (spill != null)
    {
      MergeRuns(context, memory);
      return;
    }
    // Per row: each window's result and sort order.
    if (memory != null && !spillable)
      held.Add(memory, store.Count * (32L * windows.Length + 8));
    results = new SqlValue[windows.Length][];
    for (var w = 0; w < windows.Length; ++w)
    {
      var order = Evaluate(windows[w], offsets[w], context, out var r);
      results[w] = r;
      if (w == 0)
        outputOrder = order;
    }
    outputOrder ??= Enumerable.Range(0, store.Count).ToArray();
    position = 0;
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
    var startOffset = spec.StartOffset == null ? 0 : LimitOp.Evaluate(spec.StartOffset, context, 0);
    var endOffset = spec.EndOffset == null ? 0 : LimitOp.Evaluate(spec.EndOffset, context, 0);
    if (startOffset < 0 || endOffset < 0)
      throw ZoneTreeSqlException.Error("frame starting offset must be a non-negative integer");
    var degree = context.Database?.Options.MaxDegreeOfParallelism ?? 1;
    if (degree > 1 && (n >= ParallelRows || context.Database.Options.ForceParallelPartitions > 1))
      return EvaluateInParallel(spec, partitionVectors, partitionComparer, orderComparer, argumentVectors, filterVector, orderVectors, startOffset, endOffset, result, degree);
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
      EvaluatePartition(spec, order, start, end, orderComparer, argumentVectors, filterVector, orderVectors, startOffset, endOffset, result);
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
  int[] EvaluateInParallel(WindowSpecPlan spec, Vector[] partitionVectors, RowComparer partitionComparer, RowComparer orderComparer,
      Vector[] args, Vector filter, Vector[] orderVectors, long startOffset, long endOffset, SqlValue[] result, int degree)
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
      var ps = starts[q];
      var pe = starts[q + 1];
      ParallelSort.Sort(order, ps, pe - ps, Compare, Math.Max(1, degree / partitions));
      EvaluatePartition(spec, order, ps, pe, orderComparer, args, filter, orderVectors, startOffset, endOffset, result);
    });
    return order;
  }

  void EvaluatePartition(WindowSpecPlan spec, int[] order, int ps, int pe, RowComparer orderComparer, Vector[] args, Vector filter,
      Vector[] orderVectors, long startOffset, long endOffset, SqlValue[] result)
  {
    var count = pe - ps;
    // Peer groups: rows with equal order keys.
    var groupOf = new int[count];
    var groupStart = new List<int>();
    for (var i = 0; i < count; ++i)
    {
      if (i == 0 || orderComparer.Compare(order[ps + i - 1], order[ps + i]) != 0)
        groupStart.Add(i);
      groupOf[i] = groupStart.Count - 1;
    }
    groupStart.Add(count);
    int PeerStart(int i) => groupStart[groupOf[i]];
    int PeerEnd(int i) => groupStart[groupOf[i] + 1];
    switch (spec.Name)
    {
      case "row_number":
        for (var i = 0; i < count; ++i)
          result[order[ps + i]] = SqlValue.Integer(i + 1);
        return;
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
      case "ntile":
        {
          for (var i = 0; i < count; ++i)
          {
            var buckets = args[0].Get(order[ps + i]);
            if (buckets.IsNull || buckets.Int64 <= 0)
              throw ZoneTreeSqlException.Error("argument of ntile must be a positive integer");
            var k = Math.Min(buckets.Int64, count);
            var size = count / k;
            var extra = count % k;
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
            if (off.IsNull)
            {
              result[row] = SqlValue.NullOf(spec.Type);
              continue;
            }
            var target = forward ? i + off.Int64 : i - off.Int64;
            if (target >= 0 && target < count)
              result[row] = args[0].Get(order[ps + (int)target]);
            else
              result[row] = args.Length > 2 ? args[2].Get(row) : SqlValue.NullOf(spec.Type);
          }
          return;
        }
    }
    // Frame-based functions.
    var single = new int[1];
    var vectors = args.Select(a => new Vector(a.Type, 1)).ToArray();
    AggregateState running = null;
    var runningUpTo = 0;
    for (var i = 0; i < count; ++i)
    {
      var (fs, fe) = Frame(spec, i, count, groupOf, groupStart, orderVectors, order, ps, startOffset, endOffset);
      var row = order[ps + i];
      switch (spec.Name)
      {
        case "first_value":
        case "last_value":
        case "nth_value":
          {
            var members = FrameMembers(spec, i, fs, fe, groupOf, filter, order, ps);
            int index;
            if (spec.Name == "first_value")
              index = members.Count > 0 ? members[0] : -1;
            else if (spec.Name == "last_value")
              index = members.Count > 0 ? members[^1] : -1;
            else
            {
              var nth = args[1].Get(row);
              if (nth.IsNull || nth.Int64 <= 0)
                throw ZoneTreeSqlException.Error("second argument to nth_value must be a positive integer");
              index = nth.Int64 <= members.Count ? members[(int)nth.Int64 - 1] : -1;
            }
            result[row] = index < 0 ? SqlValue.NullOf(spec.Type) : args[0].Get(order[ps + index]);
            continue;
          }
      }
      // An aggregate over the frame. A frame growing from the partition start, without
      // exclusions, is computed incrementally; any other frame is computed per row.
      var incremental = spec.StartKind == FrameBoundKind.UnboundedPreceding && spec.Exclude == FrameExclude.NoOthers;
      if (incremental)
      {
        if (running == null || fe < runningUpTo)
        {
          running = spec.Aggregate.CreateState(spec.Collation);
          running.EnsureGroups(1);
          runningUpTo = 0;
        }
        for (var k = runningUpTo; k < fe; ++k)
          Add(running, order[ps + k], args, vectors, filter, single);
        runningUpTo = Math.Max(runningUpTo, fe);
        result[row] = running.Result(0);
        continue;
      }
      var state = spec.Aggregate.CreateState(spec.Collation);
      state.EnsureGroups(1);
      foreach (var k in FrameMembers(spec, i, fs, fe, groupOf, null, order, ps))
        Add(state, order[ps + k], args, vectors, filter, single);
      result[row] = state.Result(0);
    }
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

  /// <summary>The frame of row i, as a half-open range of partition positions.</summary>
  static (int Start, int End) Frame(WindowSpecPlan spec, int i, int count, int[] groupOf, List<int> groupStart,
      Vector[] orderVectors, int[] order, int ps, long startOffset, long endOffset)
  {
    long start, end;
    switch (spec.Unit)
    {
      case FrameUnit.Rows:
        start = Bound(spec.StartKind, i, startOffset, count, true);
        end = Bound(spec.EndKind, i, endOffset, count, false) + 1;
        break;
      case FrameUnit.Groups:
        {
          var g = groupOf[i];
          var groups = groupStart.Count - 1;
          var sg = spec.StartKind switch
          {
            FrameBoundKind.UnboundedPreceding => 0,
            FrameBoundKind.Preceding => Math.Max(0, g - startOffset),
            FrameBoundKind.CurrentRow => g,
            FrameBoundKind.Following => g + startOffset,
            _ => groups,
          };
          var eg = spec.EndKind switch
          {
            FrameBoundKind.UnboundedFollowing => groups - 1,
            FrameBoundKind.Following => Math.Min(groups - 1, g + endOffset),
            FrameBoundKind.CurrentRow => g,
            FrameBoundKind.Preceding => g - endOffset,
            _ => -1,
          };
          start = sg >= groups ? count : groupStart[(int)sg];
          end = eg < 0 ? 0 : groupStart[(int)eg + 1];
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
            _ => RangeBound(spec, i, count, orderVectors, order, ps, startOffset, spec.StartKind == FrameBoundKind.Preceding, true),
          };
          end = spec.EndKind switch
          {
            FrameBoundKind.UnboundedFollowing => count,
            FrameBoundKind.CurrentRow => groupStart[groupOf[i] + 1],
            FrameBoundKind.UnboundedPreceding => 0,
            _ => RangeBound(spec, i, count, orderVectors, order, ps, endOffset, spec.EndKind == FrameBoundKind.Preceding, false),
          };
          break;
        }
    }
    start = Math.Clamp(start, 0, count);
    end = Math.Clamp(end, 0, count);
    return ((int)start, (int)Math.Max(start, end));
  }

  static long Bound(FrameBoundKind kind, int i, long offset, int count, bool isStart) => kind switch
  {
    FrameBoundKind.UnboundedPreceding => isStart ? 0 : -1,
    FrameBoundKind.Preceding => i - offset,
    FrameBoundKind.CurrentRow => i,
    FrameBoundKind.Following => i + offset,
    _ => isStart ? count : count - 1,
  };

  /// <summary>RANGE n PRECEDING / FOLLOWING over a numeric ORDER BY value.</summary>
  static long RangeBound(WindowSpecPlan spec, int i, int count, Vector[] orderVectors, int[] order, int ps, long offset, bool preceding, bool isStart)
  {
    if (orderVectors.Length != 1)
      throw ZoneTreeSqlException.Error("RANGE with offset PRECEDING/FOLLOWING requires exactly one ORDER BY term");
    var v = orderVectors[0];
    double Value(int k) => Comparison.ToDouble(v.Get(order[ps + k]));
    if (v.IsNull(order[ps + i]))
      return isStart ? 0 : count;
    var descending = spec.Descending[0];
    var x = Value(i);
    var target = preceding != descending ? x - offset : x + offset;
    // Positions where the value is past the bound in the scan direction.
    if (isStart)
    {
      for (var k = 0; k < count; ++k)
      {
        if (v.IsNull(order[ps + k]))
          continue;
        var y = Value(k);
        if (descending ? y <= target : y >= target)
          return k;
      }
      return count;
    }
    var last = -1;
    for (var k = 0; k < count; ++k)
    {
      if (v.IsNull(order[ps + k]))
        continue;
      var y = Value(k);
      if (descending ? y >= target : y <= target)
        last = k;
    }
    return last + 1;
  }

  /// <summary>The frame's positions after EXCLUDE and FILTER.</summary>
  static List<int> FrameMembers(WindowSpecPlan spec, int i, int fs, int fe, int[] groupOf, Vector filter, int[] order, int ps)
  {
    var members = new List<int>(Math.Max(0, fe - fs));
    for (var k = fs; k < fe; ++k)
    {
      switch (spec.Exclude)
      {
        case FrameExclude.CurrentRow when k == i:
          continue;
        case FrameExclude.Group when groupOf[k] == groupOf[i]:
          continue;
        case FrameExclude.Ties when groupOf[k] == groupOf[i] && k != i:
          continue;
      }
      if (filter != null)
      {
        var row = order[ps + k];
        if (filter.IsNull(row) || filter.I64[row] == 0)
          continue;
      }
      members.Add(k);
    }
    return members;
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
