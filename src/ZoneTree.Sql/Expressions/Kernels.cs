using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace ZoneTree.Sql.Expressions;

/// <summary>How a kernel reads an operand: one value per row, or one value for every row.</summary>
internal interface IOperand
{
  static abstract bool IsConstant { get; }
}

/// <summary>An operand with a value per row.</summary>
internal readonly struct RowsOperand : IOperand
{
  public static bool IsConstant => false;
}

/// <summary>An operand whose value at index 0 stands for every row.</summary>
internal readonly struct ConstantOperand : IOperand
{
  public static bool IsConstant => true;
}

/// <summary>
/// SIMD kernels for the vectorized executor, each with a scalar loop that gives the same
/// result.
/// </summary>
/// <remarks>
/// <para>
/// The kernels are written over System.Numerics.Vector&lt;T&gt;, which the JIT and NativeAOT
/// compile to the widest vectors the hardware runs well: 256 bits with AVX2, 128 with SSE or
/// Arm's AdvSimd. One body therefore serves every machine, with no code generated at run
/// time. A tail shorter than a vector takes the scalar loop, and so does everything on
/// hardware without SIMD.
/// </para>
/// <para>
/// Results are those of the scalar loops. Integer kernels detect overflow per lane and hand
/// the chunk back to the row-by-row code, which raises the error it always raised. Double
/// comparisons check for NaN, which double.CompareTo orders below every number and SIMD
/// compares do not. Double sums run four compensated lanes on every machine, scalar or not
/// (TrySumDouble). Kernels read only values: callers keep NULLs apart, because the values
/// under a NULL are whatever the vector held before.
/// </para>
/// </remarks>
internal static class Kernels
{
  /// <summary>
  /// Makes every kernel take its scalar loop, even where SIMD is hardware accelerated: tests
  /// set it to check the fallbacks against the vector paths, and the sqllogictest runner sets
  /// it for ZTSQL_SIMD=0.
  /// </summary>
  internal static bool ForceScalar;

  /// <summary>Whether the kernels take their vector paths.</summary>
  public static bool UseVectors
  {
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    get => Vector.IsHardwareAccelerated && !ForceScalar;
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  static uint MostSignificantBits(Vector<long> v)
  {
    if (Vector<byte>.Count == 32)
      return Vector256.ExtractMostSignificantBits(v.AsVector256());
    if (Vector<byte>.Count == 16)
      return Vector128.ExtractMostSignificantBits(v.AsVector128());
    return (uint)Vector512.ExtractMostSignificantBits(v.AsVector512());
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  static ulong MostSignificantBits(Vector<byte> v)
  {
    if (Vector<byte>.Count == 32)
      return Vector256.ExtractMostSignificantBits(v.AsVector256());
    if (Vector<byte>.Count == 16)
      return Vector128.ExtractMostSignificantBits(v.AsVector128());
    return Vector512.ExtractMostSignificantBits(v.AsVector512());
  }

  /// <summary>
  /// The masks of eight Int64 lanes from a mask of bytes (all bits set or clear), by
  /// sign-extending widening: the first covers bytes [0, n/8), the next [n/8, n/4), and so on.
  /// </summary>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  static void Widen(Vector<sbyte> mask, out Vector<long> l0, out Vector<long> l1, out Vector<long> l2, out Vector<long> l3,
      out Vector<long> l4, out Vector<long> l5, out Vector<long> l6, out Vector<long> l7)
  {
    Vector.Widen(mask, out var s0, out var s1);
    Vector.Widen(s0, out var i0, out var i1);
    Vector.Widen(s1, out var i2, out var i3);
    Vector.Widen(i0, out l0, out l1);
    Vector.Widen(i1, out l2, out l3);
    Vector.Widen(i2, out l4, out l5);
    Vector.Widen(i3, out l6, out l7);
  }

  static byte[] zeros = new byte[Execution.DataChunk.DefaultCapacity];

  /// <summary>
  /// n zero bytes: the NULLs of a vector without any, for kernels that read two vectors' NULLs.
  /// The array is only ever read, so threads may share it and race to grow it.
  /// </summary>
  public static ReadOnlySpan<byte> Zeros(int n)
  {
    var z = zeros;
    if (z.Length < n)
      zeros = z = new byte[n];
    return z.AsSpan(0, n);
  }

  // ───────────────────────────── Comparisons ─────────────────────────────

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  static Vector<long> Test<TOp>(Vector<long> a, Vector<long> b) where TOp : struct, ICompareOp
  {
    // Compare masks are -1 or 0: negated, or added to 1 for the complement, they are 1 or 0.
    if (typeof(TOp) == typeof(EqualOp))
      return -Vector.Equals(a, b);
    if (typeof(TOp) == typeof(NotEqualOp))
      return Vector<long>.One + Vector.Equals(a, b);
    if (typeof(TOp) == typeof(LessOp))
      return -Vector.LessThan(a, b);
    if (typeof(TOp) == typeof(LessOrEqualOp))
      return Vector<long>.One + Vector.GreaterThan(a, b);
    if (typeof(TOp) == typeof(GreaterOp))
      return -Vector.GreaterThan(a, b);
    if (typeof(TOp) == typeof(GreaterOrEqualOp))
      return Vector<long>.One + Vector.LessThan(a, b);
    throw new UnreachableException();
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  static Vector<long> Test<TOp>(Vector<double> a, Vector<double> b) where TOp : struct, ICompareOp
  {
    if (typeof(TOp) == typeof(EqualOp))
      return -Vector.Equals(a, b);
    if (typeof(TOp) == typeof(NotEqualOp))
      return Vector<long>.One + Vector.Equals(a, b);
    if (typeof(TOp) == typeof(LessOp))
      return -Vector.LessThan(a, b);
    if (typeof(TOp) == typeof(LessOrEqualOp))
      return -Vector.LessThanOrEqual(a, b);
    if (typeof(TOp) == typeof(GreaterOp))
      return -Vector.GreaterThan(a, b);
    if (typeof(TOp) == typeof(GreaterOrEqualOp))
      return -Vector.GreaterThanOrEqual(a, b);
    throw new UnreachableException();
  }

  /// <summary>
  /// result[i] = left op right, 1 or 0, for result.Length rows. An operand of kind
  /// ConstantOperand holds its value at index 0.
  /// </summary>
  public static void Compare<TOp, TLeft, TRight>(ReadOnlySpan<long> left, ReadOnlySpan<long> right, Span<long> result)
      where TOp : struct, ICompareOp where TLeft : struct, IOperand where TRight : struct, IOperand
  {
    var n = result.Length;
    left = TLeft.IsConstant ? left[..1] : left[..n];
    right = TRight.IsConstant ? right[..1] : right[..n];
    var i = 0;
    if (UseVectors)
    {
      ref var l = ref MemoryMarshal.GetReference(left);
      ref var r = ref MemoryMarshal.GetReference(right);
      ref var o = ref MemoryMarshal.GetReference(result);
      var lc = TLeft.IsConstant ? new Vector<long>(left[0]) : default;
      var rc = TRight.IsConstant ? new Vector<long>(right[0]) : default;
      for (; i <= n - Vector<long>.Count; i += Vector<long>.Count)
      {
        var a = TLeft.IsConstant ? lc : Vector.LoadUnsafe(ref l, (nuint)i);
        var b = TRight.IsConstant ? rc : Vector.LoadUnsafe(ref r, (nuint)i);
        Test<TOp>(a, b).StoreUnsafe(ref o, (nuint)i);
      }
    }
    for (; i < n; ++i)
      result[i] = TOp.Test(left[TLeft.IsConstant ? 0 : i].CompareTo(right[TRight.IsConstant ? 0 : i])) ? 1 : 0;
  }

  /// <summary>
  /// result[i] = left op right, 1 or 0, by double.CompareTo. A NaN anywhere sends the
  /// rows to the scalar loop: IEEE compares do not order it as CompareTo does.
  /// </summary>
  public static void Compare<TOp, TLeft, TRight>(ReadOnlySpan<double> left, ReadOnlySpan<double> right, Span<long> result)
      where TOp : struct, ICompareOp where TLeft : struct, IOperand where TRight : struct, IOperand
  {
    var n = result.Length;
    left = TLeft.IsConstant ? left[..1] : left[..n];
    right = TRight.IsConstant ? right[..1] : right[..n];
    var i = 0;
    if (UseVectors && !(TLeft.IsConstant && double.IsNaN(left[0])) && !(TRight.IsConstant && double.IsNaN(right[0])))
    {
      ref var l = ref MemoryMarshal.GetReference(left);
      ref var r = ref MemoryMarshal.GetReference(right);
      ref var o = ref MemoryMarshal.GetReference(result);
      var lc = TLeft.IsConstant ? new Vector<double>(left[0]) : default;
      var rc = TRight.IsConstant ? new Vector<double>(right[0]) : default;
      var ordered = Vector<long>.AllBitsSet;
      for (; i <= n - Vector<double>.Count; i += Vector<double>.Count)
      {
        var a = TLeft.IsConstant ? lc : Vector.LoadUnsafe(ref l, (nuint)i);
        var b = TRight.IsConstant ? rc : Vector.LoadUnsafe(ref r, (nuint)i);
        if (!TLeft.IsConstant)
          ordered &= Vector.Equals(a, a);
        if (!TRight.IsConstant)
          ordered &= Vector.Equals(b, b);
        Test<TOp>(a, b).StoreUnsafe(ref o, (nuint)i);
      }
      if (ordered != Vector<long>.AllBitsSet)
        i = 0;
    }
    for (; i < n; ++i)
      result[i] = TOp.Test(left[TLeft.IsConstant ? 0 : i].CompareTo(right[TRight.IsConstant ? 0 : i])) ? 1 : 0;
  }

  /// <summary>
  /// result[i] = low op1 x[i] op2 high as 1 or 0: x &gt;= low AND x &lt;= high and the other
  /// ranges, with TLow one of GreaterOp and GreaterOrEqualOp and THigh one of LessOp and
  /// LessOrEqualOp.
  /// </summary>
  public static void Range<TLow, THigh>(ReadOnlySpan<long> x, long low, long high, Span<long> result)
      where TLow : struct, ICompareOp where THigh : struct, ICompareOp
  {
    var n = result.Length;
    x = x[..n];
    var i = 0;
    if (UseVectors)
    {
      ref var s = ref MemoryMarshal.GetReference(x);
      ref var o = ref MemoryMarshal.GetReference(result);
      var lo = new Vector<long>(low);
      var hi = new Vector<long>(high);
      for (; i <= n - Vector<long>.Count; i += Vector<long>.Count)
      {
        var v = Vector.LoadUnsafe(ref s, (nuint)i);
        (Test<TLow>(v, lo) & Test<THigh>(v, hi)).StoreUnsafe(ref o, (nuint)i);
      }
    }
    for (; i < n; ++i)
      result[i] = TLow.Test(x[i].CompareTo(low)) && THigh.Test(x[i].CompareTo(high)) ? 1 : 0;
  }

  /// <summary>The range test over doubles, with the NaN check of Compare.</summary>
  public static void Range<TLow, THigh>(ReadOnlySpan<double> x, double low, double high, Span<long> result)
      where TLow : struct, ICompareOp where THigh : struct, ICompareOp
  {
    var n = result.Length;
    x = x[..n];
    var i = 0;
    if (UseVectors && !double.IsNaN(low) && !double.IsNaN(high))
    {
      ref var s = ref MemoryMarshal.GetReference(x);
      ref var o = ref MemoryMarshal.GetReference(result);
      var lo = new Vector<double>(low);
      var hi = new Vector<double>(high);
      var ordered = Vector<long>.AllBitsSet;
      for (; i <= n - Vector<double>.Count; i += Vector<double>.Count)
      {
        var v = Vector.LoadUnsafe(ref s, (nuint)i);
        ordered &= Vector.Equals(v, v);
        (Test<TLow>(v, lo) & Test<THigh>(v, hi)).StoreUnsafe(ref o, (nuint)i);
      }
      if (ordered != Vector<long>.AllBitsSet)
        i = 0;
    }
    for (; i < n; ++i)
      result[i] = TLow.Test(x[i].CompareTo(low)) && THigh.Test(x[i].CompareTo(high)) ? 1 : 0;
  }

  /// <summary>result[i] = 1 when x[i] is one of the values, else 0. For short lists: a compare per value.</summary>
  public static void In(ReadOnlySpan<long> x, ReadOnlySpan<long> values, Span<long> result)
  {
    var n = result.Length;
    x = x[..n];
    var i = 0;
    if (UseVectors && values.Length > 0)
    {
      ref var s = ref MemoryMarshal.GetReference(x);
      ref var o = ref MemoryMarshal.GetReference(result);
      for (; i <= n - Vector<long>.Count; i += Vector<long>.Count)
      {
        var v = Vector.LoadUnsafe(ref s, (nuint)i);
        var found = Vector<long>.Zero;
        foreach (var value in values)
          found |= Vector.Equals(v, new Vector<long>(value));
        (-found).StoreUnsafe(ref o, (nuint)i);
      }
    }
    for (; i < n; ++i)
      result[i] = values.Contains(x[i]) ? 1 : 0;
  }

  // ───────────────────────────── NULLs and logic ─────────────────────────────

  /// <summary>result[i] = a[i] | b[i]; returns whether any result byte is set.</summary>
  public static bool Or(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, Span<byte> result)
  {
    var n = result.Length;
    a = a[..n];
    b = b[..n];
    var i = 0;
    var any = 0;
    if (UseVectors)
    {
      ref var x = ref MemoryMarshal.GetReference(a);
      ref var y = ref MemoryMarshal.GetReference(b);
      ref var o = ref MemoryMarshal.GetReference(result);
      var acc = Vector<byte>.Zero;
      for (; i <= n - Vector<byte>.Count; i += Vector<byte>.Count)
      {
        var v = Vector.LoadUnsafe(ref x, (nuint)i) | Vector.LoadUnsafe(ref y, (nuint)i);
        v.StoreUnsafe(ref o, (nuint)i);
        acc |= v;
      }
      if (acc != Vector<byte>.Zero)
        any = 1;
    }
    for (; i < n; ++i)
    {
      var v = a[i] | b[i];
      result[i] = (byte)v;
      any |= v;
    }
    return any != 0;
  }

  /// <summary>result[i] = 1 when a[i] and b[i] are both nonzero, else 0: AND without NULLs.</summary>
  public static void And(ReadOnlySpan<long> a, ReadOnlySpan<long> b, Span<long> result)
  {
    var n = result.Length;
    a = a[..n];
    b = b[..n];
    var i = 0;
    if (UseVectors)
    {
      ref var x = ref MemoryMarshal.GetReference(a);
      ref var y = ref MemoryMarshal.GetReference(b);
      ref var o = ref MemoryMarshal.GetReference(result);
      for (; i <= n - Vector<long>.Count; i += Vector<long>.Count)
      {
        var zero = Vector.Equals(Vector.LoadUnsafe(ref x, (nuint)i), Vector<long>.Zero) | Vector.Equals(Vector.LoadUnsafe(ref y, (nuint)i), Vector<long>.Zero);
        (Vector<long>.One + zero).StoreUnsafe(ref o, (nuint)i);
      }
    }
    for (; i < n; ++i)
      result[i] = (a[i] != 0) & (b[i] != 0) ? 1 : 0;
  }

  /// <summary>result[i] = 1 when a[i] or b[i] is nonzero, else 0: OR without NULLs.</summary>
  public static void Or(ReadOnlySpan<long> a, ReadOnlySpan<long> b, Span<long> result)
  {
    var n = result.Length;
    a = a[..n];
    b = b[..n];
    var i = 0;
    if (UseVectors)
    {
      ref var x = ref MemoryMarshal.GetReference(a);
      ref var y = ref MemoryMarshal.GetReference(b);
      ref var o = ref MemoryMarshal.GetReference(result);
      for (; i <= n - Vector<long>.Count; i += Vector<long>.Count)
      {
        var zero = Vector.Equals(Vector.LoadUnsafe(ref x, (nuint)i), Vector<long>.Zero) & Vector.Equals(Vector.LoadUnsafe(ref y, (nuint)i), Vector<long>.Zero);
        (Vector<long>.One + zero).StoreUnsafe(ref o, (nuint)i);
      }
    }
    for (; i < n; ++i)
      result[i] = (a[i] != 0) | (b[i] != 0) ? 1 : 0;
  }

  /// <summary>result[i] = 1 when a[i] is zero, else 0: NOT. result may be a itself.</summary>
  public static void IsZero(ReadOnlySpan<long> a, Span<long> result)
  {
    var n = result.Length;
    a = a[..n];
    var i = 0;
    if (UseVectors)
    {
      ref var x = ref MemoryMarshal.GetReference(a);
      ref var o = ref MemoryMarshal.GetReference(result);
      for (; i <= n - Vector<long>.Count; i += Vector<long>.Count)
        (-Vector.Equals(Vector.LoadUnsafe(ref x, (nuint)i), Vector<long>.Zero)).StoreUnsafe(ref o, (nuint)i);
    }
    for (; i < n; ++i)
      result[i] = a[i] == 0 ? 1 : 0;
  }

  /// <summary>result[i] = 1 when a[i] is nonzero, else 0: an integer as a truth value.</summary>
  public static void IsNonZero(ReadOnlySpan<long> a, Span<long> result)
  {
    var n = result.Length;
    a = a[..n];
    var i = 0;
    if (UseVectors)
    {
      ref var x = ref MemoryMarshal.GetReference(a);
      ref var o = ref MemoryMarshal.GetReference(result);
      for (; i <= n - Vector<long>.Count; i += Vector<long>.Count)
        (Vector<long>.One + Vector.Equals(Vector.LoadUnsafe(ref x, (nuint)i), Vector<long>.Zero)).StoreUnsafe(ref o, (nuint)i);
    }
    for (; i < n; ++i)
      result[i] = a[i] != 0 ? 1 : 0;
  }

  /// <summary>
  /// SQL's AND over truth values with NULLs: false when either side is false, else NULL when
  /// either is NULL, else true. NULL rows get value 1. Returns whether any row is NULL.
  /// </summary>
  public static bool And(ReadOnlySpan<long> a, ReadOnlySpan<byte> aNulls, ReadOnlySpan<long> b, ReadOnlySpan<byte> bNulls, Span<long> result, Span<byte> resultNulls)
  {
    var n = result.Length;
    a = a[..n];
    b = b[..n];
    aNulls = aNulls[..n];
    bNulls = bNulls[..n];
    resultNulls = resultNulls[..n];
    var i = 0;
    var any = false;
    if (UseVectors)
    {
      ref var x = ref MemoryMarshal.GetReference(a);
      ref var y = ref MemoryMarshal.GetReference(b);
      ref var xn = ref MemoryMarshal.GetReference(aNulls);
      ref var yn = ref MemoryMarshal.GetReference(bNulls);
      ref var o = ref MemoryMarshal.GetReference(result);
      ref var on = ref MemoryMarshal.GetReference(resultNulls);
      var acc = Vector<byte>.Zero;
      for (; i <= n - Vector<byte>.Count; i += Vector<byte>.Count)
      {
        // Per row: value = (a or a NULL) and (b or b NULL); NULL = (a NULL or b NULL) and value.
        var xNull = ~Vector.Equals(Vector.LoadUnsafe(ref xn, (nuint)i), Vector<byte>.Zero);
        var yNull = ~Vector.Equals(Vector.LoadUnsafe(ref yn, (nuint)i), Vector<byte>.Zero);
        var xTrue = TruthBytes(ref x, i) | xNull;
        var yTrue = TruthBytes(ref y, i) | yNull;
        var value = xTrue & yTrue;
        var isNull = (xNull | yNull) & value;
        StoreOnes(value, ref o, i);
        (isNull & Vector<byte>.One).StoreUnsafe(ref on, (nuint)i);
        acc |= isNull;
      }
      any = acc != Vector<byte>.Zero;
    }
    for (; i < n; ++i)
    {
      var xNull = aNulls[i] != 0;
      var yNull = bNulls[i] != 0;
      var value = ((a[i] != 0) | xNull) & ((b[i] != 0) | yNull);
      var isNull = (xNull | yNull) & value;
      result[i] = value ? 1 : 0;
      resultNulls[i] = isNull ? (byte)1 : (byte)0;
      any |= isNull;
    }
    return any;
  }

  /// <summary>
  /// SQL's OR over truth values with NULLs: true when either side is true, else NULL when
  /// either is NULL, else false. NULL rows get value 0. Returns whether any row is NULL.
  /// </summary>
  public static bool Or(ReadOnlySpan<long> a, ReadOnlySpan<byte> aNulls, ReadOnlySpan<long> b, ReadOnlySpan<byte> bNulls, Span<long> result, Span<byte> resultNulls)
  {
    var n = result.Length;
    a = a[..n];
    b = b[..n];
    aNulls = aNulls[..n];
    bNulls = bNulls[..n];
    resultNulls = resultNulls[..n];
    var i = 0;
    var any = false;
    if (UseVectors)
    {
      ref var x = ref MemoryMarshal.GetReference(a);
      ref var y = ref MemoryMarshal.GetReference(b);
      ref var xn = ref MemoryMarshal.GetReference(aNulls);
      ref var yn = ref MemoryMarshal.GetReference(bNulls);
      ref var o = ref MemoryMarshal.GetReference(result);
      ref var on = ref MemoryMarshal.GetReference(resultNulls);
      var acc = Vector<byte>.Zero;
      for (; i <= n - Vector<byte>.Count; i += Vector<byte>.Count)
      {
        // Per row: value = (a and not a NULL) or (b and not b NULL); NULL = (a NULL or b NULL) and not value.
        var xNull = ~Vector.Equals(Vector.LoadUnsafe(ref xn, (nuint)i), Vector<byte>.Zero);
        var yNull = ~Vector.Equals(Vector.LoadUnsafe(ref yn, (nuint)i), Vector<byte>.Zero);
        var value = Vector.AndNot(TruthBytes(ref x, i), xNull) | Vector.AndNot(TruthBytes(ref y, i), yNull);
        var isNull = Vector.AndNot(xNull | yNull, value);
        StoreOnes(value, ref o, i);
        (isNull & Vector<byte>.One).StoreUnsafe(ref on, (nuint)i);
        acc |= isNull;
      }
      any = acc != Vector<byte>.Zero;
    }
    for (; i < n; ++i)
    {
      var xNull = aNulls[i] != 0;
      var yNull = bNulls[i] != 0;
      var value = ((a[i] != 0) & !xNull) | ((b[i] != 0) & !yNull);
      var isNull = (xNull | yNull) & !value;
      result[i] = value ? 1 : 0;
      resultNulls[i] = isNull ? (byte)1 : (byte)0;
      any |= isNull;
    }
    return any;
  }

  /// <summary>
  /// A byte mask, all bits set where the value is nonzero, for the Vector&lt;byte&gt;.Count
  /// Int64 values from i on: eight vectors of compares, narrowed.
  /// </summary>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  static Vector<byte> TruthBytes(ref long values, int i)
  {
    var c = Vector<long>.Count;
    var m0 = Vector.Equals(Vector.LoadUnsafe(ref values, (nuint)i), Vector<long>.Zero);
    var m1 = Vector.Equals(Vector.LoadUnsafe(ref values, (nuint)(i + c)), Vector<long>.Zero);
    var m2 = Vector.Equals(Vector.LoadUnsafe(ref values, (nuint)(i + 2 * c)), Vector<long>.Zero);
    var m3 = Vector.Equals(Vector.LoadUnsafe(ref values, (nuint)(i + 3 * c)), Vector<long>.Zero);
    var m4 = Vector.Equals(Vector.LoadUnsafe(ref values, (nuint)(i + 4 * c)), Vector<long>.Zero);
    var m5 = Vector.Equals(Vector.LoadUnsafe(ref values, (nuint)(i + 5 * c)), Vector<long>.Zero);
    var m6 = Vector.Equals(Vector.LoadUnsafe(ref values, (nuint)(i + 6 * c)), Vector<long>.Zero);
    var m7 = Vector.Equals(Vector.LoadUnsafe(ref values, (nuint)(i + 7 * c)), Vector<long>.Zero);
    // Narrowing keeps the low half of each lane, so all-ones and zero lanes stay so.
    var zero = Vector.Narrow(
        Vector.Narrow(Vector.Narrow(m0, m1), Vector.Narrow(m2, m3)),
        Vector.Narrow(Vector.Narrow(m4, m5), Vector.Narrow(m6, m7)));
    return ~Vector.AsVectorByte(zero);
  }

  /// <summary>Stores 1 or 0 as Int64 values from i on, for each byte of a mask (all bits set or clear).</summary>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  static void StoreOnes(Vector<byte> mask, ref long destination, int i)
  {
    var c = Vector<long>.Count;
    Widen(Vector.AsVectorSByte(mask), out var l0, out var l1, out var l2, out var l3, out var l4, out var l5, out var l6, out var l7);
    (-l0).StoreUnsafe(ref destination, (nuint)i);
    (-l1).StoreUnsafe(ref destination, (nuint)(i + c));
    (-l2).StoreUnsafe(ref destination, (nuint)(i + 2 * c));
    (-l3).StoreUnsafe(ref destination, (nuint)(i + 3 * c));
    (-l4).StoreUnsafe(ref destination, (nuint)(i + 4 * c));
    (-l5).StoreUnsafe(ref destination, (nuint)(i + 5 * c));
    (-l6).StoreUnsafe(ref destination, (nuint)(i + 6 * c));
    (-l7).StoreUnsafe(ref destination, (nuint)(i + 7 * c));
  }

  /// <summary>result[i] = 1 where nulls[i] is set (or clear, when not), else 0: IS NULL and IS NOT NULL.</summary>
  public static void NullTest(ReadOnlySpan<byte> nulls, bool not, Span<long> result)
  {
    var n = result.Length;
    nulls = nulls[..n];
    var i = 0;
    if (UseVectors)
    {
      ref var s = ref MemoryMarshal.GetReference(nulls);
      ref var o = ref MemoryMarshal.GetReference(result);
      for (; i <= n - Vector<byte>.Count; i += Vector<byte>.Count)
      {
        var clear = Vector.Equals(Vector.LoadUnsafe(ref s, (nuint)i), Vector<byte>.Zero);
        StoreOnes(not ? clear : ~clear, ref o, i);
      }
    }
    for (; i < n; ++i)
      result[i] = (nulls[i] != 0) != not ? 1 : 0;
  }

  // ───────────────────────────── Selections ─────────────────────────────

  /// <summary>For each nibble of a selection mask, the positions of its set bits, ascending, four ints apiece.</summary>
  static readonly int[] CompactTable = BuildCompactTable();

  static int[] BuildCompactTable()
  {
    var table = new int[16 * 4];
    for (var mask = 0; mask < 16; ++mask)
    {
      var c = 0;
      for (var bit = 0; bit < 4; ++bit)
      {
        if ((mask & (1 << bit)) != 0)
          table[mask * 4 + c++] = bit;
      }
    }
    return table;
  }

  /// <summary>
  /// Writes the indexes of the rows whose mask value is nonzero and that are not NULL, in
  /// order, and returns their count. nulls is empty when no row is NULL. selection needs room
  /// for mask.Length indexes.
  /// </summary>
  public static int SelectTrue(ReadOnlySpan<long> mask, ReadOnlySpan<byte> nulls, Span<int> selection)
  {
    var n = mask.Length;
    var hasNulls = !nulls.IsEmpty;
    if (hasNulls)
      nulls = nulls[..n];
    selection = selection[..n];
    var count = 0;
    var i = 0;
    if (UseVectors && Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian)
    {
      ref var m = ref MemoryMarshal.GetReference(mask);
      ref var nb = ref MemoryMarshal.GetReference(nulls);
      ref var sel = ref MemoryMarshal.GetReference(selection);
      ref var table = ref MemoryMarshal.GetArrayDataReference(CompactTable);
      // Eight rows at a time: a bit per row, then two four-row stores of indexes from a table.
      // A store writes four ints at the count so far, which is at most the rows before it,
      // so it stays inside the first n entries.
      for (; i <= n - 8; i += 8)
      {
        uint zero = 0;
        for (var k = 0; k < 8; k += Vector<long>.Count)
          zero |= MostSignificantBits(Vector.Equals(Vector.LoadUnsafe(ref m, (nuint)(i + k)), Vector<long>.Zero)) << k;
        var keep = ~zero & 0xFF;
        if (hasNulls)
          keep &= NullBits(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref nb, i)));
        var low = keep & 0xF;
        var high = keep >> 4;
        (Vector128.Create(i) + Vector128.LoadUnsafe(ref table, low * 4)).StoreUnsafe(ref sel, (nuint)count);
        count += BitOperations.PopCount(low);
        (Vector128.Create(i + 4) + Vector128.LoadUnsafe(ref table, high * 4)).StoreUnsafe(ref sel, (nuint)count);
        count += BitOperations.PopCount(high);
      }
    }
    // Branch-free: every row writes its index, and only selected rows advance the count.
    if (hasNulls)
    {
      for (; i < n; ++i)
      {
        selection[count] = i;
        count += (mask[i] != 0) & (nulls[i] == 0) ? 1 : 0;
      }
    }
    else
    {
      for (; i < n; ++i)
      {
        selection[count] = i;
        count += mask[i] != 0 ? 1 : 0;
      }
    }
    return count;
  }

  /// <summary>Of eight NULL bytes read little-endian, a bit per byte that is zero (not NULL).</summary>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  static uint NullBits(ulong bytes)
  {
    // The high bit of each byte that is nonzero, then gathered into the top byte by a
    // multiply whose partial products never meet: bit 8k lands on 56 + k.
    var set = (((bytes & 0x7F7F7F7F7F7F7F7FUL) + 0x7F7F7F7F7F7F7F7FUL) | bytes) & 0x8080808080808080UL;
    var bits = (uint)(((set >> 7) * 0x0102040810204080UL) >> 56);
    return ~bits & 0xFF;
  }

  // ───────────────────────────── Arithmetic ─────────────────────────────

  /// <summary>Whether TryBinary has a vector path for the operator.</summary>
  public static bool HasVectorPath<TOp>() where TOp : struct, IInt64BinaryOp =>
      typeof(TOp) == typeof(AddInt64) || typeof(TOp) == typeof(SubtractInt64) || typeof(TOp) == typeof(MultiplyInt64) ||
      typeof(TOp) == typeof(BitAndInt64) || typeof(TOp) == typeof(BitOrInt64);

  /// <summary>Whether TryBinary has a vector path for the operator.</summary>
  public static bool HasDoubleVectorPath<TOp>() where TOp : struct, IDoubleBinaryOp =>
      typeof(TOp) == typeof(AddDouble) || typeof(TOp) == typeof(SubtractDouble) || typeof(TOp) == typeof(MultiplyDouble) ||
      typeof(TOp) == typeof(DivideDouble);

  /// <summary>
  /// One vector of an integer operator; lanes that overflow get the sign bit of bad set. A
  /// product is computed only for operands within 32 bits, where it cannot overflow, so a
  /// lane with a wider operand counts as overflowing.
  /// </summary>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  static Vector<long> Apply<TOp>(Vector<long> a, Vector<long> b, ref Vector<long> bad) where TOp : struct, IInt64BinaryOp
  {
    if (typeof(TOp) == typeof(AddInt64))
    {
      var r = a + b;
      bad |= (a ^ r) & (b ^ r);
      return r;
    }
    if (typeof(TOp) == typeof(SubtractInt64))
    {
      var r = a - b;
      bad |= (a ^ b) & (a ^ r);
      return r;
    }
    if (typeof(TOp) == typeof(MultiplyInt64))
    {
      // Within 32 bits, the top 33 bits are all clear or all set.
      var wide = new Vector<long>(0x1_FFFF_FFFFL);
      var ha = Vector.ShiftRightLogical(a, 31);
      var hb = Vector.ShiftRightLogical(b, 31);
      var narrow = (Vector.Equals(ha, Vector<long>.Zero) | Vector.Equals(ha, wide)) & (Vector.Equals(hb, Vector<long>.Zero) | Vector.Equals(hb, wide));
      bad |= ~narrow;
      return a * b;
    }
    if (typeof(TOp) == typeof(BitAndInt64))
      return a & b;
    if (typeof(TOp) == typeof(BitOrInt64))
      return a | b;
    throw new UnreachableException();
  }

  /// <summary>
  /// result[i] = left op right in vector lanes, for add, subtract, multiply, and the bitwise
  /// AND and OR. Returns false when a lane overflowed, a product had an operand wider than 32
  /// bits, the operator has no vector path, or vectors are off; result is then partly written,
  /// and the caller runs the operator row by row, which raises the overflow error for a row
  /// that is not NULL. Rows that are NULL hold stale values, so their overflow is only a
  /// reason to go row by row.
  /// </summary>
  public static bool TryBinary<TOp, TLeft, TRight>(ReadOnlySpan<long> left, ReadOnlySpan<long> right, Span<long> result)
      where TOp : struct, IInt64BinaryOp where TLeft : struct, IOperand where TRight : struct, IOperand
  {
    if (!UseVectors || !HasVectorPath<TOp>())
      return false;
    var n = result.Length;
    left = TLeft.IsConstant ? left[..1] : left[..n];
    right = TRight.IsConstant ? right[..1] : right[..n];
    ref var l = ref MemoryMarshal.GetReference(left);
    ref var r = ref MemoryMarshal.GetReference(right);
    ref var o = ref MemoryMarshal.GetReference(result);
    var lc = TLeft.IsConstant ? new Vector<long>(left[0]) : default;
    var rc = TRight.IsConstant ? new Vector<long>(right[0]) : default;
    var bad = Vector<long>.Zero;
    var i = 0;
    for (; i <= n - Vector<long>.Count; i += Vector<long>.Count)
    {
      var a = TLeft.IsConstant ? lc : Vector.LoadUnsafe(ref l, (nuint)i);
      var b = TRight.IsConstant ? rc : Vector.LoadUnsafe(ref r, (nuint)i);
      Apply<TOp>(a, b, ref bad).StoreUnsafe(ref o, (nuint)i);
    }
    if (i < n)
    {
      // The tail as one vector of the operands, padded with zeros, which never overflow.
      Span<long> a = stackalloc long[Vector<long>.Count];
      Span<long> b = stackalloc long[Vector<long>.Count];
      Span<long> c = stackalloc long[Vector<long>.Count];
      a.Clear();
      b.Clear();
      for (var k = i; k < n; ++k)
      {
        a[k - i] = left[TLeft.IsConstant ? 0 : k];
        b[k - i] = right[TRight.IsConstant ? 0 : k];
      }
      Apply<TOp>(new Vector<long>(a), new Vector<long>(b), ref bad).CopyTo(c);
      c[..(n - i)].CopyTo(result[i..]);
    }
    return !Vector.LessThanAny(bad, Vector<long>.Zero);
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  static Vector<double> Apply<TOp>(Vector<double> a, Vector<double> b, ref Vector<long> bad) where TOp : struct, IDoubleBinaryOp
  {
    Vector<double> r;
    if (typeof(TOp) == typeof(AddDouble))
      r = a + b;
    else if (typeof(TOp) == typeof(SubtractDouble))
      r = a - b;
    else if (typeof(TOp) == typeof(MultiplyDouble))
      r = a * b;
    else if (typeof(TOp) == typeof(DivideDouble))
    {
      r = a / b;
      bad |= Vector.Equals(b, Vector<double>.Zero);
    }
    else
      throw new UnreachableException();
    // NaN becomes NULL, which the row-by-row loop sets.
    bad |= ~Vector.Equals(r, r);
    return r;
  }

  /// <summary>
  /// result[i] = left op right in vector lanes, for add, subtract, multiply and divide.
  /// Returns false when a lane's result is NaN, which makes NULL, or a divisor is zero, which fails, or
  /// when vectors are off; the caller then runs the operator row by row. Each lane is the
  /// IEEE operation the scalar code does, so results are bit for bit the same.
  /// </summary>
  public static bool TryBinary<TOp, TLeft, TRight>(ReadOnlySpan<double> left, ReadOnlySpan<double> right, Span<double> result)
      where TOp : struct, IDoubleBinaryOp where TLeft : struct, IOperand where TRight : struct, IOperand
  {
    if (!UseVectors || !HasDoubleVectorPath<TOp>())
      return false;
    var n = result.Length;
    left = TLeft.IsConstant ? left[..1] : left[..n];
    right = TRight.IsConstant ? right[..1] : right[..n];
    ref var l = ref MemoryMarshal.GetReference(left);
    ref var r = ref MemoryMarshal.GetReference(right);
    ref var o = ref MemoryMarshal.GetReference(result);
    var lc = TLeft.IsConstant ? new Vector<double>(left[0]) : default;
    var rc = TRight.IsConstant ? new Vector<double>(right[0]) : default;
    var bad = Vector<long>.Zero;
    var i = 0;
    for (; i <= n - Vector<double>.Count; i += Vector<double>.Count)
    {
      var a = TLeft.IsConstant ? lc : Vector.LoadUnsafe(ref l, (nuint)i);
      var b = TRight.IsConstant ? rc : Vector.LoadUnsafe(ref r, (nuint)i);
      Apply<TOp>(a, b, ref bad).StoreUnsafe(ref o, (nuint)i);
    }
    if (i < n)
    {
      // The tail as one vector, padded with ones, which make neither NaN nor a zero divisor.
      Span<double> a = stackalloc double[Vector<double>.Count];
      Span<double> b = stackalloc double[Vector<double>.Count];
      Span<double> c = stackalloc double[Vector<double>.Count];
      a.Fill(1);
      b.Fill(1);
      for (var k = i; k < n; ++k)
      {
        a[k - i] = left[TLeft.IsConstant ? 0 : k];
        b[k - i] = right[TRight.IsConstant ? 0 : k];
      }
      Apply<TOp>(new Vector<double>(a), new Vector<double>(b), ref bad).CopyTo(c);
      c[..(n - i)].CopyTo(result[i..]);
    }
    return bad == Vector<long>.Zero;
  }

  /// <summary>
  /// result[i] = (double)values[i], rounded to nearest as the scalar conversion rounds: the
  /// widening cast of integers to reals, which avg and total of integers make on every row.
  /// </summary>
  /// <remarks>
  /// Without AVX-512, the JIT converts a vector by splitting each value into 32-bit halves,
  /// each exact as a double, and adding them, which rounds once: the same result.
  /// </remarks>
  public static void ToDouble(ReadOnlySpan<long> values, Span<double> result)
  {
    var n = result.Length;
    values = values[..n];
    var i = 0;
    if (UseVectors)
    {
      ref var s = ref MemoryMarshal.GetReference(values);
      ref var o = ref MemoryMarshal.GetReference(result);
      for (; i <= n - Vector<long>.Count; i += Vector<long>.Count)
        Vector.ConvertToDouble(Vector.LoadUnsafe(ref s, (nuint)i)).StoreUnsafe(ref o, (nuint)i);
    }
    for (; i < n; ++i)
      result[i] = values[i];
  }

  // ───────────────────────────── Text ─────────────────────────────

  /// <summary>ASCII upper-case letters to lower case, every other byte unchanged: LIKE's folding.</summary>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  static Vector<byte> FoldAscii(Vector<byte> v) =>
      v | (Vector.LessThan(v - new Vector<byte>((byte)'A'), new Vector<byte>(26)) & new Vector<byte>(0x20));

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  static byte FoldAscii(byte b) => b is >= (byte)'A' and <= (byte)'Z' ? (byte)(b | 0x20) : b;

  /// <summary>
  /// Whether text, with its ASCII letters folded to lower case, equals folded, which is
  /// folded already: LIKE without wildcards, case-insensitive. Other bytes, UTF-8 sequences
  /// included, compare as they are.
  /// </summary>
  public static bool EqualsFolded(ReadOnlySpan<byte> text, ReadOnlySpan<byte> folded)
  {
    var n = folded.Length;
    if (text.Length != n)
      return false;
    var i = 0;
    if (UseVectors)
    {
      ref var t = ref MemoryMarshal.GetReference(text);
      ref var f = ref MemoryMarshal.GetReference(folded);
      for (; i <= n - Vector<byte>.Count; i += Vector<byte>.Count)
      {
        if (FoldAscii(Vector.LoadUnsafe(ref t, (nuint)i)) != Vector.LoadUnsafe(ref f, (nuint)i))
          return false;
      }
    }
    for (; i < n; ++i)
    {
      if (FoldAscii(text[i]) != folded[i])
        return false;
    }
    return true;
  }

  /// <summary>
  /// Where text, folded as EqualsFolded folds it, first contains folded, or -1: the pieces
  /// of a case-insensitive LIKE between its '%' wildcards. The vector path tests a vector of
  /// start positions at once by the folded first and last bytes of the infix, and compares
  /// the whole infix only where both match; the scalar loop compares at each position in turn.
  /// </summary>
  public static int IndexOfFolded(ReadOnlySpan<byte> text, ReadOnlySpan<byte> folded)
  {
    var m = folded.Length;
    if (m == 0)
      return 0;
    // The last position the infix can start at.
    var last = text.Length - m;
    var i = 0;
    if (UseVectors && last + 1 >= Vector<byte>.Count)
    {
      ref var t = ref MemoryMarshal.GetReference(text);
      var first = new Vector<byte>(folded[0]);
      var end = new Vector<byte>(folded[m - 1]);
      for (; i <= last + 1 - Vector<byte>.Count; i += Vector<byte>.Count)
      {
        var match = Vector.Equals(FoldAscii(Vector.LoadUnsafe(ref t, (nuint)i)), first) &
            Vector.Equals(FoldAscii(Vector.LoadUnsafe(ref t, (nuint)(i + m - 1))), end);
        if (match == Vector<byte>.Zero)
          continue;
        var bits = MostSignificantBits(match);
        while (bits != 0)
        {
          var at = i + BitOperations.TrailingZeroCount(bits);
          if (EqualsFolded(text.Slice(at, m), folded))
            return at;
          bits &= bits - 1;
        }
      }
    }
    for (; i <= last; ++i)
    {
      if (EqualsFolded(text.Slice(i, m), folded))
        return i;
    }
    return -1;
  }

  // ───────────────────────────── Aggregates ─────────────────────────────

  /// <summary>The number of zero bytes: rows that are not NULL.</summary>
  public static int CountClear(ReadOnlySpan<byte> nulls) => nulls.Count((byte)0);

  /// <summary>
  /// Adds the values of the rows that are not NULL to sum, as a checked row-by-row sum does,
  /// and sets any when there is such a row. Returns false, changing nothing, when vectors are
  /// off or some prefix of the rows might overflow; the caller then adds row by row, checked,
  /// and raises the error at the row where it happens.
  /// </summary>
  /// <remarks>
  /// With at most 2^14 rows, each value within 2^48 and the sum within 2^62, no prefix can
  /// overflow, so the lanes' wrapping sums add up to the exact sum the scalar loop finds.
  /// </remarks>
  public static bool TrySumInt64(ReadOnlySpan<long> values, ReadOnlySpan<byte> nulls, ref long sum, ref bool any)
  {
    const long Bound = 1L << 48;
    var n = values.Length;
    if (!UseVectors || n > 1 << 14 || sum >= 1L << 62 || sum <= -(1L << 62))
      return false;
    var hasNulls = !nulls.IsEmpty;
    if (hasNulls)
      nulls = nulls[..n];
    ref var s = ref MemoryMarshal.GetReference(values);
    ref var nb = ref MemoryMarshal.GetReference(nulls);
    var acc = Vector<long>.Zero;
    var range = Vector<long>.Zero;
    var bound = new Vector<long>(Bound);
    var c = Vector<long>.Count;
    var i = 0;
    if (hasNulls)
    {
      for (; i <= n - Vector<byte>.Count; i += Vector<byte>.Count)
      {
        var keep = Vector.AsVectorSByte(Vector.Equals(Vector.LoadUnsafe(ref nb, (nuint)i), Vector<byte>.Zero));
        Widen(keep, out var k0, out var k1, out var k2, out var k3, out var k4, out var k5, out var k6, out var k7);
        AddMasked(Vector.LoadUnsafe(ref s, (nuint)i) & k0, bound, ref acc, ref range);
        AddMasked(Vector.LoadUnsafe(ref s, (nuint)(i + c)) & k1, bound, ref acc, ref range);
        AddMasked(Vector.LoadUnsafe(ref s, (nuint)(i + 2 * c)) & k2, bound, ref acc, ref range);
        AddMasked(Vector.LoadUnsafe(ref s, (nuint)(i + 3 * c)) & k3, bound, ref acc, ref range);
        AddMasked(Vector.LoadUnsafe(ref s, (nuint)(i + 4 * c)) & k4, bound, ref acc, ref range);
        AddMasked(Vector.LoadUnsafe(ref s, (nuint)(i + 5 * c)) & k5, bound, ref acc, ref range);
        AddMasked(Vector.LoadUnsafe(ref s, (nuint)(i + 6 * c)) & k6, bound, ref acc, ref range);
        AddMasked(Vector.LoadUnsafe(ref s, (nuint)(i + 7 * c)) & k7, bound, ref acc, ref range);
      }
    }
    else
    {
      for (; i <= n - c; i += c)
        AddMasked(Vector.LoadUnsafe(ref s, (nuint)i), bound, ref acc, ref range);
    }
    if (Vector.ShiftRightLogical(range, 49) != Vector<long>.Zero)
      return false;
    var total = Vector.Sum(acc);
    for (; i < n; ++i)
    {
      if (hasNulls && nulls[i] != 0)
        continue;
      var x = values[i];
      if (x < -Bound || x >= Bound)
        return false;
      total += x;
    }
    sum += total;
    any |= hasNulls ? CountClear(nulls) > 0 : n > 0;
    return true;
  }

  /// <summary>Adds a vector to the sum, and folds x + 2^48 into range, which stays below 2^49 while every |x| &lt;= 2^48.</summary>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  static void AddMasked(Vector<long> x, Vector<long> bound, ref Vector<long> sum, ref Vector<long> range)
  {
    sum += x;
    range |= x + bound;
  }

  /// <summary>Chunks shorter than this sum doubles row by row.</summary>
  public const int LaneSumMinimum = 16;

  /// <summary>The lanes of a compensated double sum: row i adds to lane i % 4.</summary>
  public const int SumLanes = 4;

  /// <summary>
  /// Adds the values of the rows that are not NULL to a compensated sum (Kahan-Babuska-
  /// Neumaier), in four lanes: row i adds to lane i % 4, each lane compensated, then the lanes
  /// merge into the sum in lane order, as partial sums of a parallel scan merge. Returns false,
  /// changing nothing, for fewer than LaneSumMinimum rows, or when a sum might overflow; the
  /// caller then adds row by row.
  /// </summary>
  /// <remarks>
  /// The lanes are four on every machine, with AVX2 or with SSE or AdvSimd (as two pairs), and
  /// in the scalar loop: each lane runs the same IEEE operations in the same order, so the
  /// result is the same everywhere, for the same data and chunks, and never depends on thread
  /// scheduling. Its error is that of the compensated sum. NULL rows add +0.0, which leaves a
  /// finite lane unchanged; the bound on the values keeps every lane finite, so where a sum
  /// could overflow, as the row-by-row sum might, the rows go row by row instead.
  /// </remarks>
  public static bool TrySumDouble(ReadOnlySpan<double> values, ReadOnlySpan<byte> nulls, ref double sum, ref double compensation, out int added)
  {
    added = 0;
    var n = values.Length;
    if (n < LaneSumMinimum)
      return false;
    var hasNulls = !nulls.IsEmpty;
    if (hasNulls)
      nulls = nulls[..n];
    Span<double> s = stackalloc double[SumLanes];
    Span<double> c = stackalloc double[SumLanes];
    s.Clear();
    c.Clear();
    double maxAbs = 0;
    var i = 0;
    if (UseVectors && Vector256.IsHardwareAccelerated)
      i = SumLanes256(values, nulls, s, c, ref maxAbs);
    else if (UseVectors && Vector128.IsHardwareAccelerated)
      i = SumLanes128(values, nulls, s, c, ref maxAbs);
    for (; i < n; ++i)
    {
      if (hasNulls && nulls[i] != 0)
        continue;
      var x = values[i];
      var lane = i & (SumLanes - 1);
      var t = s[lane] + x;
      var ax = Math.Abs(x);
      c[lane] += Math.Abs(s[lane]) >= ax ? (s[lane] - t) + x : (x - t) + s[lane];
      s[lane] = t;
      if (ax > maxAbs)
        maxAbs = ax;
    }
    // Every prefix of the lanes, and of their merge, stays within |sum| + n * maxAbs.
    if (!(Math.Abs(sum) + n * maxAbs < 1e300))
      return false;
    for (var lane = 0; lane < SumLanes; ++lane)
    {
      var x = s[lane];
      var t = sum + x;
      if (Math.Abs(sum) >= Math.Abs(x))
        compensation += (sum - t) + x;
      else
        compensation += (x - t) + sum;
      sum = t;
      compensation += c[lane];
    }
    added = hasNulls ? CountClear(nulls) : n;
    return true;
  }

  /// <summary>The four lanes as one Vector256; returns the rows done, a multiple of four.</summary>
  static int SumLanes256(ReadOnlySpan<double> values, ReadOnlySpan<byte> nulls, Span<double> sums, Span<double> compensations, ref double maxAbs)
  {
    var n = values.Length;
    ref var v = ref MemoryMarshal.GetReference(values);
    var s = Vector256<double>.Zero;
    var c = Vector256<double>.Zero;
    var m = Vector256<double>.Zero;
    var i = 0;
    if (nulls.IsEmpty)
    {
      for (; i <= n - 4; i += 4)
        Step(Vector256.LoadUnsafe(ref v, (nuint)i), ref s, ref c, ref m);
    }
    else
    {
      ref var nb = ref MemoryMarshal.GetReference(nulls);
      for (; i <= n - 4; i += 4)
      {
        // Four NULL bytes, widened to lane masks of the rows that are not NULL.
        var bytes = Vector128.CreateScalar(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nb, i))).AsByte();
        var keep = Vector128.WidenLower(Vector128.WidenLower(Vector128.Equals(bytes, Vector128<byte>.Zero).AsSByte()));
        var wide = Vector256.WidenLower(keep.ToVector256Unsafe());
        Step(Vector256.LoadUnsafe(ref v, (nuint)i) & wide.AsDouble(), ref s, ref c, ref m);
      }
    }
    s.CopyTo(sums);
    c.CopyTo(compensations);
    maxAbs = Max(Max(m[0], m[1]), Max(m[2], m[3]));
    return i;

    static void Step(Vector256<double> x, ref Vector256<double> s, ref Vector256<double> c, ref Vector256<double> m)
    {
      var t = s + x;
      var ax = Vector256.Abs(x);
      var ge = Vector256.GreaterThanOrEqual(Vector256.Abs(s), ax);
      c += Vector256.ConditionalSelect(ge, (s - t) + x, (x - t) + s);
      s = t;
      m = Vector256.ConditionalSelect(Vector256.GreaterThan(ax, m), ax, m);
    }
  }

  /// <summary>The four lanes as two Vector128s; returns the rows done, a multiple of four.</summary>
  static int SumLanes128(ReadOnlySpan<double> values, ReadOnlySpan<byte> nulls, Span<double> sums, Span<double> compensations, ref double maxAbs)
  {
    var n = values.Length;
    ref var v = ref MemoryMarshal.GetReference(values);
    var s0 = Vector128<double>.Zero;
    var c0 = Vector128<double>.Zero;
    var m0 = Vector128<double>.Zero;
    var s1 = Vector128<double>.Zero;
    var c1 = Vector128<double>.Zero;
    var m1 = Vector128<double>.Zero;
    var hasNulls = !nulls.IsEmpty;
    ref var nb = ref MemoryMarshal.GetReference(nulls);
    var i = 0;
    for (; i <= n - 4; i += 4)
    {
      var x0 = Vector128.LoadUnsafe(ref v, (nuint)i);
      var x1 = Vector128.LoadUnsafe(ref v, (nuint)(i + 2));
      if (hasNulls)
      {
        var bytes = Vector128.CreateScalar(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nb, i))).AsByte();
        var keep = Vector128.WidenLower(Vector128.WidenLower(Vector128.Equals(bytes, Vector128<byte>.Zero).AsSByte()));
        x0 &= Vector128.WidenLower(keep).AsDouble();
        x1 &= Vector128.WidenUpper(keep).AsDouble();
      }
      Step(x0, ref s0, ref c0, ref m0);
      Step(x1, ref s1, ref c1, ref m1);
    }
    s0.CopyTo(sums);
    s1.CopyTo(sums[2..]);
    c0.CopyTo(compensations);
    c1.CopyTo(compensations[2..]);
    maxAbs = Max(Max(m0[0], m0[1]), Max(m1[0], m1[1]));
    return i;

    static void Step(Vector128<double> x, ref Vector128<double> s, ref Vector128<double> c, ref Vector128<double> m)
    {
      var t = s + x;
      var ax = Vector128.Abs(x);
      var ge = Vector128.GreaterThanOrEqual(Vector128.Abs(s), ax);
      c += Vector128.ConditionalSelect(ge, (s - t) + x, (x - t) + s);
      s = t;
      m = Vector128.ConditionalSelect(Vector128.GreaterThan(ax, m), ax, m);
    }
  }

  /// <summary>The larger, ignoring NaN as the lanes' compare-and-select does.</summary>
  static double Max(double a, double b) => b > a ? b : a;

  /// <summary>
  /// The smallest (or largest) value of the rows that are not NULL; false when there is
  /// none, or when vectors are off.
  /// </summary>
  public static bool TryMinMax(ReadOnlySpan<long> values, ReadOnlySpan<byte> nulls, bool isMax, out long result, out bool any)
  {
    result = 0;
    any = false;
    if (!UseVectors)
      return false;
    var n = values.Length;
    var hasNulls = !nulls.IsEmpty;
    if (hasNulls)
      nulls = nulls[..n];
    ref var s = ref MemoryMarshal.GetReference(values);
    ref var nb = ref MemoryMarshal.GetReference(nulls);
    var identity = isMax ? long.MinValue : long.MaxValue;
    var acc = new Vector<long>(identity);
    var fill = acc;
    var c = Vector<long>.Count;
    var i = 0;
    if (hasNulls)
    {
      for (; i <= n - Vector<byte>.Count; i += Vector<byte>.Count)
      {
        var keep = Vector.AsVectorSByte(Vector.Equals(Vector.LoadUnsafe(ref nb, (nuint)i), Vector<byte>.Zero));
        Widen(keep, out var k0, out var k1, out var k2, out var k3, out var k4, out var k5, out var k6, out var k7);
        acc = Pick(acc, Vector.ConditionalSelect(k0, Vector.LoadUnsafe(ref s, (nuint)i), fill), isMax);
        acc = Pick(acc, Vector.ConditionalSelect(k1, Vector.LoadUnsafe(ref s, (nuint)(i + c)), fill), isMax);
        acc = Pick(acc, Vector.ConditionalSelect(k2, Vector.LoadUnsafe(ref s, (nuint)(i + 2 * c)), fill), isMax);
        acc = Pick(acc, Vector.ConditionalSelect(k3, Vector.LoadUnsafe(ref s, (nuint)(i + 3 * c)), fill), isMax);
        acc = Pick(acc, Vector.ConditionalSelect(k4, Vector.LoadUnsafe(ref s, (nuint)(i + 4 * c)), fill), isMax);
        acc = Pick(acc, Vector.ConditionalSelect(k5, Vector.LoadUnsafe(ref s, (nuint)(i + 5 * c)), fill), isMax);
        acc = Pick(acc, Vector.ConditionalSelect(k6, Vector.LoadUnsafe(ref s, (nuint)(i + 6 * c)), fill), isMax);
        acc = Pick(acc, Vector.ConditionalSelect(k7, Vector.LoadUnsafe(ref s, (nuint)(i + 7 * c)), fill), isMax);
      }
    }
    else
    {
      for (; i <= n - c; i += c)
        acc = Pick(acc, Vector.LoadUnsafe(ref s, (nuint)i), isMax);
    }
    var m = identity;
    for (var k = 0; k < c; ++k)
      m = isMax ? Math.Max(m, acc[k]) : Math.Min(m, acc[k]);
    for (; i < n; ++i)
    {
      if (hasNulls && nulls[i] != 0)
        continue;
      m = isMax ? Math.Max(m, values[i]) : Math.Min(m, values[i]);
    }
    any = hasNulls ? CountClear(nulls) > 0 : n > 0;
    result = m;
    return true;

    static Vector<long> Pick(Vector<long> acc, Vector<long> x, bool isMax) => isMax ? Vector.Max(acc, x) : Vector.Min(acc, x);
  }

  /// <summary>
  /// The smallest (or largest) value of the rows that are not NULL, where the scalar loop
  /// keeps the first of equal values. Returns false, for the caller to go row by row, when
  /// vectors are off, when the result is a zero (+0.0 and -0.0 are equal but tell apart, so
  /// which comes first matters), or when a value is NaN.
  /// </summary>
  public static bool TryMinMax(ReadOnlySpan<double> values, ReadOnlySpan<byte> nulls, bool isMax, out double result, out bool any)
  {
    result = 0;
    any = false;
    if (!UseVectors)
      return false;
    var n = values.Length;
    var hasNulls = !nulls.IsEmpty;
    if (hasNulls)
      nulls = nulls[..n];
    ref var s = ref MemoryMarshal.GetReference(values);
    ref var nb = ref MemoryMarshal.GetReference(nulls);
    var identity = isMax ? double.NegativeInfinity : double.PositiveInfinity;
    var acc = new Vector<double>(identity);
    var fill = acc;
    var ordered = Vector<long>.AllBitsSet;
    var c = Vector<double>.Count;
    var i = 0;
    if (hasNulls)
    {
      for (; i <= n - Vector<byte>.Count; i += Vector<byte>.Count)
      {
        var keep = Vector.AsVectorSByte(Vector.Equals(Vector.LoadUnsafe(ref nb, (nuint)i), Vector<byte>.Zero));
        Widen(keep, out var k0, out var k1, out var k2, out var k3, out var k4, out var k5, out var k6, out var k7);
        acc = Pick(acc, Vector.ConditionalSelect(k0, Vector.LoadUnsafe(ref s, (nuint)i), fill), isMax, ref ordered);
        acc = Pick(acc, Vector.ConditionalSelect(k1, Vector.LoadUnsafe(ref s, (nuint)(i + c)), fill), isMax, ref ordered);
        acc = Pick(acc, Vector.ConditionalSelect(k2, Vector.LoadUnsafe(ref s, (nuint)(i + 2 * c)), fill), isMax, ref ordered);
        acc = Pick(acc, Vector.ConditionalSelect(k3, Vector.LoadUnsafe(ref s, (nuint)(i + 3 * c)), fill), isMax, ref ordered);
        acc = Pick(acc, Vector.ConditionalSelect(k4, Vector.LoadUnsafe(ref s, (nuint)(i + 4 * c)), fill), isMax, ref ordered);
        acc = Pick(acc, Vector.ConditionalSelect(k5, Vector.LoadUnsafe(ref s, (nuint)(i + 5 * c)), fill), isMax, ref ordered);
        acc = Pick(acc, Vector.ConditionalSelect(k6, Vector.LoadUnsafe(ref s, (nuint)(i + 6 * c)), fill), isMax, ref ordered);
        acc = Pick(acc, Vector.ConditionalSelect(k7, Vector.LoadUnsafe(ref s, (nuint)(i + 7 * c)), fill), isMax, ref ordered);
      }
    }
    else
    {
      for (; i <= n - c; i += c)
        acc = Pick(acc, Vector.LoadUnsafe(ref s, (nuint)i), isMax, ref ordered);
    }
    if (ordered != Vector<long>.AllBitsSet)
      return false;
    var m = identity;
    for (var k = 0; k < c; ++k)
      m = isMax ? (acc[k] > m ? acc[k] : m) : (acc[k] < m ? acc[k] : m);
    for (; i < n; ++i)
    {
      if (hasNulls && nulls[i] != 0)
        continue;
      var x = values[i];
      if (double.IsNaN(x))
        return false;
      m = isMax ? (x > m ? x : m) : (x < m ? x : m);
    }
    if (m == 0)
      return false;
    any = hasNulls ? CountClear(nulls) > 0 : n > 0;
    result = m;
    return true;

    static Vector<double> Pick(Vector<double> acc, Vector<double> x, bool isMax, ref Vector<long> ordered)
    {
      ordered &= Vector.Equals(x, x);
      return Vector.ConditionalSelect(isMax ? Vector.GreaterThan(x, acc) : Vector.LessThan(x, acc), x, acc);
    }
  }
}
