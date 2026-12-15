using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Mapper;

/// <summary>A positional native parameter. Use <see cref="Null"/> for a SQL NULL literal.</summary>
public readonly struct SqlArg
{
  // Keep strings intact so the network client can encode directly into its request buffer.
  public object? Source { get; }
  public string? Text => Source as string;
  readonly SqlValue value;
  public SqlValue Value => value.Type == SqlType.Null ? SqlValue.Null : value;

  SqlArg(SqlValue value, object? source = null) => (this.value, Source) = (value, source);

  static class Element<T>
  {
    internal static readonly bool IsNullableEnum = Nullable.GetUnderlyingType(typeof(T))?.IsEnum == true;
  }

  /// <summary>One collection for IN ? or NOT IN ?. A byte[] alone is still a scalar BLOB.</summary>
  public static SqlArg List<T>(IReadOnlyList<T> values)
  {
    ArgumentNullException.ThrowIfNull(values);
    // The CLR can expose a uint-backed enum array as IReadOnlyList<int>.
    // Normalize explicit enum lists before the native binder sees the array.
    if (typeof(T).IsEnum)
      return List(values, static item => Convert.ToInt64(item));
    // Generic forwarding and explicit List<MyEnum?> calls bypass the constrained overload.
    if (typeof(T).IsValueType && default(T) is null && Element<T>.IsNullableEnum)
      return List(values, static item => item is null ? (long?)null : Convert.ToInt64(item));
    // Explicit List(bytes) requests integers. Ordinary byte[] arguments are blobs.
    if (values is byte[] bytes && typeof(T) == typeof(byte))
      return new(SqlValue.Null, Array.ConvertAll(bytes, static n => (long)n));
    return new(SqlValue.Null, values);
  }

  /// <summary>Bind nullable enum values as checked integers, preserving NULL elements.</summary>
  public static SqlArg List<T>(IReadOnlyList<T?> values) where T : struct, Enum =>
    List<T?>(values);

  /// <summary>Converts a collection to its SQL storage type once at binding time.</summary>
  public static SqlArg List<T, TStorage>(IReadOnlyList<T> values, Func<T, TStorage> convert)
  {
    ArgumentNullException.ThrowIfNull(values);
    ArgumentNullException.ThrowIfNull(convert);
    var result = new TStorage[values.Count];
    for (var i = 0; i < result.Length; ++i)
      result[i] = convert(values[i]);
    return List(result);
  }

  public static SqlArg Null => new(SqlValue.Null);

  public static implicit operator SqlArg(SqlValue value) => new(value);
  public static implicit operator SqlArg(string? value) => new(SqlValue.Null, value);
  public static implicit operator SqlArg(char value) => new(SqlValue.Null, value.ToString());
  public static implicit operator SqlArg(byte[]? value) => value is null ? Null : new(SqlValue.Blob(value));
  public static implicit operator SqlArg(int value) => new(SqlValue.Integer(value));
  public static implicit operator SqlArg(long value) => new(SqlValue.Integer(value));
  public static implicit operator SqlArg(byte value) => new(SqlValue.Integer(value));
  public static implicit operator SqlArg(ushort value) => new(SqlValue.Integer(value));
  public static implicit operator SqlArg(uint value) => new(SqlValue.Integer(value));
  public static implicit operator SqlArg(ulong value) => new(SqlValue.Integer(checked((long)value)));
  public static implicit operator SqlArg(double value) => new(SqlValue.Real(value));
  public static implicit operator SqlArg(decimal value) => new(SqlValue.Decimal(value));
  public static implicit operator SqlArg(bool value) => new(SqlValue.Boolean(value));
  public static implicit operator SqlArg(Guid value) => new(SqlValue.Uuid(value));
  public static implicit operator SqlArg(DateOnly value) => new(SqlValue.Date(value));
  public static implicit operator SqlArg(TimeOnly value) => new(SqlValue.Time(value));
  public static implicit operator SqlArg(DateTime value) => new(SqlValue.Timestamp(value));

  public static implicit operator SqlArg(int? value) => value.HasValue ? value.Value : Null;
  public static implicit operator SqlArg(char? value) => value.HasValue ? value.Value : Null;
  public static implicit operator SqlArg(long? value) => value.HasValue ? value.Value : Null;
  public static implicit operator SqlArg(byte? value) => value.HasValue ? value.Value : Null;
  public static implicit operator SqlArg(ushort? value) => value.HasValue ? value.Value : Null;
  public static implicit operator SqlArg(uint? value) => value.HasValue ? value.Value : Null;
  public static implicit operator SqlArg(ulong? value) => value.HasValue ? value.Value : Null;
  public static implicit operator SqlArg(double? value) => value.HasValue ? value.Value : Null;
  public static implicit operator SqlArg(decimal? value) => value.HasValue ? value.Value : Null;
  public static implicit operator SqlArg(bool? value) => value.HasValue ? value.Value : Null;
  public static implicit operator SqlArg(Guid? value) => value.HasValue ? value.Value : Null;
  public static implicit operator SqlArg(DateOnly? value) => value.HasValue ? value.Value : Null;
  public static implicit operator SqlArg(TimeOnly? value) => value.HasValue ? value.Value : Null;
  public static implicit operator SqlArg(DateTime? value) => value.HasValue ? value.Value : Null;
}
