using ZoneTree.Sql.Binding;
using ZoneTree.Sql.Catalog;
using ZoneTree.Sql.Execution;
using ZoneTree.Sql.Expressions;
using ZoneTree.Sql.Types;
using static ZoneTree.Sql.UnitTests.Expressions.KernelTests;

namespace ZoneTree.Sql.UnitTests.Expressions;

/// <summary>
/// Evaluates vector expressions over chunks with NULLs, constant vectors and constant NULLs,
/// at every length up to three vectors of bytes and one row, with the kernels forced to their
/// scalar loops and with SIMD, and requires the same NULLs, values and errors.
/// </summary>
public sealed class VectorExpressionTests
{
  [TearDown]
  public void Restore() => Kernels.ForceScalar = false;

  // Columns: 0 integers with NULLs, 1 integers without, 2 reals with NULLs, 3 reals without,
  // 4 booleans with NULLs, 5 small integers without NULLs.
  static DataChunk Chunk(Random random, int n)
  {
    var chunk = new DataChunk([SqlType.Integer, SqlType.Integer, SqlType.Real, SqlType.Real, SqlType.Boolean, SqlType.Integer], Math.Max(n, 1)) { Count = n };
    var i0 = Longs(random, n);
    var i1 = Longs(random, n);
    var r2 = Doubles(random, n);
    var r3 = Doubles(random, n);
    for (var i = 0; i < n; ++i)
    {
      chunk.Columns[0].I64[i] = i0[i];
      chunk.Columns[1].I64[i] = i1[i];
      chunk.Columns[2].F64[i] = r2[i];
      chunk.Columns[3].F64[i] = r3[i];
      chunk.Columns[4].I64[i] = random.Next(2);
      chunk.Columns[5].I64[i] = random.Next(-4, 5);
      // NULL rows keep their values: the engine leaves stale values under NULLs.
      if (random.Next(4) == 0)
        chunk.Columns[0].SetNull(i);
      if (random.Next(5) == 0)
        chunk.Columns[2].SetNull(i);
      if (random.Next(3) == 0)
        chunk.Columns[4].SetNull(i);
    }
    return chunk;
  }

  static VExpr Column(int index, SqlType type) => new VColumn(index) { Type = type };

  static VExpr Integer(long value) => new VConstant(SqlValue.Integer(value), SqlType.Integer);

  static VExpr Real(double value) => new VConstant(SqlValue.Real(value), SqlType.Real);

  static VExpr Null(SqlType type) => new VConstant(SqlValue.NullOf(type), type);

  static readonly VExpr I0 = Column(0, SqlType.Integer);
  static readonly VExpr I1 = Column(1, SqlType.Integer);
  static readonly VExpr R2 = Column(2, SqlType.Real);
  static readonly VExpr R3 = Column(3, SqlType.Real);
  static readonly VExpr B4 = Column(4, SqlType.Boolean);
  static readonly VExpr S5 = Column(5, SqlType.Integer);

  /// <summary>Each case builds a new expression: expressions keep result vectors between calls.</summary>
  static readonly (string Name, Func<VExpr> Build)[] Cases =
  [
    ("i0 < 5", () => new VInt64Compare<LessOp>(I0, Integer(5))),
    ("5 <= i0", () => new VInt64Compare<LessOrEqualOp>(Integer(5), I0)),
    ("i0 = i1", () => new VInt64Compare<EqualOp>(I0, I1)),
    ("i1 <> s5", () => new VInt64Compare<NotEqualOp>(I1, S5)),
    ("i0 > NULL", () => new VInt64Compare<GreaterOp>(I0, Null(SqlType.Integer))),
    ("NULL >= i1", () => new VInt64Compare<GreaterOrEqualOp>(Null(SqlType.Integer), I1)),
    ("r2 >= r3", () => new VGenericCompare<GreaterOrEqualOp>(R2, R3, Collation.Binary)),
    ("r2 < 0.5", () => new VGenericCompare<LessOp>(R2, Real(0.5), Collation.Binary)),
    ("-0.0 = r3", () => new VGenericCompare<EqualOp>(Real(-0.0), R3, Collation.Binary)),
    ("r2 IS r3", () => new VGenericCompare<EqualOp>(R2, R3, Collation.Binary, nullSafe: true)),
    ("r2 IS NOT NULL-real", () => new VGenericCompare<NotEqualOp>(R2, Null(SqlType.Real), Collation.Binary, nullSafe: true)),
    ("i0 IS s5", () => new VGenericCompare<EqualOp>(I0, S5, Collation.Binary, nullSafe: true)),
    ("b4 AND i0 < 3", () => new VAnd(B4, new VInt64Compare<LessOp>(I0, Integer(3)))),
    ("b4 OR r2 > 0", () => new VOr(B4, new VGenericCompare<GreaterOp>(R2, Real(0), Collation.Binary))),
    ("i1 > 0 AND s5 > 0", () => new VAnd(new VInt64Compare<GreaterOp>(I1, Integer(0)), new VInt64Compare<GreaterOp>(S5, Integer(0)))),
    ("i1 > 0 OR s5 > 0", () => new VOr(new VInt64Compare<GreaterOp>(I1, Integer(0)), new VInt64Compare<GreaterOp>(S5, Integer(0)))),
    ("b4 AND NULL", () => new VAnd(B4, Null(SqlType.Boolean))),
    ("true OR b4", () => new VOr(new VConstant(SqlValue.Boolean(true), SqlType.Boolean), B4)),
    ("NOT b4", () => new VNot(B4)),
    ("NOT i1 < 0", () => new VNot(new VInt64Compare<LessOp>(I1, Integer(0)))),
    ("i0 IS NULL", () => new VIsNull(I0, false)),
    ("r2 IS NOT NULL", () => new VIsNull(R2, true)),
    ("r3 IS NULL", () => new VIsNull(R3, false)),
    ("truth s5", () => new VTruth(S5)),
    ("truth i0", () => new VTruth(I0)),
    ("i0 + i1", () => new VInt64Binary<AddInt64>(I0, I1, SqlType.Integer)),
    ("s5 + i0", () => new VInt64Binary<AddInt64>(S5, I0, SqlType.Integer)),
    ("i1 - s5", () => new VInt64Binary<SubtractInt64>(I1, S5, SqlType.Integer)),
    ("7 - s5", () => new VInt64Binary<SubtractInt64>(Integer(7), S5, SqlType.Integer)),
    ("s5 * i1", () => new VInt64Binary<MultiplyInt64>(S5, I1, SqlType.Integer)),
    ("s5 * 3", () => new VInt64Binary<MultiplyInt64>(S5, Integer(3), SqlType.Integer)),
    ("i0 * NULL", () => new VInt64Binary<MultiplyInt64>(I0, Null(SqlType.Integer), SqlType.Integer)),
    ("i0 & i1", () => new VInt64Binary<BitAndInt64>(I0, I1, SqlType.Integer)),
    ("i0 / s5", () => new VInt64Binary<DivideInt64>(I0, S5, SqlType.Integer)),
    ("r2 + r3", () => new VDoubleBinary<AddDouble>(R2, R3)),
    ("r2 * 2", () => new VDoubleBinary<MultiplyDouble>(R2, Real(2))),
    ("1 - r3", () => new VDoubleBinary<SubtractDouble>(Real(1), R3)),
    ("r2 / r3", () => new VDoubleBinary<DivideDouble>(R2, R3)),
    ("r3 / 0.5", () => new VDoubleBinary<DivideDouble>(R3, Real(0.5))),
    ("CAST(i0 AS REAL)", () => new VCast(I0, SqlType.Real, false)),
    ("CAST(i1 AS REAL)", () => new VCast(I1, SqlType.Real, true)),
    ("CAST(NULL AS REAL)", () => new VCast(Null(SqlType.Integer), SqlType.Real, false)),
    ("s5 IN (1, 2)", () => new VInList(S5, [Integer(1), Integer(2)], false, Collation.Binary, true)),
    ("i0 NOT IN (0, -1, NULL)", () => new VInList(I0, [Integer(0), Integer(-1), Null(SqlType.Integer)], true, Collation.Binary, true)),
    ("s5 IN (20 values)", () => new VInList(S5, Enumerable.Range(-10, 20).Select(v => Integer(v)).ToArray(), false, Collation.Binary, true)),
    ("i0 BETWEEN -3 AND 4", () => new VRange<GreaterOrEqualOp, LessOrEqualOp>(I0, Integer(-3), Integer(4), new VAnd(new VInt64Compare<GreaterOrEqualOp>(I0, Integer(-3)), new VInt64Compare<LessOrEqualOp>(I0, Integer(4))))),
    ("i0 > -3 AND i0 < NULL", () => new VRange<GreaterOp, LessOp>(I0, Integer(-3), Null(SqlType.Integer), new VAnd(new VInt64Compare<GreaterOp>(I0, Integer(-3)), new VInt64Compare<LessOp>(I0, Null(SqlType.Integer))))),
    ("r2 > -0.0 AND r2 <= 3", () => new VRange<GreaterOp, LessOrEqualOp>(R2, Real(-0.0), Real(3), new VAnd(new VGenericCompare<GreaterOp>(R2, Real(-0.0), Collation.Binary), new VGenericCompare<LessOrEqualOp>(R2, Real(3), Collation.Binary)))),
  ];

  /// <summary>A result's NULLs and values, row by row; values only where not NULL, doubles as bits.</summary>
  static string Snapshot(VExpr e, DataChunk chunk)
  {
    Vector v;
    try
    {
      v = e.Evaluate(chunk, new ExecContext());
    }
    catch (ZoneTreeSqlException ex)
    {
      return "error: " + ex.Message;
    }
    var cells = new string[chunk.Count];
    for (var i = 0; i < chunk.Count; ++i)
    {
      var r = v.IsConstant ? 0 : i;
      cells[i] = v.HasNulls && v.Nulls[r] != 0 ? "NULL"
          : v.Type == SqlType.Real ? BitConverter.DoubleToInt64Bits(v.F64[r]).ToString(System.Globalization.CultureInfo.InvariantCulture)
          : v.I64[r].ToString(System.Globalization.CultureInfo.InvariantCulture);
    }
    return string.Join(",", cells);
  }

  [Test]
  public void SameResultsWithAndWithoutSimd()
  {
    var random = new Random(41);
    foreach (var n in Lengths())
    {
      var chunk = Chunk(random, n);
      foreach (var (name, build) in Cases)
      {
        var (scalar, vector) = Both(() => Snapshot(build(), chunk));
        Assert.That(vector, Is.EqualTo(scalar), $"{name}, n={n}");
      }
    }
  }

  /// <summary>Ranges with the AND of comparisons each replaces, built apart.</summary>
  static readonly (string Name, Func<VExpr> Range, Func<VExpr> And)[] Ranges =
  [
    ("i0 BETWEEN -3 AND 4",
        () => new VRange<GreaterOrEqualOp, LessOrEqualOp>(I0, Integer(-3), Integer(4), null),
        () => new VAnd(new VInt64Compare<GreaterOrEqualOp>(I0, Integer(-3)), new VInt64Compare<LessOrEqualOp>(I0, Integer(4)))),
    ("i1 > long.MinValue AND i1 < long.MaxValue",
        () => new VRange<GreaterOp, LessOp>(I1, Integer(long.MinValue), Integer(long.MaxValue), null),
        () => new VAnd(new VInt64Compare<GreaterOp>(I1, Integer(long.MinValue)), new VInt64Compare<LessOp>(I1, Integer(long.MaxValue)))),
    ("s5 >= 2 AND s5 < -1",
        () => new VRange<GreaterOrEqualOp, LessOp>(S5, Integer(2), Integer(-1), null),
        () => new VAnd(new VInt64Compare<GreaterOrEqualOp>(S5, Integer(2)), new VInt64Compare<LessOp>(S5, Integer(-1)))),
    ("r2 > -0.0 AND r2 <= 3",
        () => new VRange<GreaterOp, LessOrEqualOp>(R2, Real(-0.0), Real(3), null),
        () => new VAnd(new VGenericCompare<GreaterOp>(R2, Real(-0.0), Collation.Binary), new VGenericCompare<LessOrEqualOp>(R2, Real(3), Collation.Binary))),
    ("r3 >= -inf AND r3 <= 0",
        () => new VRange<GreaterOrEqualOp, LessOrEqualOp>(R3, Real(double.NegativeInfinity), Real(0), null),
        () => new VAnd(new VGenericCompare<GreaterOrEqualOp>(R3, Real(double.NegativeInfinity), Collation.Binary), new VGenericCompare<LessOrEqualOp>(R3, Real(0), Collation.Binary))),
  ];

  [Test]
  public void RangesMatchTheirAnd()
  {
    var random = new Random(42);
    foreach (var n in Lengths())
    {
      var chunk = Chunk(random, n);
      foreach (var (name, range, and) in Ranges)
      {
        var expected = Snapshot(and(), chunk);
        var (scalar, vector) = Both(() => Snapshot(range(), chunk));
        Assert.That(scalar, Is.EqualTo(expected), $"{name} scalar, n={n}");
        Assert.That(vector, Is.EqualTo(expected), $"{name} vector, n={n}");
      }
    }
  }

  static BoundExpr Constant(long value) => new BoundConstant { Value = SqlValue.Integer(value), Type = SqlType.Integer };

  static BoundBinary Compare(BinaryOp op, BoundExpr left, BoundExpr right) => new() { Op = op, Left = left, Right = right, Type = SqlType.Boolean };

  static BoundBinary And(BoundExpr left, BoundExpr right) => new() { Op = BinaryOp.And, Left = left, Right = right, Type = SqlType.Boolean };

  [Test]
  public void CompilerFusesRanges()
  {
    var compiler = new ExpressionCompiler(null);
    var x = new BoundColumn { Index = 0, Type = SqlType.Integer };
    var y = new BoundColumn { Index = 1, Type = SqlType.Integer };
    var r = new BoundColumn { Index = 2, Type = SqlType.Real };
    var half = new BoundConstant { Value = SqlValue.Real(0.5), Type = SqlType.Real };
    Assert.That(compiler.Compile(And(Compare(BinaryOp.GreaterOrEqual, x, Constant(-3)), Compare(BinaryOp.LessOrEqual, x, Constant(4)))),
        Is.InstanceOf<VRange<GreaterOrEqualOp, LessOrEqualOp>>());
    // Upper bound first, and the constant on the left of the lower bound.
    Assert.That(compiler.Compile(And(Compare(BinaryOp.Less, x, Constant(4)), Compare(BinaryOp.Less, Constant(-3), x))),
        Is.InstanceOf<VRange<GreaterOp, LessOp>>());
    Assert.That(compiler.Compile(And(Compare(BinaryOp.Greater, r, half), Compare(BinaryOp.LessOrEqual, r, half))),
        Is.InstanceOf<VRange<GreaterOp, LessOrEqualOp>>());
    // Not ranges: two columns, two lower bounds, a bound that reads a column, a constant of another type.
    Assert.That(compiler.Compile(And(Compare(BinaryOp.GreaterOrEqual, x, Constant(-3)), Compare(BinaryOp.LessOrEqual, y, Constant(4)))), Is.InstanceOf<VAnd>());
    Assert.That(compiler.Compile(And(Compare(BinaryOp.GreaterOrEqual, x, Constant(-3)), Compare(BinaryOp.Greater, x, Constant(4)))), Is.InstanceOf<VAnd>());
    Assert.That(compiler.Compile(And(Compare(BinaryOp.GreaterOrEqual, x, y), Compare(BinaryOp.LessOrEqual, x, Constant(4)))), Is.InstanceOf<VAnd>());
    Assert.That(compiler.Compile(And(Compare(BinaryOp.GreaterOrEqual, r, Constant(-3)), Compare(BinaryOp.LessOrEqual, r, half))), Is.InstanceOf<VAnd>());
    Assert.That(compiler.Compile(And(Compare(BinaryOp.Equal, x, Constant(-3)), Compare(BinaryOp.LessOrEqual, x, Constant(4)))), Is.InstanceOf<VAnd>());
  }
}
