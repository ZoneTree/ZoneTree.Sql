using ZoneTree.Sql.Execution;

namespace ZoneTree.Sql.Expressions;

/// <summary>
/// Runs the kernels over the vectors of a chunk: takes care of NULLs and constant vectors,
/// and hands the kernels the spans they read.
/// </summary>
internal static class VectorKernels
{
  /// <summary>The NULLs of a vector's first count rows, or an empty span when it has none.</summary>
  public static ReadOnlySpan<byte> Nulls(Vector v, int count) => v.HasNulls ? v.Nulls.AsSpan(0, count) : default;

  /// <summary>
  /// The NULLs of a vector's first count rows, or zeros when it has none: a vector without
  /// NULLs may hold stale bytes past rows it once had, so its own bytes are not read.
  /// </summary>
  public static ReadOnlySpan<byte> NullsOrZeros(Vector v, int count) => v.HasNulls ? v.Nulls.AsSpan(0, count) : Kernels.Zeros(count);

  /// <summary>
  /// Sets the NULLs of output, a row-wise result over a and b whose NULLs are clear: a row is
  /// NULL where either input is. Returns true when a constant NULL input makes every row
  /// NULL, so the values need no computing.
  /// </summary>
  /// <remarks>
  /// Only the NULLs of a vector with HasNulls set are read: a vector without them may hold
  /// stale bytes past rows it once had.
  /// </remarks>
  public static bool PropagateNulls(Vector a, Vector b, Vector output, int count)
  {
    var an = a.HasNulls;
    var bn = b.HasNulls;
    if (!an && !bn)
      return false;
    if ((an && a.IsConstant && a.Nulls[0] != 0) || (bn && b.IsConstant && b.Nulls[0] != 0))
    {
      output.Nulls.AsSpan(0, count).Fill(1);
      output.HasNulls = count > 0;
      return true;
    }
    var aRows = an && !a.IsConstant;
    var bRows = bn && !b.IsConstant;
    var o = output.Nulls.AsSpan(0, count);
    if (aRows && bRows)
      output.HasNulls = Kernels.Or(a.Nulls.AsSpan(0, count), b.Nulls.AsSpan(0, count), o);
    else if (aRows)
      output.HasNulls = CopyNulls(a, o);
    else if (bRows)
      output.HasNulls = CopyNulls(b, o);
    return false;
  }

  /// <summary>Gives output the NULLs of a, which is not constant; output's NULLs are clear.</summary>
  public static void PropagateNulls(Vector a, Vector output, int count)
  {
    if (a.HasNulls)
      output.HasNulls = CopyNulls(a, output.Nulls.AsSpan(0, count));
  }

  static bool CopyNulls(Vector source, Span<byte> destination)
  {
    var s = source.Nulls.AsSpan(0, destination.Length);
    s.CopyTo(destination);
    return s.ContainsAnyExcept((byte)0);
  }

  /// <summary>Compares two Int64 vectors, not both constant, into result's first count values.</summary>
  public static void Compare<TOp>(Vector l, Vector r, long[] result, int count) where TOp : struct, ICompareOp
  {
    var o = result.AsSpan(0, count);
    if (r.IsConstant)
      Kernels.Compare<TOp, RowsOperand, ConstantOperand>(l.I64, r.I64, o);
    else if (l.IsConstant)
      Kernels.Compare<TOp, ConstantOperand, RowsOperand>(l.I64, r.I64, o);
    else
      Kernels.Compare<TOp, RowsOperand, RowsOperand>(l.I64, r.I64, o);
  }

  /// <summary>Compares two Double vectors, not both constant, into result's first count values.</summary>
  public static void CompareDouble<TOp>(Vector l, Vector r, long[] result, int count) where TOp : struct, ICompareOp
  {
    var o = result.AsSpan(0, count);
    if (r.IsConstant)
      Kernels.Compare<TOp, RowsOperand, ConstantOperand>(l.F64, r.F64, o);
    else if (l.IsConstant)
      Kernels.Compare<TOp, ConstantOperand, RowsOperand>(l.F64, r.F64, o);
    else
      Kernels.Compare<TOp, RowsOperand, RowsOperand>(l.F64, r.F64, o);
  }

  /// <summary>The integer operator over two vectors, not both constant, in vector lanes; false to go row by row.</summary>
  public static bool TryBinary<TOp>(Vector l, Vector r, long[] result, int count) where TOp : struct, IInt64BinaryOp
  {
    if (!Kernels.UseVectors || !Kernels.HasVectorPath<TOp>())
      return false;
    var o = result.AsSpan(0, count);
    if (r.IsConstant)
      return Kernels.TryBinary<TOp, RowsOperand, ConstantOperand>(l.I64, r.I64, o);
    if (l.IsConstant)
      return Kernels.TryBinary<TOp, ConstantOperand, RowsOperand>(l.I64, r.I64, o);
    return Kernels.TryBinary<TOp, RowsOperand, RowsOperand>(l.I64, r.I64, o);
  }

  /// <summary>The double operator over two vectors, not both constant, in vector lanes; false to go row by row.</summary>
  public static bool TryBinary<TOp>(Vector l, Vector r, double[] result, int count) where TOp : struct, IDoubleBinaryOp
  {
    if (!Kernels.UseVectors || !Kernels.HasDoubleVectorPath<TOp>())
      return false;
    var o = result.AsSpan(0, count);
    if (r.IsConstant)
      return Kernels.TryBinary<TOp, RowsOperand, ConstantOperand>(l.F64, r.F64, o);
    if (l.IsConstant)
      return Kernels.TryBinary<TOp, ConstantOperand, RowsOperand>(l.F64, r.F64, o);
    return Kernels.TryBinary<TOp, RowsOperand, RowsOperand>(l.F64, r.F64, o);
  }
}
