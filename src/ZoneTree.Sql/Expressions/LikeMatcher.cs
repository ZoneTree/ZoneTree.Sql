using System.Text;
using System.Text.RegularExpressions;
using ZoneTree.Sql.Parsing;

namespace ZoneTree.Sql.Expressions;

/// <summary>
/// Matches LIKE, GLOB and REGEXP patterns over UTF-8 text.
/// </summary>
/// <remarks>
/// LIKE is case-insensitive for ASCII letters by default, as in SQLite. Simple patterns
/// (a prefix, a suffix, a substring, an exact match) compile to span operations: the base
/// library's vectorized searches when case matters or the literal has no ASCII letter, and
/// the kernels' folded compare and search otherwise.
/// </remarks>
internal abstract class LikeMatcher
{
  public abstract bool IsMatch(ReadOnlySpan<byte> text);

  public static LikeMatcher Create(LikeKind kind, string pattern, int escape, bool caseSensitive)
  {
    switch (kind)
    {
      case LikeKind.Like:
        return CreateLike(pattern, escape, caseSensitive);
      case LikeKind.Glob:
        return new GlobMatcher(pattern);
      case LikeKind.Regexp:
        return new RegexMatcher(pattern);
      default:
        throw ZoneTreeSqlException.Error("MATCH is not supported");
    }
  }

  static LikeMatcher CreateLike(string pattern, int escape, bool caseSensitive)
  {
    if (escape < 0)
    {
      var wildcards = pattern.Count(c => c is '%' or '_');
      var underscore = pattern.Contains('_');
      if (!underscore)
      {
        if (wildcards == 0)
          return new SimpleLike(Encoding.UTF8.GetBytes(pattern), SimpleLike.Mode.Exact, caseSensitive);
        if (wildcards == 1 && pattern.EndsWith('%'))
          return new SimpleLike(Encoding.UTF8.GetBytes(pattern[..^1]), SimpleLike.Mode.Prefix, caseSensitive);
        if (wildcards == 1 && pattern.StartsWith('%'))
          return new SimpleLike(Encoding.UTF8.GetBytes(pattern[1..]), SimpleLike.Mode.Suffix, caseSensitive);
        if (wildcards == 2 && pattern.Length >= 2 && pattern.StartsWith('%') && pattern.EndsWith('%'))
          return new SimpleLike(Encoding.UTF8.GetBytes(pattern[1..^1]), SimpleLike.Mode.Contains, caseSensitive);
      }
    }
    return new GeneralLike(pattern, escape, caseSensitive);
  }

  static byte Fold(byte b) => b is >= (byte)'A' and <= (byte)'Z' ? (byte)(b | 0x20) : b;

  sealed class SimpleLike : LikeMatcher
  {
    public enum Mode
    {
      Exact,
      Prefix,
      Suffix,
      Contains,
    }

    readonly byte[] literal;

    readonly Mode mode;

    readonly bool caseSensitive;

    public SimpleLike(byte[] literal, Mode mode, bool caseSensitive)
    {
      // A literal without ASCII letters folds to itself, and folding a byte of text makes
      // it equal to such a literal byte only if it was already: case does not matter.
      if (!caseSensitive && !literal.Any(b => b is >= (byte)'A' and <= (byte)'Z' or >= (byte)'a' and <= (byte)'z'))
        caseSensitive = true;
      this.caseSensitive = caseSensitive;
      this.mode = mode;
      this.literal = caseSensitive ? literal : literal.Select(Fold).ToArray();
    }

    public override bool IsMatch(ReadOnlySpan<byte> text)
    {
      if (caseSensitive)
      {
        return mode switch
        {
          Mode.Exact => text.SequenceEqual(literal),
          Mode.Prefix => text.StartsWith(literal),
          Mode.Suffix => text.EndsWith(literal),
          _ => text.IndexOf(literal) >= 0,
        };
      }
      return mode switch
      {
        Mode.Exact => Kernels.EqualsFolded(text, literal),
        Mode.Prefix => text.Length >= literal.Length && Kernels.EqualsFolded(text[..literal.Length], literal),
        Mode.Suffix => text.Length >= literal.Length && Kernels.EqualsFolded(text[^literal.Length..], literal),
        _ => Kernels.ContainsFolded(text, literal),
      };
    }
  }

  /// <summary>LIKE with _ and %, matched by characters; a mismatch goes back to the last % only.</summary>
  sealed class GeneralLike : LikeMatcher
  {
    // Pattern items: a code point, or -1 for '_', or -2 for '%'.
    readonly int[] items;

    readonly bool caseSensitive;

    public GeneralLike(string pattern, int escape, bool caseSensitive)
    {
      this.caseSensitive = caseSensitive;
      var list = new List<int>();
      for (var i = 0; i < pattern.Length; ++i)
      {
        int c = pattern[i];
        if (char.IsHighSurrogate(pattern[i]) && i + 1 < pattern.Length)
        {
          c = char.ConvertToUtf32(pattern[i], pattern[i + 1]);
          ++i;
        }
        if (c == escape && i + 1 < pattern.Length)
        {
          ++i;
          c = pattern[i];
          list.Add(caseSensitive ? c : FoldCode(c));
          continue;
        }
        if (c == '_')
          list.Add(-1);
        else if (c == '%')
        {
          if (list.Count == 0 || list[^1] != -2)
            list.Add(-2);
        }
        else
          list.Add(caseSensitive ? c : FoldCode(c));
      }
      items = [.. list];
    }

    static int FoldCode(int c) => c is >= 'A' and <= 'Z' ? c | 0x20 : c;

    public override bool IsMatch(ReadOnlySpan<byte> text)
    {
      var codes = new List<int>(text.Length);
      var s = text;
      while (!s.IsEmpty)
      {
        System.Text.Rune.DecodeFromUtf8(s, out var rune, out var consumed);
        codes.Add(caseSensitive ? rune.Value : FoldCode(rune.Value));
        s = s[consumed..];
      }
      return Match(codes);
    }

    /// <summary>
    /// Matches the items against the text's code points without recursion, which a pattern with many % would
    /// take as deep as the text is long. On a mismatch the last % takes one more code point and the items after
    /// it start again: an earlier % taking more never helps once a later one was reached, so the match is
    /// linear in space and at most quadratic in time.
    /// </summary>
    bool Match(List<int> text)
    {
      int p = 0, t = 0, star = -1, starText = 0;
      while (t < text.Count)
      {
        if (p < items.Length && items[p] == -2)
        {
          star = p++;
          starText = t;
        }
        else if (p < items.Length && (items[p] == -1 || items[p] == text[t]))
        {
          ++p;
          ++t;
        }
        else if (star >= 0)
        {
          p = star + 1;
          t = ++starText;
        }
        else
          return false;
      }
      while (p < items.Length && items[p] == -2)
        ++p;
      return p == items.Length;
    }
  }

  /// <summary>GLOB: * ? [set] [^set], case-sensitive.</summary>
  sealed class GlobMatcher(string pattern) : LikeMatcher
  {
    readonly Regex regex = new(ToRegex(pattern), RegexOptions.CultureInvariant | RegexOptions.Singleline | RegexOptions.NonBacktracking);

    static string ToRegex(string glob)
    {
      var sb = new StringBuilder("^");
      for (var i = 0; i < glob.Length; ++i)
      {
        var c = glob[i];
        switch (c)
        {
          case '*':
            sb.Append(".*");
            break;
          case '?':
            sb.Append('.');
            break;
          case '[':
            {
              var end = glob.IndexOf(']', i + 2 <= glob.Length ? i + 2 : i + 1);
              if (end < 0)
              {
                sb.Append("\\[");
                break;
              }
              var set = glob[(i + 1)..end];
              sb.Append('[');
              if (set.StartsWith('^'))
              {
                sb.Append('^');
                set = set[1..];
              }
              foreach (var sc in set)
              {
                if (sc is '\\' or '[' or ']' or '^')
                  sb.Append('\\');
                sb.Append(sc);
              }
              sb.Append(']');
              i = end;
              break;
            }
          default:
            sb.Append(Regex.Escape(c.ToString()));
            break;
        }
      }
      return sb.Append('$').ToString();
    }

    public override bool IsMatch(ReadOnlySpan<byte> text) => regex.IsMatch(Encoding.UTF8.GetString(text));
  }

  sealed class RegexMatcher(string pattern) : LikeMatcher
  {
    readonly Regex regex = new(pattern, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public override bool IsMatch(ReadOnlySpan<byte> text) => regex.IsMatch(Encoding.UTF8.GetString(text));
  }
}
