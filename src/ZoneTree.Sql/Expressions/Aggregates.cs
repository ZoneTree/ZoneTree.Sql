using System.Text;
using ZoneTree.Sql.Catalog;
using ZoneTree.Sql.Execution;
using ZoneTree.Sql.Storage;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Expressions;

/// <summary>
/// An aggregate resolved for its argument types.
/// </summary>
internal sealed class AggregateFunction
{
  public string Name { get; init; }

  public SqlType ReturnType { get; init; }

  public SqlType[] ArgumentTypes { get; init; }

  public Func<Collation, AggregateState> CreateState { get; init; }

  /// <summary>count(*): counts rows, not values.</summary>
  public bool IsCountStar { get; init; }

  public bool IsBareColumn { get; init; }
  public bool IsExtremum { get; init; }

  /// <summary>An application's aggregate: its steps call back into the application.</summary>
  public bool Registered { get; init; }

  /// <summary>States over disjoint rows merge into one: the aggregate may run in parallel.</summary>
  public bool Mergeable { get; init; } = true;

  /// <summary>For JSON aggregates: the states for arguments of which some are JSON values.</summary>
  public Func<JsonArgument[], Func<Collation, AggregateState>> WithJsonArguments { get; init; }

  public int TaggedArgument { get; init; } = -1;
}

/// <summary>
/// The states of one aggregate for every group, in arrays indexed by group id.
/// </summary>
internal abstract class AggregateState
{
  protected int groupCount;

  public void EnsureGroups(int count)
  {
    if (count > groupCount)
    {
      Grow(Math.Max(count, groupCount * 2));
    }
  }

  protected abstract void Grow(int capacity);

  /// <summary>Clears a reusable state and returns its retained array bytes, or -1 for a state that must be replaced.</summary>
  public virtual long ResetForReuse() => -1;

  /// <summary>Adds rows [0, count) of the argument vectors to their groups. NULL arguments are skipped by callers that need it.</summary>
  public abstract void Update(int[] groups, Vector[] arguments, int count);

  /// <summary>
  /// Adds rows [0, count) to group 0, which every entry of groups names: the ungrouped
  /// aggregate. States with SIMD kernels override it; the others update by group.
  /// </summary>
  public virtual void UpdateUngrouped(int[] groups, Vector[] arguments, int count) => Update(groups, arguments, count);

  /// <summary>Apply buffered rows once all rows for these groups have arrived.</summary>
  public virtual void Finish(ExecContext context) { }

  public abstract SqlValue Result(int group);

  /// <summary>
  /// Writes the results of groups [start, start + count) to rows [0, count) of target, as
  /// <see cref="Result"/> and <see cref="Vector.Set"/> would one by one. States that keep their
  /// results in arrays write a target of their own physical type directly.
  /// </summary>
  public virtual void ResultsInto(int start, int count, Vector target)
  {
    for (var r = 0; r < count; ++r)
    {
      var value = Result(start + r);
      target.Set(r, in value);
    }
  }

  /// <summary>Marks row r of a target the state writes directly: NULL, or a value written by the caller.</summary>
  protected static void MarkNull(Vector target, int r, bool isNull)
  {
    if (isNull)
      target.SetNull(r);
    else if (target.HasNulls)
      target.Nulls[r] = 0;
  }

  /// <summary>
  /// Copies values of groups [start, start + count) to rows [0, count) of target, NULL where has
  /// is false: one array copy, and a row at a time only when some group has no value.
  /// </summary>
  protected static void CopyResults<T>(T[] values, bool[] has, int start, int count, T[] target, Vector vector)
  {
    var stored = Math.Clamp(has.Length - start, 0, count);
    Array.Copy(values, start, target, 0, stored);
    if (stored == count && !has.AsSpan(start, count).Contains(false))
    {
      if (vector.HasNulls)
        Array.Clear(vector.Nulls, 0, count);
      return;
    }
    for (var r = 0; r < count; ++r)
      MarkNull(vector, r, r >= stored || !has[start + r]);
  }

  /// <summary>
  /// About the bytes the state holds beyond a fixed size per group: DISTINCT sets and
  /// concatenated values, which a query's memory budget reserves (docs/design.md §9.5).
  /// </summary>
  public virtual long HeldBytes => 0;

  /// <summary>
  /// Merges group sources[i] of other, a state of the same aggregate over disjoint
  /// input, into group targets[i] of this state. The target groups exist.
  /// </summary>
  public abstract void Merge(AggregateState other, int[] sources, int[] targets, int count);

  /// <summary>Compensated addition of x to sum, as Kahan-Babuska-Neumaier.</summary>
  protected static void AddCompensated(ref double sum, ref double compensation, double x)
  {
    var t = sum + x;
    if (Math.Abs(sum) >= Math.Abs(x))
      compensation += (sum - t) + x;
    else
      compensation += (x - t) + sum;
    sum = t;
  }
}

internal static class Aggregates
{
  /// <summary>
  /// Whether an aggregate's partial states over disjoint inputs merge into the state
  /// over all of them, so parallel scans can compute it. group_concat depends on the
  /// order of its input.
  /// </summary>
  public static bool CanMerge(string name) =>
      !name.Equals("group_concat", StringComparison.OrdinalIgnoreCase) &&
      !name.Equals("string_agg", StringComparison.OrdinalIgnoreCase) &&
      !name.StartsWith("json_group_", StringComparison.OrdinalIgnoreCase);

  static readonly HashSet<string> Names = new(StringComparer.OrdinalIgnoreCase)
  {
    "count", "sum", "total", "avg", "min", "max", "group_concat", "string_agg", "any_value",
    "json_group_array", "json_group_object",
  };

  public static bool IsAggregate(string name, int argumentCount)
  {
    if (!Names.Contains(name))
      return false;
    // min and max with several arguments are the scalar functions.
    if ((name.Equals("min", StringComparison.OrdinalIgnoreCase) || name.Equals("max", StringComparison.OrdinalIgnoreCase)) && argumentCount != 1)
      return false;
    return true;
  }

  public static AggregateFunction BareColumn(SqlType type) => new()
  {
    Name = "any_value", IsBareColumn = true, ReturnType = type, ArgumentTypes = [type],
    CreateState = _ => new AnyValueState(type),
  };

  public static AggregateFunction Resolve(string name, SqlType[] types)
  {
    var canonical = name.ToLowerInvariant();
    switch (canonical)
    {
      case "count":
        if (types.Length == 0)
          return new AggregateFunction { Name = "count", ReturnType = SqlType.Integer, ArgumentTypes = [], IsCountStar = true, CreateState = _ => new CountState(true) };
        Expect(name, types, 1);
        return new AggregateFunction { Name = "count", ReturnType = SqlType.Integer, ArgumentTypes = [SqlType.Null], CreateState = _ => new CountState(false) };
      case "sum":
        Expect(name, types, 1);
        return types[0] switch
        {
          SqlType.Integer or SqlType.Boolean or SqlType.Null => new AggregateFunction { Name = "sum", ReturnType = SqlType.Integer, ArgumentTypes = [SqlType.Integer], CreateState = _ => new SumIntegerState() },
          SqlType.Real => new AggregateFunction { Name = "sum", ReturnType = SqlType.Real, ArgumentTypes = [SqlType.Real], CreateState = _ => new SumRealState(false) },
          SqlType.Decimal => new AggregateFunction { Name = "sum", ReturnType = SqlType.Decimal, ArgumentTypes = [SqlType.Decimal], CreateState = _ => new SumDecimalState(false) },
          SqlType.Text => new AggregateFunction { Name = "sum", ReturnType = SqlType.Real, ArgumentTypes = [SqlType.Real], CreateState = _ => new SumRealState(false) },
          _ => throw ZoneTreeSqlException.Error($"sum() of {types[0].DeclaredName()} is not supported"),
        };
      case "total":
        Expect(name, types, 1);
        return new AggregateFunction { Name = "total", ReturnType = SqlType.Real, ArgumentTypes = [SqlType.Real], CreateState = _ => new SumRealState(true) };
      case "avg":
        Expect(name, types, 1);
        if (types[0] == SqlType.Decimal)
          return new AggregateFunction { Name = "avg", ReturnType = SqlType.Decimal, ArgumentTypes = [SqlType.Decimal], CreateState = _ => new SumDecimalState(true) };
        return new AggregateFunction { Name = "avg", ReturnType = SqlType.Real, ArgumentTypes = [SqlType.Real], CreateState = _ => new AvgState() };
      case "min":
      case "max":
        {
          Expect(name, types, 1);
          var isMax = canonical == "max";
          var t = types[0];
          if (t.Physical() == PhysicalType.Int64 && t != SqlType.Null)
            return new AggregateFunction { Name = canonical, IsExtremum = true, ReturnType = t, ArgumentTypes = [t], CreateState = _ => new MinMaxInt64State(isMax, t) };
          if (t == SqlType.Real)
            return new AggregateFunction { Name = canonical, IsExtremum = true, ReturnType = t, ArgumentTypes = [t], CreateState = _ => new MinMaxRealState(isMax) };
          return new AggregateFunction { Name = canonical, IsExtremum = true, ReturnType = t, ArgumentTypes = [t], CreateState = c => new MinMaxValueState(isMax, c, t) };
        }
      case "group_concat":
      case "string_agg":
        if (types.Length is < 1 or > 2)
          throw ZoneTreeSqlException.Error($"wrong number of arguments to function {name}()");
        if (name.Equals("string_agg", StringComparison.OrdinalIgnoreCase) && types.Length != 2)
          throw ZoneTreeSqlException.Error("wrong number of arguments to function string_agg()");
        return new AggregateFunction { Name = "group_concat", ReturnType = SqlType.Text, ArgumentTypes = types.Length == 1 ? [SqlType.Text] : [SqlType.Text, SqlType.Text], CreateState = _ => new GroupConcatState() };
      case "json_group_array":
        Expect(name, types, 1);
        return new AggregateFunction
        {
          Name = "json_group_array",
          ReturnType = SqlType.Text,
          ArgumentTypes = [SqlType.Null],
          CreateState = _ => new JsonGroupState(false, [JsonArgument.Plain]),
          WithJsonArguments = flags => _ => new JsonGroupState(false, flags),
        };
      case "json_group_object":
        Expect(name, types, 2);
        return new AggregateFunction
        {
          Name = "json_group_object",
          ReturnType = SqlType.Text,
          ArgumentTypes = [SqlType.Text, SqlType.Null],
          CreateState = _ => new JsonGroupState(true, [JsonArgument.Plain, JsonArgument.Plain]),
          WithJsonArguments = flags => _ => new JsonGroupState(true, flags),
        };
      case "any_value":
        Expect(name, types, 1);
        return new AggregateFunction { Name = "any_value", ReturnType = types[0], ArgumentTypes = [types[0]], CreateState = _ => new AnyValueState(types[0]) };
    }
    throw ZoneTreeSqlException.Error($"no such function: {name}");
  }

  static void Expect(string name, SqlType[] types, int count)
  {
    if (types.Length != count)
      throw ZoneTreeSqlException.Error($"wrong number of arguments to function {name}()");
  }
}

sealed class CountState(bool star) : AggregateState
{
  long[] counts = [];

  public override long ResetForReuse()
  {
    Array.Clear(counts);
    return sizeof(long) * (long)counts.Length;
  }

  protected override void Grow(int capacity)
  {
    Array.Resize(ref counts, capacity);
    groupCount = capacity;
  }

  public override void Update(int[] groups, Vector[] arguments, int count)
  {
    var c = counts;
    if (star || !arguments[0].HasNulls)
    {
      for (var i = 0; i < count; ++i)
        ++c[groups[i]];
      return;
    }
    var v = arguments[0];
    for (var i = 0; i < count; ++i)
    {
      if (!v.IsNull(i))
        ++c[groups[i]];
    }
  }

  public override void UpdateUngrouped(int[] groups, Vector[] arguments, int count)
  {
    if (star || !arguments[0].HasNulls)
      counts[0] += count;
    else if (arguments[0].IsConstant)
      counts[0] += arguments[0].Nulls[0] != 0 ? 0 : count;
    else
      counts[0] += Kernels.CountClear(arguments[0].Nulls.AsSpan(0, count));
  }

  public override SqlValue Result(int group) => SqlValue.Integer(group < counts.Length ? counts[group] : 0);

  public override void ResultsInto(int start, int count, Vector target)
  {
    if (target.Type.Physical() != PhysicalType.Int64)
    {
      base.ResultsInto(start, count, target);
      return;
    }
    var stored = Math.Clamp(counts.Length - start, 0, count);
    Array.Copy(counts, start, target.I64, 0, stored);
    Array.Clear(target.I64, stored, count - stored);
    if (target.HasNulls)
      Array.Clear(target.Nulls, 0, count);
  }

  public override void Merge(AggregateState other, int[] sources, int[] targets, int count)
  {
    var o = ((CountState)other).counts;
    for (var i = 0; i < count; ++i)
    {
      if (sources[i] < o.Length)
        counts[targets[i]] += o[sources[i]];
    }
  }
}

sealed class SumIntegerState : AggregateState
{
  long[] sums = [];

  bool[] seen = [];

  public override long ResetForReuse()
  {
    Array.Clear(sums);
    Array.Clear(seen);
    return (sizeof(long) + sizeof(bool)) * (long)sums.Length;
  }

  protected override void Grow(int capacity)
  {
    Array.Resize(ref sums, capacity);
    Array.Resize(ref seen, capacity);
    groupCount = capacity;
  }

  public override void Update(int[] groups, Vector[] arguments, int count)
  {
    var v = arguments[0];
    var data = v.I64;
    var s = sums;
    try
    {
      if (v.IsConstant)
      {
        if (v.IsNull(0))
          return;
        for (var i = 0; i < count; ++i)
        {
          var g = groups[i];
          s[g] = checked(s[g] + data[0]);
          seen[g] = true;
        }
        return;
      }
      for (var i = 0; i < count; ++i)
      {
        if (v.HasNulls && v.Nulls[i] != 0)
          continue;
        var g = groups[i];
        s[g] = checked(s[g] + data[i]);
        seen[g] = true;
      }
    }
    catch (OverflowException)
    {
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Range, "integer overflow");
    }
  }

  public override void UpdateUngrouped(int[] groups, Vector[] arguments, int count)
  {
    var v = arguments[0];
    if (v.IsConstant || !Kernels.TrySumInt64(v.I64.AsSpan(0, count), VectorKernels.Nulls(v, count), ref sums[0], ref seen[0]))
      Update(groups, arguments, count);
  }

  public override SqlValue Result(int group) =>
      group < seen.Length && seen[group] ? SqlValue.Integer(sums[group]) : SqlValue.NullOf(SqlType.Integer);

  public override void ResultsInto(int start, int count, Vector target)
  {
    if (target.Type.Physical() != PhysicalType.Int64)
    {
      base.ResultsInto(start, count, target);
      return;
    }
    CopyResults(sums, seen, start, count, target.I64, target);
  }

  public override void Merge(AggregateState other, int[] sources, int[] targets, int count)
  {
    var o = (SumIntegerState)other;
    try
    {
      for (var i = 0; i < count; ++i)
      {
        var g = sources[i];
        if (g >= o.seen.Length || !o.seen[g])
          continue;
        var t = targets[i];
        sums[t] = checked(sums[t] + o.sums[g]);
        seen[t] = true;
      }
    }
    catch (OverflowException)
    {
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Range, "integer overflow");
    }
  }
}

sealed class SumRealState(bool total) : AggregateState
{
  double[] sums = [];

  // Kahan-Babuska-Neumaier compensation, as SQLite's sum() and total() use.
  double[] compensation = [];

  bool[] seen = [];

  public override long ResetForReuse()
  {
    Array.Clear(sums);
    Array.Clear(compensation);
    Array.Clear(seen);
    return (2 * sizeof(double) + sizeof(bool)) * (long)sums.Length;
  }

  protected override void Grow(int capacity)
  {
    Array.Resize(ref sums, capacity);
    Array.Resize(ref compensation, capacity);
    Array.Resize(ref seen, capacity);
    groupCount = capacity;
  }

  public override void Update(int[] groups, Vector[] arguments, int count)
  {
    var v = arguments[0];
    for (var i = 0; i < count; ++i)
    {
      var r = v.IsConstant ? 0 : i;
      if (v.HasNulls && v.Nulls[r] != 0)
        continue;
      var g = groups[i];
      var x = v.F64[r];
      var s = sums[g];
      var t = s + x;
      if (Math.Abs(s) >= Math.Abs(x))
        compensation[g] += (s - t) + x;
      else
        compensation[g] += (x - t) + s;
      sums[g] = t;
      seen[g] = true;
    }
  }

  public override void UpdateUngrouped(int[] groups, Vector[] arguments, int count)
  {
    var v = arguments[0];
    if (!v.IsConstant && Kernels.TrySumDouble(v.F64.AsSpan(0, count), VectorKernels.Nulls(v, count), ref sums[0], ref compensation[0], out var added))
      seen[0] |= added > 0;
    else
      Update(groups, arguments, count);
  }

  public override SqlValue Result(int group)
  {
    if (group >= seen.Length || !seen[group])
      return total ? SqlValue.Real(0) : SqlValue.NullOf(SqlType.Real);
    return SqlValue.Real(sums[group] + compensation[group]);
  }

  public override void ResultsInto(int start, int count, Vector target)
  {
    if (target.Type.Physical() != PhysicalType.Double)
    {
      base.ResultsInto(start, count, target);
      return;
    }
    for (var r = 0; r < count; ++r)
    {
      var g = start + r;
      var has = g < seen.Length && seen[g];
      if (has || total)
        target.F64[r] = has ? sums[g] + compensation[g] : 0;
      MarkNull(target, r, !has && !total);
    }
  }

  public override void Merge(AggregateState other, int[] sources, int[] targets, int count)
  {
    var o = (SumRealState)other;
    for (var i = 0; i < count; ++i)
    {
      var g = sources[i];
      if (g >= o.seen.Length || !o.seen[g])
        continue;
      var t = targets[i];
      AddCompensated(ref sums[t], ref compensation[t], o.sums[g]);
      compensation[t] += o.compensation[g];
      seen[t] = true;
    }
  }
}

sealed class SumDecimalState(bool average) : AggregateState
{
  decimal[] sums = [];

  long[] counts = [];

  // Values of one scale, such as a DECIMAL(5,2) column's, add as 64-bit mantissas instead of as decimals: a group's
  // total is its sum plus its units at that scale, exact either way. Other values, and units that could overflow,
  // go to the sum. A group that used units adds them in even at zero, so the total keeps their scale.
  long[] units = [];

  bool[] hasUnits = [];

  int unitScale = -1;

  const long UnitLimit = 1L << 62;

  public override long ResetForReuse()
  {
    Array.Clear(sums);
    Array.Clear(counts);
    Array.Clear(units);
    Array.Clear(hasUnits);
    unitScale = -1;
    return (sizeof(decimal) + 2 * sizeof(long) + sizeof(bool)) * (long)sums.Length;
  }

  protected override void Grow(int capacity)
  {
    Array.Resize(ref sums, capacity);
    Array.Resize(ref counts, capacity);
    Array.Resize(ref units, capacity);
    Array.Resize(ref hasUnits, capacity);
    groupCount = capacity;
  }

  public override void Update(int[] groups, Vector[] arguments, int count)
  {
    var v = arguments[0];
    Span<int> bits = stackalloc int[4];
    for (var i = 0; i < count; ++i)
    {
      var r = v.IsConstant ? 0 : i;
      if (v.HasNulls && v.Nulls[r] != 0)
        continue;
      var g = groups[i];
      Add(g, v.Dec[r], bits);
      ++counts[g];
    }
  }

  void Add(int group, decimal value, Span<int> bits)
  {
    decimal.GetBits(value, bits);
    var scale = (bits[3] >> 16) & 0xFF;
    // A mantissa below 2^62 added to units below 2^62 cannot overflow.
    if (bits[2] == 0 && (uint)bits[1] < 1u << 30 && (scale == unitScale || unitScale < 0))
    {
      var current = units[group];
      if (current <= -UnitLimit || current >= UnitLimit)
      {
        sums[group] = AddDecimal(sums[group], ToDecimal(current));
        current = 0;
      }
      unitScale = scale;
      var mantissa = ((long)bits[1] << 32) | (uint)bits[0];
      units[group] = bits[3] < 0 ? current - mantissa : current + mantissa;
      hasUnits[group] = true;
      return;
    }
    sums[group] = AddDecimal(sums[group], value);
  }

  static decimal AddDecimal(decimal left, decimal right)
  {
    try
    {
      return left + right;
    }
    catch (OverflowException e)
    {
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Range, "decimal overflow", e);
    }
  }

  decimal ToDecimal(long value)
  {
    var magnitude = (ulong)Math.Abs(value);
    return new decimal((int)(uint)magnitude, (int)(uint)(magnitude >> 32), 0, value < 0, (byte)unitScale);
  }

  decimal Total(int group) => hasUnits[group] ? AddDecimal(sums[group], ToDecimal(units[group])) : sums[group];

  public override SqlValue Result(int group)
  {
    if (group >= counts.Length || counts[group] == 0)
      return SqlValue.NullOf(SqlType.Decimal);
    var total = Total(group);
    return SqlValue.Decimal(average ? total / counts[group] : total);
  }

  public override void ResultsInto(int start, int count, Vector target)
  {
    if (target.Type.Physical() != PhysicalType.Decimal)
    {
      base.ResultsInto(start, count, target);
      return;
    }
    for (var r = 0; r < count; ++r)
    {
      var g = start + r;
      var has = g < counts.Length && counts[g] != 0;
      if (has)
      {
        var total = Total(g);
        target.Dec[r] = average ? total / counts[g] : total;
      }
      MarkNull(target, r, !has);
    }
  }

  public override void Merge(AggregateState other, int[] sources, int[] targets, int count)
  {
    var o = (SumDecimalState)other;
    for (var i = 0; i < count; ++i)
    {
      var g = sources[i];
      if (g >= o.counts.Length)
        continue;
      var target = targets[i];
      sums[target] = AddDecimal(sums[target], o.Total(g));
      counts[target] += o.counts[g];
    }
  }
}

sealed class AvgState : AggregateState
{
  double[] sums = [];

  double[] compensation = [];

  long[] counts = [];

  public override long ResetForReuse()
  {
    Array.Clear(sums);
    Array.Clear(compensation);
    Array.Clear(counts);
    return (2 * sizeof(double) + sizeof(long)) * (long)sums.Length;
  }

  protected override void Grow(int capacity)
  {
    Array.Resize(ref sums, capacity);
    Array.Resize(ref compensation, capacity);
    Array.Resize(ref counts, capacity);
    groupCount = capacity;
  }

  public override void Update(int[] groups, Vector[] arguments, int count)
  {
    var v = arguments[0];
    for (var i = 0; i < count; ++i)
    {
      var r = v.IsConstant ? 0 : i;
      if (v.HasNulls && v.Nulls[r] != 0)
        continue;
      var g = groups[i];
      var x = v.F64[r];
      var s = sums[g];
      var t = s + x;
      if (Math.Abs(s) >= Math.Abs(x))
        compensation[g] += (s - t) + x;
      else
        compensation[g] += (x - t) + s;
      sums[g] = t;
      ++counts[g];
    }
  }

  public override void UpdateUngrouped(int[] groups, Vector[] arguments, int count)
  {
    var v = arguments[0];
    if (!v.IsConstant && Kernels.TrySumDouble(v.F64.AsSpan(0, count), VectorKernels.Nulls(v, count), ref sums[0], ref compensation[0], out var added))
      counts[0] += added;
    else
      Update(groups, arguments, count);
  }

  public override SqlValue Result(int group)
  {
    if (group >= counts.Length || counts[group] == 0)
      return SqlValue.NullOf(SqlType.Real);
    return SqlValue.Real((sums[group] + compensation[group]) / counts[group]);
  }

  public override void ResultsInto(int start, int count, Vector target)
  {
    if (target.Type.Physical() != PhysicalType.Double)
    {
      base.ResultsInto(start, count, target);
      return;
    }
    for (var r = 0; r < count; ++r)
    {
      var g = start + r;
      var has = g < counts.Length && counts[g] != 0;
      if (has)
        target.F64[r] = (sums[g] + compensation[g]) / counts[g];
      MarkNull(target, r, !has);
    }
  }

  public override void Merge(AggregateState other, int[] sources, int[] targets, int count)
  {
    var o = (AvgState)other;
    for (var i = 0; i < count; ++i)
    {
      var g = sources[i];
      if (g >= o.counts.Length || o.counts[g] == 0)
        continue;
      var t = targets[i];
      AddCompensated(ref sums[t], ref compensation[t], o.sums[g]);
      compensation[t] += o.compensation[g];
      counts[t] += o.counts[g];
    }
  }
}

sealed class MinMaxInt64State(bool isMax, SqlType type) : AggregateState
{
  long[] values = [];

  bool[] seen = [];

  public override long ResetForReuse()
  {
    Array.Clear(seen);
    return (sizeof(long) + sizeof(bool)) * (long)values.Length;
  }

  protected override void Grow(int capacity)
  {
    Array.Resize(ref values, capacity);
    Array.Resize(ref seen, capacity);
    groupCount = capacity;
  }

  public override void Update(int[] groups, Vector[] arguments, int count)
  {
    var v = arguments[0];
    for (var i = 0; i < count; ++i)
    {
      var r = v.IsConstant ? 0 : i;
      if (v.HasNulls && v.Nulls[r] != 0)
        continue;
      var g = groups[i];
      var x = v.I64[r];
      if (!seen[g] || (isMax ? x > values[g] : x < values[g]))
      {
        values[g] = x;
        seen[g] = true;
      }
    }
  }

  public override void UpdateUngrouped(int[] groups, Vector[] arguments, int count)
  {
    var v = arguments[0];
    if (v.IsConstant || !Kernels.TryMinMax(v.I64.AsSpan(0, count), VectorKernels.Nulls(v, count), isMax, out var x, out var any))
    {
      Update(groups, arguments, count);
      return;
    }
    if (any && (!seen[0] || (isMax ? x > values[0] : x < values[0])))
    {
      values[0] = x;
      seen[0] = true;
    }
  }

  public override SqlValue Result(int group) =>
      group < seen.Length && seen[group] ? SqlValue.FromInt64(type, values[group]) : SqlValue.NullOf(type);

  public override void ResultsInto(int start, int count, Vector target)
  {
    if (target.Type.Physical() != PhysicalType.Int64)
    {
      base.ResultsInto(start, count, target);
      return;
    }
    CopyResults(values, seen, start, count, target.I64, target);
  }

  public override void Merge(AggregateState other, int[] sources, int[] targets, int count)
  {
    var o = (MinMaxInt64State)other;
    for (var i = 0; i < count; ++i)
    {
      var g = sources[i];
      if (g >= o.seen.Length || !o.seen[g])
        continue;
      var t = targets[i];
      var x = o.values[g];
      if (!seen[t] || (isMax ? x > values[t] : x < values[t]))
      {
        values[t] = x;
        seen[t] = true;
      }
    }
  }
}

sealed class MinMaxRealState(bool isMax) : AggregateState
{
  double[] values = [];

  bool[] seen = [];

  public override long ResetForReuse()
  {
    Array.Clear(seen);
    return (sizeof(double) + sizeof(bool)) * (long)values.Length;
  }

  protected override void Grow(int capacity)
  {
    Array.Resize(ref values, capacity);
    Array.Resize(ref seen, capacity);
    groupCount = capacity;
  }

  public override void Update(int[] groups, Vector[] arguments, int count)
  {
    var v = arguments[0];
    for (var i = 0; i < count; ++i)
    {
      var r = v.IsConstant ? 0 : i;
      if (v.HasNulls && v.Nulls[r] != 0)
        continue;
      var g = groups[i];
      var x = v.F64[r];
      if (!seen[g] || (isMax ? x > values[g] : x < values[g]))
      {
        values[g] = x;
        seen[g] = true;
      }
    }
  }

  public override void UpdateUngrouped(int[] groups, Vector[] arguments, int count)
  {
    var v = arguments[0];
    if (v.IsConstant || !Kernels.TryMinMax(v.F64.AsSpan(0, count), VectorKernels.Nulls(v, count), isMax, out var x, out var any))
    {
      Update(groups, arguments, count);
      return;
    }
    // The chunk's extreme is never a zero here, so a tie with the kept value is the same bits.
    if (any && (!seen[0] || (isMax ? x > values[0] : x < values[0])))
    {
      values[0] = x;
      seen[0] = true;
    }
  }

  public override SqlValue Result(int group) =>
      group < seen.Length && seen[group] ? SqlValue.Real(values[group]) : SqlValue.NullOf(SqlType.Real);

  public override void ResultsInto(int start, int count, Vector target)
  {
    if (target.Type.Physical() != PhysicalType.Double)
    {
      base.ResultsInto(start, count, target);
      return;
    }
    CopyResults(values, seen, start, count, target.F64, target);
  }

  public override void Merge(AggregateState other, int[] sources, int[] targets, int count)
  {
    var o = (MinMaxRealState)other;
    for (var i = 0; i < count; ++i)
    {
      var g = sources[i];
      if (g >= o.seen.Length || !o.seen[g])
        continue;
      var t = targets[i];
      var x = o.values[g];
      if (!seen[t] || (isMax ? x > values[t] : x < values[t]))
      {
        values[t] = x;
        seen[t] = true;
      }
    }
  }
}

sealed class MinMaxValueState(bool isMax, Collation collation, SqlType type) : AggregateState
{
  SqlValue[] values = [];

  bool[] seen = [];

  protected override void Grow(int capacity)
  {
    Array.Resize(ref values, capacity);
    Array.Resize(ref seen, capacity);
    groupCount = capacity;
  }

  public override void Update(int[] groups, Vector[] arguments, int count)
  {
    var v = arguments[0];
    for (var i = 0; i < count; ++i)
    {
      if (v.IsNull(i))
        continue;
      var g = groups[i];
      var x = v.Get(i);
      if (!seen[g])
      {
        values[g] = x;
        seen[g] = true;
        continue;
      }
      var c = Comparison.Compare(in x, in values[g], collation);
      if (isMax ? c > 0 : c < 0)
        values[g] = x;
    }
  }

  public override SqlValue Result(int group) =>
      group < seen.Length && seen[group] ? values[group] : SqlValue.NullOf(type);

  public override void Merge(AggregateState other, int[] sources, int[] targets, int count)
  {
    var o = (MinMaxValueState)other;
    for (var i = 0; i < count; ++i)
    {
      var g = sources[i];
      if (g >= o.seen.Length || !o.seen[g])
        continue;
      var t = targets[i];
      if (!seen[t])
      {
        values[t] = o.values[g];
        seen[t] = true;
        continue;
      }
      var c = Comparison.Compare(in o.values[g], in values[t], collation);
      if (isMax ? c > 0 : c < 0)
        values[t] = o.values[g];
    }
  }
}

sealed class GroupConcatState : AggregateState
{
  List<byte>[] values = [];

  long held;

  public override long HeldBytes => held;

  protected override void Grow(int capacity)
  {
    Array.Resize(ref values, capacity);
    groupCount = capacity;
  }

  public override void Update(int[] groups, Vector[] arguments, int count)
  {
    var v = arguments[0];
    var separator = arguments.Length > 1 ? arguments[1] : null;
    for (var i = 0; i < count; ++i)
    {
      if (v.IsNull(i))
        continue;
      var g = groups[i];
      var list = values[g];
      var before = list?.Count ?? 0;
      if (list == null)
        values[g] = list = [];
      else
      {
        if (separator == null)
          list.Add((byte)',');
        else if (!separator.IsNull(i))
          list.AddRange(separator.Bytes[separator.IsConstant ? 0 : i].Span);
      }
      var value = v.Bytes[v.IsConstant ? 0 : i];
      list.AddRange(value.Span);
      held += list.Count - before;
    }
  }

  public override SqlValue Result(int group)
  {
    var list = group < values.Length ? values[group] : null;
    return list == null ? SqlValue.NullOf(SqlType.Text) : SqlValue.Text(list.ToArray());
  }

  public override void Merge(AggregateState other, int[] sources, int[] targets, int count) =>
      throw new InvalidOperationException("group_concat depends on its input order and does not merge");
}

// A single built-in MIN/MAX selects the row for every bare result column.
// The key and its payload travel together through filtering, spill and merge.
sealed class ExtremumRowState(bool max, Collation collation, SqlType type, AnyValueState[] columns) : AggregateState
{
  readonly AnyValueState[] payload = columns;
  SqlValue[] keys = [];

  protected override void Grow(int capacity)
  {
    Array.Resize(ref keys, capacity);
    Array.Fill(keys, SqlValue.NullOf(type), groupCount, capacity - groupCount);
    foreach (var column in payload)
      column.EnsureGroups(capacity);
    groupCount = capacity;
  }

  bool Select(int group, in SqlValue candidate)
  {
    ref var current = ref keys[group];
    if (!current.IsNull)
    {
      if (candidate.IsNull)
        return false;
      var order = Comparison.Compare(in candidate, in current, collation);
      if (max ? order <= 0 : order >= 0)
        return false;
    }
    current = candidate;
    return true;
  }

  public override void Update(int[] groups, Vector[] arguments, int count)
  {
    for (var i = 0; i < count; ++i)
    {
      var group = groups[i];
      if (Select(group, arguments[0].Get(i)))
        for (var j = 0; j < payload.Length; ++j)
          payload[j].Select(group, arguments[j + 1].Get(i));
    }
  }

  public override SqlValue Result(int group) =>
      group < keys.Length && !keys[group].IsNull ? keys[group] : SqlValue.NullOf(type);

  public override void Merge(AggregateState other, int[] sources, int[] targets, int count)
  {
    var source = (ExtremumRowState)other;
    for (var i = 0; i < count; ++i)
    {
      var from = sources[i];
      if (from < source.keys.Length && Select(targets[i], source.keys[from]))
        for (var j = 0; j < payload.Length; ++j)
          payload[j].Select(targets[i], source.payload[j].Result(from));
    }
  }
}

sealed class AnyValueState(SqlType type) : AggregateState
{
  public void Select(int group, in SqlValue value)
  {
    values[group] = value;
    seen[group] = true;
  }

  SqlValue[] values = [];

  bool[] seen = [];

  protected override void Grow(int capacity)
  {
    Array.Resize(ref values, capacity);
    Array.Resize(ref seen, capacity);
    groupCount = capacity;
  }

  public override void Update(int[] groups, Vector[] arguments, int count)
  {
    var v = arguments[0];
    for (var i = 0; i < count; ++i)
    {
      var g = groups[i];
      if (seen[g])
        continue;
      values[g] = v.Get(i);
      seen[g] = true;
    }
  }

  public override SqlValue Result(int group) =>
      group < seen.Length && seen[group] ? values[group] : SqlValue.NullOf(type);

  public override void Merge(AggregateState other, int[] sources, int[] targets, int count)
  {
    var o = (AnyValueState)other;
    for (var i = 0; i < count; ++i)
    {
      var g = sources[i];
      var t = targets[i];
      if (seen[t] || g >= o.seen.Length || !o.seen[g])
        continue;
      values[t] = o.values[g];
      seen[t] = true;
    }
  }
}

/// <summary>
/// count(DISTINCT x) and other DISTINCT aggregates: passes each group's first
/// occurrence of a value to the inner state. Text arguments with a collation are told
/// apart by their collated form, as in SQLite; the inner state sees the original value.
/// </summary>
internal sealed class DistinctState(AggregateState inner, SqlType[] types, Collation[] collations, int taggedArgument) : AggregateState
{
  /// <summary>Each group's values, by their collated encoding, with the encoding of the original value.</summary>
  readonly Dictionary<(int, ByteKey), ByteKey> seen = [];

  readonly KeyBuilder builder = new();

  readonly bool collated = collations != null && collations.Any(c => c != Collation.Binary);

  byte[] collateScratch;

  int[] one = new int[1];

  Vector[] single;

  long held;

  public override long HeldBytes => held + inner.HeldBytes;

  protected override void Grow(int capacity)
  {
    inner.EnsureGroups(capacity);
    groupCount = capacity;
  }

  ByteKey Encode(Vector[] arguments, int row, bool collate)
  {
    builder.Clear();
    // Ordering keys travel with the first row but are not part of its identity.
    for (var a = 0; a < types.Length; ++a)
    {
      var v = arguments[a].Get(row);
      // DISTINCT compares the original text. The first occurrence supplies
      // the JSON kind to the aggregate, even if a later arm has the same text.
      if (a == taggedArgument && !v.IsNull)
        v = Json.Untag(v);
      if (collate && types[a] == SqlType.Text && collations[a] != Collation.Binary && !v.IsNull)
        builder.WriteText(Comparison.Collate(v.Span, collations[a], ref collateScratch));
      else
        builder.Write(v, types[a], false);
    }
    return new ByteKey(builder.ToArray());
  }

  // Collated entries retain both the comparison key and the original value.
  long EntryBytes(ByteKey key, ByteKey original) =>
      64L + key.Bytes.Length + (collated ? original.Bytes.Length : 0);

  public override void Update(int[] groups, Vector[] arguments, int count)
  {
    single ??= arguments.Select(a => new Vector(a.Type, 1)).ToArray();
    for (var i = 0; i < count; ++i)
    {
      // The aggregate decides whether NULL contributes. For example,
      // json_group_array(DISTINCT x) retains a single JSON null.
      var key = Encode(arguments, i, collated);
      var group = groups[i];
      if (seen.ContainsKey((group, key)))
        continue;
      var original = collated ? Encode(arguments, i, false) : key;
      seen.Add((group, key), original);
      held += EntryBytes(key, original);
      for (var a = 0; a < arguments.Length; ++a)
        single[a].Set(0, arguments[a].Get(i));
      one[0] = group;
      inner.Update(one, single, 1);
    }
  }

  public override void Finish(ExecContext context) => inner.Finish(context);

  public override SqlValue Result(int group) => inner.Result(group);

  public override void ResultsInto(int start, int count, Vector target) => inner.ResultsInto(start, count, target);

  /// <summary>Adds the other state's distinct values that this one lacks to the inner state.</summary>
  public override void Merge(AggregateState other, int[] sources, int[] targets, int count)
  {
    var o = (DistinctState)other;
    if (count == 0 || o.seen.Count == 0)
      return;
    var map = new Dictionary<int, int>(count);
    for (var i = 0; i < count; ++i)
      map[sources[i]] = targets[i];
    single ??= types.Select(t => new Vector(t, 1)).ToArray();
    foreach (var ((group, key), original) in o.seen)
    {
      if (!map.TryGetValue(group, out var t) || !seen.TryAdd((t, key), original))
        continue;
      held += EntryBytes(key, original);
      var reader = new KeyReader(original.Bytes);
      for (var a = 0; a < types.Length; ++a)
        single[a].Set(0, reader.Read(types[a]));
      one[0] = t;
      inner.Update(one, single, 1);
    }
  }
}

/// <summary>json_group_array and json_group_object: each group's values, in input order.</summary>
sealed class JsonGroupState(bool isObject, JsonArgument[] json) : AggregateState
{
  Json.Node[] values = [];

  long held;

  public override long HeldBytes => held;

  protected override void Grow(int capacity)
  {
    Array.Resize(ref values, capacity);
    groupCount = capacity;
  }

  public override void Update(int[] groups, Vector[] arguments, int count)
  {
    var index = isObject ? 1 : 0;
    for (var i = 0; i < count; ++i)
    {
      var g = groups[i];
      if (isObject && arguments[0].IsNull(i))
        continue;
      var container = values[g] ??= new Json.Node(isObject);
      var key = isObject ? arguments[0].Get(i).ToString() : null;
      var value = arguments[index].Get(i);
      var node = Json.FromSql(value, json[index]);
      container.Children.Add((key, node));
      held += 96L + 2L * (key?.Length ?? 0) + node.PayloadBytes(in value);
    }
  }

  public override SqlValue Result(int group)
  {
    var v = group < values.Length ? values[group] : null;
    return v?.Text() ?? SqlValue.Text(isObject ? "{}" : "[]");
  }

  public override void Merge(AggregateState other, int[] sources, int[] targets, int count) =>
      throw new InvalidOperationException("JSON aggregates depend on their input order and do not merge");
}

/// <summary>Bytes compared by value, for hash sets and dictionaries.</summary>
internal readonly struct ByteKey(byte[] bytes) : IEquatable<ByteKey>
{
  public readonly byte[] Bytes = bytes;

  public bool Equals(ByteKey other) => Bytes.AsSpan().SequenceEqual(other.Bytes);

  public override bool Equals(object obj) => obj is ByteKey k && Equals(k);

  public override int GetHashCode()
  {
    var h = new HashCode();
    h.AddBytes(Bytes);
    return h.ToHashCode();
  }
}
