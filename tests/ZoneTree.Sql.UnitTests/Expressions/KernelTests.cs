using System.Numerics;
using ZoneTree.Sql.Expressions;

namespace ZoneTree.Sql.UnitTests.Expressions;

/// <summary>
/// Checks each SIMD kernel against its scalar loop (Kernels.ForceScalar) and against a plain
/// reference, on random data with boundary values, for every length up to three vectors of
/// bytes and one row, and for full chunks.
/// </summary>
public sealed class KernelTests
{
  /// <summary>Kernels over NULL bytes work in blocks of Vector&lt;byte&gt;.Count rows, the widest unit.</summary>
  static readonly int MaxLength = 3 * Vector<byte>.Count + 1;

  internal static IEnumerable<int> Lengths() => Enumerable.Range(0, MaxLength + 1).Concat([255, 2047, 2048, 2049]);

  internal static readonly long[] LongEdges =
  [
    long.MinValue, long.MinValue + 1, long.MaxValue, long.MaxValue - 1, 0, 1, -1, 2, -2,
    int.MaxValue, int.MinValue, (long)int.MaxValue + 1, (long)int.MinValue - 1, 1L << 32, -(1L << 32),
    1L << 48, -(1L << 48), (1L << 48) - 1, 1L << 62, -(1L << 62), 3037000499, -3037000499, 3037000500,
  ];

  internal static readonly double[] DoubleEdges =
  [
    0.0, -0.0, 1, -1, 0.5, -0.5, double.PositiveInfinity, double.NegativeInfinity, double.MaxValue, -double.MaxValue,
    double.Epsilon, -double.Epsilon, 1e300, -1e300, 1e-300, 0.1, 3, -3,
  ];

  [TearDown]
  public void Restore() => Kernels.ForceScalar = false;

  /// <summary>Values that are often equal (a small range) with boundary values among them.</summary>
  internal static long[] Longs(Random random, int n)
  {
    var values = new long[n];
    for (var i = 0; i < n; ++i)
    {
      values[i] = random.Next(4) switch
      {
        0 => LongEdges[random.Next(LongEdges.Length)],
        1 => random.NextInt64(),
        2 => random.NextInt64(-1_000_000, 1_000_000),
        _ => random.Next(-5, 6),
      };
    }
    return values;
  }

  internal static double[] Doubles(Random random, int n, bool nan = false)
  {
    var values = new double[n];
    for (var i = 0; i < n; ++i)
    {
      values[i] = random.Next(5) switch
      {
        0 => DoubleEdges[random.Next(DoubleEdges.Length)],
        1 => (random.NextDouble() - 0.5) * 1e6,
        2 => random.Next(-5, 6) * 0.5,
        3 when nan && random.Next(40) == 0 => double.NaN,
        _ => random.Next(-5, 6),
      };
    }
    return values;
  }

  internal static byte[] Nulls(Random random, int n, int oneIn)
  {
    var nulls = new byte[n];
    for (var i = 0; i < n; ++i)
      nulls[i] = random.Next(oneIn) == 0 ? (byte)1 : (byte)0;
    return nulls;
  }

  /// <summary>Runs f with the scalar loops, then with vectors; both results are returned.</summary>
  internal static (T Scalar, T Vector) Both<T>(Func<T> f)
  {
    Kernels.ForceScalar = true;
    T scalar;
    try
    {
      scalar = f();
    }
    finally
    {
      Kernels.ForceScalar = false;
    }
    return (scalar, f());
  }

  static void CompareLongs<TOp>(Func<int, bool> test) where TOp : struct, ICompareOp
  {
    var random = new Random(typeof(TOp).Name.Length);
    foreach (var n in Lengths())
    {
      var a = Longs(random, n);
      var b = Longs(random, n);
      // Equal values often: half of b copies a.
      for (var i = 0; i < n; i += 2)
        b[i] = a[i];
      var c = n > 0 ? a[n / 2] : 7;
      long[] Run(Action<long[]> kernel)
      {
        var o = new long[n];
        kernel(o);
        return o;
      }
      var cases = new (string Name, Func<long[]> Run, Func<int, long> Expected)[]
      {
        ("rows, rows", () => Run(o => Kernels.Compare<TOp, RowsOperand, RowsOperand>(a, b, o)), i => test(a[i].CompareTo(b[i])) ? 1 : 0),
        ("rows, constant", () => Run(o => Kernels.Compare<TOp, RowsOperand, ConstantOperand>(a, [c], o)), i => test(a[i].CompareTo(c)) ? 1 : 0),
        ("constant, rows", () => Run(o => Kernels.Compare<TOp, ConstantOperand, RowsOperand>([c], b, o)), i => test(c.CompareTo(b[i])) ? 1 : 0),
      };
      foreach (var (name, run, expected) in cases)
      {
        var (scalar, vector) = Both(run);
        var reference = Enumerable.Range(0, n).Select(expected).ToArray();
        Assert.That(scalar, Is.EqualTo(reference), $"{typeof(TOp).Name} {name} scalar, n={n}");
        Assert.That(vector, Is.EqualTo(reference), $"{typeof(TOp).Name} {name} vector, n={n}");
      }
    }
  }

  [Test]
  public void CompareInt64()
  {
    CompareLongs<EqualOp>(c => c == 0);
    CompareLongs<NotEqualOp>(c => c != 0);
    CompareLongs<LessOp>(c => c < 0);
    CompareLongs<LessOrEqualOp>(c => c <= 0);
    CompareLongs<GreaterOp>(c => c > 0);
    CompareLongs<GreaterOrEqualOp>(c => c >= 0);
  }

  static void CompareDoubles<TOp>(Func<int, bool> test, bool nan) where TOp : struct, ICompareOp
  {
    var random = new Random(typeof(TOp).Name.Length + (nan ? 100 : 0));
    foreach (var n in Lengths())
    {
      var a = Doubles(random, n, nan);
      var b = Doubles(random, n, nan);
      for (var i = 0; i < n; i += 3)
        b[i] = a[i];
      // -0.0 against 0.0 compares equal.
      for (var i = 1; i < n; i += 7)
      {
        a[i] = 0.0;
        b[i] = -0.0;
      }
      var c = n > 0 ? a[n / 2] : 0.5;
      long[] Run(Action<long[]> kernel)
      {
        var o = new long[n];
        kernel(o);
        return o;
      }
      var cases = new (string Name, Func<long[]> Run, Func<int, long> Expected)[]
      {
        ("rows, rows", () => Run(o => Kernels.Compare<TOp, RowsOperand, RowsOperand>(a, b, o)), i => test(a[i].CompareTo(b[i])) ? 1 : 0),
        ("rows, constant", () => Run(o => Kernels.Compare<TOp, RowsOperand, ConstantOperand>(a, [c], o)), i => test(a[i].CompareTo(c)) ? 1 : 0),
        ("constant, rows", () => Run(o => Kernels.Compare<TOp, ConstantOperand, RowsOperand>([c], b, o)), i => test(c.CompareTo(b[i])) ? 1 : 0),
      };
      foreach (var (name, run, expected) in cases)
      {
        var (scalar, vector) = Both(run);
        var reference = Enumerable.Range(0, n).Select(expected).ToArray();
        Assert.That(scalar, Is.EqualTo(reference), $"{typeof(TOp).Name} {name} scalar, n={n}");
        Assert.That(vector, Is.EqualTo(reference), $"{typeof(TOp).Name} {name} vector, n={n}");
      }
    }
  }

  [TestCase(false)]
  [TestCase(true)]
  public void CompareDouble(bool nan)
  {
    CompareDoubles<EqualOp>(c => c == 0, nan);
    CompareDoubles<NotEqualOp>(c => c != 0, nan);
    CompareDoubles<LessOp>(c => c < 0, nan);
    CompareDoubles<LessOrEqualOp>(c => c <= 0, nan);
    CompareDoubles<GreaterOp>(c => c > 0, nan);
    CompareDoubles<GreaterOrEqualOp>(c => c >= 0, nan);
  }

  static void CheckRange<TLow, THigh>(bool lowInclusive, bool highInclusive) where TLow : struct, ICompareOp where THigh : struct, ICompareOp
  {
    var random = new Random(lowInclusive ? 3 : 4);
    foreach (var n in Lengths())
    {
      var x = Longs(random, n);
      long low = -3, high = 4;
      var (scalar, vector) = Both(() =>
      {
        var o = new long[n];
        Kernels.Range<TLow, THigh>(x, low, high, o);
        return o;
      });
      var reference = x.Select(v => (lowInclusive ? v >= low : v > low) && (highInclusive ? v <= high : v < high) ? 1L : 0).ToArray();
      Assert.That(scalar, Is.EqualTo(reference), $"scalar n={n}");
      Assert.That(vector, Is.EqualTo(reference), $"vector n={n}");
      var d = Doubles(random, n, nan: true);
      double dl = -0.0, dh = 2.5;
      var (ds, dv) = Both(() =>
      {
        var o = new long[n];
        Kernels.Range<TLow, THigh>(d, dl, dh, o);
        return o;
      });
      var dr = d.Select(v => (lowInclusive ? v.CompareTo(dl) >= 0 : v.CompareTo(dl) > 0) && (highInclusive ? v.CompareTo(dh) <= 0 : v.CompareTo(dh) < 0) ? 1L : 0).ToArray();
      Assert.That(ds, Is.EqualTo(dr), $"double scalar n={n}");
      Assert.That(dv, Is.EqualTo(dr), $"double vector n={n}");
    }
  }

  [Test]
  public void Range()
  {
    CheckRange<GreaterOrEqualOp, LessOrEqualOp>(true, true);
    CheckRange<GreaterOp, LessOrEqualOp>(false, true);
    CheckRange<GreaterOrEqualOp, LessOp>(true, false);
    CheckRange<GreaterOp, LessOp>(false, false);
  }

  [Test]
  public void InList()
  {
    var random = new Random(11);
    foreach (var n in Lengths())
    {
      var x = Longs(random, n);
      foreach (long[] list in new[] { new long[] { 3 }, [long.MinValue, 0, -2], [1, 2, 3, 4, 5, 6, 7, long.MaxValue, -5, 9, 10, 11, 12, 13, 14, 15] })
      {
        var (scalar, vector) = Both(() =>
        {
          var o = new long[n];
          Kernels.In(x, list, o);
          return o;
        });
        var reference = x.Select(v => list.Contains(v) ? 1L : 0).ToArray();
        Assert.That(scalar, Is.EqualTo(reference), $"scalar n={n}");
        Assert.That(vector, Is.EqualTo(reference), $"vector n={n}");
      }
    }
  }

  [Test]
  public void Logic()
  {
    var random = new Random(12);
    foreach (var n in Lengths())
    {
      // Truth values are usually 0 or 1, but any nonzero integer is true.
      var a = Enumerable.Range(0, n).Select(_ => random.Next(5) switch { 0 => 0L, 1 => 1, 2 => 0, 3 => 1, _ => LongEdges[random.Next(LongEdges.Length)] }).ToArray();
      var b = Enumerable.Range(0, n).Select(_ => random.Next(3) == 0 ? 0L : 1).ToArray();
      var an = Nulls(random, n, 4);
      var bn = Nulls(random, n, 3);
      // Nonzero NULL bytes other than 1 still mean NULL.
      for (var i = 0; i < n; i += 11)
        an[i] = an[i] == 0 ? (byte)0 : (byte)0x80;

      long[] Unary(Action<long[]> kernel)
      {
        var o = new long[n];
        kernel(o);
        return o;
      }
      void Check(string name, Func<long[]> run, Func<int, long> expected)
      {
        var (scalar, vector) = Both(run);
        var reference = Enumerable.Range(0, n).Select(expected).ToArray();
        Assert.That(scalar, Is.EqualTo(reference), $"{name} scalar n={n}");
        Assert.That(vector, Is.EqualTo(reference), $"{name} vector n={n}");
      }
      Check("and", () => Unary(o => Kernels.And(a, b, o)), i => a[i] != 0 && b[i] != 0 ? 1 : 0);
      Check("or", () => Unary(o => Kernels.Or(a, b, o)), i => a[i] != 0 || b[i] != 0 ? 1 : 0);
      Check("not", () => Unary(o => Kernels.IsZero(a, o)), i => a[i] == 0 ? 1 : 0);
      Check("truth", () => Unary(o => Kernels.IsNonZero(a, o)), i => a[i] != 0 ? 1 : 0);
      Check("is null", () => Unary(o => Kernels.NullTest(an, false, o)), i => an[i] != 0 ? 1 : 0);
      Check("is not null", () => Unary(o => Kernels.NullTest(an, true, o)), i => an[i] == 0 ? 1 : 0);

      // Three-valued AND and OR: compare truth values and NULLs, not values under NULLs.
      foreach (var and in new[] { true, false })
      {
        var (scalar, vector) = Both(() =>
        {
          var o = new long[n];
          var on = new byte[n];
          var any = and ? Kernels.And(a, an, b, bn, o, on) : Kernels.Or(a, an, b, bn, o, on);
          return (o, on, any);
        });
        for (var i = 0; i < n; ++i)
        {
          bool? x = an[i] != 0 ? null : a[i] != 0;
          bool? y = bn[i] != 0 ? null : b[i] != 0;
          var expected = and ? x & y : x | y;
          foreach (var (name, r) in new[] { ("scalar", scalar), ("vector", vector) })
          {
            Assert.That(r.on[i] != 0, Is.EqualTo(expected == null), $"{(and ? "and" : "or")} {name} NULL n={n} i={i}");
            if (expected != null)
              Assert.That(r.o[i], Is.EqualTo(expected.Value ? 1 : 0), $"{(and ? "and" : "or")} {name} value n={n} i={i}");
          }
        }
        Assert.That(scalar.any, Is.EqualTo(scalar.on.Any(x => x != 0)));
        Assert.That(vector.any, Is.EqualTo(vector.on.Any(x => x != 0)));
      }

      var (orScalar, orVector) = Both(() =>
      {
        var o = new byte[n];
        return (o, Kernels.Or(an, bn, o));
      });
      var orReference = Enumerable.Range(0, n).Select(i => (byte)(an[i] | bn[i])).ToArray();
      Assert.That(orScalar.o, Is.EqualTo(orReference));
      Assert.That(orVector.o, Is.EqualTo(orReference));
      Assert.That(orScalar.Item2, Is.EqualTo(orReference.Any(x => x != 0)));
      Assert.That(orVector.Item2, Is.EqualTo(orReference.Any(x => x != 0)));
    }
  }

  [Test]
  public void SelectTrue()
  {
    var random = new Random(13);
    foreach (var n in Lengths())
    {
      foreach (var density in new[] { 0, 1, 2, 10, 11 })
      {
        // density 0: nothing selected; 1: everything; else about one in density.
        var mask = Enumerable.Range(0, n).Select(_ => density switch
        {
          0 => 0L,
          1 => random.Next(3) == 0 ? -7 : 1,
          _ => random.Next(density) == 0 ? 1 : 0,
        }).ToArray();
        var nulls = Nulls(random, n, 5);
        foreach (var withNulls in new[] { false, true })
        {
          var (scalar, vector) = Both(() =>
          {
            var selection = new int[n];
            var count = Kernels.SelectTrue(mask, withNulls ? nulls : default, selection);
            return selection[..count];
          });
          var reference = Enumerable.Range(0, n).Where(i => mask[i] != 0 && !(withNulls && nulls[i] != 0)).ToArray();
          Assert.That(scalar, Is.EqualTo(reference), $"scalar n={n} density={density} nulls={withNulls}");
          Assert.That(vector, Is.EqualTo(reference), $"vector n={n} density={density} nulls={withNulls}");
        }
      }
    }
  }

  [Test]
  public void IntegersToReals()
  {
    var random = new Random(15);
    foreach (var n in Lengths())
    {
      var x = Longs(random, n);
      // Integers that round to a double: odd values past 2^53, halfway cases among them.
      for (var i = 0; i < n; i += 3)
        x[i] = ((1L << 53) + 1 + 2L * random.Next(1000)) * (random.Next(2) == 0 ? 1 : -1) << random.Next(9);
      var (scalar, vector) = Both(() =>
      {
        var o = new double[n];
        Kernels.ToDouble(x, o);
        return o.Select(BitConverter.DoubleToInt64Bits).ToArray();
      });
      var reference = x.Select(v => BitConverter.DoubleToInt64Bits(v)).ToArray();
      Assert.That(scalar, Is.EqualTo(reference), $"scalar n={n}");
      Assert.That(vector, Is.EqualTo(reference), $"vector n={n}");
    }
  }

  static byte Fold(byte b) => b is >= (byte)'A' and <= (byte)'Z' ? (byte)(b | 0x20) : b;

  [Test]
  public void FoldedTextSearch()
  {
    // Letters of both cases, the bytes just outside the letter ranges, and UTF-8 for é and É,
    // which ASCII folding leaves apart.
    byte[] alphabet = [(byte)'a', (byte)'B', (byte)'c', (byte)'A', (byte)'b', (byte)'C', (byte)'@', (byte)'[', (byte)'`', (byte)'{', (byte)'z', (byte)'Z', (byte)'0', 0xC3, 0xA9, 0x89];
    var random = new Random(14);
    for (var n = 0; n <= 3 * System.Numerics.Vector<byte>.Count + 5; ++n)
    {
      for (var round = 0; round < 12; ++round)
      {
        var text = Enumerable.Range(0, n).Select(_ => alphabet[random.Next(alphabet.Length)]).ToArray();
        var m = random.Next(0, Math.Min(n, 9) + 2);
        var literal = Enumerable.Range(0, m).Select(_ => alphabet[random.Next(alphabet.Length)]).ToArray();
        // Often plant the literal, in any case, at a random position, the end included.
        if (m <= n && random.Next(2) == 0)
        {
          var at = random.Next(2) == 0 ? n - m : random.Next(n - m + 1);
          for (var k = 0; k < m; ++k)
            text[at + k] = random.Next(2) == 0 ? literal[k] : (byte)(literal[k] is >= (byte)'a' and <= (byte)'z' ? literal[k] & ~0x20 : literal[k]);
        }
        var folded = literal.Select(Fold).ToArray();
        var foldedText = text.Select(Fold).ToArray();
        var contains = foldedText.AsSpan().IndexOf(folded) >= 0 || m == 0;
        var equals = foldedText.AsSpan().SequenceEqual(folded);
        var (scalar, vector) = Both(() => (Kernels.ContainsFolded(text, folded), Kernels.EqualsFolded(text, folded)));
        Assert.That(scalar, Is.EqualTo((contains, equals)), $"scalar n={n} m={m}");
        Assert.That(vector, Is.EqualTo((contains, equals)), $"vector n={n} m={m}");
        var (scalarSelf, vectorSelf) = Both(() => Kernels.EqualsFolded(text, foldedText));
        Assert.That(scalarSelf && vectorSelf, Is.True);
      }
    }
  }

  static void CheckInt64Binary<TOp>(Func<long, long, long?> reference) where TOp : struct, IInt64BinaryOp
  {
    var random = new Random(typeof(TOp).Name.Length * 7);
    var vectorized = 0;
    foreach (var n in Lengths())
    {
      foreach (var small in new[] { true, false })
      {
        // Small values never overflow, so the vector path must succeed on them.
        var a = small ? Enumerable.Range(0, n).Select(_ => random.NextInt64(-1_000_000, 1_000_000)).ToArray() : Longs(random, n);
        var b = small ? Enumerable.Range(0, n).Select(_ => random.NextInt64(-1_000_000, 1_000_000)).ToArray() : Longs(random, n);
        var c = n > 0 ? b[0] : 3;
        var shapes = new (string Name, Func<long[], bool> Run, Func<int, long?> Expected)[]
        {
          ("rows, rows", o => Kernels.TryBinary<TOp, RowsOperand, RowsOperand>(a, b, o), i => reference(a[i], b[i])),
          ("rows, constant", o => Kernels.TryBinary<TOp, RowsOperand, ConstantOperand>(a, [c], o), i => reference(a[i], c)),
          ("constant, rows", o => Kernels.TryBinary<TOp, ConstantOperand, RowsOperand>([c], b, o), i => reference(c, b[i])),
        };
        foreach (var (name, run, expected) in shapes)
        {
          var (scalar, vector) = Both(() =>
          {
            var o = new long[n];
            return (run(o), o);
          });
          Assert.That(scalar.Item1, Is.False, "the scalar path is the row-by-row operator");
          var rows = Enumerable.Range(0, n).Select(expected).ToArray();
          var overflows = rows.Any(r => r == null);
          if (overflows)
            Assert.That(vector.Item1, Is.False, $"{typeof(TOp).Name} {name}: an overflowing row must go row by row, n={n}");
          if (small)
            Assert.That(vector.Item1, Is.True, $"{typeof(TOp).Name} {name}: small values stay in vectors, n={n}");
          if (vector.Item1)
          {
            ++vectorized;
            Assert.That(vector.o, Is.EqualTo(rows.Select(r => r.Value).ToArray()), $"{typeof(TOp).Name} {name} n={n}");
          }
        }
      }
    }
    Assert.That(vectorized, Is.GreaterThan(0));
  }

  static long? Checked(Func<long> f)
  {
    try
    {
      return f();
    }
    catch (OverflowException)
    {
      return null;
    }
  }

  [Test]
  public void Int64Arithmetic()
  {
    CheckInt64Binary<AddInt64>((a, b) => Checked(() => checked(a + b)));
    CheckInt64Binary<SubtractInt64>((a, b) => Checked(() => checked(a - b)));
    CheckInt64Binary<MultiplyInt64>((a, b) => Checked(() => checked(a * b)));
    CheckInt64Binary<BitAndInt64>((a, b) => a & b);
    CheckInt64Binary<BitOrInt64>((a, b) => a | b);
    // No vector path: always row by row.
    Assert.That(Kernels.TryBinary<DivideInt64, RowsOperand, RowsOperand>([4L, 6, 8, 10, 12], [2L, 3, 4, 5, 6], new long[5]), Is.False);
  }

  static void CheckDoubleBinary<TOp>(Func<double, double, double?> reference) where TOp : struct, IDoubleBinaryOp
  {
    var random = new Random(typeof(TOp).Name.Length * 13);
    var vectorized = 0;
    foreach (var n in Lengths())
    {
      foreach (var plain in new[] { true, false })
      {
        // Plain values (no zero, infinity or NaN) never make a NULL, so the vector path must succeed.
        var a = plain ? Enumerable.Range(0, n).Select(_ => random.NextDouble() + 0.5).ToArray() : Doubles(random, n, nan: true);
        var b = plain ? Enumerable.Range(0, n).Select(_ => -random.NextDouble() - 0.5).ToArray() : Doubles(random, n, nan: true);
        var c = n > 0 ? b[0] : 3;
        var shapes = new (string Name, Func<double[], bool> Run, Func<int, double?> Expected)[]
        {
          ("rows, rows", o => Kernels.TryBinary<TOp, RowsOperand, RowsOperand>(a, b, o), i => reference(a[i], b[i])),
          ("rows, constant", o => Kernels.TryBinary<TOp, RowsOperand, ConstantOperand>(a, [c], o), i => reference(a[i], c)),
          ("constant, rows", o => Kernels.TryBinary<TOp, ConstantOperand, RowsOperand>([c], b, o), i => reference(c, b[i])),
        };
        foreach (var (name, run, expected) in shapes)
        {
          var (scalar, vector) = Both(() =>
          {
            var o = new double[n];
            return (run(o), o);
          });
          Assert.That(scalar.Item1, Is.False);
          var rows = Enumerable.Range(0, n).Select(expected).ToArray();
          if (rows.Any(r => r == null))
            Assert.That(vector.Item1, Is.False, $"{typeof(TOp).Name} {name}: a NULL row must go row by row, n={n}");
          if (plain)
            Assert.That(vector.Item1, Is.True, $"{typeof(TOp).Name} {name} n={n}");
          if (vector.Item1)
          {
            ++vectorized;
            var bits = rows.Select(r => BitConverter.DoubleToInt64Bits(r.Value)).ToArray();
            Assert.That(vector.o.Select(BitConverter.DoubleToInt64Bits).ToArray(), Is.EqualTo(bits), $"{typeof(TOp).Name} {name} n={n}");
          }
        }
      }
    }
    Assert.That(vectorized, Is.GreaterThan(0));
  }

  static double? NotNaN(double r) => double.IsNaN(r) ? null : r;

  [Test]
  public void DoubleArithmetic()
  {
    CheckDoubleBinary<AddDouble>((a, b) => NotNaN(a + b));
    CheckDoubleBinary<SubtractDouble>((a, b) => NotNaN(a - b));
    CheckDoubleBinary<MultiplyDouble>((a, b) => NotNaN(a * b));
    CheckDoubleBinary<DivideDouble>((a, b) => b == 0 ? null : NotNaN(a / b));
  }
}
