using System.Globalization;
using ZoneTree.Sql.Catalog;

namespace ZoneTree.Sql.Types;

/// <summary>
/// The length a CHAR, VARCHAR, BINARY or VARBINARY column declares, enforced on write as PostgreSQL and SQL Server
/// enforce it: a longer value fails instead of being stored. Text counts characters, a blob bytes. There is no
/// padding to a fixed width.
/// </summary>
internal static class DeclaredLength
{
  /// <summary>The declared maximum, or -1 when the column's type declares none (TEXT, VARCHAR(MAX)).</summary>
  public static int Of(ColumnDef column)
  {
    var declared = column.DeclaredType;
    if (declared == null || column.Type is not (SqlType.Text or SqlType.Blob))
      return -1;
    var open = declared.IndexOf('(');
    var close = open < 0 ? -1 : declared.IndexOf(')', open + 1);
    if (close < 0)
      return -1;
    var name = string.Join(' ', declared[..open].Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();
    if (name is not ("CHAR" or "CHARACTER" or "VARCHAR" or "CHAR VARYING" or "CHARACTER VARYING" or "NCHAR" or "NVARCHAR"
        or "NATIONAL CHAR" or "NATIONAL CHARACTER" or "NATIONAL VARCHAR" or "NATIONAL CHAR VARYING"
        or "NATIONAL CHARACTER VARYING" or "VARCHAR2" or "NVARCHAR2" or "BINARY" or "VARBINARY" or "BINARY VARYING"))
      return -1;
    // Oracle's VARCHAR2(10 CHAR) and VARCHAR2(10 BYTE) state the unit after the number.
    var argument = declared[(open + 1)..close].Trim();
    var space = argument.IndexOf(' ');
    if (space > 0)
      argument = argument[..space];
    return int.TryParse(argument, NumberStyles.None, CultureInfo.InvariantCulture, out var length) ? length : -1;
  }

  /// <summary>Fails for a value longer than the column allows. An out-of-row reference was checked when written.</summary>
  public static void Check(in SqlValue value, ColumnDef column, int max, string table)
  {
    if (value.IsNull || value.Type is not (SqlType.Text or SqlType.Blob) || Storage.Overflow.IsReference(in value))
      return;
    var bytes = value.Bytes.Span;
    // UTF-8 has no more characters than bytes: only a longer value needs counting.
    if (bytes.Length <= max)
      return;
    var length = bytes.Length;
    var unit = "bytes";
    if (value.Type == SqlType.Text)
    {
      length = 0;
      foreach (var b in bytes)
      {
        if ((b & 0xC0) != 0x80)
          ++length;
      }
      if (length <= max)
        return;
      unit = "characters";
    }
    throw new ZoneTreeSqlException(ZoneTreeSqlConstraint.DataType,
        $"value too long: {table}.{column.Name} is {column.DeclaredType}, which holds at most {max} {unit}");
  }
}
