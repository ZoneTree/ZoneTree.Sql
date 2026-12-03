using ZoneTree.Sql.Expressions;
using static ZoneTree.Sql.UnitTests.Expressions.KernelTests;

namespace ZoneTree.Sql.UnitTests.Expressions;

/// <summary>
/// Checks the aggregate kernels: integer sums exact and overflowing where a checked sum
/// overflows, double sums the same with and without SIMD and as accurate as the row-by-row
/// compensated sum, and minimum and maximum as the scalar loops keep them.
/// </summary>
public sealed class AggregateKernelTests
{
  [TearDown]
  public void Restore() => Kernels.ForceScalar = false;

  /// <summary>The checked row-by-row sum, or null where some prefix overflows.</summary>
  static long? CheckedSum(long start, long[] values, byte[] nulls)
  {
    var s = start;
    try
    {
      for (var i = 0; i < values.Length; ++i)
      {
        if (nulls == null || nulls[i] == 0)
          s = checked(s + values[i]);
      }
    }
    catch (OverflowException)
    {
      return null;
    }
    return s;
  }

  [Test]
  public void SumInt64()
  {
    var random = new Random(21);
    var vectorized = 0;
    foreach (var n in Lengths())
    {
      foreach (var kind in new[] { "small", "edges", "near bound", "large" })
      {
        var values = kind switch
        {
          "small" => Enumerable.Range(0, n).Select(_ => random.NextInt64(-1_000_000_000, 1_000_000_000)).ToArray(),
          "edges" => Longs(random, n),
          "near bound" => Enumerable.Range(0, n).Select(_ => random.Next(2) == 0 ? (1L << 48) - 1 : -(1L << 48)).ToArray(),
          // Past the bound but far from overflow alone: a few rows of them overflow together.
          _ => Enumerable.Range(0, n).Select(_ => random.NextInt64(1L << 56, 1L << 61)).ToArray(),
        };
        foreach (var nulls in new[] { null, Nulls(random, n, 3), Enumerable.Repeat((byte)1, n).ToArray() })
        {
          foreach (var start in new[] { 0L, -5, (1L << 62) - 1, long.MaxValue - 10, long.MinValue })
          {
            var expected = CheckedSum(start, values, nulls);
            var (scalar, vector) = Both(() =>
            {
              var sum = start;
              var any = false;
              var done = Kernels.TrySumInt64(values, nulls, ref sum, ref any);
              return (done, sum, any);
            });
            Assert.That(scalar.done, Is.False, "the scalar path is the checked row-by-row loop");
            if (kind == "small" && start == 0)
              Assert.That(vector.done, Is.True, $"small values stay in vectors, n={n}");
            if (!vector.done)
            {
              Assert.That(vector.sum, Is.EqualTo(start), "a refused sum changes nothing");
              continue;
            }
            ++vectorized;
            Assert.That(expected, Is.Not.Null, $"a sum that overflows must go row by row: {kind} n={n} start={start}");
            Assert.That(vector.sum, Is.EqualTo(expected.Value), $"{kind} n={n} start={start}");
            var anyRow = Enumerable.Range(0, n).Any(i => nulls == null || nulls[i] == 0);
            Assert.That(vector.any, Is.EqualTo(anyRow));
          }
        }
      }
    }
    Assert.That(vectorized, Is.GreaterThan(0));
  }

  /// <summary>Kahan-Babuska-Neumaier over the rows in order: the aggregate's row-by-row sum.</summary>
  static double SequentialSum(double[] values, byte[] nulls)
  {
    double s = 0, c = 0;
    for (var i = 0; i < values.Length; ++i)
    {
      if (nulls != null && nulls[i] != 0)
        continue;
      var x = values[i];
      var t = s + x;
      c += Math.Abs(s) >= Math.Abs(x) ? (s - t) + x : (x - t) + s;
      s = t;
    }
    return s + c;
  }

  [Test]
  public void SumDouble()
  {
    var random = new Random(22);
    foreach (var n in Lengths())
    {
      foreach (var kind in new[] { "plain", "cancelling", "edges" })
      {
        var values = kind switch
        {
          "plain" => Enumerable.Range(0, n).Select(_ => (random.NextDouble() - 0.3) * 1000).ToArray(),
          // Large values that cancel, and small ones: compensation decides the result.
          "cancelling" => Enumerable.Range(0, n).Select(i => i % 3 == 0 ? 1e16 * (i % 2 == 0 ? 1 : -1) : random.NextDouble()).ToArray(),
          _ => Doubles(random, n),
        };
        foreach (var nulls in new[] { null, Nulls(random, n, 4) })
        {
          var (scalar, vector) = Both(() =>
          {
            double sum = 0.25, compensation = 0;
            var done = Kernels.TrySumDouble(values, nulls, ref sum, ref compensation, out var added);
            return (done, sum, compensation, added);
          });
          // The same lanes with and without SIMD, bit for bit.
          Assert.That(vector.done, Is.EqualTo(scalar.done), $"{kind} n={n}");
          Assert.That(BitConverter.DoubleToInt64Bits(vector.sum), Is.EqualTo(BitConverter.DoubleToInt64Bits(scalar.sum)), $"{kind} n={n}");
          Assert.That(BitConverter.DoubleToInt64Bits(vector.compensation), Is.EqualTo(BitConverter.DoubleToInt64Bits(scalar.compensation)), $"{kind} n={n}");
          Assert.That(vector.added, Is.EqualTo(scalar.added));
          if (n < Kernels.LaneSumMinimum)
          {
            Assert.That(vector.done, Is.False, "short chunks sum row by row");
            continue;
          }
          var finite = values.Where((x, i) => nulls == null || nulls[i] == 0).All(double.IsFinite) && values.All(x => Math.Abs(x) < 1e290);
          if (!vector.done)
          {
            Assert.That(finite, Is.False, $"only a sum that might overflow goes row by row: {kind} n={n}");
            Assert.That(vector.sum, Is.EqualTo(0.25));
            continue;
          }
          Assert.That(vector.added, Is.EqualTo(Enumerable.Range(0, n).Count(i => nulls == null || nulls[i] == 0)));
          var lanes = vector.sum + vector.compensation;
          var sequential = SequentialSum([0.25, .. values], nulls == null ? null : [0, .. nulls]);
          var scale = values.Where((x, i) => nulls == null || nulls[i] == 0).Select(Math.Abs).DefaultIfEmpty(0).Max();
          Assert.That(lanes, Is.EqualTo(sequential).Within(Math.Max(Math.Abs(sequential), scale) * 1e-15 + 1e-300), $"{kind} n={n}");
        }
      }
    }
  }

  [Test]
  public void SumDoubleRefusesWhatMightOverflow()
  {
    var values = Enumerable.Repeat(1e308, 32).ToArray();
    values[5] = -1e308;
    double sum = 0, compensation = 0;
    foreach (var force in new[] { true, false })
    {
      Kernels.ForceScalar = force;
      Assert.That(Kernels.TrySumDouble(values, null, ref sum, ref compensation, out _), Is.False);
      values[7] = double.PositiveInfinity;
      Assert.That(Kernels.TrySumDouble(values, null, ref sum, ref compensation, out _), Is.False);
      Assert.That(sum, Is.Zero);
    }
  }

  [Test]
  public void MinMaxInt64()
  {
    var random = new Random(23);
    foreach (var n in Lengths())
    {
      var values = Longs(random, n);
      foreach (var nulls in new[] { null, Nulls(random, n, 3), Enumerable.Repeat((byte)1, n).ToArray() })
      {
        var rows = values.Where((_, i) => nulls == null || nulls[i] == 0).ToArray();
        foreach (var isMax in new[] { false, true })
        {
          var (scalar, vector) = Both(() =>
          {
            var done = Kernels.TryMinMax(values, nulls, isMax, out long m, out var any);
            return (done, m, any);
          });
          Assert.That(scalar.done, Is.False);
          Assert.That(vector.done, Is.True);
          Assert.That(vector.any, Is.EqualTo(rows.Length > 0));
          if (rows.Length > 0)
            Assert.That(vector.m, Is.EqualTo(isMax ? rows.Max() : rows.Min()), $"n={n} max={isMax}");
        }
      }
    }
  }

  [Test]
  public void MinMaxDouble()
  {
    var random = new Random(24);
    foreach (var n in Lengths())
    {
      foreach (var nan in new[] { false, true })
      {
        var values = Doubles(random, n, nan);
        foreach (var nulls in new[] { null, Nulls(random, n, 3) })
        {
          foreach (var isMax in new[] { false, true })
          {
            // The scalar aggregate: the first of equal values stays.
            var seen = false;
            double expected = 0;
            var sawNaN = false;
            for (var i = 0; i < n; ++i)
            {
              if (nulls != null && nulls[i] != 0)
                continue;
              var x = values[i];
              sawNaN |= double.IsNaN(x);
              if (!seen || (isMax ? x > expected : x < expected))
              {
                expected = x;
                seen = true;
              }
            }
            var (scalar, vector) = Both(() =>
            {
              var done = Kernels.TryMinMax(values, nulls, isMax, out double m, out var any);
              return (done, m, any);
            });
            Assert.That(scalar.done, Is.False);
            if (sawNaN || (seen && expected == 0))
            {
              Assert.That(vector.done, Is.False, $"NaN and zeros go row by row: n={n}");
              continue;
            }
            Assert.That(vector.done, Is.True, $"n={n}");
            Assert.That(vector.any, Is.EqualTo(seen));
            if (seen)
              Assert.That(BitConverter.DoubleToInt64Bits(vector.m), Is.EqualTo(BitConverter.DoubleToInt64Bits(expected)), $"n={n} max={isMax}");
          }
        }
      }
    }
  }
}
