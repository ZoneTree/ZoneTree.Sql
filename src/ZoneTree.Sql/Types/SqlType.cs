namespace ZoneTree.Sql.Types;

/// <summary>
/// The type of a column or an expression. Every column has exactly one type.
/// </summary>
public enum SqlType : byte
{
  /// <summary>The type of the NULL literal before it is coerced.</summary>
  Null = 0,
  /// <summary>A 64-bit signed integer.</summary>
  Integer = 1,
  /// <summary>A 64-bit IEEE 754 floating-point number.</summary>
  Real = 2,
  /// <summary>UTF-8 text.</summary>
  Text = 3,
  /// <summary>Bytes.</summary>
  Blob = 4,
  /// <summary>True or false.</summary>
  Boolean = 5,
  /// <summary>A .NET decimal.</summary>
  Decimal = 6,
  /// <summary>A date, stored as its day number.</summary>
  Date = 7,
  /// <summary>A time of day, stored as its ticks.</summary>
  Time = 8,
  /// <summary>A date and time, stored as its ticks.</summary>
  Timestamp = 9,
  /// <summary>A GUID.</summary>
  Uuid = 10,
}

/// <summary>
/// The physical representation of a type inside vectors.
/// </summary>
internal enum PhysicalType : byte
{
  /// <summary>long: Integer, Boolean (0 or 1), Date (day number), Time and Timestamp (ticks).</summary>
  Int64,
  /// <summary>double: Real.</summary>
  Double,
  /// <summary>decimal: Decimal.</summary>
  Decimal,
  /// <summary>Guid: Uuid.</summary>
  Guid,
  /// <summary>A reference to bytes: Text (UTF-8) and Blob.</summary>
  Bytes,
}

internal static class SqlTypes
{
  public static PhysicalType Physical(this SqlType type) => type switch
  {
    SqlType.Real => PhysicalType.Double,
    SqlType.Decimal => PhysicalType.Decimal,
    SqlType.Uuid => PhysicalType.Guid,
    SqlType.Text or SqlType.Blob => PhysicalType.Bytes,
    _ => PhysicalType.Int64,
  };

  /// <summary>
  /// The width of the fixed row slot of a type, or 0 for a variable-width type.
  /// </summary>
  public static int FixedWidth(this SqlType type) => type switch
  {
    SqlType.Integer or SqlType.Real or SqlType.Time or SqlType.Timestamp => 8,
    SqlType.Boolean => 1,
    SqlType.Date => 4,
    SqlType.Decimal or SqlType.Uuid => 16,
    _ => 0,
  };

  public static bool IsVariableWidth(this SqlType type) => type is SqlType.Text or SqlType.Blob;

  public static bool IsNumeric(this SqlType type) => type is SqlType.Integer or SqlType.Real or SqlType.Decimal;

  public static string Name(this SqlType type) => type switch
  {
    SqlType.Null => "null",
    SqlType.Integer => "integer",
    SqlType.Real => "real",
    SqlType.Text => "text",
    SqlType.Blob => "blob",
    SqlType.Boolean => "boolean",
    SqlType.Decimal => "decimal",
    SqlType.Date => "date",
    SqlType.Time => "time",
    SqlType.Timestamp => "timestamp",
    SqlType.Uuid => "uuid",
    _ => "unknown",
  };

  public static string DeclaredName(this SqlType type) => type switch
  {
    SqlType.Null => "NULL",
    SqlType.Integer => "INTEGER",
    SqlType.Real => "REAL",
    SqlType.Text => "TEXT",
    SqlType.Blob => "BLOB",
    SqlType.Boolean => "BOOLEAN",
    SqlType.Decimal => "DECIMAL",
    SqlType.Date => "DATE",
    SqlType.Time => "TIME",
    SqlType.Timestamp => "TIMESTAMP",
    SqlType.Uuid => "UUID",
    _ => "UNKNOWN",
  };

  /// <summary>
  /// Maps a declared type name to a type, or returns false for an unknown name.
  /// </summary>
  public static bool TryParse(string name, out SqlType type)
  {
    switch (name.ToUpperInvariant())
    {
      case "INTEGER":
      case "INT":
      case "BIGINT":
      case "SMALLINT":
      case "TINYINT":
      case "MEDIUMINT":
      case "INT2":
      case "INT4":
      case "INT8":
      case "UNSIGNED BIG INT":
        type = SqlType.Integer;
        return true;
      case "REAL":
      case "DOUBLE":
      case "DOUBLE PRECISION":
      case "FLOAT":
      case "FLOAT4":
      case "FLOAT8":
        type = SqlType.Real;
        return true;
      case "TEXT":
      case "VARCHAR":
      case "CHAR":
      case "CHARACTER":
      case "CHARACTER VARYING":
      case "NATIONAL CHARACTER":
      case "NATIONAL CHAR":
      case "NATIONAL VARCHAR":
      case "NATIONAL CHARACTER VARYING":
      case "NATIONAL CHAR VARYING":
      case "NCHAR":
      case "NVARCHAR":
      case "NVARCHAR2":
      case "VARCHAR2":
      case "NTEXT":
      case "TINYTEXT":
      case "MEDIUMTEXT":
      case "LONGTEXT":
      case "BLOB SUB_TYPE TEXT":
      case "NCLOB":
      case "VARYING CHARACTER":
      case "NATIVE CHARACTER":
      case "CLOB":
      case "STRING":
      case "JSON":
        type = SqlType.Text;
        return true;
      case "BLOB":
      case "BINARY":
      case "TINYBLOB":
      case "MEDIUMBLOB":
      case "LONGBLOB":
      case "BYTEA":
      case "RAW":
      case "LONG RAW":
      case "IMAGE":
      case "VARBINARY":
        type = SqlType.Blob;
        return true;
      case "BOOLEAN":
      case "BOOL":
        type = SqlType.Boolean;
        return true;
      case "NUMERIC":
      case "NUMBER":
      case "DECIMAL":
        type = SqlType.Decimal;
        return true;
      case "DATE":
        type = SqlType.Date;
        return true;
      case "TIME":
        type = SqlType.Time;
        return true;
      case "DATETIME":
      case "DATETIME2":
      case "SMALLDATETIME":
      case "DATETIME64":
      case "TIMESTAMP":
        type = SqlType.Timestamp;
        return true;
      case "UUID":
      case "GUID":
      case "UNIQUEIDENTIFIER":
        type = SqlType.Uuid;
        return true;
      default:
        type = SqlType.Null;
        return false;
    }
  }
}
