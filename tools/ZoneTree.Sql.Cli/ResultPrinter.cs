using System.Text;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Cli;

enum OutputMode
{
  Table,
  Ascii,
  Markdown,
  Csv,
  Tsv,
  Json,
  JsonLines,
  Line,
  List,
  Insert,
}

/// <summary>How results print.</summary>
sealed class PrintSettings
{
  public OutputMode Mode { get; set; } = OutputMode.Table;

  /// <summary>Rows a table shows, the first and last halves of them; 0 shows every row.</summary>
  public int MaxRows { get; set; } = 40;

  /// <summary>Whether a table shows each column's type under its name.</summary>
  public bool ShowTypes { get; set; } = true;

  /// <summary>Whether CSV, TSV and list output start with the column names.</summary>
  public bool Headers { get; set; } = true;

  public string NullText { get; set; } = "NULL";

  /// <summary>The table that insert output names.</summary>
  public string InsertTable { get; set; } = "data";

  public Theme Theme { get; set; } = Theme.Plain;

  public Glyphs Glyphs { get; set; } = Glyphs.Unicode;

  /// <summary>The width a table must fit, or 0 for no limit.</summary>
  public int Width { get; set; }

  public PrintSettings With(Theme theme, int width)
  {
    var copy = (PrintSettings)MemberwiseClone();
    copy.Theme = theme;
    copy.Width = width;
    return copy;
  }
}

/// <summary>What a printed result held and showed.</summary>
sealed class PrintSummary
{
  public long Rows { get; set; }

  public long ShownRows { get; set; }

  public int Columns { get; set; }

  public int ShownColumns { get; set; }
}

sealed record ResultColumn(string Name, string Type, SqlType SqlType)
{
  public bool AlignRight => ValueFormat.IsNumeric(SqlType);
}

/// <summary>
/// Prints the rows of a statement in an output mode. Table modes read every row, keeping
/// the first and last ones to show; the other modes stream.
/// </summary>
static class ResultPrinter
{
  /// <summary>Characters of a value a table measures; longer values are cut first.</summary>
  const int CellCharacterLimit = 2000;

  public static ResultColumn[] Columns(ZoneTreeSqlStatement statement)
  {
    var columns = new ResultColumn[statement.ColumnCount];
    for (var c = 0; c < columns.Length; ++c)
      columns[c] = new ResultColumn(statement.GetName(c), statement.GetDeclaredType(c).ToLowerInvariant(), statement.GetColumnType(c));
    return columns;
  }

  /// <summary>
  /// Prints a statement's rows; <paramref name="hasRow"/> tells whether it is on its first
  /// row. <paramref name="beforeOutput"/> runs before anything is written.
  /// </summary>
  public static PrintSummary Print(ZoneTreeSqlStatement statement, bool hasRow, TextWriter output, PrintSettings settings, Action beforeOutput)
  {
    var columns = Columns(statement);
    switch (settings.Mode)
    {
      case OutputMode.Table:
      case OutputMode.Ascii:
      case OutputMode.Markdown:
        {
          var limit = settings.Mode == OutputMode.Markdown ? 0 : settings.MaxRows;
          var (head, tail, count) = Collect(statement, hasRow, columns.Length, settings, limit);
          beforeOutput();
          return settings.Mode == OutputMode.Markdown
              ? PrintMarkdown(columns, head, output, settings)
              : PrintTable(columns, head, tail, count, output, settings);
        }
      default:
        beforeOutput();
        return PrintStream(statement, hasRow, columns, output, settings);
    }
  }

  static (List<Cell[]> Head, List<Cell[]> Tail, long Count) Collect(ZoneTreeSqlStatement statement, bool hasRow, int columns, PrintSettings settings, int limit)
  {
    var head = new List<Cell[]>();
    var tail = new Queue<Cell[]>();
    var headLimit = limit > 0 ? (limit + 1) / 2 : int.MaxValue;
    var tailLimit = limit > 0 ? limit / 2 : 0;
    long count = 0;
    var unicode = settings.Glyphs == Glyphs.Unicode;
    for (var more = hasRow; more; more = statement.Step())
    {
      ++count;
      var row = new Cell[columns];
      for (var c = 0; c < columns; ++c)
      {
        var cell = ValueFormat.Display(statement.GetValue(c), settings.NullText);
        var text = cell.Text.Length > CellCharacterLimit ? cell.Text[..CellCharacterLimit] : cell.Text;
        row[c] = cell with { Text = Terminal.SingleLine(text, unicode) };
      }
      if (head.Count < headLimit)
      {
        head.Add(row);
        continue;
      }
      tail.Enqueue(row);
      if (tail.Count > tailLimit)
        tail.Dequeue();
    }
    return (head, [.. tail], count);
  }

  // ───────────────────────────── Tables ─────────────────────────────

  static PrintSummary PrintTable(ResultColumn[] columns, List<Cell[]> head, List<Cell[]> tail, long count, TextWriter output, PrintSettings settings)
  {
    var theme = settings.Theme;
    var glyphs = settings.Glyphs;
    var box = settings.Mode == OutputMode.Ascii ? glyphs.AsciiBox : glyphs.Box;
    var ellipsis = settings.Mode == OutputMode.Ascii ? "~" : glyphs.Ellipsis;
    var n = columns.Length;
    var natural = new int[n];
    for (var c = 0; c < n; ++c)
      natural[c] = Math.Max(1, Math.Max(Terminal.DisplayWidth(columns[c].Name), settings.ShowTypes ? Terminal.DisplayWidth(columns[c].Type) : 0));
    foreach (var row in head.Concat(tail))
    {
      for (var c = 0; c < n; ++c)
        natural[c] = Math.Max(natural[c], Terminal.DisplayWidth(row[c].Text));
    }
    var (visible, widths) = Fit(columns, natural, settings.Width, settings.ShowTypes);

    // The columns in order, with -1 where hidden columns are: hiding takes them from the
    // middle, so they are one run.
    var segments = new List<int>(visible);
    if (visible.Count < n)
    {
      var gap = visible.Count;
      for (var k = 1; k < visible.Count; ++k)
      {
        if (visible[k] != visible[k - 1] + 1)
        {
          gap = k;
          break;
        }
      }
      segments.Insert(gap, -1);
    }

    var sb = new StringBuilder();
    void Rule(string left, string mid, string right)
    {
      sb.Append(theme.Border).Append(left);
      for (var k = 0; k < segments.Count; ++k)
      {
        if (k > 0)
          sb.Append(mid);
        sb.Append(Repeat(box.Horizontal, (segments[k] < 0 ? 1 : widths[segments[k]]) + 2));
      }
      sb.Append(right).Append(theme.Reset).Append('\n');
    }
    void Line(Func<int, (string Text, string Style, bool Right)> cell, string gapText)
    {
      var bar = theme.Paint(theme.Border, box.Vertical);
      sb.Append(bar);
      foreach (var c in segments)
      {
        if (c < 0)
        {
          sb.Append(' ').Append(theme.Paint(theme.Muted, gapText)).Append(' ').Append(bar);
          continue;
        }
        var (text, style, right) = cell(c);
        var fitted = Terminal.Pad(Terminal.Truncate(text, widths[c], ellipsis), widths[c], right);
        sb.Append(' ').Append(theme.Paint(style, fitted)).Append(' ').Append(bar);
      }
      sb.Append('\n');
    }

    Rule(box.TopLeft, box.TopMid, box.TopRight);
    Line(c => (columns[c].Name, theme.Header, columns[c].AlignRight), ellipsis);
    if (settings.ShowTypes)
      Line(c => (columns[c].Type, theme.ColumnType, columns[c].AlignRight), " ");
    Rule(box.MidLeft, box.MidMid, box.MidRight);
    foreach (var row in head)
      Line(c => (row[c].Text, row[c].Style(theme), columns[c].AlignRight), ellipsis);
    var shown = head.Count + tail.Count;
    if (count > shown)
      Line(c => (glyphs.VerticalEllipsis, theme.Muted, columns[c].AlignRight), glyphs.VerticalEllipsis);
    foreach (var row in tail)
      Line(c => (row[c].Text, row[c].Style(theme), columns[c].AlignRight), ellipsis);
    Rule(box.BottomLeft, box.BottomMid, box.BottomRight);
    output.Write(sb.ToString());
    return new PrintSummary { Rows = count, ShownRows = shown, Columns = n, ShownColumns = visible.Count };
  }

  /// <summary>Prints rows the shell made itself, such as a table's columns, as a table.</summary>
  public static void PrintCells(ResultColumn[] columns, List<Cell[]> rows, TextWriter output, PrintSettings settings) =>
      PrintTable(columns, rows, [], rows.Count, output, settings);

  static string Repeat(string text, int count) => count <= 0 ? "" : new StringBuilder(text.Length * count).Insert(0, text, count).ToString();

  /// <summary>
  /// Chooses the columns a table shows and their widths. When the natural widths do not fit,
  /// the widest columns narrow; when even narrow columns do not fit, middle columns hide.
  /// </summary>
  internal static (List<int> Visible, int[] Widths) Fit(ResultColumn[] columns, int[] natural, int limit, bool showTypes = false)
  {
    var n = columns.Length;
    var visible = Enumerable.Range(0, n).ToList();
    var widths = (int[])natural.Clone();
    if (limit <= 0)
      return (visible, widths);
    // A column keeps room for its name and type, up to 16 columns, before values narrow it further.
    int Label(int c) => Math.Max(Terminal.DisplayWidth(columns[c].Name), showTypes ? Terminal.DisplayWidth(columns[c].Type) : 0);
    int MinWidth(int c) => Math.Min(natural[c], Math.Max(6, Math.Min(Label(c), 16)));
    int Frame() => 3 * visible.Count + 1 + (visible.Count < n ? 4 : 0);
    while (visible.Count > 1 && visible.Sum(MinWidth) + Frame() > limit)
      visible.RemoveAt(visible.Count / 2);
    var total = visible.Sum(c => widths[c]) + Frame();
    while (total > limit)
    {
      var widest = -1;
      foreach (var c in visible)
      {
        if (widths[c] > MinWidth(c) && (widest < 0 || widths[c] > widths[widest]))
          widest = c;
      }
      if (widest < 0)
        break;
      // Narrow the widest column to the next widest, or by what is still too much.
      var next = visible.Where(c => c != widest).Select(c => widths[c]).DefaultIfEmpty(0).Max();
      var step = Math.Max(1, Math.Min(total - limit, widths[widest] - Math.Max(next, MinWidth(widest))));
      step = Math.Min(step, widths[widest] - MinWidth(widest));
      widths[widest] -= step;
      total -= step;
    }
    return (visible, widths);
  }

  static PrintSummary PrintMarkdown(ResultColumn[] columns, List<Cell[]> rows, TextWriter output, PrintSettings settings)
  {
    var n = columns.Length;
    string Escape(string text) => text.Replace("|", "\\|");
    var widths = new int[n];
    for (var c = 0; c < n; ++c)
      widths[c] = Math.Max(3, Terminal.DisplayWidth(Escape(columns[c].Name)));
    foreach (var row in rows)
    {
      for (var c = 0; c < n; ++c)
        widths[c] = Math.Max(widths[c], Terminal.DisplayWidth(Escape(row[c].Text)));
    }
    var sb = new StringBuilder();
    sb.Append('|');
    for (var c = 0; c < n; ++c)
      sb.Append(' ').Append(Terminal.Pad(Escape(columns[c].Name), widths[c], columns[c].AlignRight)).Append(" |");
    sb.Append("\n|");
    for (var c = 0; c < n; ++c)
      sb.Append(' ').Append(columns[c].AlignRight ? new string('-', widths[c] - 1) + ":" : new string('-', widths[c])).Append(" |");
    sb.Append('\n');
    foreach (var row in rows)
    {
      sb.Append('|');
      for (var c = 0; c < n; ++c)
        sb.Append(' ').Append(Terminal.Pad(Escape(row[c].Text), widths[c], columns[c].AlignRight)).Append(" |");
      sb.Append('\n');
    }
    output.Write(sb.ToString());
    return new PrintSummary { Rows = rows.Count, ShownRows = rows.Count, Columns = n, ShownColumns = n };
  }

  // ───────────────────────────── Streams ─────────────────────────────

  static PrintSummary PrintStream(ZoneTreeSqlStatement statement, bool hasRow, ResultColumn[] columns, TextWriter output, PrintSettings settings)
  {
    var theme = settings.Theme;
    var n = columns.Length;
    var sb = new StringBuilder();
    long count = 0;
    var mode = settings.Mode;
    var separator = mode switch
    {
      OutputMode.Csv => ",",
      OutputMode.Tsv => "\t",
      _ => "|",
    };
    var nameWidth = columns.Length == 0 ? 0 : columns.Max(c => Terminal.DisplayWidth(c.Name));
    var insertPrefix = mode == OutputMode.Insert
        ? "INSERT INTO " + SqlScanner.QuoteName(settings.InsertTable) + " (" + string.Join(", ", columns.Select(c => SqlScanner.QuoteName(c.Name))) + ") VALUES ("
        : null;
    string Field(string text) => mode switch
    {
      OutputMode.Csv => ValueFormat.Csv(text, ','),
      OutputMode.Tsv => text.Replace("\\", "\\\\").Replace("\t", "\\t").Replace("\n", "\\n").Replace("\r", "\\r"),
      _ => text,
    };

    if (settings.Headers && mode is OutputMode.Csv or OutputMode.Tsv or OutputMode.List && n > 0)
    {
      sb.Append(theme.Header).AppendJoin(separator, columns.Select(c => Field(c.Name))).Append(theme.Reset).Append('\n');
    }
    if (mode == OutputMode.Json)
      sb.Append('[');

    for (var more = hasRow; more; more = statement.Step())
    {
      ++count;
      switch (mode)
      {
        case OutputMode.Csv:
        case OutputMode.Tsv:
        case OutputMode.List:
          {
            var nullText = mode == OutputMode.List ? settings.NullText : "";
            for (var c = 0; c < n; ++c)
            {
              if (c > 0)
                sb.Append(separator);
              sb.Append(Field(ValueFormat.Plain(statement.GetValue(c), nullText)));
            }
            sb.Append('\n');
            break;
          }
        case OutputMode.Json:
        case OutputMode.JsonLines:
          {
            if (mode == OutputMode.Json)
              sb.Append(count == 1 ? "\n  " : ",\n  ");
            sb.Append('{');
            for (var c = 0; c < n; ++c)
            {
              if (c > 0)
                sb.Append(", ");
              sb.Append(theme.Paint(theme.Accent, ValueFormat.JsonString(columns[c].Name))).Append(": ");
              ValueFormat.Json(sb, statement.GetValue(c), theme);
            }
            sb.Append('}');
            if (mode == OutputMode.JsonLines)
              sb.Append('\n');
            break;
          }
        case OutputMode.Line:
          {
            if (count > 1)
              sb.Append('\n');
            var label = $" row {count:N0} ";
            var rule = settings.Glyphs.Rule;
            var length = Math.Clamp(settings.Width > 0 ? settings.Width : 40, 16, 40);
            sb.Append(theme.Paint(theme.Border, Repeat(rule, 3) + label + Repeat(rule, length - 3 - label.Length))).Append('\n');
            for (var c = 0; c < n; ++c)
            {
              var cell = ValueFormat.Display(statement.GetValue(c), settings.NullText);
              var text = statement.GetColumnType(c) == SqlType.Blob ? ValueFormat.Plain(statement.GetValue(c), settings.NullText) : cell.Text;
              var lines = text.Split('\n');
              sb.Append(theme.Paint(theme.Header, Terminal.Pad(columns[c].Name, nameWidth, alignRight: true))).Append("  ");
              for (var l = 0; l < lines.Length; ++l)
              {
                if (l > 0)
                  sb.Append('\n').Append(' ', nameWidth + 2);
                sb.Append(theme.Paint(cell.Style(theme), lines[l].TrimEnd('\r')));
              }
              sb.Append('\n');
            }
            break;
          }
        case OutputMode.Insert:
          {
            sb.Append(theme.Keyword.Length > 0 ? SqlScanner.Highlight(insertPrefix, theme) : insertPrefix);
            for (var c = 0; c < n; ++c)
            {
              if (c > 0)
                sb.Append(", ");
              var literal = ValueFormat.Literal(statement.GetValue(c));
              sb.Append(theme.Colors ? SqlScanner.Highlight(literal, theme) : literal);
            }
            sb.Append(");\n");
            break;
          }
      }
      if (sb.Length > 1 << 16)
      {
        output.Write(sb.ToString());
        sb.Clear();
      }
    }
    if (mode == OutputMode.Json)
      sb.Append(count == 0 ? "]\n" : "\n]\n");
    output.Write(sb.ToString());
    return new PrintSummary { Rows = count, ShownRows = count, Columns = n, ShownColumns = n };
  }

  /// <summary>
  /// Prints EXPLAIN's rows (id, parent, notused, detail) as the tree they describe.
  /// </summary>
  public static long PrintPlan(ZoneTreeSqlStatement statement, bool hasRow, TextWriter output, PrintSettings settings, Action beforeOutput)
  {
    var theme = settings.Theme;
    var glyphs = settings.Glyphs;
    var nodes = new List<(long Id, long Parent, string Detail)>();
    for (var more = hasRow; more; more = statement.Step())
      nodes.Add((statement.GetInt64(0), statement.GetInt64(1), statement.GetString(3)));
    beforeOutput();
    var ids = nodes.Select(x => x.Id).ToHashSet();
    var children = nodes.ToLookup(x => ids.Contains(x.Parent) ? x.Parent : 0);
    var sb = new StringBuilder();
    sb.Append(theme.Paint(theme.Header, "QUERY PLAN")).Append('\n');
    void Walk(long parent, string indent)
    {
      var list = children[parent].ToList();
      for (var i = 0; i < list.Count; ++i)
      {
        var last = i == list.Count - 1;
        sb.Append(theme.Paint(theme.Border, indent + (last ? glyphs.TreeLast : glyphs.TreeBranch)));
        sb.Append(SqlScanner.Highlight(list[i].Detail, theme)).Append('\n');
        if (list[i].Id != parent)
          Walk(list[i].Id, indent + (last ? "    " : glyphs.TreePipe));
      }
    }
    Walk(0, "");
    output.Write(sb.ToString());
    return nodes.Count;
  }
}
