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
      var escaped = false;
      foreach (var rune in pattern.EnumerateRunes())
      {
        var c = rune.Value;
        if (escaped)
        {
          list.Add(caseSensitive ? c : FoldCode(c));
          escaped = false;
        }
        else if (c == escape)
          escaped = true;
        else if (c == '_')
          list.Add(-1);
        else if (c == '%')
        {
          if (list.Count == 0 || list[^1] != -2)
            list.Add(-2);
        }
        else
          list.Add(caseSensitive ? c : FoldCode(c));
      }
      // A dangling ESCAPE never matches, even after a wildcard.
      items = escaped ? null : [.. list];
    }

    static int FoldCode(int c) => c is >= 'A' and <= 'Z' ? c | 0x20 : c;

    // Retry only the last %, advancing by one complete UTF-8 character.
    // Keep byte positions rather than allocating a list of code points per row.
    public override bool IsMatch(ReadOnlySpan<byte> text)
    {
      if (items == null)
        return false;
      int p = 0, t = 0, star = -1, starText = 0;
      while (t < text.Length)
      {
        if (p < items.Length && items[p] == -2)
        {
          star = p++;
          starText = t;
          continue;
        }
        Rune.DecodeFromUtf8(text[t..], out var rune, out var size);
        if (p < items.Length && (items[p] == -1 || items[p] == (caseSensitive ? rune.Value : FoldCode(rune.Value))))
        {
          ++p;
          t += size;
        }
        else if (star >= 0)
        {
          p = star + 1;
          Rune.DecodeFromUtf8(text[starText..], out _, out var skip);
          starText += skip;
          t = starText;
        }
        else
          return false;
      }
      while (p < items.Length && items[p] == -2)
        ++p;
      return p == items.Length;
    }
  }

  /// <summary>
  /// GLOB: * ? [set] [^set], case-sensitive, over characters as LIKE matches them: '?' and a set each take one
  /// code point, also outside the Basic Multilingual Plane.
  /// </summary>
  sealed class GlobMatcher : LikeMatcher
  {
    const int Any = -1;

    const int Star = -2;

    // Pattern items: a code point, Any for '?', Star for '*', or -3 - i for set i.
    readonly int[] items;

    // Each set: inclusive code point ranges as pairs, and whether it matches what they do not.
    readonly (int[] Ranges, bool Negated)[] sets;

    public GlobMatcher(string pattern)
    {
      var runes = pattern.EnumerateRunes().Select(r => r.Value).ToArray();
      var list = new List<int>();
      var setList = new List<(int[], bool)>();
      for (var i = 0; i < runes.Length; ++i)
      {
        var c = runes[i];
        if (c == '*')
        {
          if (list.Count == 0 || list[^1] != Star)
            list.Add(Star);
        }
        else if (c == '?')
          list.Add(Any);
        else if (c == '[' && ParseSet(runes, i, out var set, out var end))
        {
          list.Add(-3 - setList.Count);
          setList.Add(set);
          i = end;
        }
        else
          list.Add(c);
      }
      items = [.. list];
      sets = [.. setList];
    }

    // A set runs to the first ']' after its first member, so "[]a]" and "[^]a]" hold ']'. A '-' between two
    // members makes a range, which matches nothing when reversed; one first or last is itself. A '[' that no
    // ']' closes is itself.
    static bool ParseSet(int[] runes, int open, out (int[], bool) set, out int end)
    {
      set = default;
      var first = open + 1;
      var negated = first < runes.Length && runes[first] == '^';
      if (negated)
        ++first;
      end = first + 1;
      while (end < runes.Length && runes[end] != ']')
        ++end;
      if (end >= runes.Length)
        return false;
      var ranges = new List<int>();
      for (var j = first; j < end; ++j)
      {
        ranges.Add(runes[j]);
        if (j + 2 < end && runes[j + 1] == '-')
        {
          ranges.Add(runes[j + 2]);
          j += 2;
        }
        else
          ranges.Add(runes[j]);
      }
      set = ([.. ranges], negated);
      return true;
    }

    bool Matches(int item, int c)
    {
      if (item >= 0)
        return item == c;
      if (item == Any)
        return true;
      var (ranges, negated) = sets[-3 - item];
      for (var k = 0; k < ranges.Length; k += 2)
      {
        if (c >= ranges[k] && c <= ranges[k + 1])
          return !negated;
      }
      return negated;
    }

    // As LIKE: retry only the last '*', one complete UTF-8 character further each time.
    public override bool IsMatch(ReadOnlySpan<byte> text)
    {
      int p = 0, t = 0, star = -1, starText = 0;
      while (t < text.Length)
      {
        if (p < items.Length && items[p] == Star)
        {
          star = p++;
          starText = t;
          continue;
        }
        Rune.DecodeFromUtf8(text[t..], out var rune, out var size);
        if (p < items.Length && Matches(items[p], rune.Value))
        {
          ++p;
          t += size;
        }
        else if (star >= 0)
        {
          p = star + 1;
          Rune.DecodeFromUtf8(text[starText..], out _, out var skip);
          starText += skip;
          t = starText;
        }
        else
          return false;
      }
      while (p < items.Length && items[p] == Star)
        ++p;
      return p == items.Length;
    }
  }

  sealed class RegexMatcher(string pattern) : LikeMatcher
  {
    readonly Regex regex = new(pattern, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public override bool IsMatch(ReadOnlySpan<byte> text) => regex.IsMatch(Encoding.UTF8.GetString(text));
  }
}
