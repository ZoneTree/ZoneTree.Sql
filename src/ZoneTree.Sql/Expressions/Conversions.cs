using System.Buffers;
using System.Globalization;
using System.Text;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Expressions;

/// <summary>
/// Conversions between SQL types.
/// </summary>
/// <remarks>
/// Implicit conversions are lossless or fail, as values stored into SQLite STRICT
/// tables are. Numeric casts require the whole input to spell a number.
/// </remarks>
internal static class Conversions
{
  static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

  static ReadOnlySpan<byte> TrimNumber(ReadOnlySpan<byte> text)
  {
    // Preserve the Unicode whitespace accepted by string.Trim without decoding a string.
    text = text[Ascii.Trim(text)];
    if (!text.IsEmpty && (text[0] >= 128 || text[^1] >= 128))
    {
      while (Rune.DecodeFromUtf8(text, out var first, out var size) == OperationStatus.Done && Rune.IsWhiteSpace(first))
        text = text[size..];
      while (Rune.DecodeLastFromUtf8(text, out var last, out var width) == OperationStatus.Done && Rune.IsWhiteSpace(last))
        text = text[..^width];
    }

    // .NET accepts trailing NULs. SQL treats them as part of the value.
    return !text.IsEmpty && text[^1] == 0 ? default : text;
  }

  static bool TryParseInteger(ReadOnlySpan<byte> text, out long value)
  {
    text = TrimNumber(text);
    value = 0;
    return !text.IsEmpty &&
        (long.TryParse(text, NumberStyles.AllowLeadingSign, Invariant, out value) ||
         long.TryParse(text, NumberStyles.Float, Invariant, out value));
  }

  /// <summary>
  /// A REAL as a DECIMAL: its 15 significant digits, the digits a REAL shows, as PostgreSQL converts
  /// float8 to numeric. 1.005 becomes 1.005, not the double's binary value 1.00499999999999989...,
  /// so it rounds as written, and 0.1 + 0.2 becomes 0.3.
  /// </summary>
  static bool TryRealToDecimal(double d, out decimal value)
  {
    // Let the decimal parser check the displayed digits against the exact bounds.
    Span<char> digits = stackalloc char[32];
    value = default;
    return d.TryFormat(digits, out var length, "G15", Invariant) &&
        decimal.TryParse(digits[..length], NumberStyles.Float, Invariant, out value);
  }

  internal static bool TryParseDate(ReadOnlySpan<char> text, out DateOnly value) =>
      DateOnly.TryParseExact(text.Trim(), "yyyy-MM-dd", Invariant, DateTimeStyles.None, out value);

  static readonly string[] TimeFormats = ["HH:mm", "HH:mm:ss", "HH:mm:ss.FFFFFFF"];

  static readonly string[] TimestampFormats =
  [
    "yyyy-MM-dd",
    "yyyy-MM-dd HH:mm",
    "yyyy-MM-dd HH:mm:ss",
    "yyyy-MM-dd HH:mm:ss.FFFFFFF",
    "yyyy-MM-ddTHH:mm",
    "yyyy-MM-ddTHH:mm:ss",
    "yyyy-MM-ddTHH:mm:ss.FFFFFFF",
    "yyyy-MM-ddTHH:mm:ssK",
    "yyyy-MM-ddTHH:mm:ss.FFFFFFFK",
    "yyyy-MM-dd HH:mm:ssK",
    "yyyy-MM-dd HH:mm:ss.FFFFFFFK",
  ];

  /// <summary>
  /// Converts a value to a type without losing information, or fails.
  /// </summary>
  public static bool TryConvertImplicit(in SqlValue value, SqlType target, out SqlValue result)
  {
    if (value.IsNull)
    {
      result = SqlValue.NullOf(target);
      return true;
    }
    var source = value.Type;
    if (source == target || target == SqlType.Null)
    {
      result = value;
      return true;
    }
    switch (target)
    {
      case SqlType.Integer:
        switch (source)
        {
          case SqlType.Boolean:
            result = SqlValue.Integer(value.Int64);
            return true;
          case SqlType.Real:
            {
              var d = value.Double;
              if (d >= -9.2233720368547758E18 && d < 9.2233720368547758E18 && Math.Floor(d) == d)
              {
                result = SqlValue.Integer((long)d);
                return true;
              }
              break;
            }
          case SqlType.Decimal:
            {
              var m = value.DecimalValue;
              if (decimal.Truncate(m) == m && m >= long.MinValue && m <= long.MaxValue)
              {
                result = SqlValue.Integer((long)m);
                return true;
              }
              break;
            }
          case SqlType.Text:
            if (TryParseInteger(value.Span, out var integer))
            {
              result = SqlValue.Integer(integer);
              return true;
            }
            break;
        }
        break;
      case SqlType.Real:
        switch (source)
        {
          case SqlType.Integer:
          case SqlType.Boolean:
            result = SqlValue.Real(value.Int64);
            return true;
          case SqlType.Decimal:
            result = SqlValue.Real((double)value.DecimalValue);
            return true;
          case SqlType.Text:
            if (double.TryParse(value.TextValue.Trim(), NumberStyles.Float, Invariant, out var d))
            {
              result = SqlValue.Real(d);
              return true;
            }
            break;
        }
        break;
      case SqlType.Decimal:
        switch (source)
        {
          case SqlType.Integer:
          case SqlType.Boolean:
            result = SqlValue.Decimal(value.Int64);
            return true;
          case SqlType.Real:
            if (TryRealToDecimal(value.Double, out var number))
            {
              result = SqlValue.Decimal(number);
              return true;
            }
            break;
          case SqlType.Text:
            if (decimal.TryParse(value.TextValue.Trim(), NumberStyles.Float, Invariant, out var m))
            {
              result = SqlValue.Decimal(m);
              return true;
            }
            break;
        }
        break;
      case SqlType.Boolean:
        switch (source)
        {
          case SqlType.Integer:
            if (value.Int64 is 0 or 1)
            {
              result = SqlValue.Boolean(value.Int64 != 0);
              return true;
            }
            break;
          case SqlType.Text:
            {
              var s = value.TextValue.Trim();
              if (s == "1" || s.Equals("true", StringComparison.OrdinalIgnoreCase))
              {
                result = SqlValue.Boolean(true);
                return true;
              }
              if (s == "0" || s.Equals("false", StringComparison.OrdinalIgnoreCase))
              {
                result = SqlValue.Boolean(false);
                return true;
              }
              break;
            }
        }
        break;
      case SqlType.Text:
        if (source is SqlType.Integer or SqlType.Real or SqlType.Decimal or SqlType.Boolean or SqlType.Date or SqlType.Time or SqlType.Timestamp or SqlType.Uuid)
        {
          result = SqlValue.Text(value.ToString());
          return true;
        }
        break;
      case SqlType.Date:
        if (source == SqlType.Text && TryParseDate(value.TextValue, out var date))
        {
          result = SqlValue.Date(date);
          return true;
        }
        if (source == SqlType.Timestamp)
        {
          result = SqlValue.Date(DateOnly.FromDateTime(value.TimestampValue));
          return true;
        }
        break;
      case SqlType.Time:
        if (source == SqlType.Text && TimeOnly.TryParseExact(value.TextValue.Trim(), TimeFormats, Invariant, DateTimeStyles.None, out var time))
        {
          result = SqlValue.Time(time);
          return true;
        }
        break;
      case SqlType.Timestamp:
        if (source == SqlType.Text && TryParseTimestamp(value.TextValue, out var ts))
        {
          result = SqlValue.Timestamp(ts);
          return true;
        }
        if (source == SqlType.Date)
        {
          result = SqlValue.Timestamp(value.DateValue.ToDateTime(TimeOnly.MinValue));
          return true;
        }
        break;
      case SqlType.Uuid:
        if (source == SqlType.Text && Guid.TryParse(value.TextValue, out var g))
        {
          result = SqlValue.Uuid(g);
          return true;
        }
        if (source == SqlType.Blob && value.Span.Length == 16)
        {
          result = SqlValue.Uuid(new Guid(value.Span));
          return true;
        }
        break;
    }
    result = default;
    return false;
  }

  public static bool TryParseTimestamp(ReadOnlySpan<char> text, out DateTime value)
  {
    text = text.Trim();
    // Try the usual date and timestamp formats directly before testing the full set.
    var format = text.Length switch
    {
      10 => "yyyy-MM-dd",
      19 => text[10] == 'T' ? "yyyy-MM-ddTHH:mm:ss" : "yyyy-MM-dd HH:mm:ss",
      >= 21 and <= 27 when text[19] == '.' => text[10] == 'T' ? "yyyy-MM-ddTHH:mm:ss.FFFFFFF" : "yyyy-MM-dd HH:mm:ss.FFFFFFF",
      _ => null
    };
    if (format != null && DateTime.TryParseExact(text, format, Invariant, DateTimeStyles.None, out value))
      return true;
    // DateTime can wrap UTC underflow back into day one. DateTimeOffset
    // validates both the local clock value and the resulting UTC instant.
    if (DateTimeOffset.TryParseExact(text, TimestampFormats, Invariant, DateTimeStyles.AssumeUniversal, out var timestamp))
    {
      value = new DateTime(timestamp.UtcTicks);
      return true;
    }
    value = default;
    return false;
  }

  public static SqlValue ConvertImplicit(in SqlValue value, SqlType target)
  {
    if (TryConvertImplicit(in value, target, out var result))
      return result;
    throw new ZoneTreeSqlException(ZoneTreeSqlConstraint.DataType,
        $"cannot convert {value.Type.DeclaredName()} value {Quote(value)} to {target.DeclaredName()}");
  }

  static string Quote(in SqlValue value) =>
      value.Type == SqlType.Text ? "'" + value.TextValue + "'" : value.ToString();

  static SqlValue CastInteger(in SqlValue value)
  {
    switch (value.Type.Physical())
    {
      case PhysicalType.Int64:
        return SqlValue.Integer(value.Int64);
      case PhysicalType.Double:
      case PhysicalType.Decimal:
        try
        {
          return SqlValue.Integer(value.Type == SqlType.Real
              ? checked((long)value.Double)
              : (long)value.DecimalValue);
        }
        catch (OverflowException e)
        {
          throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Range, "integer overflow", e);
        }
      case PhysicalType.Bytes:
        if (TryParseInteger(value.Span, out var integer))
          return SqlValue.Integer(integer);
        throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Mismatch,
            $"cannot cast {value.Type.DeclaredName()} to INTEGER. Expected a whole number in the signed 64-bit range");
      default:
        throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Mismatch, $"cannot cast {value.Type.DeclaredName()} to INTEGER");
    }
  }

  static SqlValue CastNumericText(in SqlValue value, SqlType target)
  {
    var text = TrimNumber(value.Span);
    if (target == SqlType.Decimal && decimal.TryParse(text, NumberStyles.Float, Invariant, out var number))
      return SqlValue.Decimal(number);

    // On a failed DECIMAL parse, distinguish an out-of-range number from malformed input.
    if (!double.TryParse(text, NumberStyles.Float, Invariant, out var real) || double.IsNaN(real))
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Mismatch,
          $"cannot cast {value.Type.DeclaredName()} to {target.DeclaredName()}. Expected a number");
    if (target == SqlType.Decimal || double.IsInfinity(real))
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Range, $"numeric field overflow: value exceeds {target.DeclaredName()} range");
    return SqlValue.Real(real);
  }

  /// <summary>CAST(value AS target).</summary>
  public static SqlValue Cast(in SqlValue value, SqlType target)
  {
    if (value.IsNull)
      return SqlValue.NullOf(target);
    if (target == SqlType.Integer)
      return CastInteger(in value);
    if (target is SqlType.Real or SqlType.Decimal && value.Type is SqlType.Text or SqlType.Blob)
      return CastNumericText(in value, target);
    if (TryConvertImplicit(in value, target, out var result))
      return result;
    var source = value.Type;
    switch (target)
    {
      case SqlType.Decimal when source == SqlType.Real:
        return SqlValue.Decimal(value.Double > 0 ? decimal.MaxValue : decimal.MinValue);
      case SqlType.Boolean:
        switch (source)
        {
          case SqlType.Integer:
            return SqlValue.Boolean(value.Int64 != 0);
          case SqlType.Real:
            return SqlValue.Boolean(value.Double != 0);
          case SqlType.Decimal:
            return SqlValue.Boolean(value.DecimalValue != 0);
          case SqlType.Text:
            return SqlValue.Boolean(TextToReal(value.TextValue) != 0);
        }
        break;
      case SqlType.Text:
        if (source == SqlType.Blob)
          return SqlValue.Text(value.Bytes);
        break;
      case SqlType.Blob:
        // TEXT and BLOB are distinct storage classes. An explicit cast can reuse the UTF-8 bytes.
        return source == SqlType.Text ? SqlValue.Blob(value.Bytes) : SqlValue.Blob(Encoding.UTF8.GetBytes(value.ToString()));
      case SqlType.Timestamp:
        if (source == SqlType.Integer)
        {
          if (value.Int64 < DateTimeOffset.MinValue.ToUnixTimeSeconds() ||
              value.Int64 > DateTimeOffset.MaxValue.ToUnixTimeSeconds())
            throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Range, "Unix seconds outside the TIMESTAMP range");
          return SqlValue.Timestamp(DateTime.UnixEpoch.AddSeconds(value.Int64));
        }
        break;
    }
    throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Mismatch,
        $"cannot cast {source.DeclaredName()} to {target.DeclaredName()}");
  }

  // Getters and printf retain their permissive prefix and saturation rules.
  public static long RealToInteger(double d)
  {
    if (double.IsNaN(d))
      return 0;
    if (d >= 9.2233720368547758E18)
      return long.MaxValue;
    if (d <= -9.2233720368547758E18)
      return long.MinValue;
    return (long)d;
  }

  /// <summary>Truncate the numeric prefix toward zero, saturating at the integer limits.</summary>
  public static long TextToInteger(string s)
  {
    var text = NumericPrefix(s, out var integerLength);
    if (text.IsEmpty)
      return 0;
    var exponent = text[integerLength..].IndexOfAny('e', 'E');
    if (exponent >= 0)
    {
      exponent += integerLength;
      return ScaledInteger(text[..exponent], integerLength, text[(exponent + 1)..]);
    }
    if (integerLength == 0 || !char.IsAsciiDigit(text[integerLength - 1]))
      return 0;
    if (long.TryParse(text[..integerLength], NumberStyles.AllowLeadingSign, Invariant, out var integer))
      return integer;
    return text[0] == '-' ? long.MinValue : long.MaxValue;
  }

  // Move the decimal point before truncating. Even a decimal intermediate
  // can round a long string of fractional nines up to the next integer.
  static long ScaledInteger(ReadOnlySpan<char> digits, int point, ReadOnlySpan<char> exponent)
  {
    if (!int.TryParse(exponent, NumberStyles.AllowLeadingSign, Invariant, out var shift))
      shift = exponent[0] == '-' ? int.MinValue : int.MaxValue;
    var negative = digits[0] == '-';
    var start = digits[0] is '-' or '+' ? 1 : 0;
    var remaining = (long)point - start + shift;
    ulong value = 0;
    for (var i = start; remaining > 0; ++i)
    {
      if (i < digits.Length && digits[i] == '.')
        continue;
      if (i >= digits.Length && value == 0)
        return 0;
      if (value > (ulong)long.MaxValue / 10)
        return negative ? long.MinValue : long.MaxValue;
      value = value * 10 + (i < digits.Length ? (uint)(digits[i] - '0') : 0);
      --remaining;
    }
    if (value > long.MaxValue)
      return negative ? long.MinValue : long.MaxValue;
    return negative ? -(long)value : (long)value;
  }

  public static double TextToReal(string s)
  {
    var text = NumericPrefix(s, out var integerLength);
    if (text.IsEmpty)
      return 0;
    if (text.Length == integerLength && long.TryParse(text, NumberStyles.AllowLeadingSign, Invariant, out var integer))
      return integer;
    return double.Parse(text, NumberStyles.Float, Invariant);
  }

  public static decimal TextToDecimal(ReadOnlySpan<byte> text)
  {
    if (decimal.TryParse(text, NumberStyles.Float, Invariant, out var number))
      return number;
    var digits = NumericPrefix(Encoding.UTF8.GetString(text), out _);
    if (digits.IsEmpty)
      return 0;
    if (decimal.TryParse(digits, NumberStyles.Float, Invariant, out number))
      return number;
    throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Range, "numeric field overflow: value exceeds DECIMAL range");
  }

  static ReadOnlySpan<char> NumericPrefix(ReadOnlySpan<char> s, out int integerLength)
  {
    var i = 0;
    while (i < s.Length && char.IsWhiteSpace(s[i]))
      ++i;
    var start = i;
    if (i < s.Length && (s[i] == '+' || s[i] == '-'))
      ++i;
    var digitsStart = i;
    while (i < s.Length && char.IsAsciiDigit(s[i]))
      ++i;
    integerLength = i - start;
    var hasDigits = i > digitsStart;
    if (i < s.Length && s[i] == '.')
    {
      ++i;
      var fracStart = i;
      while (i < s.Length && char.IsAsciiDigit(s[i]))
        ++i;
      hasDigits |= i > fracStart;
    }
    if (!hasDigits)
      return default;
    if (i < s.Length && (s[i] == 'e' || s[i] == 'E'))
    {
      var e = i + 1;
      if (e < s.Length && (s[e] == '+' || s[e] == '-'))
        ++e;
      var expStart = e;
      while (e < s.Length && char.IsAsciiDigit(s[e]))
        ++e;
      if (e > expStart)
        i = e;
    }
    return s[start..i];
  }

  /// <summary>
  /// The common type two operands are converted to for comparison or arithmetic, or
  /// Null when there is none.
  /// </summary>
  public static SqlType CommonNumericType(SqlType a, SqlType b)
  {
    if (a == b)
      return a;
    if (a == SqlType.Null)
      return b;
    if (b == SqlType.Null)
      return a;
    if (a == SqlType.Boolean)
      a = SqlType.Integer;
    if (b == SqlType.Boolean)
      b = SqlType.Integer;
    if (a == b)
      return a;
    if (a.IsNumeric() && b.IsNumeric())
    {
      if (a == SqlType.Real || b == SqlType.Real)
        return SqlType.Real;
      return SqlType.Decimal;
    }
    return SqlType.Null;
  }
}
