using System.Text;

namespace ZoneTree.Sql.Types;

/// <summary>
/// A homogeneous input column, kept separate from stored scalars. Arrays match the
/// vector engine, except int[] inputs widen on read. A set bit means SQL NULL.
/// </summary>
internal readonly struct SqlList(SqlType type, Array data, byte[] nulls = null)
{
  public readonly SqlType Type = type;
  public readonly Array Data = data;
  public readonly byte[] Nulls = nulls;

  public int Count => Data?.Length ?? 0;

  public bool IsNull(int i) => Nulls != null && (Nulls[i >> 3] & (1 << (i & 7))) != 0;

  public SqlValue Get(int i)
  {
    if (IsNull(i))
      return SqlValue.NullOf(Type);
    return Type switch
    {
      SqlType.Integer => SqlValue.Integer(Data is long[] numbers ? numbers[i] : ((int[])Data)[i]),
      SqlType.Real => SqlValue.Real(((double[])Data)[i]),
      SqlType.Decimal => SqlValue.Decimal(((decimal[])Data)[i]),
      SqlType.Uuid => SqlValue.Uuid(((Guid[])Data)[i]),
      SqlType.Text => SqlValue.Text(((BytesRef[])Data)[i]),
      SqlType.Blob => SqlValue.Blob(((BytesRef[])Data)[i]),
      _ => SqlValue.FromInt64(Type, ((long[])Data)[i]),
    };
  }

  public static SqlList From<T>(IReadOnlyList<T> values)
  {
    ArgumentNullException.ThrowIfNull(values);
    if (typeof(T).IsEnum)
      return Map<T, long>(values, SqlType.Integer, static x => Convert.ToInt64(x));
    if (typeof(T).IsValueType && default(T) is null && Nullable.GetUnderlyingType(typeof(T))?.IsEnum == true)
      return NullableMap<T, long>(values, SqlType.Integer, static x => x is null ? null : Convert.ToInt64(x));
    return From((object)values);
  }

  public static SqlList From(object values)
  {
    ArgumentNullException.ThrowIfNull(values);
    // The CLR permits a signed array to be cast to its unsigned counterpart.
    // Avoid reinterpreting unsigned values as negative numbers.
    if (values.GetType() == typeof(long[]) || values.GetType() == typeof(int[]))
      return new(SqlType.Integer, (Array)values);
    if (values is sbyte[] signed && values.GetType() == typeof(sbyte[]))
      return Map<sbyte, long>(signed, SqlType.Integer, static x => x);
    if (values is uint[] u && values.GetType() == typeof(uint[]))
      return Map<uint, long>(u, SqlType.Integer, static x => x);
    if (values is ushort[] us && values.GetType() == typeof(ushort[]))
      return Map<ushort, long>(us, SqlType.Integer, static x => x);
    if (values is ulong[] ul && values.GetType() == typeof(ulong[]))
      return Map<ulong, long>(ul, SqlType.Integer, static x => checked((long)x));
    // Object bindings and wire requests can carry a boxed enum array. The CLR
    // also presents it as a list of the signed integer type of the same width.
    if (values is Array array && array.GetType().IsSZArray)
    {
      var element = array.GetType().GetElementType();
      if (element.IsEnum || element.IsGenericType && Nullable.GetUnderlyingType(element)?.IsEnum == true)
      {
        var data = new long[array.Length];
        byte[] nulls = null;
        for (var i = 0; i < data.Length; ++i)
          if (array.GetValue(i) is { } item)
            data[i] = Convert.ToInt64(item);
          else
            MarkNull(ref nulls, data.Length, i);
        return new(SqlType.Integer, data, nulls);
      }
    }
    return values switch
    {
      Guid[] a => new(SqlType.Uuid, a),
      decimal[] a => new(SqlType.Decimal, a),
      IReadOnlyList<long> a => Map<long, long>(a, SqlType.Integer, static x => x),
      IReadOnlyList<int> a => Map<int, long>(a, SqlType.Integer, static x => x),
      IReadOnlyList<short> a => Map<short, long>(a, SqlType.Integer, static x => x),
      IReadOnlyList<uint> a => Map<uint, long>(a, SqlType.Integer, static x => x),
      IReadOnlyList<ushort> a => Map<ushort, long>(a, SqlType.Integer, static x => x),
      IReadOnlyList<ulong> a => Map<ulong, long>(a, SqlType.Integer, static x => checked((long)x)),
      IReadOnlyList<sbyte> a when values is not byte[] => Map<sbyte, long>(a, SqlType.Integer, static x => x),
      IReadOnlyList<byte> a => Map<byte, long>(a, SqlType.Integer, static x => x),
      IReadOnlyList<bool> a => Map<bool, long>(a, SqlType.Boolean, static x => x ? 1 : 0),
      IReadOnlyList<DateOnly> a => Map<DateOnly, long>(a, SqlType.Date, static x => x.DayNumber),
      IReadOnlyList<TimeOnly> a => Map<TimeOnly, long>(a, SqlType.Time, static x => x.Ticks),
      IReadOnlyList<DateTime> a => Map<DateTime, long>(a, SqlType.Timestamp, static x => x.Ticks),
      IReadOnlyList<double> a => Reals(a),
      IReadOnlyList<float> a => NullableMap<float, double>(a, SqlType.Real, static x => float.IsNaN(x) ? null : x),
      IReadOnlyList<Guid> a => Map<Guid, Guid>(a, SqlType.Uuid, static x => x),
      IReadOnlyList<decimal> a => Map<decimal, decimal>(a, SqlType.Decimal, static x => x),
      IReadOnlyList<long?> a => NullableMap<long?, long>(a, SqlType.Integer, static x => x),
      IReadOnlyList<int?> a => NullableMap<int?, long>(a, SqlType.Integer, static x => x),
      IReadOnlyList<short?> a => NullableMap<short?, long>(a, SqlType.Integer, static x => x),
      IReadOnlyList<uint?> a => NullableMap<uint?, long>(a, SqlType.Integer, static x => x),
      IReadOnlyList<ushort?> a => NullableMap<ushort?, long>(a, SqlType.Integer, static x => x),
      IReadOnlyList<ulong?> a => NullableMap<ulong?, long>(a, SqlType.Integer, static x => checked((long?)x)),
      IReadOnlyList<sbyte?> a => NullableMap<sbyte?, long>(a, SqlType.Integer, static x => x),
      IReadOnlyList<byte?> a => NullableMap<byte?, long>(a, SqlType.Integer, static x => x),
      IReadOnlyList<bool?> a => NullableMap<bool?, long>(a, SqlType.Boolean, static x => x == null ? null : x.Value ? 1 : 0),
      IReadOnlyList<DateOnly?> a => NullableMap<DateOnly?, long>(a, SqlType.Date, static x => x?.DayNumber),
      IReadOnlyList<TimeOnly?> a => NullableMap<TimeOnly?, long>(a, SqlType.Time, static x => x?.Ticks),
      IReadOnlyList<DateTime?> a => NullableMap<DateTime?, long>(a, SqlType.Timestamp, static x => x?.Ticks),
      IReadOnlyList<double?> a => NullableMap<double?, double>(a, SqlType.Real, static x => double.IsNaN(x.GetValueOrDefault()) ? null : x),
      IReadOnlyList<float?> a => NullableMap<float?, double>(a, SqlType.Real, static x => float.IsNaN(x.GetValueOrDefault()) ? null : x),
      IReadOnlyList<Guid?> a => NullableMap<Guid?, Guid>(a, SqlType.Uuid, static x => x),
      IReadOnlyList<decimal?> a => NullableMap<decimal?, decimal>(a, SqlType.Decimal, static x => x),
      IReadOnlyList<string> a => Text(a),
      IReadOnlyList<byte[]> a => NullableMap<byte[], BytesRef>(a, SqlType.Blob, static x => x == null ? null : new BytesRef(x)),
      _ => throw new NotSupportedException($"Expected a typed array or IReadOnlyList of SQL scalars, received {values.GetType()}."),
    };
  }

  static SqlList Map<T, U>(IReadOnlyList<T> source, SqlType type, Func<T, U> convert)
  {
    var data = new U[source.Count];
    for (var i = 0; i < data.Length; ++i)
      data[i] = convert(source[i]);
    return new(type, data);
  }

  static void MarkNull(ref byte[] nulls, int length, int i)
  {
    nulls ??= new byte[(length + 7L) >> 3];
    nulls[i >> 3] |= (byte)(1 << (i & 7));
  }

  static SqlList NullableMap<T, U>(IReadOnlyList<T> source, SqlType type, Func<T, U?> convert) where U : struct
  {
    var data = new U[source.Count];
    byte[] nulls = null;
    for (var i = 0; i < data.Length; ++i)
    {
      if (convert(source[i]) is { } value)
        data[i] = value;
      else
        MarkNull(ref nulls, data.Length, i);
    }
    return new(type, data, nulls);
  }

  static SqlList Reals(IReadOnlyList<double> source)
  {
    var data = source as double[] ?? source.ToArray();
    byte[] nulls = null;
    for (var i = 0; i < data.Length; ++i)
      if (double.IsNaN(data[i]))
        MarkNull(ref nulls, data.Length, i);
    return new(SqlType.Real, data, nulls);
  }

  static SqlList Text(IReadOnlyList<string> source)
  {
    var data = new BytesRef[source.Count];
    var size = 0;
    for (var i = 0; i < data.Length; ++i)
      if (source[i] is { } text)
        size = checked(size + Encoding.UTF8.GetByteCount(text));
    var utf8 = new byte[size];
    byte[] nulls = null;
    var offset = 0;
    for (var i = 0; i < data.Length; ++i)
    {
      if (source[i] is not { } text)
      {
        MarkNull(ref nulls, data.Length, i);
        continue;
      }
      var length = Encoding.UTF8.GetBytes(text, utf8.AsSpan(offset));
      data[i] = new BytesRef(utf8, offset, length);
      offset += length;
    }
    return new(SqlType.Text, data, nulls);
  }
}
