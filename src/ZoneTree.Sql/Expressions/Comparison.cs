using System.Runtime.CompilerServices;
using ZoneTree.Sql.Catalog;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Expressions;

internal static class Comparison
{
  /// <summary>
  /// Compares two non-null values of one type, or of numeric types. NULL sorts first.
  /// </summary>
  public static int Compare(in SqlValue a, in SqlValue b, Collation collation)
  {
    if (a.IsNull || b.IsNull)
      return a.IsNull ? (b.IsNull ? 0 : -1) : 1;
    var ta = a.Type;
    var tb = b.Type;
    if (ta != tb)
    {
      if (ta == SqlType.Integer && tb == SqlType.Real)
        return IntegerReal(a.Int64, b.Double);
      if (ta == SqlType.Real && tb == SqlType.Integer)
        return -IntegerReal(b.Int64, a.Double);
      var common = Conversions.CommonNumericType(ta, tb);
      if (common == SqlType.Integer)
        return a.Int64.CompareTo(b.Int64);
      if (common == SqlType.Real)
        return ToDouble(in a).CompareTo(ToDouble(in b));
      if (common == SqlType.Decimal)
        return ToDecimal(in a).CompareTo(ToDecimal(in b));
      // Different storage classes order as SQLite orders them: numbers, text, blob.
      return Rank(ta).CompareTo(Rank(tb));
    }
    switch (ta.Physical())
    {
      case PhysicalType.Int64:
        return a.Int64.CompareTo(b.Int64);
      case PhysicalType.Double:
        return a.Double.CompareTo(b.Double);
      case PhysicalType.Decimal:
        return a.DecimalValue.CompareTo(b.DecimalValue);
      case PhysicalType.Guid:
        return CompareGuid(a.Guid, b.Guid);
      default:
        return ta == SqlType.Text ? CompareText(a.Span, b.Span, collation) : a.Span.SequenceCompareTo(b.Span);
    }
  }

  // For equal numbers of the same type, a cast to TEXT can still expose
  // scale or the sign of zero (for DECIMAL, via REAL). Compare without formatting.
  public static bool DifferentNumericRepresentation(in SqlValue a, in SqlValue b) =>
      a.Type == SqlType.Decimal && (a.DecimalValue.Scale != b.DecimalValue.Scale ||
          decimal.IsNegative(a.DecimalValue) != decimal.IsNegative(b.DecimalValue)) ||
      a.Type == SqlType.Real && double.IsNegative(a.Double) != double.IsNegative(b.Double);

  // Compare whole parts before converting the integer. Above 2^53 a REAL
  // has no fractional bits, but rounding the integer can erase a difference.
  public static int IntegerReal(long integer, double real)
  {
    if (real >= 9223372036854775808.0)
      return -1;
    if (real < long.MinValue || double.IsNaN(real))
      return 1;
    var order = integer.CompareTo((long)real);
    return order != 0 ? order : ((double)integer).CompareTo(real);
  }

  // These assignments can succeed while changing the result of equality.
  public static bool CanLoseEquality(SqlType source, SqlType target) =>
      source is SqlType.Integer or SqlType.Text && target == SqlType.Real ||
      source == SqlType.Timestamp && target == SqlType.Date ||
      source == SqlType.Real && target == SqlType.Decimal;

  // A lookup can use the other side's representation only if the
  // converted key still compares equal. NULL handling belongs to the caller.
  public static bool TryEqualityKey(in SqlValue value, SqlType target, out SqlValue key)
  {
    if (!Conversions.TryConvertImplicit(value, target, out key))
      return false;
    if (value.IsNull || !CanLoseEquality(value.Type, target))
      return true;
    return target switch
    {
      SqlType.Date => value.Int64 % TimeSpan.TicksPerDay == 0,
      SqlType.Decimal => (double)key.DecimalValue == value.Double,
      SqlType.Real when value.Type == SqlType.Integer => IntegerReal(value.Int64, key.Double) == 0,
      _ => !key.IsNull, // A non-null TEXT spelling of NaN becomes SQL NULL.
    };
  }

  static int Rank(SqlType t) => t switch
  {
    SqlType.Integer or SqlType.Real or SqlType.Decimal or SqlType.Boolean => 1,
    SqlType.Text => 2,
    SqlType.Blob => 3,
    _ => 4,
  };

  public static double ToDouble(in SqlValue v) => v.Type switch
  {
    SqlType.Real => v.Double,
    SqlType.Decimal => (double)v.DecimalValue,
    _ => v.Int64,
  };

  public static decimal ToDecimal(in SqlValue v) => v.Type switch
  {
    SqlType.Real => (decimal)v.Double,
    SqlType.Decimal => v.DecimalValue,
    _ => v.Int64,
  };

  /// <summary>Guids compare in the order of their text form, as keys sort them.</summary>
  public static int CompareGuid(Guid a, Guid b)
  {
    Span<byte> x = stackalloc byte[16];
    Span<byte> y = stackalloc byte[16];
    a.TryWriteBytes(x, bigEndian: true, out _);
    b.TryWriteBytes(y, bigEndian: true, out _);
    return x.SequenceCompareTo(y);
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public static int CompareText(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, Collation collation)
  {
    switch (collation)
    {
      case Collation.Binary:
        return a.SequenceCompareTo(b);
      case Collation.NoCase:
        return CompareNoCase(a, b);
      case Collation.RTrim:
        return a.TrimEnd((byte)' ').SequenceCompareTo(b.TrimEnd((byte)' '));
      default:
        return Collations.SortKey(collation, a).AsSpan().SequenceCompareTo(Collations.SortKey(collation, b));
    }
  }

  static int CompareNoCase(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
  {
    var n = Math.Min(a.Length, b.Length);
    for (var i = 0; i < n; ++i)
    {
      var x = a[i];
      var y = b[i];
      if (x == y)
        continue;
      if (x is >= (byte)'A' and <= (byte)'Z')
        x |= 0x20;
      if (y is >= (byte)'A' and <= (byte)'Z')
        y |= 0x20;
      if (x != y)
        return x - y;
    }
    return a.Length - b.Length;
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public static bool TextEquals(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, Collation collation) =>
      collation == Collation.Binary ? a.SequenceEqual(b) : CompareText(a, b, collation) == 0;

  /// <summary>The collated form of text, as index keys store it.</summary>
  public static ReadOnlySpan<byte> Collate(ReadOnlySpan<byte> text, Collation collation, ref byte[] scratch)
  {
    switch (collation)
    {
      case Collation.NoCase:
        {
          var hasUpper = false;
          foreach (var b in text)
          {
            if (b is >= (byte)'A' and <= (byte)'Z')
            {
              hasUpper = true;
              break;
            }
          }
          if (!hasUpper)
            return text;
          if (scratch == null || scratch.Length < text.Length)
            scratch = new byte[Math.Max(text.Length, 64)];
          for (var i = 0; i < text.Length; ++i)
          {
            var b = text[i];
            scratch[i] = b is >= (byte)'A' and <= (byte)'Z' ? (byte)(b | 0x20) : b;
          }
          return scratch.AsSpan(0, text.Length);
        }
      case Collation.RTrim:
        return text.TrimEnd((byte)' ');
      case Collation.Binary:
        return text;
      default:
        return Collations.SortKey(collation, text);
    }
  }
}
