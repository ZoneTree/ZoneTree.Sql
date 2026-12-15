using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Mapper;

/// <summary>A positional native parameter. Use <see cref="Null"/> for a SQL NULL literal.</summary>
public readonly struct SqlArg
{
  // Keep strings intact so the network client can encode directly into its request buffer.
  public string? Text { get; }
  readonly SqlValue value;
  public SqlValue Value => value.Type == SqlType.Null ? SqlValue.Null : value;

  SqlArg(SqlValue value, string? text = null) => (this.value, Text) = (value, text);

  public static SqlArg Null => new(SqlValue.Null);

  public static implicit operator SqlArg(SqlValue value) => new(value);
  public static implicit operator SqlArg(string? value) => new(SqlValue.Null, value);
  public static implicit operator SqlArg(byte[]? value) => value is null ? Null : new(SqlValue.Blob(value));
  public static implicit operator SqlArg(int value) => new(SqlValue.Integer(value));
  public static implicit operator SqlArg(long value) => new(SqlValue.Integer(value));
  public static implicit operator SqlArg(double value) => new(SqlValue.Real(value));
  public static implicit operator SqlArg(decimal value) => new(SqlValue.Decimal(value));
  public static implicit operator SqlArg(bool value) => new(SqlValue.Boolean(value));
  public static implicit operator SqlArg(Guid value) => new(SqlValue.Uuid(value));
  public static implicit operator SqlArg(DateOnly value) => new(SqlValue.Date(value));
  public static implicit operator SqlArg(TimeOnly value) => new(SqlValue.Time(value));
  public static implicit operator SqlArg(DateTime value) => new(SqlValue.Timestamp(value));

  public static implicit operator SqlArg(int? value) => value.HasValue ? value.Value : Null;
  public static implicit operator SqlArg(long? value) => value.HasValue ? value.Value : Null;
  public static implicit operator SqlArg(double? value) => value.HasValue ? value.Value : Null;
  public static implicit operator SqlArg(decimal? value) => value.HasValue ? value.Value : Null;
  public static implicit operator SqlArg(bool? value) => value.HasValue ? value.Value : Null;
  public static implicit operator SqlArg(Guid? value) => value.HasValue ? value.Value : Null;
  public static implicit operator SqlArg(DateOnly? value) => value.HasValue ? value.Value : Null;
  public static implicit operator SqlArg(TimeOnly? value) => value.HasValue ? value.Value : Null;
  public static implicit operator SqlArg(DateTime? value) => value.HasValue ? value.Value : Null;
}
