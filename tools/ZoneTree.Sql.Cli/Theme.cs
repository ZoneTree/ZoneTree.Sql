namespace ZoneTree.Sql.Cli;

/// <summary>
/// The styles the shell writes with: ANSI escape sequences, or empty strings when colors are
/// off, so callers format the same way either way.
/// </summary>
sealed class Theme
{
  public bool Colors { get; }

  public string Reset { get; }

  public string Bold { get; }

  public string Dim { get; }

  public string Italic { get; }

  public string Underline { get; }

  // SQL text.
  public string Keyword { get; }

  public string Type { get; }

  public string Function { get; }

  public string String { get; }

  public string Number { get; }

  public string Constant { get; }

  public string Comment { get; }

  public string Parameter { get; }

  // Result values.
  public string Header { get; }

  public string ColumnType { get; }

  public string Border { get; }

  public string Null { get; }

  public string NumberValue { get; }

  public string BooleanValue { get; }

  public string TemporalValue { get; }

  public string UuidValue { get; }

  public string BlobValue { get; }

  // Messages and the prompt.
  public string Success { get; }

  public string Error { get; }

  public string Warning { get; }

  public string Muted { get; }

  public string Accent { get; }

  public string Prompt { get; }

  public string PromptArrow { get; }

  public string Transaction { get; }

  public string Hint { get; }

  public string Match { get; }

  public static readonly Theme Plain = new(false);

  public static readonly Theme Colored = new(true);

  Theme(bool colors)
  {
    Colors = colors;
    string S(string code) => colors ? "\u001b[" + code + "m" : "";
    Reset = S("0");
    Bold = S("1");
    Dim = S("2");
    Italic = S("3");
    Underline = S("4");
    Keyword = S("1;94");
    Type = S("35");
    Function = S("36");
    String = S("32");
    Number = S("33");
    Constant = S("33");
    Comment = S("90;3");
    Parameter = S("95");
    Header = S("1");
    ColumnType = S("90");
    Border = S("90");
    Null = S("90;3");
    NumberValue = S("36");
    BooleanValue = S("33");
    TemporalValue = S("32");
    UuidValue = S("35");
    BlobValue = S("90");
    Success = S("32");
    Error = S("1;31");
    Warning = S("33");
    Muted = S("90");
    Accent = S("36");
    Prompt = S("1;36");
    PromptArrow = S("1;32");
    Transaction = S("1;33");
    Hint = S("90");
    Match = S("4;1");
  }

  /// <summary>The text in a style, followed by a reset.</summary>
  public string Paint(string style, string text) => style.Length == 0 || text.Length == 0 ? text : style + text + Reset;
}

/// <summary>
/// The symbols the shell draws with: Unicode where the terminal takes UTF-8, ASCII otherwise.
/// </summary>
sealed class Glyphs
{
  public string Check { get; private init; }

  public string Cross { get; private init; }

  public string Warn { get; private init; }

  public string Info { get; private init; }

  public string Arrow { get; private init; }

  public string Continuation { get; private init; }

  public string Dot { get; private init; }

  public string Ellipsis { get; private init; }

  public string VerticalEllipsis { get; private init; }

  public string Rule { get; private init; }

  public string[] Spinner { get; private init; }

  public string ProgressFull { get; private init; }

  public string ProgressEmpty { get; private init; }

  public BoxChars Box { get; private init; }

  public BoxChars AsciiBox { get; private init; }

  public string TreeBranch { get; private init; }

  public string TreeLast { get; private init; }

  public string TreePipe { get; private init; }

  public static readonly Glyphs Unicode = new()
  {
    Check = "✔",
    Cross = "✘",
    Warn = "⚠",
    Info = "●",
    Arrow = "❯",
    Continuation = "│",
    Dot = "·",
    Ellipsis = "…",
    VerticalEllipsis = "⋮",
    Rule = "─",
    Spinner = ["⠋", "⠙", "⠹", "⠸", "⠼", "⠴", "⠦", "⠧", "⠇", "⠏"],
    ProgressFull = "━",
    ProgressEmpty = "─",
    Box = BoxChars.Rounded,
    AsciiBox = BoxChars.Ascii,
    TreeBranch = "├── ",
    TreeLast = "└── ",
    TreePipe = "│   ",
  };

  public static readonly Glyphs Ascii = new()
  {
    Check = "ok",
    Cross = "error:",
    Warn = "warning:",
    Info = "*",
    Arrow = ">",
    Continuation = "|",
    Dot = "-",
    Ellipsis = "~",
    VerticalEllipsis = ":",
    Rule = "-",
    Spinner = ["|", "/", "-", "\\"],
    ProgressFull = "#",
    ProgressEmpty = ".",
    Box = BoxChars.Ascii,
    AsciiBox = BoxChars.Ascii,
    TreeBranch = "|-- ",
    TreeLast = "`-- ",
    TreePipe = "|   ",
  };
}

/// <summary>The characters of a table frame.</summary>
sealed record BoxChars(
    string TopLeft, string TopMid, string TopRight,
    string MidLeft, string MidMid, string MidRight,
    string BottomLeft, string BottomMid, string BottomRight,
    string Horizontal, string Vertical)
{
  public static readonly BoxChars Rounded = new("╭", "┬", "╮", "├", "┼", "┤", "╰", "┴", "╯", "─", "│");

  public static readonly BoxChars Ascii = new("+", "+", "+", "+", "+", "+", "+", "+", "+", "-", "|");
}
