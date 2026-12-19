using System.Text;
using System.Text.RegularExpressions;
using ZoneTree.Sql.Parsing;

namespace ZoneTree.Sql.Expressions;

/// <summary>
/// Matches LIKE, GLOB and REGEXP patterns over UTF-8 text.
/// </summary>
/// <remarks>
/// LIKE is case-insensitive for ASCII letters by default, as in SQLite. Patterns whose only
/// wildcard is % (an exact match, a prefix, a suffix, pieces in order) compile to span
/// operations: the base library's vectorized searches when case matters or the pattern has no
/// ASCII letter, and the kernels' folded compare and search otherwise.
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

  static LikeMatcher CreateLike(string pattern, int escape, bool caseSensitive) =>
      escape < 0 && !pattern.Contains('_') ? new SegmentLike(pattern, caseSensitive) : new GeneralLike(pattern, escape, caseSensitive);

  static byte Fold(byte b) => b is >= (byte)'A' and <= (byte)'Z' ? (byte)(b | 0x20) : b;

  /// <summary>
  /// LIKE whose only wildcard is %: literal pieces the text starts with, ends with, and holds in
  /// between in order, such as '%special%requests%'. Each middle piece is found at its leftmost
  /// place, which leaves the most text for the pieces after it, so one forward search per piece
  /// decides the match. A piece of UTF-8 starts with a lead byte, so a byte search finds it only at
  /// the start of a character.
  /// </summary>
  sealed class SegmentLike : LikeMatcher
  {
    // The text starts with first and ends with last; without a %, it equals first.
    readonly byte[] first;

    readonly byte[] last;

    readonly byte[][] middle;

    readonly bool exact;

    readonly bool caseSensitive;

    public SegmentLike(string pattern, bool caseSensitive)
    {
      // A pattern without ASCII letters folds to itself, and folding a byte of text makes
      // it equal to such a pattern byte only if it was already: case does not matter.
      if (!caseSensitive && !pattern.Any(char.IsAsciiLetter))
        caseSensitive = true;
      this.caseSensitive = caseSensitive;
      var pieces = pattern.Split('%');
      exact = pieces.Length == 1;
      first = Encode(pieces[0]);
      last = exact ? [] : Encode(pieces[^1]);
      middle = [.. pieces.Skip(1).SkipLast(1).Where(p => p.Length > 0).Select(Encode)];
    }

    byte[] Encode(string piece)
    {
      var bytes = Encoding.UTF8.GetBytes(piece);
      if (!caseSensitive)
      {
        for (var i = 0; i < bytes.Length; ++i)
          bytes[i] = Fold(bytes[i]);
      }
      return bytes;
    }

    bool Equal(ReadOnlySpan<byte> text, byte[] piece) => caseSensitive ? text.SequenceEqual(piece) : Kernels.EqualsFolded(text, piece);

    public override bool IsMatch(ReadOnlySpan<byte> text)
    {
      if (exact)
        return Equal(text, first);
      if (text.Length < first.Length + last.Length || !Equal(text[..first.Length], first) || !Equal(text[^last.Length..], last))
        return false;
      var rest = text[first.Length..^last.Length];
      foreach (var piece in middle)
      {
        var at = caseSensitive ? rest.IndexOf(piece) : Kernels.IndexOfFolded(rest, piece);
        if (at < 0)
          return false;
        rest = rest[(at + piece.Length)..];
      }
      return true;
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
