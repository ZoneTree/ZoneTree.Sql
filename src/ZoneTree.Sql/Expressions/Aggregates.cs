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

  /// <summary>Adds rows [0, count) of the argument vectors to their groups. NULL arguments are skipped by callers that need it.</summary>
  public abstract void Update(int[] groups, Vector[] arguments, int count);

  public abstract SqlValue Result(int group);
}

internal static class Aggregates
{
  static readonly HashSet<string> Names = new(StringComparer.OrdinalIgnoreCase)
  {
    "count", "sum", "total", "avg", "min", "max", "group_concat", "string_agg", "any_value",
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

  public static AggregateFunction Resolve(string name, SqlType[] types, bool star)
  {
    switch (name.ToLowerInvariant())
    {
      case "count":
        if (star || types.Length == 0)
          return new AggregateFunction { Name = "count", ReturnType = SqlType.Integer, ArgumentTypes = [], IsCountStar = true, CreateState = _ => new CountState(true) };
        return new AggregateFunction { Name = "count", ReturnType = SqlType.Integer, ArgumentTypes = [SqlType.Null], CreateState = _ => new CountState(false) };
      case "sum":
        Expect(name, types, 1);
        return types[0] switch
        {
          SqlType.Integer or SqlType.Boolean or SqlType.Null => new AggregateFunction { Name = "sum", ReturnType = SqlType.Integer, ArgumentTypes = [SqlType.Integer], CreateState = _ => new SumIntegerState() },
          SqlType.Real => new AggregateFunction { Name = "sum", ReturnType = SqlType.Real, ArgumentTypes = [SqlType.Real], CreateState = _ => new SumRealState(false) },
          SqlType.Decimal => new AggregateFunction { Name = "sum", ReturnType = SqlType.Decimal, ArgumentTypes = [SqlType.Decimal], CreateState = _ => new SumDecimalState(false) },
          SqlType.Text => new AggregateFunction { Name = "sum", ReturnType = SqlType.Real, ArgumentTypes = [SqlType.Real], CreateState = _ => new SumRealState(false) },
          _ => throw ZoneSqlException.Error($"sum() of {types[0].DeclaredName()} is not supported"),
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
          var isMax = name.Equals("max", StringComparison.OrdinalIgnoreCase);
          var t = types[0];
          if (t.Physical() == PhysicalType.Int64 && t != SqlType.Null)
            return new AggregateFunction { Name = name, ReturnType = t, ArgumentTypes = [t], CreateState = _ => new MinMaxInt64State(isMax, t) };
          if (t == SqlType.Real)
            return new AggregateFunction { Name = name, ReturnType = t, ArgumentTypes = [t], CreateState = _ => new MinMaxRealState(isMax) };
          return new AggregateFunction { Name = name, ReturnType = t, ArgumentTypes = [t], CreateState = c => new MinMaxValueState(isMax, c, t) };
        }
      case "group_concat":
      case "string_agg":
        if (types.Length is < 1 or > 2)
          throw ZoneSqlException.Error($"wrong number of arguments to function {name}()");
        if (name.Equals("string_agg", StringComparison.OrdinalIgnoreCase) && types.Length != 2)
          throw ZoneSqlException.Error("wrong number of arguments to function string_agg()");
        return new AggregateFunction { Name = "group_concat", ReturnType = SqlType.Text, ArgumentTypes = types.Length == 1 ? [SqlType.Text] : [SqlType.Text, SqlType.Text], CreateState = _ => new GroupConcatState() };
      case "any_value":
        Expect(name, types, 1);
        return new AggregateFunction { Name = "any_value", ReturnType = types[0], ArgumentTypes = [types[0]], CreateState = _ => new AnyValueState(types[0]) };
    }
    throw ZoneSqlException.Error($"no such function: {name}");
  }

  static void Expect(string name, SqlType[] types, int count)
  {
    if (types.Length != count)
      throw ZoneSqlException.Error($"wrong number of arguments to function {name}()");
  }
}

sealed class CountState(bool star) : AggregateState
{
  long[] counts = [];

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

  public override SqlValue Result(int group) => SqlValue.Integer(group < counts.Length ? counts[group] : 0);
}

sealed class SumIntegerState : AggregateState
{
  long[] sums = [];

  bool[] seen = [];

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
      throw new ZoneSqlException(ZoneSqlErrorCode.Range, "integer overflow");
    }
  }

  public override SqlValue Result(int group) =>
      group < seen.Length && seen[group] ? SqlValue.Integer(sums[group]) : SqlValue.NullOf(SqlType.Integer);
}

sealed class SumRealState(bool total) : AggregateState
{
  double[] sums = [];

  // Kahan-Babuska-Neumaier compensation, as SQLite's sum() and total() use.
  double[] compensation = [];

  bool[] seen = [];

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

  public override SqlValue Result(int group)
  {
    if (group >= seen.Length || !seen[group])
      return total ? SqlValue.Real(0) : SqlValue.NullOf(SqlType.Real);
    return SqlValue.Real(sums[group] + compensation[group]);
  }
}

sealed class SumDecimalState(bool average) : AggregateState
{
  decimal[] sums = [];

  long[] counts = [];

  protected override void Grow(int capacity)
  {
    Array.Resize(ref sums, capacity);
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
      sums[g] += v.Dec[r];
      ++counts[g];
    }
  }

  public override SqlValue Result(int group)
  {
    if (group >= counts.Length || counts[group] == 0)
      return SqlValue.NullOf(SqlType.Decimal);
    return SqlValue.Decimal(average ? sums[group] / counts[group] : sums[group]);
  }
}

sealed class AvgState : AggregateState
{
  double[] sums = [];

  double[] compensation = [];

  long[] counts = [];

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

  public override SqlValue Result(int group)
  {
    if (group >= counts.Length || counts[group] == 0)
      return SqlValue.NullOf(SqlType.Real);
    return SqlValue.Real((sums[group] + compensation[group]) / counts[group]);
  }
}

sealed class MinMaxInt64State(bool isMax, SqlType type) : AggregateState
{
  long[] values = [];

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

  public override SqlValue Result(int group) =>
      group < seen.Length && seen[group] ? SqlValue.FromInt64(type, values[group]) : SqlValue.NullOf(type);
}

sealed class MinMaxRealState(bool isMax) : AggregateState
{
  double[] values = [];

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

  public override SqlValue Result(int group) =>
      group < seen.Length && seen[group] ? SqlValue.Real(values[group]) : SqlValue.NullOf(SqlType.Real);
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
}

sealed class GroupConcatState : AggregateState
{
  List<byte>[] values = [];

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
      if (list == null)
        values[g] = list = [];
      else
      {
        if (separator == null)
          list.Add((byte)',');
        else if (!separator.IsNull(i))
          list.AddRange(separator.Bytes[separator.IsConstant ? 0 : i].Span);
      }
      list.AddRange(v.Bytes[v.IsConstant ? 0 : i].Span);
    }
  }

  public override SqlValue Result(int group)
  {
    var list = group < values.Length ? values[group] : null;
    return list == null ? SqlValue.NullOf(SqlType.Text) : SqlValue.Text(list.ToArray());
  }
}

sealed class AnyValueState(SqlType type) : AggregateState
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
      var g = groups[i];
      if (seen[g])
        continue;
      values[g] = v.Get(i);
      seen[g] = true;
    }
  }

  public override SqlValue Result(int group) =>
      group < seen.Length && seen[group] ? values[group] : SqlValue.NullOf(type);
}

/// <summary>
/// count(DISTINCT x) and other DISTINCT aggregates: passes each group's first
/// occurrence of a value to the inner state.
/// </summary>
internal sealed class DistinctState(AggregateState inner, SqlType[] types) : AggregateState
{
  readonly HashSet<(int, ByteKey)> seen = [];

  readonly KeyBuilder builder = new();

  int[] one = new int[1];

  Vector[] single;

  protected override void Grow(int capacity)
  {
    inner.EnsureGroups(capacity);
    groupCount = capacity;
  }

  public override void Update(int[] groups, Vector[] arguments, int count)
  {
    single ??= types.Select(t => new Vector(t, 1)).ToArray();
    for (var i = 0; i < count; ++i)
    {
      if (arguments[0].IsNull(i))
        continue;
      builder.Clear();
      for (var a = 0; a < arguments.Length; ++a)
        builder.Write(arguments[a].Get(i), types[a], false);
      if (!seen.Add((groups[i], new ByteKey(builder.ToArray()))))
        continue;
      for (var a = 0; a < arguments.Length; ++a)
        single[a].Set(0, arguments[a].Get(i));
      one[0] = groups[i];
      inner.Update(one, single, 1);
    }
  }

  public override SqlValue Result(int group) => inner.Result(group);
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
