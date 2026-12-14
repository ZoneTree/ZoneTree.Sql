using System.Globalization;
using System.Text;

namespace ZoneTree.Sql.Expressions;

/// <summary>SQLite dump escapes. Ordinary quoted SQL strings never interpret backslashes.</summary>
internal static class UnicodeLiterals
{
  public static string Decode(ReadOnlySpan<char> text)
  {
    var output = new StringBuilder(text.Length);
    Span<char> chars = stackalloc char[2];
    int slash;
    while ((slash = text.IndexOf('\\')) >= 0)
    {
      output.Append(text[..slash]);
      text = text[(slash + 1)..];
      var code = Escape(ref text);
      if (code is >= 0xd800 and <= 0xdbff && text.StartsWith("\\"))
      {
        text = text[1..];
        var low = Escape(ref text);
        if (low is < 0xdc00 or > 0xdfff)
          throw Invalid();
        output.Append((char)code).Append((char)low);
      }
      else if (Rune.TryCreate(code, out var rune))
        output.Append(chars[..rune.EncodeToUtf16(chars)]);
      else
        throw Invalid();
    }
    return output.Append(text).ToString();
  }

  static int Escape(ref ReadOnlySpan<char> text)
  {
    if (text.IsEmpty)
      throw Invalid();
    var digits = 4;
    switch (text[0])
    {
      case '\\':
        text = text[1..];
        return '\\';
      case 'u':
        text = text[1..];
        break;
      case '+':
        digits = 6;
        text = text[1..];
        break;
      case 'U':
        digits = 8;
        text = text[1..];
        break;
    }
    if (text.Length < digits || text[..digits].Contains('\0') ||
        !int.TryParse(text[..digits], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var value))
      throw Invalid();
    text = text[digits..];
    return value;
  }

  static ZoneTreeSqlException Invalid() => ZoneTreeSqlException.Error("invalid Unicode escape");

  public static string Quote(string text)
  {
    if (!text.AsSpan().ContainsAnyInRange('\0', '\u001f'))
      return "'" + text.Replace("'", "''") + "'";

    // Include NUL so our own dumps, too, preserve the complete value.
    var result = new StringBuilder("unistr('");
    foreach (var c in text)
    {
      if (c < ' ')
        result.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
      else
      {
        if (c is '\\' or '\'')
          result.Append(c);
        result.Append(c);
      }
    }
    return result.Append("')").ToString();
  }
}
