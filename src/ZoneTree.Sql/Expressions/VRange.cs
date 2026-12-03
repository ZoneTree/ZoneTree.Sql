using ZoneTree.Sql.Execution;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Expressions;

/// <summary>
/// x &gt;= low AND x &lt;= high, and the same with strict bounds, over a column of integers or
/// reals and constant bounds: BETWEEN, or the range written out. One pass of the range kernel
/// replaces two comparisons and an AND, with their two intermediate vectors.
/// </summary>
/// <remarks>
/// With both bounds present, a row's result is the AND of the two comparisons: NULL only
/// where x is NULL. A NULL bound makes the AND's three-valued logic matter, so that case,
/// and a constant x, evaluate the AND this replaces.
/// </remarks>
internal sealed class VRange<TLow, THigh> : VExpr where TLow : struct, ICompareOp where THigh : struct, ICompareOp
{
  readonly VExpr operand;

  readonly VExpr low;

  readonly VExpr high;

  readonly VExpr and;

  public VRange(VExpr operand, VExpr low, VExpr high, VExpr and)
  {
    this.operand = operand;
    this.low = low;
    this.high = high;
    this.and = and;
    Type = SqlType.Boolean;
  }

  public override Vector Evaluate(DataChunk input, ExecContext context)
  {
    var v = operand.Evaluate(input, context);
    var lo = low.Evaluate(input, context);
    var hi = high.Evaluate(input, context);
    if (v.IsConstant || !lo.IsConstant || !hi.IsConstant || lo.IsNull(0) || hi.IsNull(0))
      return and.Evaluate(input, context);
    var count = input.Count;
    var o = Result(count);
    if (v.Type.Physical() == PhysicalType.Double)
      Kernels.Range<TLow, THigh>(v.F64, lo.F64[0], hi.F64[0], o.I64.AsSpan(0, count));
    else
      Kernels.Range<TLow, THigh>(v.I64, lo.I64[0], hi.I64[0], o.I64.AsSpan(0, count));
    VectorKernels.PropagateNulls(v, o, count);
    return o;
  }
}
