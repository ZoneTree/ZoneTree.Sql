using System.Globalization;
using ZoneTree.Sql.Catalog;
using ZoneTree.Sql.Parsing;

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
    return close < 0 ? -1 : Of(declared.AsSpan(0, open), declared.AsSpan(open + 1, close - open - 1));
  }

  /// <summary>CAST(x AS VARCHAR(n)): the maximum the target type declares, or -1.</summary>
  public static int Of(TypeName type, SqlType target) =>
      target is SqlType.Text or SqlType.Blob && type is { Arguments.Count: > 0 } ? Of(type.Name, type.Arguments[0]) : -1;

  /// <summary>The type names whose single argument is a maximum length.</summary>
  static readonly string[] SizedNames =
  [
    "CHAR", "CHARACTER", "VARCHAR", "CHAR VARYING", "CHARACTER VARYING", "NCHAR", "NVARCHAR", "NATIONAL CHAR",
    "NATIONAL CHARACTER", "NATIONAL VARCHAR", "NATIONAL CHAR VARYING", "NATIONAL CHARACTER VARYING", "VARCHAR2",
    "NVARCHAR2", "BINARY", "VARBINARY", "BINARY VARYING",
  ];

  static int Of(ReadOnlySpan<char> name, ReadOnlySpan<char> argument)
  {
    var sized = false;
    foreach (var candidate in SizedNames)
    {
      if (SameWords(name, candidate))
      {
        sized = true;
        break;
      }
    }
    if (!sized)
      return -1;
    // Oracle's VARCHAR2(10 CHAR) and VARCHAR2(10 BYTE) state the unit after the number.
    argument = argument.Trim();
    var space = argument.IndexOf(' ');
    if (space > 0)
      argument = argument[..space];
    return int.TryParse(argument, NumberStyles.None, CultureInfo.InvariantCulture, out var length) ? length : -1;
  }

  /// <summary>Whether a type name has the words of a candidate, ignoring case and the spaces between them.</summary>
  static bool SameWords(ReadOnlySpan<char> name, string candidate)
  {
    var expected = candidate.AsSpan();
    name = name.Trim();
    while (true)
    {
      var end = name.IndexOf(' ');
      var word = end < 0 ? name : name[..end];
      var expectedEnd = expected.IndexOf(' ');
      var expectedWord = expectedEnd < 0 ? expected : expected[..expectedEnd];
      if (!word.Equals(expectedWord, StringComparison.OrdinalIgnoreCase))
        return false;
      if (end < 0 || expectedEnd < 0)
        return end < 0 && expectedEnd < 0;
      name = name[(end + 1)..].TrimStart();
      expected = expected[(expectedEnd + 1)..];
    }
  }

  /// <summary>
  /// CAST to a sized type keeps a text's first max characters, or a blob's first max bytes, as PostgreSQL and SQL
  /// Server cut an explicit cast. The result shares the value's bytes: nothing is copied.
  /// </summary>
  public static SqlValue Truncate(in SqlValue value, int max)
  {
    if (value.IsNull || value.Type is not (SqlType.Text or SqlType.Blob))
      return value;
    var bytes = value.Bytes;
    if (bytes.Length <= max || Storage.Overflow.IsReference(in bytes))
      return value;
    var cut = max;
    if (value.Type == SqlType.Text)
    {
      // Cut before the first byte of character max + 1.
      var span = bytes.Span;
      var characters = 0;
      for (cut = 0; cut < span.Length; ++cut)
      {
        if ((span[cut] & 0xC0) == 0x80)
          continue;
        if (characters == max)
          break;
        ++characters;
      }
      if (cut == span.Length)
        return value;
      return SqlValue.Text(bytes.Array, bytes.Offset, cut);
    }
    return SqlValue.Blob(bytes.Array, bytes.Offset, cut);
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
