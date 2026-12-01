using System.Globalization;
using System.Text;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Cli;

/// <summary>What a value is, for its color and alignment.</summary>
enum CellKind : byte
{
  Text,
  Number,
  Null,
  Boolean,
  Temporal,
  Uuid,
  Blob,
}

/// <summary>A value as the shell shows it.</summary>
readonly record struct Cell(string Text, CellKind Kind)
{
  public string Style(Theme theme) => Kind switch
  {
    CellKind.Number => theme.NumberValue,
    CellKind.Null => theme.Null,
    CellKind.Boolean => theme.BooleanValue,
    CellKind.Temporal => theme.TemporalValue,
    CellKind.Uuid => theme.UuidValue,
    CellKind.Blob => theme.BlobValue,
    _ => "",
  };
}

/// <summary>
/// Values as text: for display, CSV, JSON and SQL literals that read back as the same value.
/// </summary>
static class ValueFormat
{
  /// <summary>Bytes of a blob that a table cell shows; a longer blob shows its size.</summary>
  const int BlobBytesShown = 32;

  public static bool IsNumeric(SqlType type) => type is SqlType.Integer or SqlType.Real or SqlType.Decimal;

  public static Cell Display(in SqlValue value, string nullText)
  {
    if (value.IsNull)
      return new(nullText, CellKind.Null);
    return value.Type switch
    {
      SqlType.Integer or SqlType.Real or SqlType.Decimal => new(value.ToString(), CellKind.Number),
      SqlType.Boolean => new(value.BooleanValue ? "true" : "false", CellKind.Boolean),
      SqlType.Date or SqlType.Time or SqlType.Timestamp => new(value.ToString(), CellKind.Temporal),
      SqlType.Uuid => new(value.ToString(), CellKind.Uuid),
      SqlType.Blob => new(BlobDisplay(value.Span), CellKind.Blob),
      _ => new(value.ToString(), CellKind.Text),
    };
  }

  static string BlobDisplay(ReadOnlySpan<byte> bytes)
  {
    if (bytes.Length <= BlobBytesShown)
      return "X'" + Convert.ToHexString(bytes) + "'";
    return "X'" + Convert.ToHexString(bytes[..BlobBytesShown]) + "…' (" + Terminal.FormatBytes(bytes.Length) + ")";
  }

  /// <summary>A value as plain text, for CSV, TSV and list output: complete, without truncation.</summary>
  public static string Plain(in SqlValue value, string nullText)
  {
    if (value.IsNull)
      return nullText;
    return value.Type switch
    {
      SqlType.Boolean => value.BooleanValue ? "true" : "false",
      SqlType.Blob => "X'" + Convert.ToHexString(value.Span) + "'",
      _ => value.ToString(),
    };
  }

  /// <summary>A SQL literal that reads back as the value in a column of its type.</summary>
  public static string Literal(in SqlValue value)
  {
    if (value.IsNull)
      return "NULL";
    switch (value.Type)
    {
      case SqlType.Integer:
        return value.Int64.ToString(CultureInfo.InvariantCulture);
      case SqlType.Real:
        {
          var d = value.Double;
          if (double.IsNaN(d))
            return "NULL";
          if (double.IsPositiveInfinity(d))
            return "1e999";
          if (double.IsNegativeInfinity(d))
            return "-1e999";
          var text = d.ToString("R", CultureInfo.InvariantCulture);
          // A whole number keeps a fraction, so that it reads as a REAL.
          return text.Contains('.') || text.Contains('E') ? text : text + ".0";
        }
      case SqlType.Decimal:
        return value.DecimalValue.ToString(CultureInfo.InvariantCulture);
      case SqlType.Boolean:
        return value.BooleanValue ? "TRUE" : "FALSE";
      case SqlType.Blob:
        return "X'" + Convert.ToHexString(value.Span) + "'";
      case SqlType.Time:
        return Quote(value.TimeValue.Ticks % TimeSpan.TicksPerMillisecond == 0
            ? value.ToString()
            : value.TimeValue.ToString("HH:mm:ss.fffffff", CultureInfo.InvariantCulture));
      case SqlType.Timestamp:
        return Quote(value.TimestampValue.Ticks % TimeSpan.TicksPerMillisecond == 0
            ? value.ToString()
            : value.TimestampValue.ToString("yyyy-MM-dd HH:mm:ss.fffffff", CultureInfo.InvariantCulture));
      default:
        return Quote(value.ToString());
    }
  }

  public static string Quote(string text) => "'" + text.Replace("'", "''") + "'";

  /// <summary>A CSV field: quoted when it holds the separator, a quote, a line break or edge spaces.</summary>
  public static string Csv(string text, char separator)
  {
    if (text.Length == 0)
      return text;
    var quote = text[0] == ' ' || text[^1] == ' ';
    foreach (var c in text)
    {
      if (c == separator || c is '"' or '\n' or '\r')
      {
        quote = true;
        break;
      }
    }
    return quote ? "\"" + text.Replace("\"", "\"\"") + "\"" : text;
  }

  /// <summary>A value as JSON: numbers and booleans as themselves, other values as strings.</summary>
  public static void Json(StringBuilder sb, in SqlValue value, Theme theme)
  {
    if (value.IsNull)
    {
      sb.Append(theme.Paint(theme.Null, "null"));
      return;
    }
    switch (value.Type)
    {
      case SqlType.Integer:
      case SqlType.Decimal:
        sb.Append(theme.Paint(theme.NumberValue, value.ToString()));
        return;
      case SqlType.Real:
        sb.Append(double.IsFinite(value.Double)
            ? theme.Paint(theme.NumberValue, value.Double.ToString("R", CultureInfo.InvariantCulture))
            : theme.Paint(theme.Null, "null"));
        return;
      case SqlType.Boolean:
        sb.Append(theme.Paint(theme.BooleanValue, value.BooleanValue ? "true" : "false"));
        return;
      case SqlType.Blob:
        sb.Append(theme.Paint(theme.String, JsonString(Convert.ToHexString(value.Span))));
        return;
      default:
        sb.Append(theme.Paint(theme.String, JsonString(value.ToString())));
        return;
    }
  }

  public static string JsonString(string text)
  {
    var sb = new StringBuilder(text.Length + 2);
    sb.Append('"');
    foreach (var c in text)
    {
      switch (c)
      {
        case '"':
          sb.Append("\\\"");
          break;
        case '\\':
          sb.Append("\\\\");
          break;
        case '\n':
          sb.Append("\\n");
          break;
        case '\r':
          sb.Append("\\r");
          break;
        case '\t':
          sb.Append("\\t");
          break;
        case < ' ':
          sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
          break;
        default:
          sb.Append(c);
          break;
      }
    }
    sb.Append('"');
    return sb.ToString();
  }
}
