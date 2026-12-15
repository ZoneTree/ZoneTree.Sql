#if !NETSTANDARD2_0
using System.Collections.Frozen;
using AsciiChar = System.Char;
#endif
using System.Runtime.CompilerServices;
using System.Text;

namespace ZoneTree.Sql.Parsing;

internal enum TokenKind : byte
{
  End,
  Identifier,
  QuotedIdentifier,
  String,
  Blob,
  Integer,
  Real,
  Parameter,
  LeftParen,
  RightParen,
  Comma,
  Semicolon,
  Dot,
  Plus,
  Minus,
  Star,
  Slash,
  Percent,
  Concat,
  Arrow,
  DoubleArrow,
  ShiftLeft,
  ShiftRight,
  Ampersand,
  Pipe,
  Tilde,
  Less,
  LessOrEqual,
  Greater,
  GreaterOrEqual,
  Equal,
  NotEqual,
}

/// <summary>
/// The SQLite keywords, plus FILTER, OVER and WINDOW, which SQLite treats as keywords only
/// in context.
/// </summary>
internal enum Keyword : byte
{
  None,
  Abort,
  Action,
  Add,
  After,
  All,
  Alter,
  Always,
  Analyze,
  And,
  As,
  Asc,
  Attach,
  Autoincrement,
  Before,
  Begin,
  Between,
  By,
  Cascade,
  Case,
  Cast,
  Check,
  Collate,
  Column,
  Commit,
  Conflict,
  Constraint,
  Create,
  Cross,
  Current,
  CurrentDate,
  CurrentTime,
  CurrentTimestamp,
  Database,
  Default,
  Deferrable,
  Deferred,
  Delete,
  Desc,
  Detach,
  Distinct,
  Do,
  Drop,
  Each,
  Else,
  End,
  Escape,
  Except,
  Exclude,
  Exclusive,
  Exists,
  Explain,
  Fail,
  Filter,
  First,
  Following,
  For,
  Foreign,
  From,
  Full,
  Generated,
  Glob,
  Group,
  Groups,
  Having,
  If,
  Ignore,
  Immediate,
  In,
  Index,
  Indexed,
  Initially,
  Inner,
  Insert,
  Instead,
  Intersect,
  Into,
  Is,
  Isnull,
  Join,
  Key,
  Last,
  Left,
  Like,
  Limit,
  Match,
  Materialized,
  Natural,
  No,
  Not,
  Nothing,
  Notnull,
  Null,
  Nulls,
  Of,
  Offset,
  On,
  Or,
  Order,
  Others,
  Outer,
  Over,
  Partition,
  Plan,
  Pragma,
  Preceding,
  Primary,
  Query,
  Raise,
  Range,
  Recursive,
  References,
  Regexp,
  Reindex,
  Release,
  Rename,
  Replace,
  Restrict,
  Returning,
  Right,
  Rollback,
  Row,
  Rows,
  Savepoint,
  Select,
  Set,
  Table,
  Temp,
  Temporary,
  Then,
  Ties,
  To,
  Transaction,
  Trigger,
  Unbounded,
  Union,
  Unique,
  Update,
  Using,
  Vacuum,
  Values,
  View,
  Virtual,
  When,
  Where,
  Window,
  With,
  Without,
}

internal static class KeywordTable
{
#if NETSTANDARD2_0
  static readonly Dictionary<string, Keyword> Lookup;
#else
  static readonly FrozenDictionary<string, Keyword>.AlternateLookup<ReadOnlySpan<char>> Lookup;
#endif

  static readonly bool[] Reserved;

  /// <summary>
  /// The keywords that fall back to identifiers, as SQLite's %fallback ID list makes them,
  /// plus INDEXED (SQLite's id token class) and FILTER, OVER and WINDOW (contextual).
  /// </summary>
  static readonly Keyword[] NonReserved =
  [
    Keyword.Abort, Keyword.Action, Keyword.After, Keyword.Analyze, Keyword.Asc, Keyword.Attach,
    Keyword.Before, Keyword.Begin, Keyword.By, Keyword.Cascade, Keyword.Cast, Keyword.Column,
    Keyword.Conflict, Keyword.Database, Keyword.Deferred, Keyword.Desc, Keyword.Detach, Keyword.Do,
    Keyword.Each, Keyword.End, Keyword.Exclusive, Keyword.Explain, Keyword.Fail, Keyword.For,
    Keyword.Ignore, Keyword.Immediate, Keyword.Initially, Keyword.Instead, Keyword.Match, Keyword.No,
    Keyword.Plan, Keyword.Query, Keyword.Key, Keyword.Of, Keyword.Offset, Keyword.Pragma,
    Keyword.Raise, Keyword.Recursive, Keyword.Release, Keyword.Replace, Keyword.Restrict, Keyword.Row,
    Keyword.Rows, Keyword.Rollback, Keyword.Savepoint, Keyword.Temp, Keyword.Temporary,
    Keyword.Trigger, Keyword.Vacuum, Keyword.View, Keyword.Virtual, Keyword.With, Keyword.Without,
    Keyword.Nulls, Keyword.First, Keyword.Last, Keyword.Current, Keyword.Following,
    Keyword.Partition, Keyword.Preceding, Keyword.Range, Keyword.Unbounded, Keyword.Exclude,
    Keyword.Groups, Keyword.Others, Keyword.Ties, Keyword.Generated, Keyword.Always,
    Keyword.Materialized, Keyword.Reindex, Keyword.Rename, Keyword.CurrentDate, Keyword.CurrentTime,
    Keyword.CurrentTimestamp, Keyword.If, Keyword.Indexed, Keyword.Filter, Keyword.Over,
    Keyword.Window,
  ];

  static KeywordTable()
  {
    var entries = new Dictionary<string, Keyword>(StringComparer.OrdinalIgnoreCase);
#if NETSTANDARD2_0
    foreach (var keyword in (Keyword[])Enum.GetValues(typeof(Keyword)))
#else
    foreach (var keyword in Enum.GetValues<Keyword>())
#endif
    {
      if (keyword == Keyword.None)
        continue;
      var text = keyword switch
      {
        Keyword.CurrentDate => "CURRENT_DATE",
        Keyword.CurrentTime => "CURRENT_TIME",
        Keyword.CurrentTimestamp => "CURRENT_TIMESTAMP",
        _ => keyword.ToString().ToUpperInvariant(),
      };
      entries[text] = keyword;
    }
#if NETSTANDARD2_0
    Lookup = entries;
#else
    Lookup = entries.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase)
        .GetAlternateLookup<ReadOnlySpan<char>>();
#endif
    Reserved = new bool[(int)Keyword.Without + 1];
    for (var i = 1; i < Reserved.Length; ++i)
      Reserved[i] = true;
    foreach (var keyword in NonReserved)
      Reserved[(int)keyword] = false;
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public static Keyword Find(ReadOnlySpan<char> text)
  {
    if (text.Length < 2 || text.Length > 17)
      return Keyword.None;
#if NETSTANDARD2_0
    return Lookup.TryGetValue(text.ToString(), out var keyword) ? keyword : Keyword.None;
#else
    return Lookup.TryGetValue(text, out var keyword) ? keyword : Keyword.None;
#endif
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public static bool IsReserved(Keyword keyword) => Reserved[(int)keyword];

  public static bool IsJoinKeyword(Keyword keyword) => keyword is Keyword.Cross or Keyword.Full or
      Keyword.Inner or Keyword.Left or Keyword.Natural or Keyword.Outer or Keyword.Right;
}

internal readonly struct Token
{
  public readonly TokenKind Kind;

  /// <summary>The keyword of a bare identifier, or None.</summary>
  public readonly Keyword Keyword;

  public readonly int Start;

  public readonly int End;

  public Token(TokenKind kind, Keyword keyword, int start, int end)
  {
    Kind = kind;
    Keyword = keyword;
    Start = start;
    End = end;
  }

  public int Length => End - Start;

  public override string ToString() => $"{Kind} {Keyword} [{Start}..{End})";
}

internal static class SqlErrors
{
  public static SqlSyntaxException Create(ReadOnlySpan<char> sql, string message, int position)
  {
    var line = 1;
    var lineStart = 0;
    var end = Math.Min(position, sql.Length);
    for (var i = 0; i < end; ++i)
    {
      if (sql[i] == '\n')
      {
        ++line;
        lineStart = i + 1;
      }
    }
    return new SqlSyntaxException(message, position, line, position - lineStart + 1);
  }
}

/// <summary>
/// Splits SQL text into tokens. Tokens hold offsets into the text; values such as
/// identifier names and string contents are extracted only when the parser needs them.
/// </summary>
internal static class Lexer
{
  internal const int ReusableTokenCapacity = 512;

  public static List<Token> Tokenize(ReadOnlySpan<char> sql, List<Token> tokens = null, int offset = 0)
  {
    // A long literal or comment can occupy most of the text. Grow with the actual token count.
    tokens ??= new List<Token>(Math.Min(ReusableTokenCapacity, Math.Max(16, (sql.Length - offset) / 4)));
    tokens.Clear();
    var n = sql.Length;
    var i = offset;
    while (i < n)
    {
      var c = sql[i];
      switch (c)
      {
        case ' ':
        case '\t':
        case '\n':
        case '\r':
        case '\f':
        case '\v':
          ++i;
          continue;
        case '-':
          if (i + 1 < n && sql[i + 1] == '-')
          {
            i += 2;
            while (i < n && sql[i] != '\n')
              ++i;
            continue;
          }
          if (i + 1 < n && sql[i + 1] == '>')
          {
            if (i + 2 < n && sql[i + 2] == '>')
            {
              tokens.Add(new Token(TokenKind.DoubleArrow, Keyword.None, i, i + 3));
              i += 3;
            }
            else
            {
              tokens.Add(new Token(TokenKind.Arrow, Keyword.None, i, i + 2));
              i += 2;
            }
            continue;
          }
          tokens.Add(new Token(TokenKind.Minus, Keyword.None, i, ++i));
          continue;
        case '/':
          if (i + 1 < n && sql[i + 1] == '*')
          {
            var close = sql.Slice(i + 2).IndexOf("*/".AsSpan());
            i = close < 0 ? n : i + 4 + close;
            continue;
          }
          tokens.Add(new Token(TokenKind.Slash, Keyword.None, i, ++i));
          continue;
        case '(':
          tokens.Add(new Token(TokenKind.LeftParen, Keyword.None, i, ++i));
          continue;
        case ')':
          tokens.Add(new Token(TokenKind.RightParen, Keyword.None, i, ++i));
          continue;
        case ',':
          tokens.Add(new Token(TokenKind.Comma, Keyword.None, i, ++i));
          continue;
        case ';':
          tokens.Add(new Token(TokenKind.Semicolon, Keyword.None, i, ++i));
          continue;
        case '+':
          tokens.Add(new Token(TokenKind.Plus, Keyword.None, i, ++i));
          continue;
        case '*':
          tokens.Add(new Token(TokenKind.Star, Keyword.None, i, ++i));
          continue;
        case '%':
          tokens.Add(new Token(TokenKind.Percent, Keyword.None, i, ++i));
          continue;
        case '&':
          tokens.Add(new Token(TokenKind.Ampersand, Keyword.None, i, ++i));
          continue;
        case '~':
          tokens.Add(new Token(TokenKind.Tilde, Keyword.None, i, ++i));
          continue;
        case '=':
          if (i + 1 < n && sql[i + 1] == '=')
          {
            tokens.Add(new Token(TokenKind.Equal, Keyword.None, i, i + 2));
            i += 2;
          }
          else
          {
            tokens.Add(new Token(TokenKind.Equal, Keyword.None, i, ++i));
          }
          continue;
        case '<':
          if (i + 1 < n)
          {
            var next = sql[i + 1];
            if (next == '=')
            {
              tokens.Add(new Token(TokenKind.LessOrEqual, Keyword.None, i, i + 2));
              i += 2;
              continue;
            }
            if (next == '>')
            {
              tokens.Add(new Token(TokenKind.NotEqual, Keyword.None, i, i + 2));
              i += 2;
              continue;
            }
            if (next == '<')
            {
              tokens.Add(new Token(TokenKind.ShiftLeft, Keyword.None, i, i + 2));
              i += 2;
              continue;
            }
          }
          tokens.Add(new Token(TokenKind.Less, Keyword.None, i, ++i));
          continue;
        case '>':
          if (i + 1 < n)
          {
            var next = sql[i + 1];
            if (next == '=')
            {
              tokens.Add(new Token(TokenKind.GreaterOrEqual, Keyword.None, i, i + 2));
              i += 2;
              continue;
            }
            if (next == '>')
            {
              tokens.Add(new Token(TokenKind.ShiftRight, Keyword.None, i, i + 2));
              i += 2;
              continue;
            }
          }
          tokens.Add(new Token(TokenKind.Greater, Keyword.None, i, ++i));
          continue;
        case '!':
          if (i + 1 < n && sql[i + 1] == '=')
          {
            tokens.Add(new Token(TokenKind.NotEqual, Keyword.None, i, i + 2));
            i += 2;
            continue;
          }
          throw Unrecognized(sql, i, i + 1);
        case '|':
          if (i + 1 < n && sql[i + 1] == '|')
          {
            tokens.Add(new Token(TokenKind.Concat, Keyword.None, i, i + 2));
            i += 2;
          }
          else
          {
            tokens.Add(new Token(TokenKind.Pipe, Keyword.None, i, ++i));
          }
          continue;
        case '.':
          if (i + 1 < n && AsciiChar.IsAsciiDigit(sql[i + 1]))
          {
            i = Number(sql, i, tokens);
            continue;
          }
          tokens.Add(new Token(TokenKind.Dot, Keyword.None, i, ++i));
          continue;
        case '\'':
          {
            var end = Quoted(sql, i, '\'');
            tokens.Add(new Token(TokenKind.String, Keyword.None, i, end));
            i = end;
            continue;
          }
        case '"':
          {
            var end = Quoted(sql, i, '"');
            tokens.Add(new Token(TokenKind.QuotedIdentifier, Keyword.None, i, end));
            i = end;
            continue;
          }
        case '`':
          {
            var end = Quoted(sql, i, '`');
            tokens.Add(new Token(TokenKind.QuotedIdentifier, Keyword.None, i, end));
            i = end;
            continue;
          }
        case '[':
          {
            var close = sql.Slice(i + 1).IndexOf(']');
            if (close < 0)
              throw Unrecognized(sql, i, n);
            close += i + 1;
            tokens.Add(new Token(TokenKind.QuotedIdentifier, Keyword.None, i, close + 1));
            i = close + 1;
            continue;
          }
        case '?':
          {
            var start = i++;
            while (i < n && AsciiChar.IsAsciiDigit(sql[i]))
              ++i;
            tokens.Add(new Token(TokenKind.Parameter, Keyword.None, start, i));
            continue;
          }
        case ':':
        case '@':
        case '$':
          {
            var start = i++;
            while (i < n && IsIdentifierPart(sql[i]))
              ++i;
            if (i == start + 1)
              throw Unrecognized(sql, start, start + 1);
            tokens.Add(new Token(TokenKind.Parameter, Keyword.None, start, i));
            continue;
          }
      }
      if (AsciiChar.IsAsciiDigit(c))
      {
        i = Number(sql, i, tokens);
        continue;
      }
      if ((c == 'x' || c == 'X') && i + 1 < n && sql[i + 1] == '\'')
      {
        var end = Quoted(sql, i + 1, '\'');
        var hexLength = end - i - 3;
        if (hexLength % 2 != 0 || !IsHex(sql.Slice(i + 2, hexLength)))
          throw Unrecognized(sql, i, end);
        tokens.Add(new Token(TokenKind.Blob, Keyword.None, i, end));
        i = end;
        continue;
      }
      if (IsIdentifierStart(c))
      {
        var start = i++;
        while (i < n && IsIdentifierPart(sql[i]))
          ++i;
        var keyword = KeywordTable.Find(sql.Slice(start, i - start));
        tokens.Add(new Token(TokenKind.Identifier, keyword, start, i));
        continue;
      }
      throw Unrecognized(sql, i, i + 1);
    }
    tokens.Add(new Token(TokenKind.End, Keyword.None, n, n));
    return tokens;
  }

  static SqlSyntaxException Unrecognized(ReadOnlySpan<char> sql, int start, int end)
  {
    end = Math.Min(end, sql.Length);
    return SqlErrors.Create(sql, $"unrecognized token: \"{sql.Slice(start, end - start).ToString()}\"", start);
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  static bool IsIdentifierStart(char c) => AsciiChar.IsAsciiLetter(c) || c == '_' || c >= 0x80;

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  internal static bool IsIdentifierPart(char c) =>
      AsciiChar.IsAsciiLetterOrDigit(c) || c == '_' || c == '$' || c >= 0x80;

  static bool IsHex(ReadOnlySpan<char> text)
  {
    foreach (var c in text)
    {
      if (!AsciiChar.IsAsciiHexDigit(c))
        return false;
    }
    return true;
  }

  /// <summary>Returns the offset after the closing quote; a doubled quote is an escape.</summary>
  static int Quoted(ReadOnlySpan<char> sql, int start, char quote)
  {
    var i = start + 1;
    while (true)
    {
      var close = sql.Slice(i).IndexOf(quote);
      if (close < 0)
        throw Unrecognized(sql, start, sql.Length);
      close += i;
      if (close + 1 < sql.Length && sql[close + 1] == quote)
      {
        i = close + 2;
        continue;
      }
      return close + 1;
    }
  }

  static int Number(ReadOnlySpan<char> sql, int i, List<Token> tokens)
  {
    var n = sql.Length;
    var start = i;
    var kind = TokenKind.Integer;
    if (sql[i] == '0' && i + 2 < n && (sql[i + 1] == 'x' || sql[i + 1] == 'X') && AsciiChar.IsAsciiHexDigit(sql[i + 2]))
    {
      i += 2;
      while (i < n && AsciiChar.IsAsciiHexDigit(sql[i]))
        ++i;
    }
    else
    {
      while (i < n && AsciiChar.IsAsciiDigit(sql[i]))
        ++i;
      if (i < n && sql[i] == '.')
      {
        kind = TokenKind.Real;
        ++i;
        while (i < n && AsciiChar.IsAsciiDigit(sql[i]))
          ++i;
      }
      if (i < n && (sql[i] == 'e' || sql[i] == 'E'))
      {
        var j = i + 1;
        if (j < n && (sql[j] == '+' || sql[j] == '-'))
          ++j;
        if (j < n && AsciiChar.IsAsciiDigit(sql[j]))
        {
          kind = TokenKind.Real;
          i = j;
          while (i < n && AsciiChar.IsAsciiDigit(sql[i]))
            ++i;
        }
      }
    }
    if (i < n && IsIdentifierPart(sql[i]))
    {
      var end = i;
      while (end < n && IsIdentifierPart(sql[end]))
        ++end;
      throw Unrecognized(sql, start, end);
    }
    tokens.Add(new Token(kind, Keyword.None, start, i));
    return i;
  }

  /// <summary>The contents of a string literal.</summary>
  public static string UnquoteString(string sql, in Token token)
  {
    var inner = sql.AsSpan(token.Start + 1, token.Length - 2);
    return inner.IndexOf('\'') >= 0 ? inner.ToString().Replace("''", "'") : inner.ToString();
  }

#if !NETSTANDARD2_0
  /// <summary>Encodes the literal directly into the stored UTF-8 bytes, collapsing doubled quotes.</summary>
  public static byte[] UnquoteStringUtf8(ReadOnlySpan<char> inner)
  {
    // The lexer has already checked that every interior quote is paired.
    var bytes = new byte[Encoding.UTF8.GetByteCount(inner) - inner.Count('\'') / 2];
    var written = 0;
    int quote;
    while ((quote = inner.IndexOf('\'')) >= 0)
    {
      written += Encoding.UTF8.GetBytes(inner[..(quote + 1)], bytes.AsSpan(written));
      inner = inner[(quote + 2)..];
    }
    Encoding.UTF8.GetBytes(inner, bytes.AsSpan(written));
    return bytes;
  }

#endif
  /// <summary>The name of a quoted identifier.</summary>
  public static string UnquoteIdentifier(string sql, in Token token)
  {
    var quote = sql[token.Start];
    var inner = sql.AsSpan(token.Start + 1, token.Length - 2);
    if (quote == '[')
      return inner.ToString();
    return inner.IndexOf(quote) >= 0
        ? inner.ToString().Replace(new string(quote, 2), quote.ToString())
        : inner.ToString();
  }

  public static byte[] DecodeBlob(string sql, in Token token) =>
#if NETSTANDARD2_0
      // The lexer already validated every hex digit. The analyzer needs only the syntax.
      Array.Empty<byte>();
#else
      Convert.FromHexString(sql.AsSpan(token.Start + 2, token.Length - 3));
#endif
}
