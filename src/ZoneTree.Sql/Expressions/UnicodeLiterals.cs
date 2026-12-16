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

  // The dump function includes NUL. printf applies its own field precision
  // and NUL termination before asking for the same control escapes.
  public static bool NeedsEscapes(ReadOnlySpan<byte> text) => text.ContainsAnyInRange((byte)0, (byte)31);

  public static byte[] Quote(ReadOnlySpan<byte> text)
  {
    var bytes = new byte[EscapedLength(text, wrap: true)];
    Escape(text, bytes, wrap: true);
    return bytes;
  }

  public static int EscapedLength(ReadOnlySpan<byte> text, bool wrap)
  {
    long length = text.Length + (wrap ? 10 : 0);
    foreach (var b in text)
      length += b < ' ' ? 5 : b is (byte)'\\' or (byte)'\'' ? 1 : 0;
    return length > Storage.Overflow.MaxLength ? throw Storage.Overflow.TooBig() : (int)length;
  }

  public static void Escape(ReadOnlySpan<byte> text, Span<byte> output, bool wrap)
  {
    if (wrap)
    {
      "unistr('"u8.CopyTo(output);
      output = output[8..];
    }
    var i = 0;
    foreach (var b in text)
    {
      if (b < ' ')
      {
        "\\u00"u8.CopyTo(output[i..]);
        i += 4;
        output[i++] = (byte)('0' + (b >> 4));
        output[i++] = "0123456789abcdef"u8[b & 15];
      }
      else
      {
        if (b is (byte)'\\' or (byte)'\'')
          output[i++] = b;
        output[i++] = b;
      }
    }
    if (wrap)
      "')"u8.CopyTo(output[i..]);
  }
}
