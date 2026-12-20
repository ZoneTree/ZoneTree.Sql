using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace ZoneTree.Sql.Types;

/// <summary>
/// A reference to bytes inside an array: UTF-8 text or a blob. Stored row arrays are
/// immutable, so a reference into one stays valid for as long as it is held.
/// </summary>
public readonly struct BytesRef
{
  /// <summary>The array that holds the bytes.</summary>
  public readonly byte[] Array;
  /// <summary>Where the bytes start in <see cref="Array"/>.</summary>
  public readonly int Offset;
  /// <summary>The number of bytes.</summary>
  public readonly int Length;

  /// <summary>References <paramref name="length"/> bytes of an array from <paramref name="offset"/>, without a copy.</summary>
  public BytesRef(byte[] array, int offset, int length)
  {
    Array = array;
    Offset = offset;
    Length = length;
  }

  /// <summary>References a whole array, without a copy.</summary>
  public BytesRef(byte[] array)
  {
    Array = array;
    Offset = 0;
    Length = array.Length;
  }

  /// <summary>The bytes as a span.</summary>
  public ReadOnlySpan<byte> Span
  {
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    get => new(Array, Offset, Length);
  }

  /// <summary>Copies the bytes to a new array.</summary>
  public byte[] ToArray() => Span.ToArray();

  /// <summary>Decodes the bytes as UTF-8 text.</summary>
  public string ToUtf16() => Encoding.UTF8.GetString(Array, Offset, Length);

  /// <summary>Encodes a string as UTF-8 into a new array and references it.</summary>
  public static BytesRef FromString(string value) => new(Encoding.UTF8.GetBytes(value));

  /// <summary>No bytes.</summary>
  public static readonly BytesRef Empty = new([], 0, 0);
}

/// <summary>
/// One typed SQL value: a constant, a parameter, or a value read from a row.
/// </summary>
[StructLayout(LayoutKind.Explicit)]
public readonly struct SqlValue
{
  [FieldOffset(0)]
  readonly byte[] bytes;

  [FieldOffset(8)]
  readonly long i64;

  [FieldOffset(8)]
  readonly double f64;

  [FieldOffset(8)]
  readonly decimal dec;

  [FieldOffset(8)]
  readonly Guid guid;

  [FieldOffset(8)]
  readonly int offset;

  [FieldOffset(12)]
  readonly int length;

  [FieldOffset(24)]
  readonly SqlType type;

  [FieldOffset(25)]
  readonly bool isNull;

  SqlValue(SqlType type, long value)
  {
    this.type = type;
    i64 = value;
  }

  SqlValue(double value)
  {
    type = SqlType.Real;
    f64 = value;
  }

  SqlValue(decimal value)
  {
    type = SqlType.Decimal;
    dec = value;
  }

  SqlValue(Guid value)
  {
    type = SqlType.Uuid;
    guid = value;
  }

  SqlValue(SqlType type, byte[] array, int offset, int length)
  {
    this.type = type;
    bytes = array;
    this.offset = offset;
    this.length = length;
  }

  SqlValue(SqlType type, bool isNull)
  {
    this.type = type;
    this.isNull = isNull;
  }

  /// <summary>The untyped NULL.</summary>
  public static readonly SqlValue Null = new(SqlType.Null, true);

  /// <summary>A NULL of a type.</summary>
  public static SqlValue NullOf(SqlType type) => new(type, true);

  /// <summary>An INTEGER.</summary>
  public static SqlValue Integer(long value) => new(SqlType.Integer, value);

  /// <summary>A BOOLEAN.</summary>
  public static SqlValue Boolean(bool value) => new(SqlType.Boolean, value ? 1 : 0);

  /// <summary>A REAL. NaN gives a NULL of type REAL.</summary>
  public static SqlValue Real(double value) =>
      double.IsNaN(value) ? NullOf(SqlType.Real) : new(value);

  /// <summary>A DECIMAL.</summary>
  public static SqlValue Decimal(decimal value) => new(value);

  /// <summary>A UUID.</summary>
  public static SqlValue Uuid(Guid value) => new(value);

  /// <summary>A DATE, stored as its day number.</summary>
  public static SqlValue Date(DateOnly value) => new(SqlType.Date, value.DayNumber);

  /// <summary>A DATE from its day number, as <see cref="DateOnly.DayNumber"/> counts days.</summary>
  public static SqlValue DateFromDayNumber(long dayNumber) => new(SqlType.Date, dayNumber);

  /// <summary>A TIME, stored as its ticks.</summary>
  public static SqlValue Time(TimeOnly value) => new(SqlType.Time, value.Ticks);

  /// <summary>A TIMESTAMP, stored as its ticks; the <see cref="DateTime.Kind"/> is not kept.</summary>
  public static SqlValue Timestamp(DateTime value) => new(SqlType.Timestamp, value.Ticks);

  /// <summary>A TIME or TIMESTAMP from its ticks.</summary>
  public static SqlValue FromTicks(SqlType type, long ticks) => new(type, ticks);

  /// <summary>TEXT: the string encoded as UTF-8.</summary>
  public static SqlValue Text(string value) => Text(Encoding.UTF8.GetBytes(value));

  /// <summary>TEXT over UTF-8 bytes, without a copy: the array must not change while the value is in use.</summary>
  public static SqlValue Text(byte[] utf8) => new(SqlType.Text, utf8, 0, utf8.Length);

  /// <summary>TEXT over a range of UTF-8 bytes, without a copy: the array must not change while the value is in use.</summary>
  public static SqlValue Text(byte[] utf8, int offset, int length) => new(SqlType.Text, utf8, offset, length);

  /// <summary>TEXT over referenced UTF-8 bytes, without a copy.</summary>
  public static SqlValue Text(in BytesRef utf8) => new(SqlType.Text, utf8.Array, utf8.Offset, utf8.Length);

  /// <summary>A BLOB over an array, without a copy: the array must not change while the value is in use.</summary>
  public static SqlValue Blob(byte[] value) => new(SqlType.Blob, value, 0, value.Length);

  /// <summary>A BLOB over a range of an array, without a copy: the array must not change while the value is in use.</summary>
  public static SqlValue Blob(byte[] value, int offset, int length) => new(SqlType.Blob, value, offset, length);

  /// <summary>A BLOB over referenced bytes, without a copy.</summary>
  public static SqlValue Blob(in BytesRef value) => new(SqlType.Blob, value.Array, value.Offset, value.Length);

  /// <summary>Makes a value of a type from its 64-bit physical form.</summary>
  public static SqlValue FromInt64(SqlType type, long value) => new(type, value);

  /// <summary>The type of the value; a NULL keeps a type too, <see cref="SqlType.Null"/> for the untyped NULL.</summary>
  public SqlType Type
  {
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    get => type;
  }

  /// <summary>True for a NULL of any type.</summary>
  public bool IsNull
  {
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    get => isNull;
  }

  /// <summary>The 64-bit physical form: integers, booleans, dates, times, timestamps.</summary>
  public long Int64
  {
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    get => i64;
  }

  /// <summary>The value of a REAL.</summary>
  public double Double
  {
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    get => f64;
  }

  /// <summary>The value of a DECIMAL.</summary>
  public decimal DecimalValue => dec;

  /// <summary>The value of a UUID.</summary>
  public Guid Guid => guid;

  /// <summary>The value of a BOOLEAN: true when <see cref="Int64"/> is not 0.</summary>
  public bool BooleanValue => i64 != 0;

  /// <summary>The bytes of TEXT (UTF-8) or a BLOB, without a copy.</summary>
  public BytesRef Bytes => new(bytes, offset, length);

  /// <summary>The bytes of TEXT (UTF-8) or a BLOB as a span.</summary>
  public ReadOnlySpan<byte> Span => new(bytes, offset, length);

  /// <summary>The value of a DATE.</summary>
  public DateOnly DateValue => DateOnly.FromDayNumber((int)i64);

  /// <summary>The value of a TIME.</summary>
  public TimeOnly TimeValue => new(i64);

  /// <summary>The value of a TIMESTAMP, with <see cref="DateTimeKind.Unspecified"/>.</summary>
  public DateTime TimestampValue => new(i64);

  /// <summary>The value of TEXT as a string; null for NULL.</summary>
  public string TextValue => isNull ? null : Encoding.UTF8.GetString(bytes, offset, length);

  /// <summary>
  /// The value as an integer, as <see cref="ZoneTreeSqlStatement.GetInt64"/> reads a column. A REAL is
  /// truncated toward zero and saturates at the range of <see cref="long"/>; a DECIMAL is truncated;
  /// BOOLEAN, DATE, TIME and TIMESTAMP give their 64-bit form (0 or 1, day number, ticks); other types
  /// convert their text's leading number, as SQLite does. NULL reads as 0.
  /// </summary>
  public long ToInt64()
  {
    if (isNull)
      return 0;
    return type.Physical() switch
    {
      PhysicalType.Int64 => i64,
      PhysicalType.Double => Expressions.Conversions.RealToInteger(f64),
      PhysicalType.Decimal => (long)dec,
      _ => Expressions.Conversions.TextToInteger(ToString()),
    };
  }

  /// <summary>
  /// The value as a double, as <see cref="ZoneTreeSqlStatement.GetDouble"/> reads a column. INTEGER and
  /// DECIMAL convert, BOOLEAN, DATE, TIME and TIMESTAMP give their 64-bit form, other types convert their
  /// text's leading number. NULL reads as 0.
  /// </summary>
  public double ToDouble()
  {
    if (isNull)
      return 0;
    return type.Physical() switch
    {
      PhysicalType.Double => f64,
      PhysicalType.Int64 => i64,
      PhysicalType.Decimal => (double)dec,
      _ => Expressions.Conversions.TextToReal(ToString()),
    };
  }

  /// <summary>
  /// The value as a decimal, as <see cref="ZoneTreeSqlStatement.GetDecimal"/> reads a column.
  /// TEXT and UTF-8 BLOBs use the leading number. NULL reads as 0.
  /// </summary>
  public decimal ToDecimal() => isNull ? 0 : type switch
  {
    SqlType.Decimal => dec,
    SqlType.Text or SqlType.Blob => Expressions.Conversions.TextToDecimal(Span),
    _ => Expressions.Comparison.ToDecimal(Expressions.Conversions.Cast(this, SqlType.Decimal)),
  };

  /// <summary>
  /// Converts to the .NET object that ADO.NET returns for this type.
  /// </summary>
  public object ToObject()
  {
    if (isNull)
      return DBNull.Value;
    return type switch
    {
      SqlType.Integer => i64,
      SqlType.Real => f64,
      SqlType.Text => Encoding.UTF8.GetString(bytes, offset, length),
      SqlType.Blob => Span.ToArray(),
      SqlType.Boolean => i64 != 0,
      SqlType.Decimal => dec,
      SqlType.Date => DateValue,
      SqlType.Time => TimeValue,
      SqlType.Timestamp => TimestampValue,
      SqlType.Uuid => guid,
      _ => DBNull.Value,
    };
  }

  /// <summary>
  /// Makes a value from a .NET object, as an ADO.NET parameter supplies it.
  /// </summary>
  public static SqlValue FromObject(object value) => FromParameter(value, out _, allowList: false);

  // Try the scalar cases first. Boxed numbers need no collection interface test.
  internal static SqlValue FromParameter(object value, out object list, bool allowList = true)
  {
    list = null;
    switch (value)
    {
      case null:
      case DBNull:
        return Null;
      case long v:
        return Integer(v);
      case int v:
        return Integer(v);
      case short v:
        return Integer(v);
      case byte v:
        return Integer(v);
      case sbyte v:
        return Integer(v);
      case ushort v:
        return Integer(v);
      case uint v:
        return Integer(v);
      case ulong v:
        return v <= long.MaxValue ? Integer((long)v) : Decimal(v);
      case bool v:
        return Boolean(v);
      case double v:
        return Real(v);
      case float v:
        return Real(v);
      case decimal v:
        return Decimal(v);
      case string v:
        return Text(v);
      case char v:
        return Text(v.ToString());
      case byte[] v when !allowList || v.GetType() == typeof(byte[]):
        return Blob(v);
      case ReadOnlyMemory<byte> v:
        return Blob(v.ToArray());
      case Memory<byte> v:
        return Blob(v.ToArray());
      case Guid v:
        return Uuid(v);
      case DateOnly v:
        return Date(v);
      case TimeOnly v:
        return Time(v);
      case TimeSpan v:
        return FromTicks(SqlType.Time, v.Ticks);
      case DateTime v:
        return Timestamp(v);
      case DateTimeOffset v:
        return Timestamp(v.UtcDateTime);
      case Enum v:
        return Integer(Convert.ToInt64(v, CultureInfo.InvariantCulture));
      case SqlValue v:
        return v;
      case System.Collections.IEnumerable when allowList:
        list = value;
        return default;
      default:
        throw new NotSupportedException($"A parameter of type {value.GetType()} is not supported.");
    }
  }

  /// <summary>
  /// Formats SQL values as text, using NULL, numbers in the invariant culture, a REAL with
  /// 15 significant digits, a BLOB as X'..' hex, a DATE as yyyy-MM-dd, a TIME or TIMESTAMP with
  /// zero, three or seven fractional digits to preserve every tick.
  /// </summary>
  public override string ToString()
  {
    if (isNull)
      return "NULL";
    return type switch
    {
      SqlType.Integer => i64.ToString(CultureInfo.InvariantCulture),
      SqlType.Real => SqlFormat.Real(f64),
      SqlType.Text => Encoding.UTF8.GetString(bytes, offset, length),
      SqlType.Blob => "X'" + Convert.ToHexString(bytes, offset, length) + "'",
      SqlType.Boolean => i64 != 0 ? "1" : "0",
      SqlType.Decimal => dec.ToString(CultureInfo.InvariantCulture),
      SqlType.Date => DateValue.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
      SqlType.Time => SqlFormat.Time(i64),
      SqlType.Timestamp => SqlFormat.Timestamp(i64),
      SqlType.Uuid => guid.ToString(),
      _ => "?",
    };
  }
}

internal static class SqlFormat
{
  /// <summary>
  /// Formats a double as SQLite prints it: 15 significant digits, with ".0" for whole numbers.
  /// </summary>
  public static string Real(double value)
  {
    if (double.IsPositiveInfinity(value))
      return "Inf";
    if (double.IsNegativeInfinity(value))
      return "-Inf";
    var s = value.ToString("G15", CultureInfo.InvariantCulture);
    if (s.Contains('E'))
    {
      // SQLite prints exponents as e+NN.
      var mantissaEnd = s.IndexOf('E');
      var mantissa = s[..mantissaEnd];
      if (!mantissa.Contains('.'))
        mantissa += ".0";
      var exponent = int.Parse(s[(mantissaEnd + 1)..], CultureInfo.InvariantCulture);
      return mantissa + "e" + (exponent < 0 ? "-" : "+") + Math.Abs(exponent).ToString("00", CultureInfo.InvariantCulture);
    }
    if (!s.Contains('.'))
      s += ".0";
    return s;
  }

  public static string Time(long ticks)
  {
    var t = new TimeOnly(ticks);
    var format = ticks % TimeSpan.TicksPerSecond == 0 ? "HH:mm:ss"
        : ticks % TimeSpan.TicksPerMillisecond == 0 ? "HH:mm:ss.fff" : "HH:mm:ss.fffffff";
    return t.ToString(format, CultureInfo.InvariantCulture);
  }

  public static string Timestamp(long ticks)
  {
    var t = new DateTime(ticks);
    var format = ticks % TimeSpan.TicksPerSecond == 0 ? "yyyy-MM-dd HH:mm:ss"
        : ticks % TimeSpan.TicksPerMillisecond == 0 ? "yyyy-MM-dd HH:mm:ss.fff" : "yyyy-MM-dd HH:mm:ss.fffffff";
    return t.ToString(format, CultureInfo.InvariantCulture);
  }
}
