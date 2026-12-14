using System.Buffers;
using System.Text;
using ZoneTree.Sql.Parsing;

namespace ZoneTree.Sql.Cli;

enum SqlTokenKind : byte
{
  Space,
  LineComment,
  BlockComment,
  String,
  Blob,
  QuotedName,
  Number,
  Word,
  Parameter,
  Semicolon,
  LeftParen,
  RightParen,
  Comma,
  Dot,
  Operator,
}

readonly record struct SqlToken(SqlTokenKind Kind, int Start, int End, bool Unterminated = false)
{
  public int Length => End - Start;

  public bool IsTrivia => Kind is SqlTokenKind.Space or SqlTokenKind.LineComment or SqlTokenKind.BlockComment;
}

/// <summary>
/// The statements of a script: each one's range without its semicolon, and whether the
/// text ends inside a statement, string or comment.
/// </summary>
sealed class SqlScript
{
  public List<(int Start, int End, int FirstWordLength)> Statements { get; } = [];

  /// <summary>Text after the last terminated statement that is not only whitespace and comments.</summary>
  public bool HasIncompleteTail { get; private set; }

  /// <summary>A string, quoted name or block comment that the text does not close.</summary>
  public bool HasUnterminatedToken => open != '\0';

  /// <summary>Whether Enter should run the text: every statement ends with a semicolon.</summary>
  public bool IsComplete => !HasIncompleteTail && !HasUnterminatedToken;

  char open;
  int start;
  int firstWordLength;
  int words;
  bool create;
  bool trigger;
  bool body;
  int depth;

  /// <summary>
  /// Scans a whole script or one more line at its offset in the accumulated text.
  /// Inside a trigger body, only the semicolon following the outer END ends the statement.
  /// </summary>
  public void Append(string text, int offset, List<SqlToken> tokens = null)
  {
    var i = 0;
    if (HasUnterminatedToken)
    {
      // The first line already counted this token. Resume after its closing delimiter.
      i = SqlScanner.ScanDelimited(text, 0, open, out var unterminated);
      if (unterminated)
        return;
      open = '\0';
    }
    foreach (var t in SqlScanner.Tokenize(text, tokens, i))
    {
      if (t.Unterminated)
        open = t.Kind == SqlTokenKind.Blob ? '\'' : text[t.Start];
      if (t.IsTrivia)
        continue;
      if (t.Kind == SqlTokenKind.Semicolon)
      {
        if (!HasIncompleteTail || (trigger && !(body && depth == 0)))
          continue;
        Statements.Add((start, offset + t.Start, firstWordLength));
        HasIncompleteTail = false;
        words = 0;
        create = trigger = body = false;
        depth = 0;
        continue;
      }
      if (!HasIncompleteTail)
      {
        HasIncompleteTail = true;
        start = offset + t.Start;
        firstWordLength = t.Kind == SqlTokenKind.Word ? t.Length : 0;
      }
      if (t.Kind != SqlTokenKind.Word)
        continue;
      var word = text.AsSpan(t.Start, t.Length);
      if (words == 0)
        create = word.Equals("CREATE", StringComparison.OrdinalIgnoreCase);
      else if (create && words <= 2 && word.Equals("TRIGGER", StringComparison.OrdinalIgnoreCase))
        trigger = true;
      ++words;
      if (!trigger)
        continue;
      if (word.Equals("BEGIN", StringComparison.OrdinalIgnoreCase))
      {
        body = true;
        ++depth;
      }
      else if (body && word.Equals("CASE", StringComparison.OrdinalIgnoreCase))
        ++depth;
      else if (body && word.Equals("END", StringComparison.OrdinalIgnoreCase))
        --depth;
    }
  }

  /// <summary>At end of input the last statement can omit its semicolon.</summary>
  public void Finish(int length)
  {
    if (HasIncompleteTail)
      Statements.Add((start, length, firstWordLength));
  }
}

/// <summary>
/// A tokenizer for SQLite's SQL that is enough to split scripts into statements, tell
/// whether input is complete, highlight it and complete names. The engine's parser has
/// the final word on what a statement means.
/// </summary>
static class SqlScanner
{
  public static readonly HashSet<string> Keywords = new(StringComparer.OrdinalIgnoreCase)
  {
    "ABORT", "ACTION", "ADD", "AFTER", "ALL", "ALTER", "ALWAYS", "ANALYZE", "AND", "AS", "ASC", "ATTACH",
    "AUTOINCREMENT", "BEFORE", "BEGIN", "BETWEEN", "BY", "CASCADE", "CASE", "CAST", "CHECK", "COLLATE",
    "COLUMN", "COMMIT", "CONFLICT", "CONSTRAINT", "CREATE", "CROSS", "CURRENT", "CURRENT_DATE",
    "CURRENT_TIME", "CURRENT_TIMESTAMP", "DATABASE", "DEFAULT", "DEFERRABLE", "DEFERRED", "DELETE", "DESC",
    "DETACH", "DISTINCT", "DO", "DROP", "EACH", "ELSE", "END", "ESCAPE", "EXCEPT", "EXCLUDE", "EXCLUSIVE",
    "EXISTS", "EXPLAIN", "FAIL", "FILTER", "FIRST", "FOLLOWING", "FOR", "FOREIGN", "FROM", "FULL",
    "GENERATED", "GLOB", "GROUP", "GROUPS", "HAVING", "IF", "IGNORE", "IMMEDIATE", "IN", "INDEX", "INDEXED",
    "INITIALLY", "INNER", "INSERT", "INSTEAD", "INTERSECT", "INTO", "IS", "ISNULL", "JOIN", "KEY", "LAST",
    "LEFT", "LIKE", "LIMIT", "MATCH", "MATERIALIZED", "NATURAL", "NO", "NOT", "NOTHING", "NOTNULL", "NULLS",
    "OF", "OFFSET", "ON", "OR", "ORDER", "OTHERS", "OUTER", "OVER", "PARTITION", "PLAN", "PRAGMA",
    "PRECEDING", "PRIMARY", "QUERY", "RAISE", "RANGE", "RECURSIVE", "REFERENCES", "REGEXP", "REINDEX",
    "RELEASE", "RENAME", "REPLACE", "RESTRICT", "RETURNING", "RIGHT", "ROLLBACK", "ROW", "ROWS", "SAVEPOINT",
    "SELECT", "SET", "STORED", "STRICT", "TABLE", "TEMP", "TEMPORARY", "THEN", "TIES", "TO", "TRANSACTION",
    "TRIGGER", "UNBOUNDED", "UNION", "UNIQUE", "UPDATE", "USING", "VACUUM", "VALUES", "VIEW", "VIRTUAL",
    "WHEN", "WHERE", "WINDOW", "WITH", "WITHOUT",
  };

  public static readonly HashSet<string> Constants = new(StringComparer.OrdinalIgnoreCase) { "NULL", "TRUE", "FALSE" };

  /// <summary>The type names ZoneTree.Sql's columns take.</summary>
  public static readonly HashSet<string> Types = new(StringComparer.OrdinalIgnoreCase)
  {
    "INTEGER", "INT", "BIGINT", "SMALLINT", "TINYINT", "MEDIUMINT", "REAL", "DOUBLE", "FLOAT", "TEXT",
    "VARCHAR", "CHAR", "CHARACTER", "NCHAR", "NVARCHAR", "CLOB", "STRING", "JSON", "BLOB", "BINARY",
    "VARBINARY", "BOOLEAN", "BOOL", "NUMERIC", "DECIMAL", "DATE", "TIME", "DATETIME", "TIMESTAMP", "UUID",
    "GUID", "UNIQUEIDENTIFIER", "NTEXT", "VARCHAR2", "NVARCHAR2", "NCLOB", "TINYTEXT", "MEDIUMTEXT", "LONGTEXT",
    "TINYBLOB", "MEDIUMBLOB", "LONGBLOB", "BYTEA", "RAW", "IMAGE", "FLOAT4", "FLOAT8", "NUMBER", "DATETIME2",
    "SMALLDATETIME", "DATETIME64",
  };

  /// <summary>The built-in functions: scalar, aggregate, window and table-valued.</summary>
  public static readonly HashSet<string> Functions = new(StringComparer.OrdinalIgnoreCase)
  {
    "abs", "acos", "any_value", "asin", "atan", "atan2", "avg", "ceil", "ceiling", "changes", "char",
    "char_length", "character_length", "coalesce", "concat", "concat_ws", "cos", "count", "cume_dist",
    "date", "datetime", "degrees",
    "dense_rank", "exp", "first_value", "floor", "format", "generate_series", "glob", "group_concat", "hex",
    "if", "ifnull", "iif", "instr", "json", "json_array", "json_array_length", "json_each", "json_error_position",
    "json_extract", "json_group_array", "json_group_object", "json_object", "json_patch", "json_quote",
    "json_remove", "json_tree", "json_type", "json_valid", "julianday", "lag", "last_insert_rowid",
    "last_value", "lcase", "lead", "left", "length", "like", "likelihood", "likely", "ln", "log", "log10", "log2", "lower",
    "ltrim", "max", "min", "mod", "nth_value", "ntile", "nullif", "nvl", "octet_length", "percent_rank", "pi",
    "pow", "power", "printf", "quote", "radians", "random", "randomblob", "rank", "repeat", "replace",
    "replicate", "reverse", "right", "round",
    "row_number", "rtrim", "sign", "sin", "sqlite_version", "sqrt", "strftime", "string_agg", "substr",
    "substring", "sum", "tan", "time", "timediff", "total", "total_changes", "trim", "trunc", "typeof",
    "ucase", "unhex", "unicode", "unistr", "unistr_quote", "unixepoch", "unlikely", "upper", "zeroblob", "zonetree_sql_version",
  };

  static bool IsWordStart(char c) => char.IsLetter(c) || c == '_' || (c > 127 && !char.IsWhiteSpace(c) && !char.IsPunctuation(c));

  public static bool IsWordPart(char c) => IsWordStart(c) || char.IsAsciiDigit(c) || c == '$';

  public static List<SqlToken> Tokenize(string text, List<SqlToken> tokens = null, int offset = 0)
  {
    tokens ??= [];
    tokens.Clear();
    var n = text.Length;
    var i = offset;
    while (i < n)
    {
      var c = text[i];
      var start = i;
      var next = i + 1 < n ? text[i + 1] : '\0';
      if (char.IsWhiteSpace(c))
      {
        while (i < n && char.IsWhiteSpace(text[i]))
          ++i;
        tokens.Add(new(SqlTokenKind.Space, start, i));
      }
      else if (c == '-' && next == '-')
      {
        i = text.IndexOf('\n', i);
        if (i < 0)
          i = n;
        tokens.Add(new(SqlTokenKind.LineComment, start, i));
      }
      else if (c == '/' && next == '*')
      {
        i = ScanDelimited(text, i + 2, c, out var open);
        tokens.Add(new(SqlTokenKind.BlockComment, start, i, open));
      }
      else if (c == '\'')
      {
        i = ScanDelimited(text, i + 1, c, out var open);
        tokens.Add(new(SqlTokenKind.String, start, i, open));
      }
      else if (c is 'x' or 'X' && next == '\'')
      {
        i = ScanDelimited(text, i + 2, '\'', out var open);
        tokens.Add(new(SqlTokenKind.Blob, start, i, open));
      }
      else if (c is '"' or '`' or '[')
      {
        i = ScanDelimited(text, i + 1, c, out var open);
        tokens.Add(new(SqlTokenKind.QuotedName, start, i, open));
      }
      else if (char.IsAsciiDigit(c) || (c == '.' && char.IsAsciiDigit(next)))
      {
        i = ScanNumber(text, i);
        tokens.Add(new(SqlTokenKind.Number, start, i));
      }
      else if (IsWordStart(c))
      {
        while (i < n && IsWordPart(text[i]))
          ++i;
        tokens.Add(new(SqlTokenKind.Word, start, i));
      }
      else if (c == '?')
      {
        ++i;
        while (i < n && char.IsAsciiDigit(text[i]))
          ++i;
        tokens.Add(new(SqlTokenKind.Parameter, start, i));
      }
      else if (c is ':' or '@' or '$' && IsWordPart(next))
      {
        ++i;
        while (i < n && IsWordPart(text[i]))
          ++i;
        tokens.Add(new(SqlTokenKind.Parameter, start, i));
      }
      else
      {
        ++i;
        var kind = c switch
        {
          ';' => SqlTokenKind.Semicolon,
          '(' => SqlTokenKind.LeftParen,
          ')' => SqlTokenKind.RightParen,
          ',' => SqlTokenKind.Comma,
          '.' => SqlTokenKind.Dot,
          _ => SqlTokenKind.Operator,
        };
        if (kind == SqlTokenKind.Operator && i < n)
        {
          var pair = string.Concat(c, text[i]);
          if (pair is "||" or "<=" or ">=" or "<>" or "!=" or "==" or "<<" or ">>" or "->")
          {
            ++i;
            if (pair == "->" && i < n && text[i] == '>')
              ++i;
          }
        }
        tokens.Add(new(kind, start, i));
      }
    }
    return tokens;
  }

  static readonly SearchValues<char> Boundaries = SearchValues.Create(";'\"`[-/rR");

  /// <summary>Find the statement boundary and any RETURNING clause in one pass.
  /// Leave uncertain boundaries to the full script scanner.</summary>
  public static bool IsInsertLine(ReadOnlySpan<char> line, out bool returning)
  {
    returning = false;
    if (line.IsEmpty || line[^1] != ';' || !line.StartsWith("INSERT ", StringComparison.OrdinalIgnoreCase))
      return false;
    var i = "INSERT ".Length;
    while (i < line.Length)
    {
      i += line[i..].IndexOfAny(Boundaries);
      if (i == line.Length - 1)
        return true;
      if (line[i] is 'r' or 'R')
      {
        const string keyword = "RETURNING";
        if (line[i..].StartsWith(keyword, StringComparison.OrdinalIgnoreCase) &&
            !Lexer.IsIdentifierPart(line[i + keyword.Length]) && StartsWord(line, i))
          returning = true;
        ++i;
        continue;
      }
      if (line[i] is '-' or '/')
      {
        if (line[i + 1] == (line[i] == '-' ? '-' : '*'))
          return false;
        ++i;
        continue;
      }
      if (line[i] is not ('\'' or '"' or '`' or '['))
        return false;
      i = ScanDelimited(line, i + 1, line[i], out _);
    }
    return false;
  }

  static bool StartsWord(ReadOnlySpan<char> line, int i)
  {
    // A numbered parameter ends at its last digit, even without whitespace.
    if (char.IsAsciiDigit(line[i - 1]))
    {
      while (i > 0 && char.IsAsciiDigit(line[i - 1]))
        --i;
      return i > 0 && line[i - 1] == '?';
    }
    return line[i - 1] is not (':' or '@') && !Lexer.IsIdentifierPart(line[i - 1]);
  }

  /// <summary>Scans from the first character inside a quote, bracketed name or block comment.</summary>
  internal static int ScanDelimited(ReadOnlySpan<char> text, int i, char quote, out bool unterminated)
  {
    if (quote is '/' or '[')
    {
      var close = quote == '/' ? text[i..].IndexOf("*/", StringComparison.Ordinal) : text[i..].IndexOf(']');
      unterminated = close < 0;
      return unterminated ? text.Length : i + close + (quote == '/' ? 2 : 1);
    }
    while (i < text.Length)
    {
      if (text[i] == quote)
      {
        if (i + 1 < text.Length && text[i + 1] == quote)
        {
          i += 2;
          continue;
        }
        unterminated = false;
        return i + 1;
      }
      ++i;
    }
    unterminated = true;
    return text.Length;
  }

  static int ScanNumber(string text, int i)
  {
    var n = text.Length;
    if (text[i] == '0' && i + 1 < n && text[i + 1] is 'x' or 'X')
    {
      i += 2;
      while (i < n && char.IsAsciiHexDigit(text[i]))
        ++i;
      return i;
    }
    while (i < n && (char.IsAsciiDigit(text[i]) || text[i] == '_'))
      ++i;
    if (i < n && text[i] == '.')
    {
      ++i;
      while (i < n && char.IsAsciiDigit(text[i]))
        ++i;
    }
    if (i < n && text[i] is 'e' or 'E')
    {
      var j = i + 1;
      if (j < n && text[j] is '+' or '-')
        ++j;
      if (j < n && char.IsAsciiDigit(text[j]))
      {
        i = j;
        while (i < n && char.IsAsciiDigit(text[i]))
          ++i;
      }
    }
    return i;
  }

  /// <summary>Splits the text with the same rules as the line-oriented script reader.</summary>
  public static SqlScript Analyze(string text)
  {
    var script = new SqlScript();
    script.Append(text, 0);
    script.Finish(text.Length);
    return script;
  }

  /// <summary>The first words of a statement, upper-cased: what kind of statement it is.</summary>
  public static List<string> LeadingWords(string text, int count)
  {
    var words = new List<string>(count);
    foreach (var t in Tokenize(text))
    {
      if (t.IsTrivia)
        continue;
      if (t.Kind != SqlTokenKind.Word)
        break;
      words.Add(text.Substring(t.Start, t.Length).ToUpperInvariant());
      if (words.Count == count)
        break;
    }
    return words;
  }

  /// <summary>The style of every character of SQL text, or null where it has none.</summary>
  public static string[] Styles(string text, Theme theme)
  {
    var styles = new string[text.Length];
    if (!theme.Colors)
      return styles;
    var tokens = Tokenize(text);
    for (var k = 0; k < tokens.Count; ++k)
    {
      var t = tokens[k];
      var style = t.Kind switch
      {
        SqlTokenKind.LineComment or SqlTokenKind.BlockComment => theme.Comment,
        SqlTokenKind.String or SqlTokenKind.Blob => theme.String,
        SqlTokenKind.Number => theme.Number,
        SqlTokenKind.Parameter => theme.Parameter,
        SqlTokenKind.Word => WordStyle(text, tokens, k, theme),
        _ => null,
      };
      if (style != null)
        Array.Fill(styles, style, t.Start, t.Length);
    }
    return styles;
  }

  static string WordStyle(string text, List<SqlToken> tokens, int index, Theme theme)
  {
    var t = tokens[index];
    var word = text.Substring(t.Start, t.Length);
    var previous = PreviousSignificant(tokens, index);
    if (previous is { Kind: SqlTokenKind.Dot })
      return null;
    var next = NextSignificant(tokens, index);
    var call = next is { Kind: SqlTokenKind.LeftParen };
    if (Constants.Contains(word))
      return theme.Constant;
    if (call && Functions.Contains(word) && !word.Equals("IN", StringComparison.OrdinalIgnoreCase))
      return theme.Function;
    if (Keywords.Contains(word))
      return theme.Keyword;
    if (Types.Contains(word))
      return theme.Type;
    return call ? theme.Function : null;
  }

  static SqlToken? PreviousSignificant(List<SqlToken> tokens, int index)
  {
    for (var k = index - 1; k >= 0; --k)
    {
      if (!tokens[k].IsTrivia)
        return tokens[k];
    }
    return null;
  }

  static SqlToken? NextSignificant(List<SqlToken> tokens, int index)
  {
    for (var k = index + 1; k < tokens.Count; ++k)
    {
      if (!tokens[k].IsTrivia)
        return tokens[k];
    }
    return null;
  }

  /// <summary>SQL text with its highlighting as escape sequences.</summary>
  public static string Highlight(string text, Theme theme)
  {
    if (!theme.Colors)
      return text;
    var styles = Styles(text, theme);
    var sb = new StringBuilder(text.Length * 2);
    string current = null;
    for (var i = 0; i < text.Length; ++i)
    {
      var style = styles[i];
      if (!ReferenceEquals(style, current))
      {
        if (current != null)
          sb.Append(theme.Reset);
        if (style != null)
          sb.Append(style);
        current = style;
      }
      sb.Append(text[i]);
    }
    if (current != null)
      sb.Append(theme.Reset);
    return sb.ToString();
  }

  /// <summary>A name as SQL writes it: bare when it can be, double-quoted otherwise.</summary>
  public static string QuoteName(string name)
  {
    var bare = name.Length > 0 && (char.IsAsciiLetter(name[0]) || name[0] == '_') &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') &&
        !Keywords.Contains(name) && !Constants.Contains(name);
    return bare ? name : "\"" + name.Replace("\"", "\"\"") + "\"";
  }

  /// <summary>Whether text is a SQL keyword, for matching the user's letter case in completions.</summary>
  public static bool IsKeyword(string word) => Keywords.Contains(word) || Constants.Contains(word);

  /// <summary>A name without its quotes: "a""b" is a"b.</summary>
  public static string Unquote(string name)
  {
    if (name.Length >= 2 && name[0] is '"' or '`' && name[^1] == name[0])
      return name[1..^1].Replace(new string(name[0], 2), name[0].ToString());
    if (name.Length >= 2 && name[0] == '[' && name[^1] == ']')
      return name[1..^1];
    return name;
  }

  /// <summary>Catalogs written before PRAGMA number_type kept the spelling
  /// NUMBER for columns stored as DECIMAL. Make those dumps self-contained too.</summary>
  public static string DumpTableSql(string createTable)
  {
    if (!createTable.Contains("NUMBER", StringComparison.OrdinalIgnoreCase))
      return createTable;
    var table = (CreateTableStatement)SqlParser.ParseOne(createTable);
    return Execution.ColumnRenamer.Apply(createTable, table.Columns.Where(c => c.Type is { IsBareNumber: true })
        .Select(c => (c.Type.Start, c.Type.End, "DECIMAL")));
  }

  /// <summary>
  /// The generated columns of a CREATE TABLE statement, which an INSERT may not name: those
  /// whose definition has GENERATED, or AS followed by a parenthesis, outside parentheses.
  /// </summary>
  public static HashSet<string> GeneratedColumns(string createTable)
  {
    var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var tokens = Tokenize(createTable).Where(t => !t.IsTrivia).ToList();
    string Text(SqlToken t) => createTable.Substring(t.Start, t.Length);
    void Check(int from, int to)
    {
      if (from >= to || tokens[from].Kind is not (SqlTokenKind.Word or SqlTokenKind.QuotedName))
        return;
      var name = Unquote(Text(tokens[from]));
      if (tokens[from].Kind == SqlTokenKind.Word && name.ToUpperInvariant() is "CONSTRAINT" or "PRIMARY" or "UNIQUE" or "CHECK" or "FOREIGN")
        return;
      var depth = 0;
      for (var k = from + 1; k < to; ++k)
      {
        var t = tokens[k];
        if (t.Kind == SqlTokenKind.LeftParen)
          ++depth;
        else if (t.Kind == SqlTokenKind.RightParen)
          --depth;
        else if (depth == 0 && t.Kind == SqlTokenKind.Word)
        {
          var word = Text(t);
          if (word.Equals("GENERATED", StringComparison.OrdinalIgnoreCase) ||
              (word.Equals("AS", StringComparison.OrdinalIgnoreCase) && k + 1 < to && tokens[k + 1].Kind == SqlTokenKind.LeftParen))
          {
            result.Add(name);
            return;
          }
        }
      }
    }
    var open = tokens.FindIndex(t => t.Kind == SqlTokenKind.LeftParen);
    if (open < 0)
      return result;
    var level = 0;
    var start = open + 1;
    for (var k = open + 1; k < tokens.Count; ++k)
    {
      var t = tokens[k];
      if (t.Kind == SqlTokenKind.LeftParen)
      {
        ++level;
      }
      else if (t.Kind == SqlTokenKind.RightParen)
      {
        if (level == 0)
        {
          Check(start, k);
          break;
        }
        --level;
      }
      else if (t.Kind == SqlTokenKind.Comma && level == 0)
      {
        Check(start, k);
        start = k + 1;
      }
    }
    return result;
  }
}
