using ZoneTree.Sql.Catalog;
using ZoneTree.Sql.Execution;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Expressions;

/// <summary>Membership against a typed parameter. No expression or parameter slot per element.</summary>
internal sealed class VInParameter : VExpr
{
  readonly VExpr operand;
  readonly int slot;
  readonly bool not;
  readonly Collation collation;
  byte[] scratch;

  public VInParameter(VExpr operand, int slot, bool not, Collation collation)
  {
    this.operand = operand;
    this.slot = slot;
    this.not = not;
    this.collation = collation;
    Type = SqlType.Boolean;
  }

  public override Vector Evaluate(DataChunk input, ExecContext context)
  {
    var list = context.Lists[slot].Value;
    if (list.Count == 0)
    {
      var constant = ConstantResult();
      constant.I64[0] = not ? 1 : 0;
      return constant;
    }
    var v = operand.Evaluate(input, context);
    var count = v.IsConstant ? 1 : input.Count;
    var output = v.IsConstant ? ConstantResult() : Result(count);
    var matches = output.I64.AsSpan(0, count);
    if (list.Data is long[] numbers && list.Count <= VInList.ShortList)
    {
      if (list.Nulls == null)
        Kernels.In(v.I64, numbers, matches);
      else
      {
        Span<long> nonNull = stackalloc long[VInList.ShortList];
        var n = 0;
        for (var i = 0; i < numbers.Length; ++i)
          if (!list.IsNull(i))
            nonNull[n++] = numbers[i];
        Kernels.In(v.I64, nonNull[..n], matches);
      }
    }
    else if (list.Data is int[] ints && ints.Length <= VInList.ShortList)
    {
      Span<long> widened = stackalloc long[VInList.ShortList];
      for (var i = 0; i < ints.Length; ++i)
        widened[i] = ints[i];
      Kernels.In(v.I64, widened[..ints.Length], matches);
    }
    else if (list.Count <= 8)
    {
      for (var i = 0; i < count; ++i)
      {
        matches[i] = 0;
        if (v.IsNull(i))
          continue;
        var x = v.Get(i);
        for (var j = 0; j < list.Count; ++j)
        {
          if (list.IsNull(j))
            continue;
          var y = list.Get(j);
          if (Comparison.Compare(in x, in y, collation) == 0)
          {
            matches[i] = 1;
            break;
          }
        }
      }
    }
    else
    {
      switch (Set(context, in list))
      {
        case HashSet<long> integers: Probe(integers, v.I64, matches); break;
        case HashSet<double> reals: Probe(reals, v.F64, matches); break;
        case HashSet<decimal> decimals: Probe(decimals, v.Dec, matches); break;
        case HashSet<Guid> guids: Probe(guids, v.Guids, matches); break;
        case HashSet<BytesRef> bytes:
          var lookup = bytes.GetAlternateLookup<ReadOnlySpan<byte>>();
          for (var i = 0; i < count; ++i)
            matches[i] = !v.IsNull(i) && lookup.Contains(Comparison.Collate(v.Bytes[i].Span, collation, ref scratch)) ? 1 : 0;
          break;
      }
    }
    if (v.IsConstant)
    {
      if (v.IsNull(0))
        output.SetNull(0);
    }
    else
      VectorKernels.PropagateNulls(v, output, count);
    if (list.Nulls != null)
      for (var i = 0; i < count; ++i)
        if (matches[i] == 0)
          output.SetNull(i);
    if (not)
      Kernels.IsZero(matches, matches);
    return output;
  }

  static void Probe<T>(HashSet<T> set, T[] data, Span<long> matches)
  {
    for (var i = 0; i < matches.Length; ++i)
      matches[i] = set.Contains(data[i]) ? 1 : 0;
  }

  // A set belongs to this execution only. Parallel scans and repeated uses of
  // a slot with the same collation share the immutable set once built.
  object Set(ExecContext context, in SqlList list)
  {
    var sets = context.ListSets ??= [];
    lock (sets)
    {
      var key = (slot, collation);
      if (sets.TryGetValue(key, out var set))
        return set;
      context.Memory?.Reserve((long)list.Count * 32);
      set = list.Data switch
      {
        long[] a => Build(a, list, context),
        int[] a => BuildIntegers(a, context),
        double[] a => Build(a, list, context),
        decimal[] a => Build(a, list, context),
        Guid[] a => Build(a, list, context),
        _ => BuildBytes(list, context),
      };
      sets.Add(key, set);
      return set;
    }
  }

  static HashSet<long> BuildIntegers(int[] data, ExecContext context)
  {
    var set = new HashSet<long>(data.Length);
    for (var i = 0; i < data.Length; ++i)
    {
      if ((i & 2047) == 0)
        context.CheckCancellation();
      set.Add(data[i]);
    }
    return set;
  }

  static HashSet<T> Build<T>(T[] data, in SqlList list, ExecContext context)
  {
    var set = new HashSet<T>(data.Length);
    for (var i = 0; i < data.Length; ++i)
    {
      if ((i & 2047) == 0)
        context.CheckCancellation();
      if (!list.IsNull(i))
        set.Add(data[i]);
    }
    return set;
  }

  sealed class ByteSlices : IEqualityComparer<BytesRef>, IAlternateEqualityComparer<ReadOnlySpan<byte>, BytesRef>
  {
    internal static readonly ByteSlices Instance = new();

    public bool Equals(BytesRef x, BytesRef y) => x.Span.SequenceEqual(y.Span);
    public int GetHashCode(BytesRef obj) => ByteKeyComparer.Hash(obj.Span);
    public bool Equals(ReadOnlySpan<byte> key, BytesRef entry) => key.SequenceEqual(entry.Span);
    public int GetHashCode(ReadOnlySpan<byte> key) => ByteKeyComparer.Hash(key);
    public BytesRef Create(ReadOnlySpan<byte> key) => new(key.ToArray());
  }

  HashSet<BytesRef> BuildBytes(in SqlList list, ExecContext context)
  {
    var data = (BytesRef[])list.Data;
    var set = new HashSet<BytesRef>(data.Length, ByteSlices.Instance);
    var lookup = set.GetAlternateLookup<ReadOnlySpan<byte>>();
    for (var i = 0; i < data.Length; ++i)
    {
      if ((i & 2047) == 0)
        context.CheckCancellation();
      if (list.IsNull(i))
        continue;
      if (collation == Collation.Binary)
      {
        set.Add(data[i]);
        continue;
      }
      var bytes = Comparison.Collate(data[i].Span, collation, ref scratch);
      context.Memory?.Reserve(bytes.Length);
      lookup.Add(bytes);
    }
    return set;
  }
}
