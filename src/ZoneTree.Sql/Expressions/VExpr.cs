using System.Runtime.CompilerServices;
using ZoneTree.Sql.Binding;
using ZoneTree.Sql.Catalog;
using ZoneTree.Sql.Execution;
using ZoneTree.Sql.Parsing;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Expressions;

/// <summary>
/// A compiled expression that evaluates a whole chunk at once.
/// </summary>
internal abstract class VExpr
{
  public SqlType Type;

  protected Vector result;

  protected Vector Result(int count)
  {
    if (result == null)
      result = new Vector(Type, Math.Max(count, 1));
    else
      result.EnsureCapacity(count);
    result.IsConstant = false;
    if (result.HasNulls)
    {
      Array.Clear(result.Nulls);
      result.HasNulls = false;
    }
    return result;
  }

  protected Vector ConstantResult()
  {
    result ??= new Vector(Type, 1);
    result.IsConstant = true;
    if (result.HasNulls)
    {
      Array.Clear(result.Nulls);
      result.HasNulls = false;
    }
    return result;
  }

  /// <summary>Evaluates the expression for the rows of the chunk. The vector stays valid until the next call.</summary>
  public abstract Vector Evaluate(DataChunk input, ExecContext context);

  /// <summary>Evaluates the expression for one row.</summary>
  public virtual SqlValue EvaluateRow(DataChunk input, int row, ExecContext context)
  {
    var v = Evaluate(input, context);
    return v.Get(row);
  }
}

/// <summary>
/// Checks the thread's stack, then evaluates its operand: the compiler puts one every few levels of a deeply nested
/// expression, whose evaluation recurses as deeply (ExpressionCompiler.Compile).
/// </summary>
internal sealed class VStackCheck : VExpr
{
  readonly VExpr operand;

  public VStackCheck(VExpr operand)
  {
    this.operand = operand;
    Type = operand.Type;
  }

  public override Vector Evaluate(DataChunk input, ExecContext context)
  {
    SqlDepth.EnsureStack();
    return operand.Evaluate(input, context);
  }
}

internal sealed class VColumn(int index) : VExpr
{
  public readonly int Index = index;

  public override Vector Evaluate(DataChunk input, ExecContext context) => input.Columns[Index];
}

internal sealed class VConstant : VExpr
{
  readonly SqlValue value;

  public VConstant(SqlValue value, SqlType type)
  {
    Type = type;
    this.value = value;
  }

  // INSERT ... VALUES already has the scalar. Avoid allocating a vector just to read it back.
  public override SqlValue EvaluateRow(DataChunk input, int row, ExecContext context) =>
      value.Type == Type ? value : base.EvaluateRow(input, row, context);

  public override Vector Evaluate(DataChunk input, ExecContext context)
  {
    if (result == null)
    {
      result = new Vector(Type, 1);
      result.SetConstant(in value);
    }
    return result;
  }
}

internal sealed class VParameter : VExpr
{
  public readonly int Index;

  public VParameter(int index, SqlType type)
  {
    Index = index;
    Type = type;
  }

  public override SqlValue EvaluateRow(DataChunk input, int row, ExecContext context) =>
      context.Parameters[Index].Type == Type ? context.Parameters[Index] : base.EvaluateRow(input, row, context);

  public override Vector Evaluate(DataChunk input, ExecContext context)
  {
    var v = ConstantResult();
    v.SetConstant(in context.Parameters[Index]);
    return v;
  }
}

internal sealed class VOuterColumn : VExpr
{
  readonly int depth;

  readonly int index;

  public VOuterColumn(int depth, int index, SqlType type)
  {
    this.depth = depth;
    this.index = index;
    Type = type;
  }

  public override Vector Evaluate(DataChunk input, ExecContext context)
  {
    var (chunk, row) = context.OuterRow(depth);
    var v = ConstantResult();
    v.SetConstant(chunk.Columns[index].Get(row));
    return v;
  }
}

// ───────────────────────────── Arithmetic ─────────────────────────────

internal interface IInt64BinaryOp
{
  /// <summary>Applies the operator; returns false to make the row NULL.</summary>
  static abstract bool Apply(long a, long b, out long result);
}

internal interface IDoubleBinaryOp
{
  static abstract bool Apply(double a, double b, out double result);
}

internal struct AddInt64 : IInt64BinaryOp
{
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public static bool Apply(long a, long b, out long r)
  {
    r = a + b;
    if (((a ^ r) & (b ^ r)) < 0)
      throw Overflow();
    return true;
  }

  internal static ZoneTreeSqlException Overflow() => new(ZoneTreeSqlErrorCode.Range, "integer overflow");

  /// <summary>A zero divisor fails, as in PostgreSQL and SQL Server, rather than making NULL as in SQLite.</summary>
  internal static ZoneTreeSqlException DivisionByZero() => new(ZoneTreeSqlErrorCode.Range, "division by zero");
}

internal struct SubtractInt64 : IInt64BinaryOp
{
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public static bool Apply(long a, long b, out long r)
  {
    r = a - b;
    if (((a ^ b) & (a ^ r)) < 0)
      throw AddInt64.Overflow();
    return true;
  }
}

internal struct MultiplyInt64 : IInt64BinaryOp
{
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public static bool Apply(long a, long b, out long r)
  {
    var high = Math.BigMul(a, b, out r);
    if ((high != 0 || r < 0) && (high != -1 || r >= 0))
      throw AddInt64.Overflow();
    return true;
  }
}

internal struct DivideInt64 : IInt64BinaryOp
{
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public static bool Apply(long a, long b, out long r)
  {
    if (b == 0)
      throw AddInt64.DivisionByZero();
    if (b == -1 && a == long.MinValue)
      throw AddInt64.Overflow();
    r = a / b;
    return true;
  }
}

internal struct ModuloInt64 : IInt64BinaryOp
{
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public static bool Apply(long a, long b, out long r)
  {
    if (b == 0)
      throw AddInt64.DivisionByZero();
    r = b == -1 ? 0 : a % b;
    return true;
  }
}

internal struct BitAndInt64 : IInt64BinaryOp
{
  public static bool Apply(long a, long b, out long r)
  {
    r = a & b;
    return true;
  }
}

internal struct BitOrInt64 : IInt64BinaryOp
{
  public static bool Apply(long a, long b, out long r)
  {
    r = a | b;
    return true;
  }
}

internal struct ShiftLeftInt64 : IInt64BinaryOp
{
  public static bool Apply(long a, long b, out long r)
  {
    // A negative count shifts in the opposite direction. Clamp before
    // negation since the magnitude of long.MinValue cannot fit in a long.
    if (b < 0)
      r = a >> (b <= -64 ? 63 : (int)-b);
    else
      r = b >= 64 ? 0 : a << (int)b;
    return true;
  }
}

internal struct ShiftRightInt64 : IInt64BinaryOp
{
  public static bool Apply(long a, long b, out long r)
  {
    if (b < 0)
      r = b <= -64 ? 0 : a << (int)-b;
    else
      r = a >> (b >= 64 ? 63 : (int)b);
    return true;
  }
}

internal struct AddDouble : IDoubleBinaryOp
{
  public static bool Apply(double a, double b, out double r)
  {
    r = a + b;
    return !double.IsNaN(r);
  }
}

internal struct SubtractDouble : IDoubleBinaryOp
{
  public static bool Apply(double a, double b, out double r)
  {
    r = a - b;
    return !double.IsNaN(r);
  }
}

internal struct MultiplyDouble : IDoubleBinaryOp
{
  public static bool Apply(double a, double b, out double r)
  {
    r = a * b;
    return !double.IsNaN(r);
  }
}

internal struct DivideDouble : IDoubleBinaryOp
{
  public static bool Apply(double a, double b, out double r)
  {
    if (b == 0)
      throw AddInt64.DivisionByZero();
    r = a / b;
    return !double.IsNaN(r);
  }
}

internal struct ModuloDouble : IDoubleBinaryOp
{
  public static bool Apply(double a, double b, out double r)
  {
    if (b == 0)
      throw AddInt64.DivisionByZero();
    // SQLite's % converts real operands to integers: a divisor that truncates to zero makes NULL.
    var ib = (long)b;
    if (ib == 0)
    {
      r = 0;
      return false;
    }
    r = ib == -1 ? 0 : (long)a % ib;
    return true;
  }
}

internal sealed class VInt64Binary<TOp> : VExpr where TOp : struct, IInt64BinaryOp
{
  readonly VExpr left;

  readonly VExpr right;

  public VInt64Binary(VExpr left, VExpr right, SqlType type)
  {
    this.left = left;
    this.right = right;
    Type = type;
  }

  public override Vector Evaluate(DataChunk input, ExecContext context)
  {
    var l = left.Evaluate(input, context);
    var r = right.Evaluate(input, context);
    var count = input.Count;
    if (l.IsConstant && r.IsConstant)
    {
      var c = ConstantResult();
      if (l.IsNull(0) || r.IsNull(0) || !TOp.Apply(l.I64[0], r.I64[0], out var v))
        c.SetNull(0);
      else
        c.I64[0] = v;
      return c;
    }
    var o = Result(count);
    var od = o.I64;
    if (VectorKernels.PropagateNulls(l, r, o, count))
      return o;
    // Vector lanes first; an overflowing lane, even under a NULL, sends the chunk row by
    // row, which raises the error only for rows that are not NULL.
    if (VectorKernels.TryBinary<TOp>(l, r, od, count))
      return o;
    var anyNulls = l.HasNulls || r.HasNulls;
    if (!anyNulls)
    {
      var ld = l.I64;
      var rd = r.I64;
      if (r.IsConstant)
      {
        var b = rd[0];
        for (var i = 0; i < count; ++i)
        {
          if (!TOp.Apply(ld[i], b, out od[i]))
            o.SetNull(i);
        }
      }
      else if (l.IsConstant)
      {
        var a = ld[0];
        for (var i = 0; i < count; ++i)
        {
          if (!TOp.Apply(a, rd[i], out od[i]))
            o.SetNull(i);
        }
      }
      else
      {
        for (var i = 0; i < count; ++i)
        {
          if (!TOp.Apply(ld[i], rd[i], out od[i]))
            o.SetNull(i);
        }
      }
      return o;
    }
    for (var i = 0; i < count; ++i)
    {
      if (l.IsNull(i) || r.IsNull(i))
      {
        o.SetNull(i);
        continue;
      }
      if (!TOp.Apply(l.I64[l.IsConstant ? 0 : i], r.I64[r.IsConstant ? 0 : i], out od[i]))
        o.SetNull(i);
    }
    return o;
  }
}

internal sealed class VDoubleBinary<TOp> : VExpr where TOp : struct, IDoubleBinaryOp
{
  readonly VExpr left;

  readonly VExpr right;

  public VDoubleBinary(VExpr left, VExpr right)
  {
    this.left = left;
    this.right = right;
    Type = SqlType.Real;
  }

  public override Vector Evaluate(DataChunk input, ExecContext context)
  {
    var l = left.Evaluate(input, context);
    var r = right.Evaluate(input, context);
    var count = input.Count;
    if (l.IsConstant && r.IsConstant)
    {
      var c = ConstantResult();
      if (l.IsNull(0) || r.IsNull(0) || !TOp.Apply(l.F64[0], r.F64[0], out var v))
        c.SetNull(0);
      else
        c.F64[0] = v;
      return c;
    }
    var o = Result(count);
    var od = o.F64;
    if (VectorKernels.PropagateNulls(l, r, o, count))
      return o;
    // Vector lanes first; a NaN or a zero divisor, which make NULLs, sends the chunk row by row.
    if (VectorKernels.TryBinary<TOp>(l, r, od, count))
      return o;
    var ld = l.F64;
    var rd = r.F64;
    var lc = l.IsConstant;
    var rc = r.IsConstant;
    var anyNulls = l.HasNulls || r.HasNulls;
    for (var i = 0; i < count; ++i)
    {
      if (anyNulls && (l.IsNull(i) || r.IsNull(i)))
      {
        o.SetNull(i);
        continue;
      }
      if (!TOp.Apply(ld[lc ? 0 : i], rd[rc ? 0 : i], out od[i]))
        o.SetNull(i);
    }
    return o;
  }
}

internal sealed class VDecimalBinary : VExpr
{
  readonly VExpr left;

  readonly VExpr right;

  readonly BinaryOp op;

  public VDecimalBinary(VExpr left, VExpr right, BinaryOp op)
  {
    this.left = left;
    this.right = right;
    this.op = op;
    Type = SqlType.Decimal;
  }

  public override Vector Evaluate(DataChunk input, ExecContext context)
  {
    var l = left.Evaluate(input, context);
    var r = right.Evaluate(input, context);
    var count = l.IsConstant && r.IsConstant ? 1 : input.Count;
    var o = l.IsConstant && r.IsConstant ? ConstantResult() : Result(count);
    for (var i = 0; i < count; ++i)
    {
      if (l.IsNull(i) || r.IsNull(i))
      {
        o.SetNull(i);
        continue;
      }
      var a = l.Dec[l.IsConstant ? 0 : i];
      var b = r.Dec[r.IsConstant ? 0 : i];
      try
      {
        switch (op)
        {
          case BinaryOp.Add:
            o.Dec[i] = a + b;
            break;
          case BinaryOp.Subtract:
            o.Dec[i] = a - b;
            break;
          case BinaryOp.Multiply:
            o.Dec[i] = a * b;
            break;
          case BinaryOp.Divide:
            if (b == 0)
              throw AddInt64.DivisionByZero();
            o.Dec[i] = a / b;
            break;
          case BinaryOp.Modulo:
            if (b == 0)
              throw AddInt64.DivisionByZero();
            o.Dec[i] = a % b;
            break;
        }
      }
      catch (OverflowException)
      {
        throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Range, "decimal overflow");
      }
    }
    return o;
  }
}

// ───────────────────────────── Comparisons ─────────────────────────────

internal interface ICompareOp
{
  static abstract bool Test(int comparison);
}

internal struct EqualOp : ICompareOp
{
  public static bool Test(int c) => c == 0;
}

internal struct NotEqualOp : ICompareOp
{
  public static bool Test(int c) => c != 0;
}

internal struct LessOp : ICompareOp
{
  public static bool Test(int c) => c < 0;
}

internal struct LessOrEqualOp : ICompareOp
{
  public static bool Test(int c) => c <= 0;
}

internal struct GreaterOp : ICompareOp
{
  public static bool Test(int c) => c > 0;
}

internal struct GreaterOrEqualOp : ICompareOp
{
  public static bool Test(int c) => c >= 0;
}

/// <summary>Compares two Int64-backed vectors (integers, booleans, dates, times, timestamps).</summary>
internal sealed class VInt64Compare<TOp> : VExpr where TOp : struct, ICompareOp
{
  readonly VExpr left;

  readonly VExpr right;

  public VInt64Compare(VExpr left, VExpr right)
  {
    this.left = left;
    this.right = right;
    Type = SqlType.Boolean;
  }

  public override Vector Evaluate(DataChunk input, ExecContext context)
  {
    var l = left.Evaluate(input, context);
    var r = right.Evaluate(input, context);
    if (l.IsConstant && r.IsConstant)
    {
      var c = ConstantResult();
      if (l.IsNull(0) || r.IsNull(0))
        c.SetNull(0);
      else
        c.I64[0] = TOp.Test(l.I64[0].CompareTo(r.I64[0])) ? 1 : 0;
      return c;
    }
    var count = input.Count;
    var o = Result(count);
    if (!VectorKernels.PropagateNulls(l, r, o, count))
      VectorKernels.Compare<TOp>(l, r, o.I64, count);
    return o;
  }
}

/// <summary>Only exactly representable integers can match a REAL hash key.</summary>
internal sealed class VExactRealKey(VExpr operand) : VExpr
{
  public override Vector Evaluate(DataChunk input, ExecContext context)
  {
    var values = operand.Evaluate(input, context);
    var output = values.IsConstant ? ConstantResult() : Result(input.Count);
    var count = values.IsConstant ? 1 : input.Count;
    for (var i = 0; i < count; ++i)
    {
      var n = values.I64[i];
      var d = (double)n;
      if (values.IsNull(i) || d >= 9223372036854775808.0 || (long)d != n)
        output.SetNull(i);
      else
        output.F64[i] = d;
    }
    return output;
  }
}

/// <summary>Compares compatible vectors, with a collation for text.</summary>
internal sealed class VGenericCompare<TOp> : VExpr where TOp : struct, ICompareOp
{
  readonly VExpr left;

  readonly VExpr right;

  readonly Collation collation;

  readonly bool nullSafe;

  public VGenericCompare(VExpr left, VExpr right, Collation collation, bool nullSafe = false)
  {
    this.left = left;
    this.right = right;
    this.collation = collation;
    this.nullSafe = nullSafe;
    Type = SqlType.Boolean;
  }

  public override Vector Evaluate(DataChunk input, ExecContext context)
  {
    var l = left.Evaluate(input, context);
    var r = right.Evaluate(input, context);
    var constant = l.IsConstant && r.IsConstant;
    var physical = l.Type.Physical();
    if (!constant && physical is PhysicalType.Int64 or PhysicalType.Double && r.Type.Physical() == physical)
      return EvaluateNumeric(l, r, input.Count);
    var count = constant ? 1 : input.Count;
    var o = constant ? ConstantResult() : Result(count);
    var od = o.I64;
    for (var i = 0; i < count; ++i)
    {
      var ln = l.IsNull(i);
      var rn = r.IsNull(i);
      if (ln || rn)
      {
        if (nullSafe)
          od[i] = TOp.Test(ln && rn ? 0 : 1) ? 1 : 0;
        else
          o.SetNull(i);
        continue;
      }
      var li = l.IsConstant ? 0 : i;
      var ri = r.IsConstant ? 0 : i;
      int c;
      switch (physical)
      {
        case PhysicalType.Int64:
          c = r.Type == SqlType.Real ? Comparison.IntegerReal(l.I64[li], r.F64[ri]) : l.I64[li].CompareTo(r.I64[ri]);
          break;
        case PhysicalType.Double:
          c = r.Type == SqlType.Integer ? -Comparison.IntegerReal(r.I64[ri], l.F64[li]) : l.F64[li].CompareTo(r.F64[ri]);
          break;
        case PhysicalType.Decimal:
          c = l.Dec[li].CompareTo(r.Dec[ri]);
          break;
        case PhysicalType.Guid:
          c = Comparison.CompareGuid(l.Guids[li], r.Guids[ri]);
          break;
        default:
          c = l.Type == SqlType.Text
              ? Comparison.CompareText(l.Bytes[li].Span, r.Bytes[ri].Span, collation)
              : l.Bytes[li].Span.SequenceCompareTo(r.Bytes[ri].Span);
          break;
      }
      od[i] = TOp.Test(c) ? 1 : 0;
    }
    return o;
  }

  /// <summary>Doubles, and integers under IS and IS NOT, compared by the kernels.</summary>
  Vector EvaluateNumeric(Vector l, Vector r, int count)
  {
    var o = Result(count);
    if (!nullSafe && VectorKernels.PropagateNulls(l, r, o, count))
      return o;
    if (l.Type.Physical() == PhysicalType.Double)
      VectorKernels.CompareDouble<TOp>(l, r, o.I64, count);
    else
      VectorKernels.Compare<TOp>(l, r, o.I64, count);
    if (nullSafe && (l.HasNulls || r.HasNulls))
    {
      // IS and IS NOT: two NULLs are equal, a NULL and a value are not, and the result is never NULL.
      var od = o.I64;
      for (var i = 0; i < count; ++i)
      {
        var ln = l.IsNull(i);
        var rn = r.IsNull(i);
        if (ln || rn)
          od[i] = TOp.Test(ln && rn ? 0 : 1) ? 1 : 0;
      }
    }
    return o;
  }
}

// ───────────────────────────── Logic ─────────────────────────────

// A compiled expression owns its slot. Borrow the vector for this chunk only.
internal sealed class VBetweenValue : VExpr
{
  public Vector Value;

  public override Vector Evaluate(DataChunk input, ExecContext context) => Value;
}

internal sealed class VBetween(VExpr operand, VBetweenValue slot, VExpr test) : VExpr
{
  public override Vector Evaluate(DataChunk input, ExecContext context)
  {
    slot.Value = operand.Evaluate(input, context);
    try { return test.Evaluate(input, context); }
    finally { slot.Value = null; }
  }
}

internal sealed class VAnd(VExpr left, VExpr right) : VExpr
{
  public override Vector Evaluate(DataChunk input, ExecContext context)
  {
    Type = SqlType.Boolean;
    var l = left.Evaluate(input, context);
    var r = right.Evaluate(input, context);
    var constant = l.IsConstant && r.IsConstant;
    var count = constant ? 1 : input.Count;
    var o = constant ? ConstantResult() : Result(count);
    var od = o.I64;
    if (!l.IsConstant && !r.IsConstant)
    {
      if (!l.HasNulls && !r.HasNulls)
        Kernels.And(l.I64, r.I64, od.AsSpan(0, count));
      else
        o.HasNulls = Kernels.And(l.I64, VectorKernels.NullsOrZeros(l, count), r.I64, VectorKernels.NullsOrZeros(r, count), od.AsSpan(0, count), o.Nulls);
      return o;
    }
    for (var i = 0; i < count; ++i)
    {
      var ln = l.IsNull(i);
      var rn = r.IsNull(i);
      var lv = !ln && l.I64[l.IsConstant ? 0 : i] != 0;
      var rv = !rn && r.I64[r.IsConstant ? 0 : i] != 0;
      if ((!ln && !lv) || (!rn && !rv))
        od[i] = 0;
      else if (ln || rn)
        o.SetNull(i);
      else
        od[i] = 1;
    }
    return o;
  }
}

internal sealed class VOr(VExpr left, VExpr right) : VExpr
{
  public override Vector Evaluate(DataChunk input, ExecContext context)
  {
    Type = SqlType.Boolean;
    var l = left.Evaluate(input, context);
    var r = right.Evaluate(input, context);
    var constant = l.IsConstant && r.IsConstant;
    var count = constant ? 1 : input.Count;
    var o = constant ? ConstantResult() : Result(count);
    var od = o.I64;
    if (!l.IsConstant && !r.IsConstant)
    {
      if (!l.HasNulls && !r.HasNulls)
        Kernels.Or(l.I64, r.I64, od.AsSpan(0, count));
      else
        o.HasNulls = Kernels.Or(l.I64, VectorKernels.NullsOrZeros(l, count), r.I64, VectorKernels.NullsOrZeros(r, count), od.AsSpan(0, count), o.Nulls);
      return o;
    }
    for (var i = 0; i < count; ++i)
    {
      var ln = l.IsNull(i);
      var rn = r.IsNull(i);
      var lv = !ln && l.I64[l.IsConstant ? 0 : i] != 0;
      var rv = !rn && r.I64[r.IsConstant ? 0 : i] != 0;
      if (lv || rv)
        od[i] = 1;
      else if (ln || rn)
        o.SetNull(i);
      else
        od[i] = 0;
    }
    return o;
  }
}

internal sealed class VNot(VExpr operand) : VExpr
{
  public override Vector Evaluate(DataChunk input, ExecContext context)
  {
    Type = SqlType.Boolean;
    var v = operand.Evaluate(input, context);
    var count = v.IsConstant ? 1 : input.Count;
    var o = v.IsConstant ? ConstantResult() : Result(count);
    if (!v.IsConstant)
    {
      Kernels.IsZero(v.I64, o.I64.AsSpan(0, count));
      VectorKernels.PropagateNulls(v, o, count);
      return o;
    }
    for (var i = 0; i < count; ++i)
    {
      if (v.IsNull(i))
        o.SetNull(i);
      else
        o.I64[i] = v.I64[i] != 0 ? 0 : 1;
    }
    return o;
  }
}

internal sealed class VIsNull(VExpr operand, bool not) : VExpr
{
  public override Vector Evaluate(DataChunk input, ExecContext context)
  {
    Type = SqlType.Boolean;
    var v = operand.Evaluate(input, context);
    var count = v.IsConstant ? 1 : input.Count;
    var o = v.IsConstant ? ConstantResult() : Result(count);
    var od = o.I64;
    if (!v.HasNulls)
    {
      Array.Fill(od, not ? 1 : 0, 0, count);
      return o;
    }
    if (!v.IsConstant)
    {
      Kernels.NullTest(v.Nulls, not, od.AsSpan(0, count));
      return o;
    }
    for (var i = 0; i < count; ++i)
      od[i] = v.IsNull(i) != not ? 1 : 0;
    return o;
  }
}

/// <summary>Makes an Integer usable as a condition: x &lt;&gt; 0.</summary>
internal sealed class VTruth(VExpr operand) : VExpr
{
  public override Vector Evaluate(DataChunk input, ExecContext context)
  {
    Type = SqlType.Boolean;
    var v = operand.Evaluate(input, context);
    var count = v.IsConstant ? 1 : input.Count;
    var o = v.IsConstant ? ConstantResult() : Result(count);
    var physical = v.Type.Physical();
    if (physical == PhysicalType.Int64 && !v.IsConstant)
    {
      Kernels.IsNonZero(v.I64, o.I64.AsSpan(0, count));
      VectorKernels.PropagateNulls(v, o, count);
      return o;
    }
    for (var i = 0; i < count; ++i)
    {
      if (v.IsNull(i))
      {
        o.SetNull(i);
        continue;
      }
      o.I64[i] = physical switch
      {
        PhysicalType.Double => v.F64[i] != 0 ? 1 : 0,
        PhysicalType.Decimal => v.Dec[i] != 0 ? 1 : 0,
        PhysicalType.Bytes => Conversions.TextToReal(v.Bytes[i].ToUtf16()) != 0 ? 1 : 0,
        // A UUID has no truth value, as it has no CAST to BOOLEAN.
        PhysicalType.Guid => throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Mismatch, $"cannot cast {v.Type.DeclaredName()} to BOOLEAN"),
        _ => v.I64[i] != 0 ? 1 : 0,
      };
    }
    return o;
  }
}

internal sealed class VNegate : VExpr
{
  readonly VExpr operand;

  public VNegate(VExpr operand)
  {
    this.operand = operand;
    Type = operand.Type;
  }

  public override Vector Evaluate(DataChunk input, ExecContext context)
  {
    var v = operand.Evaluate(input, context);
    var count = v.IsConstant ? 1 : input.Count;
    var o = v.IsConstant ? ConstantResult() : Result(count);
    for (var i = 0; i < count; ++i)
    {
      if (v.IsNull(i))
      {
        o.SetNull(i);
        continue;
      }
      switch (Type.Physical())
      {
        case PhysicalType.Double:
          o.F64[i] = -v.F64[i];
          break;
        case PhysicalType.Decimal:
          o.Dec[i] = -v.Dec[i];
          break;
        default:
          if (v.I64[i] == long.MinValue)
            throw AddInt64.Overflow();
          o.I64[i] = -v.I64[i];
          break;
      }
    }
    return o;
  }
}

internal sealed class VBitwiseNot : VExpr
{
  readonly VExpr operand;

  public VBitwiseNot(VExpr operand)
  {
    this.operand = operand;
    Type = SqlType.Integer;
  }

  public override Vector Evaluate(DataChunk input, ExecContext context)
  {
    var v = operand.Evaluate(input, context);
    var count = v.IsConstant ? 1 : input.Count;
    var o = v.IsConstant ? ConstantResult() : Result(count);
    for (var i = 0; i < count; ++i)
    {
      if (v.IsNull(i))
        o.SetNull(i);
      else
        o.I64[i] = ~v.I64[i];
    }
    return o;
  }
}

internal sealed class VConcat : VExpr
{
  readonly VExpr left;

  readonly VExpr right;

  public VConcat(VExpr left, VExpr right)
  {
    this.left = left;
    this.right = right;
    Type = left.Type;
  }

  public override Vector Evaluate(DataChunk input, ExecContext context)
  {
    var l = left.Evaluate(input, context);
    var r = right.Evaluate(input, context);
    var constant = l.IsConstant && r.IsConstant;
    var count = constant ? 1 : input.Count;
    var o = constant ? ConstantResult() : Result(count);
    for (var i = 0; i < count; ++i)
    {
      if (l.IsNull(i) || r.IsNull(i))
      {
        o.SetNull(i);
        continue;
      }
      var a = l.Bytes[l.IsConstant ? 0 : i].Span;
      var b = r.Bytes[r.IsConstant ? 0 : i].Span;
      var bytes = new byte[a.Length + b.Length];
      a.CopyTo(bytes);
      b.CopyTo(bytes.AsSpan(a.Length));
      o.Bytes[i] = new BytesRef(bytes);
    }
    return o;
  }
}

internal sealed class VCast : VExpr
{
  readonly VExpr operand;

  readonly bool implicitConversion;

  /// <summary>CAST(x AS DECIMAL(p, s)): the precision and scale each value is fitted to, or -1.</summary>
  readonly int decimalPrecision;

  readonly int decimalScale;

  /// <summary>CAST(x AS VARCHAR(n)): the characters, or bytes of a blob, each value is cut to, or -1.</summary>
  readonly int maxLength;

  public VCast(VExpr operand, SqlType target, bool implicitConversion, int decimalPrecision = -1, int decimalScale = -1, int maxLength = -1)
  {
    this.operand = operand;
    Type = target;
    this.implicitConversion = implicitConversion;
    this.decimalPrecision = decimalPrecision;
    this.decimalScale = decimalScale;
    this.maxLength = maxLength;
  }

  public override Vector Evaluate(DataChunk input, ExecContext context)
  {
    var v = operand.Evaluate(input, context);
    var count = v.IsConstant ? 1 : input.Count;
    var o = v.IsConstant ? ConstantResult() : Result(count);
    var source = v.Type;
    // Temporal values share the integer buffer, but are not numeric widenings.
    if (source is SqlType.Integer or SqlType.Boolean && Type == SqlType.Real)
    {
      if (!v.IsConstant)
      {
        Kernels.ToDouble(v.I64, o.F64.AsSpan(0, count));
        VectorKernels.PropagateNulls(v, o, count);
        return o;
      }
      for (var i = 0; i < count; ++i)
      {
        if (v.IsNull(i))
          o.SetNull(i);
        else
          o.F64[i] = v.I64[i];
      }
      return o;
    }
    if (source == SqlType.Integer && Type == SqlType.Boolean && implicitConversion)
    {
      // Only an explicit cast or condition accepts arbitrary nonzero integers.
      for (var i = 0; i < count; ++i)
      {
        if (v.IsNull(i))
          o.SetNull(i);
        else if (v.I64[i] is 0 or 1)
          o.I64[i] = v.I64[i];
        else
          o.Set(i, Conversions.ConvertImplicit(v.Get(i), Type));
      }
      return o;
    }
    if (Type == SqlType.Integer && (source == SqlType.Boolean || !implicitConversion && source.Physical() == PhysicalType.Int64))
    {
      Array.Copy(v.I64, o.I64, count);
      if (v.HasNulls)
      {
        Array.Copy(v.Nulls, o.Nulls, count);
        o.HasNulls = true;
      }
      return o;
    }
    for (var i = 0; i < count; ++i)
    {
      var value = v.Get(i);
      var converted = implicitConversion ? Conversions.ConvertImplicit(in value, Type) : Conversions.Cast(in value, Type);
      if (decimalPrecision >= 0)
        converted = DecimalScale.Cast(in converted, decimalPrecision, decimalScale);
      else if (maxLength >= 0)
        converted = DeclaredLength.Truncate(in converted, maxLength);
      o.Set(i, in converted);
    }
    return o;
  }
}

/// <summary>CASE and IIF evaluate each branch on the rows that still need it.
/// COALESCE and IFNULL have no separate THEN arms: the first non-null test is the result.</summary>
internal sealed class VCase : VExpr
{
  readonly VExpr operand;
  readonly VExpr[] whens;
  readonly VExpr[] thens;
  readonly VExpr otherwise;
  readonly Collation[] whenCollations;
  int[] remaining;
  int[] selected;
  DataChunk subset;

  public VCase(VExpr operand, VExpr[] whens, VExpr[] thens, VExpr otherwise, SqlType type, Collation[] whenCollations = null)
  {
    this.operand = operand;
    this.whens = whens;
    this.thens = thens;
    this.otherwise = otherwise;
    this.whenCollations = whenCollations;
    Type = type;
  }

  public override Vector Evaluate(DataChunk input, ExecContext context)
  {
    var count = input.Count;
    if (count == 0)
      return Result(0);
    var key = operand?.Evaluate(input, context);
    var pending = count;
    Vector output = null;
    for (var w = 0; w < whens.Length; ++w)
    {
      var test = whens[w];
      var collation = whenCollations?[w] ?? Collation.Binary;
      var direct = pending == count || test is VColumn or VConstant;
      var condition = test.Evaluate(direct ? input : Gather(input, remaining.AsSpan(0, pending)), context);
      if (pending == count)
      {
        if (thens == null && !condition.HasNulls)
          return condition;
        if (count == 1 || (condition.IsConstant && (key == null || key.IsConstant)))
        {
          if (Matches(key, 0, condition, 0, collation))
            return thens == null ? condition : thens[w].Evaluate(input, context);
          continue;
        }
        if (remaining == null || remaining.Length < count)
        {
          remaining = new int[count];
          if (thens != null)
            selected = new int[count];
        }
      }

      // Keep original positions for the result and the once-evaluated CASE operand.
      // Only a gathered test uses positions relative to the pending rows.
      var next = 0;
      var matches = 0;
      for (var j = 0; j < pending; ++j)
      {
        var row = pending == count ? j : remaining[j];
        var index = direct ? row : j;
        if (!Matches(key, row, condition, index, collation))
          remaining[next++] = row;
        else if (thens == null)
          (output ??= Result(count)).CopyRow(condition, index, row);
        else
          selected[matches++] = row;
      }
      if (matches == count)
        return thens[w].Evaluate(input, context);
      if (matches > 0)
        Write(thens[w], selected.AsSpan(0, matches), input, context, output ??= Result(count));
      pending = next;
      if (pending == 0)
        return output;
    }

    if (pending == count && otherwise != null)
      return otherwise.Evaluate(input, context);
    output ??= Result(count);
    if (otherwise != null)
      Write(otherwise, remaining.AsSpan(0, pending), input, context, output);
    else
      for (var i = 0; i < pending; ++i)
        output.SetNull(pending == count ? i : remaining[i]);
    return output;
  }

  bool Matches(Vector key, int row, Vector condition, int index, Collation collation)
  {
    if (condition.IsNull(index))
      return false;
    if (key == null)
      return thens == null || condition.I64[condition.IsConstant ? 0 : index] != 0;
    if (key.IsNull(row))
      return false;
    var a = key.Get(row);
    var b = condition.Get(index);
    return Comparison.Compare(in a, in b, collation) == 0;
  }

  DataChunk Gather(DataChunk input, ReadOnlySpan<int> rows)
  {
    subset ??= new DataChunk(new Vector[input.ColumnCount], 0);
    subset.Gather(input, rows);
    return subset;
  }

  void Write(VExpr arm, ReadOnlySpan<int> rows, DataChunk input, ExecContext context, Vector output)
  {
    var direct = arm is VColumn or VConstant;
    var values = arm.Evaluate(direct ? input : Gather(input, rows), context);
    for (var i = 0; i < rows.Length; ++i)
      output.CopyRow(values, direct ? rows[i] : i, rows[i]);
  }
}

internal sealed class VFunction : VExpr
{
  readonly ScalarFunction function;

  readonly VExpr[] arguments;

  readonly SqlValue[] values;

  readonly Vector[] vectors;

  public VFunction(ScalarFunction function, VExpr[] arguments)
  {
    this.function = function;
    this.arguments = arguments;
    values = new SqlValue[arguments.Length];
    vectors = new Vector[arguments.Length];
    Type = function.ReturnType;
  }

  public override Vector Evaluate(DataChunk input, ExecContext context)
  {
    var constant = function.Deterministic;
    for (var a = 0; a < arguments.Length; ++a)
    {
      vectors[a] = arguments[a].Evaluate(input, context);
      constant &= vectors[a].IsConstant;
    }
    if (arguments.Length == 0 && !function.Deterministic)
      constant = false;
    var count = constant ? 1 : input.Count;
    var o = constant ? ConstantResult() : Result(count);
    for (var i = 0; i < count; ++i)
    {
      var hasNull = false;
      for (var a = 0; a < vectors.Length; ++a)
      {
        values[a] = vectors[a].Get(i);
        hasNull |= values[a].IsNull;
      }
      if (hasNull && function.PropagatesNull)
      {
        o.SetNull(i);
        continue;
      }
      var r = function.Invoke(values, context);
      if (r.IsNull)
        o.SetNull(i);
      else if (r.Type != Type && Type != SqlType.Null)
        o.Set(i, Conversions.Cast(in r, Type));
      else
        o.Set(i, in r);
    }
    return o;
  }
}

internal sealed class VInList : VExpr
{
  readonly VExpr operand;

  readonly VExpr[] values;

  readonly bool not;

  readonly Collation collation;

  HashSet<long> longSet;

  Vector[] listInputs;

  bool setHasNull;

  public VInList(VExpr operand, VExpr[] values, bool not, Collation collation, bool constantList)
  {
    this.operand = operand;
    this.values = values;
    this.not = not;
    this.collation = collation;
    Type = SqlType.Boolean;
    ConstantList = constantList;
  }

  bool ConstantList { get; }

  /// <summary>Lists of at most this many integers are tested by a SIMD compare per value instead of a hash lookup.</summary>
  internal const int ShortList = 16;

  // A constant list of integers, built once per execution: parameters can change between
  // executions, nothing else in it can.
  long longExecution = -1;

  long[] longValues;

  void BuildLongList(DataChunk input, ExecContext context)
  {
    if (longValues != null && longExecution == context.ExecutionId && context.ExecutionId != 0)
      return;
    longExecution = context.ExecutionId;
    longSet ??= [];
    longSet.Clear();
    setHasNull = false;
    foreach (var e in values)
    {
      var ev = e.Evaluate(input, context);
      if (ev.IsNull(0))
        setHasNull = true;
      else if (ev.Type.Physical() == PhysicalType.Int64)
        longSet.Add(ev.I64[0]);
      else if (Comparison.TryEqualityKey(ev.Get(0), SqlType.Integer, out var key))
        longSet.Add(key.Int64);
    }
    longValues = [.. longSet];
  }

  // A constant list of text, blobs or reals, built once per execution: bytes are compared
  // raw (collated first under a collation), reals by value.
  long setExecution = -1;

  bool setUsable;

  byte[][] byteValues;

  HashSet<ByteKey> byteSet;

  HashSet<double> doubleSet;

  bool collated;

  byte[] collateScratch;

  /// <summary>
  /// Builds the constant set when every value has the operand's type; false sends the
  /// comparison down the general path, which compares across types.
  /// </summary>
  bool TryConstantSet(DataChunk input, ExecContext context, SqlType type)
  {
    if (setExecution == context.ExecutionId && context.ExecutionId != 0)
      return setUsable;
    setExecution = context.ExecutionId;
    setUsable = false;
    setHasNull = false;
    collated = type == SqlType.Text && collation != Collation.Binary;
    var bytes = type == SqlType.Real ? null : new List<byte[]>();
    if (type == SqlType.Real)
      (doubleSet ??= []).Clear();
    foreach (var e in values)
    {
      var ev = e.Evaluate(input, context);
      if (ev.IsNull(0))
      {
        setHasNull = true;
        continue;
      }
      if (type == SqlType.Real)
      {
        if (ev.Type == type)
          doubleSet.Add(ev.F64[0]);
        else if (Comparison.TryEqualityKey(ev.Get(0), type, out var key))
          doubleSet.Add(key.Double);
        continue;
      }
      if (ev.Type != type)
        return false;
      var span = ev.Bytes[0].Span;
      if (collated)
        span = Comparison.Collate(span, collation, ref collateScratch);
      bytes.Add(span.ToArray());
    }
    if (bytes != null)
    {
      byteValues = [.. bytes];
      byteSet = byteValues.Length > 8 ? new HashSet<ByteKey>(byteValues.Select(b => new ByteKey(b)), ByteKeyComparer.Instance) : null;
    }
    setUsable = true;
    return true;
  }

  bool ContainsBytes(ReadOnlySpan<byte> span)
  {
    if (byteSet != null)
      return byteSet.GetAlternateLookup<ReadOnlySpan<byte>>().Contains(span);
    foreach (var b in byteValues)
    {
      if (span.SequenceEqual(b))
        return true;
    }
    return false;
  }

  public override Vector Evaluate(DataChunk input, ExecContext context)
  {
    var v = operand.Evaluate(input, context);
    var count = v.IsConstant ? 1 : input.Count;
    var o = v.IsConstant ? ConstantResult() : Result(count);
    if (ConstantList && v.Type.Physical() == PhysicalType.Int64)
    {
      BuildLongList(input, context);
      if (!v.IsConstant)
      {
        // Membership as 1 or 0 for every row (stale values under NULLs too), then the NULLs:
        // the operand's, and rows not found in a list with a NULL in it.
        var od = o.I64.AsSpan(0, count);
        if (longValues.Length <= ShortList)
          Kernels.In(v.I64, longValues, od);
        else
        {
          var data = v.I64;
          for (var i = 0; i < od.Length; ++i)
            od[i] = longSet.Contains(data[i]) ? 1 : 0;
        }
        VectorKernels.PropagateNulls(v, o, count);
        if (setHasNull)
        {
          for (var i = 0; i < od.Length; ++i)
          {
            if (od[i] == 0)
              o.SetNull(i);
          }
        }
        if (not)
          Kernels.IsZero(od, od);
        return o;
      }
      for (var i = 0; i < count; ++i)
      {
        if (v.IsNull(i))
        {
          o.SetNull(i);
          continue;
        }
        if (longSet.Contains(v.I64[i]))
          o.I64[i] = not ? 0 : 1;
        else if (setHasNull)
          o.SetNull(i);
        else
          o.I64[i] = not ? 1 : 0;
      }
      return o;
    }
    if (ConstantList && v.Type.Physical() is PhysicalType.Bytes or PhysicalType.Double && TryConstantSet(input, context, v.Type))
    {
      for (var i = 0; i < count; ++i)
      {
        if (v.IsNull(i))
        {
          o.SetNull(i);
          continue;
        }
        var r = v.IsConstant ? 0 : i;
        bool found;
        if (v.Type.Physical() == PhysicalType.Double)
        {
          var d = v.F64[r];
          found = doubleSet.Contains(d == 0 ? 0 : d);
        }
        else
        {
          var span = v.Bytes[r].Span;
          if (collated)
            span = Comparison.Collate(span, collation, ref collateScratch);
          found = ContainsBytes(span);
        }
        if (found)
          o.I64[i] = not ? 0 : 1;
        else if (setHasNull)
          o.SetNull(i);
        else
          o.I64[i] = not ? 1 : 0;
      }
      return o;
    }
    // Mixed exact and approximate values can require pairwise comparisons.
    // Reuse the scratch slots across input batches, including one-row writes.
    var lists = listInputs ??= new Vector[values.Length];
    var allConstant = v.IsConstant;
    for (var e = 0; e < values.Length; ++e)
    {
      lists[e] = values[e].Evaluate(input, context);
      allConstant &= lists[e].IsConstant;
    }
    if (v.IsConstant && !allConstant)
    {
      // A constant operand against per-row values: one result per row.
      count = input.Count;
      o = Result(count);
    }
    for (var i = 0; i < count; ++i)
    {
      if (v.IsNull(i))
      {
        o.SetNull(i);
        continue;
      }
      var x = v.Get(i);
      var found = false;
      var sawNull = false;
      foreach (var list in lists)
      {
        if (list.IsNull(i))
        {
          sawNull = true;
          continue;
        }
        var y = list.Get(i);
        if (Comparison.Compare(in x, in y, collation) == 0)
        {
          found = true;
          break;
        }
      }
      if (found)
        o.I64[i] = not ? 0 : 1;
      else if (sawNull)
        o.SetNull(i);
      else
        o.I64[i] = not ? 1 : 0;
    }
    Array.Clear(lists);
    return o;
  }
}

internal sealed class VLike : VExpr
{
  readonly VExpr operand;

  readonly VExpr pattern;

  readonly VExpr escape;

  readonly Parsing.LikeKind kind;

  readonly bool not;

  readonly bool caseSensitive;

  // The UTF-8 pattern and escape the matcher was made for.
  byte[] cachedPattern;

  int cachedEscape = -2;

  LikeMatcher matcher;

  public VLike(VExpr operand, VExpr pattern, VExpr escape, Parsing.LikeKind kind, bool not, bool caseSensitive)
  {
    this.operand = operand;
    this.pattern = pattern;
    this.escape = escape;
    this.kind = kind;
    this.not = not;
    this.caseSensitive = caseSensitive;
    Type = SqlType.Boolean;
  }

  public override Vector Evaluate(DataChunk input, ExecContext context)
  {
    var v = operand.Evaluate(input, context);
    var p = pattern.Evaluate(input, context);
    var e = escape?.Evaluate(input, context);
    var constant = v.IsConstant && p.IsConstant && (e?.IsConstant ?? true);
    var count = constant ? 1 : input.Count;
    var o = constant ? ConstantResult() : Result(count);
    // A constant pattern and escape give every row the matcher of the first row that reads them.
    var fixedPattern = p.IsConstant && (e?.IsConstant ?? true);
    LikeMatcher rowMatcher = null;
    for (var i = 0; i < count; ++i)
    {
      if (v.IsNull(i) || p.IsNull(i) || (e != null && e.IsNull(i)))
      {
        o.SetNull(i);
        continue;
      }
      if (rowMatcher == null || !fixedPattern)
        rowMatcher = Matcher(p, e, i);
      var text = v.Type is SqlType.Text or SqlType.Blob ? v.Bytes[v.IsConstant ? 0 : i].Span : System.Text.Encoding.UTF8.GetBytes(v.Get(i).ToString());
      o.I64[i] = rowMatcher.IsMatch(text) != not ? 1 : 0;
    }
    return o;
  }

  /// <summary>The matcher for row i's pattern and escape: the last one made while they stay the same.</summary>
  LikeMatcher Matcher(Vector p, Vector e, int i)
  {
    ReadOnlySpan<byte> patternBytes = p.Type is SqlType.Text or SqlType.Blob
        ? p.Bytes[p.IsConstant ? 0 : i].Span : System.Text.Encoding.UTF8.GetBytes(p.Get(i).ToString());
    var escapeChar = -1;
    if (e != null)
    {
      var es = e.Get(i).Span;
      if (System.Text.Rune.DecodeFromUtf8(es, out var rune, out var size) != System.Buffers.OperationStatus.Done || size != es.Length)
        throw ZoneTreeSqlException.Error("ESCAPE expression must be a single character");
      escapeChar = rune.Value;
    }
    if (matcher == null || cachedEscape != escapeChar || !patternBytes.SequenceEqual(cachedPattern))
    {
      matcher = LikeMatcher.Create(kind, System.Text.Encoding.UTF8.GetString(patternBytes), escapeChar, caseSensitive);
      cachedPattern = patternBytes.ToArray();
      cachedEscape = escapeChar;
    }
    return matcher;
  }
}
