using System.Diagnostics;
using System.Globalization;
using System.Text;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Cli;

sealed partial class Shell
{
  /// <summary>Splits a command line into words; single or double quotes keep spaces in a word.</summary>
  internal static List<string> SplitArguments(string line)
  {
    var words = new List<string>();
    var sb = new StringBuilder();
    var quote = '\0';
    var inWord = false;
    foreach (var c in line)
    {
      if (quote != '\0')
      {
        if (c == quote)
          quote = '\0';
        else
          sb.Append(c);
        continue;
      }
      if (c is '"' or '\'')
      {
        quote = c;
        inWord = true;
        continue;
      }
      if (char.IsWhiteSpace(c))
      {
        if (inWord)
        {
          words.Add(sb.ToString());
          sb.Clear();
          inWord = false;
        }
        continue;
      }
      sb.Append(c);
      inWord = true;
    }
    if (inWord)
      words.Add(sb.ToString());
    return words;
  }

  void RunCommand(string line)
  {
    var words = SplitArguments(line);
    var name = words[0];
    var args = words.Skip(1).ToList();
    lastFailed = false;

    // psql's backslash commands, for those whose fingers know them.
    if (name.StartsWith('\\'))
    {
      switch (name)
      {
        case "\\q":
          name = ".exit";
          break;
        case "\\d":
        case "\\d+":
          name = args.Count == 0 ? ".tables" : ".describe";
          break;
        case "\\dt":
        case "\\dv":
          name = ".tables";
          break;
        case "\\di":
          name = ".indexes";
          break;
        case "\\x":
          print.Mode = print.Mode == OutputMode.Line ? OutputMode.Table : OutputMode.Line;
          Success($"Output mode is {ModeName(print.Mode)}");
          return;
        case "\\i":
          name = ".read";
          break;
        case "\\o":
          name = ".output";
          break;
        case "\\timing":
          name = ".timer";
          break;
        case "\\?":
        case "\\h":
          name = ".help";
          break;
      }
    }
    var command = CommandTable.Find(name);
    if (command == null)
    {
      var closest = Closest(name.TrimStart('.', '\\'), CommandTable.All.Select(c => c.Name));
      ReportError(new ShellException($"unknown command {name}" + (closest != null ? $"; did you mean .{closest}?" : "; .help lists commands")), null, false);
      return;
    }
    if (command.ServerOnly && server == null)
    {
      ReportError(new ShellException($".{command.Name} works on a server: start ztsql with zt://HOST/DATABASE, zt+unix:///PATH?database=NAME or --server"), null, false);
      return;
    }
    try
    {
      switch (command.Name)
      {
        case "help":
          Help(args.FirstOrDefault());
          break;
        case "tables":
          Tables(args.FirstOrDefault());
          break;
        case "schema":
          SchemaCommand(args.FirstOrDefault());
          break;
        case "describe":
          if (args.Count == 0)
            throw new ShellException("usage: .describe NAME");
          Describe(args[0]);
          break;
        case "indexes":
          Indexes(args.FirstOrDefault());
          break;
        case "mode":
          Mode(args);
          break;
        case "maxrows":
          if (args.Count > 0)
          {
            if (!int.TryParse(args[0], out var n) || n < 0)
              throw new ShellException("usage: .maxrows N, where 0 shows every row");
            print.MaxRows = n;
          }
          Success(print.MaxRows == 0 ? "Tables show every row" : $"Tables show at most {Terminal.Count(print.MaxRows, "row")}");
          break;
        case "types":
          print.ShowTypes = Toggle(args, print.ShowTypes);
          Success($"Column types are {(print.ShowTypes ? "shown" : "hidden")}");
          break;
        case "headers":
          print.Headers = Toggle(args, print.Headers);
          Success($"Headers are {(print.Headers ? "on" : "off")}");
          break;
        case "nullvalue":
          print.NullText = args.Count > 0 ? args[0] : "";
          Success($"NULL shows as '{print.NullText}'");
          break;
        case "timer":
          // `.timer` alone reports the state: flipping it would turn the timer off for someone checking it.
          if (args.Count > 0)
          {
            timer = Toggle(args, timer);
            Success($"Timer is {(timer ? "on" : "off")}");
          }
          else
            Note($"Timer is {(timer ? "on" : "off")}; .timer on or .timer off changes it");
          break;
        case "echo":
          echo = Toggle(args, echo);
          Success($"Echo is {(echo ? "on" : "off")}");
          break;
        case "bail":
          bail = Toggle(args, bail);
          Success($"Bail is {(bail ? "on" : "off")}");
          break;
        case "output":
        case "once":
          Output(args.FirstOrDefault(), command.Name == "once");
          break;
        case "read":
          if (args.Count == 0)
            throw new ShellException("usage: .read FILE");
          RunFile(args[0]);
          break;
        case "import":
          if (args.Count == 0)
            throw new ShellException("usage: .import FILE [TABLE]");
          Import(ExpandHome(args[0]), args.ElementAtOrDefault(1));
          break;
        case "dump":
          Dump(args.FirstOrDefault());
          break;
        case "open":
          OpenCommand(args.FirstOrDefault());
          break;
        case "info":
          Info();
          break;
        case "checkpoint":
          Checkpoint();
          break;
        case "backup":
          BackupCommand(args);
          break;
        case "history":
          HistoryCommand(args.FirstOrDefault());
          break;
        case "databases":
        case "use":
        case "create-database":
        case "drop-database":
        case "users":
        case "set-user":
        case "remove-user":
        case "verifier":
        case "sessions":
        case "kill":
        case "drain":
          ServerCommand(command.Name, args);
          break;
        case "clear":
          stdout.Write("\u001b[H\u001b[2J");
          break;
        case "exit":
          exitCode = args.Count > 0 && int.TryParse(args[0], out var code) ? code : 0;
          break;
      }
    }
    catch (Exception e) when (IsReportable(e))
    {
      ReportError(e, null, false);
    }
    stdout.Flush();
  }

  static bool Toggle(List<string> args, bool current)
  {
    if (args.Count == 0)
      return !current;
    return args[0].ToLowerInvariant() switch
    {
      "on" or "yes" or "true" or "1" => true,
      "off" or "no" or "false" or "0" => false,
      _ => throw new ShellException($"expected on or off, not {args[0]}"),
    };
  }

  /// <summary>Whether a name matches a pattern: LIKE's % and _, globs' * and ?, or else a substring.</summary>
  internal static bool Matches(string name, string pattern)
  {
    if (string.IsNullOrEmpty(pattern))
      return true;
    if (pattern.IndexOfAny(['%', '_', '*', '?']) < 0)
      return name.Contains(pattern, StringComparison.OrdinalIgnoreCase);
    bool Match(int n, int p)
    {
      while (p < pattern.Length)
      {
        var c = pattern[p];
        if (c is '%' or '*')
        {
          for (var k = n; k <= name.Length; ++k)
          {
            if (Match(k, p + 1))
              return true;
          }
          return false;
        }
        if (n >= name.Length || (c is not ('_' or '?') && char.ToUpperInvariant(c) != char.ToUpperInvariant(name[n])))
          return false;
        ++n;
        ++p;
      }
      return n == name.Length;
    }
    return Match(0, 0);
  }

  // ───────────────────────────── Help ─────────────────────────────

  void Help(string topic)
  {
    var t = theme;
    var sb = new StringBuilder();
    if (topic != null)
    {
      var command = CommandTable.Find(topic) ?? throw new ShellException($"no command .{topic.TrimStart('.')}");
      sb.Append(t.Paint(t.Accent, "." + command.Name)).Append(' ').Append(command.Arguments).Append('\n');
      sb.Append("  ").Append(command.Description).Append('\n');
      if (command.Aliases.Length > 0)
        sb.Append("  ").Append(t.Paint(t.Muted, "also " + string.Join(", ", command.Aliases.Select(a => "." + a)))).Append('\n');
      stdout.Write(sb.ToString());
      return;
    }
    // A usage longer than the column puts its description on the next line.
    var commands = CommandTable.All.Where(IsAvailable).ToList();
    var width = commands.Select(c => Terminal.DisplayWidth(c.Name + " " + c.Arguments)).Where(w => w <= 30).Max() + 3;
    foreach (var group in commands.GroupBy(c => c.Group))
    {
      sb.Append(t.Paint(t.Header, group.Key)).Append('\n');
      foreach (var c in group)
      {
        var usage = "." + c.Name + (c.Arguments.Length > 0 ? " " + c.Arguments : "");
        sb.Append("  ").Append(t.Paint(t.Accent, "." + c.Name)).Append(c.Arguments.Length > 0 ? " " + t.Paint(t.Muted, c.Arguments) : "");
        var used = Terminal.DisplayWidth(usage);
        if (used >= width)
          sb.Append('\n').Append(' ', width + 2);
        else
          sb.Append(' ', width - used);
        sb.Append(c.Description).Append('\n');
      }
      sb.Append('\n');
    }
    sb.Append(t.Paint(t.Header, "Keys")).Append('\n');
    (string Key, string What)[] keys =
    [
      ("Enter", "run the input once it ends with ;"),
      ("Alt+Enter", "start a new line"),
      ("Tab", "complete tables, columns, keywords, commands and files"),
      ("Up / Down", "walk the history; with text typed, only entries that start with it"),
      ("Right / End", "take the grey suggestion from history"),
      ("Ctrl+R", "search the history"),
      ("Ctrl+A / Ctrl+E", "line start / end; Ctrl+W, Ctrl+U, Ctrl+K delete"),
      ("Ctrl+L", "clear the screen"),
      ("Ctrl+C", "cancel the input; Ctrl+D or .exit leaves"),
    ];
    var keyWidth = keys.Max(k => k.Key.Length) + 3;
    foreach (var (key, what) in keys)
      sb.Append("  ").Append(t.Paint(t.Accent, key.PadRight(keyWidth))).Append(what).Append('\n');
    sb.Append('\n').Append(t.Paint(t.Muted, "SQL is SQLite's with strict types: INTEGER REAL TEXT BLOB BOOLEAN DECIMAL DATE TIME TIMESTAMP UUID.")).Append('\n');
    stdout.Write(sb.ToString());
  }

  // ───────────────────────────── Schema ─────────────────────────────

  void Tables(string pattern)
  {
    var objects = schema.Objects.Where(o => Matches(o.Name, pattern)).OrderBy(o => o.Name, StringComparer.OrdinalIgnoreCase).ToList();
    if (objects.Count == 0)
    {
      if (pattern != null)
        Note($"No table or view matches {pattern}.");
      else
        Note("No tables yet. Create one:  CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT);");
      return;
    }
    var (target, toTerminal, t) = ResultTarget();
    if (!toTerminal)
    {
      foreach (var o in objects)
        target.Write(o.Name + "\n");
      target.Flush();
      return;
    }
    var cell = objects.Max(o => Terminal.DisplayWidth(o.Name)) + 3;
    var columns = Math.Max(1, (Terminal.Width - 1) / cell);
    var rows = (objects.Count + columns - 1) / columns;
    var sb = new StringBuilder();
    for (var r = 0; r < rows; ++r)
    {
      for (var c = 0; c < columns; ++c)
      {
        var index = c * rows + r;
        if (index >= objects.Count)
          break;
        var o = objects[index];
        var style = o.IsView ? t.Accent + t.Italic : t.Accent;
        sb.Append(t.Paint(style, o.Name));
        if (c < columns - 1)
          sb.Append(' ', cell - Terminal.DisplayWidth(o.Name));
      }
      sb.Append('\n');
    }
    target.Write(sb.ToString());
    var views = objects.Count(o => o.IsView);
    var summary = Terminal.Count(objects.Count - views, "table") + (views > 0 ? $" {glyphs.Dot} {Terminal.Count(views, "view")} (italic)" : "");
    Note(summary);
  }

  List<string[]> SchemaRows() =>
      SchemaCache.Query(session, "SELECT type, name, tbl_name, sql FROM sqlite_schema")
          .Concat(SchemaCache.Query(session, "SELECT type, name, tbl_name, sql FROM sqlite_temp_schema")).ToList();

  void SchemaCommand(string pattern)
  {
    // Indexes and triggers come with the table they belong to.
    var rows = SchemaRows().Where(r => r[3] != null && Matches(r[2], pattern)).ToList();
    var (target, _, t) = ResultTarget();
    if (rows.Count == 0)
    {
      Note(pattern == null ? "The database is empty." : $"Nothing matches {pattern}.");
      return;
    }
    var sb = new StringBuilder();
    foreach (var r in rows)
      sb.Append(SqlScanner.Highlight(r[3], t)).Append(";\n");
    target.Write(sb.ToString());
    target.Flush();
    CloseOnce();
  }

  void Describe(string name)
  {
    var o = schema.Find(name) ?? throw new ShellException($"no such table or view: {name}" + (Closest(name, schema.Objects.Select(x => x.Name)) is { } similar ? $"; did you mean {similar}?" : ""));
    var quoted = SqlScanner.QuoteName(o.Name);
    var t = theme;
    var foreignKeys = o.IsView ? [] : SchemaCache.Query(session, $"PRAGMA foreign_key_list({quoted})");
    var indexes = o.IsView ? [] : SchemaCache.Query(session, $"PRAGMA index_list({quoted})");
    var primaryKeyColumns = o.Columns.Count(c => c.PrimaryKey > 0);

    var title = new StringBuilder();
    title.Append(t.Paint(t.Header, o.Name)).Append(t.Paint(t.Muted, $"  {(o.Temporary ? "temporary " : "")}{o.Type} {glyphs.Dot} {Terminal.Count(o.Columns.Count, "column")}"));
    if (!o.IsView && indexes.Count > 0)
      title.Append(t.Paint(t.Muted, $" {glyphs.Dot} {Terminal.Count(indexes.Count, "index", "indexes")}"));
    stdout.Write(title + "\n");

    var columns = o.IsView
        ? new[] { new ResultColumn("#", "", SqlType.Integer), new ResultColumn("column", "", SqlType.Text), new ResultColumn("type", "", SqlType.Text) }
        : new[]
        {
          new ResultColumn("#", "", SqlType.Integer), new ResultColumn("column", "", SqlType.Text), new ResultColumn("type", "", SqlType.Text),
          new ResultColumn("null", "", SqlType.Text), new ResultColumn("default", "", SqlType.Text), new ResultColumn("key", "", SqlType.Text),
        };
    var rows = new List<Cell[]>();
    for (var i = 0; i < o.Columns.Count; ++i)
    {
      var c = o.Columns[i];
      var number = new Cell((i + 1).ToString(CultureInfo.InvariantCulture), CellKind.Number);
      var type = new Cell(c.Type, CellKind.Uuid);
      if (o.IsView)
      {
        rows.Add([number, new Cell(c.Name, CellKind.Text), type]);
        continue;
      }
      var keys = new List<string>();
      if (c.PrimaryKey > 0)
        keys.Add(primaryKeyColumns > 1 ? $"PK {c.PrimaryKey}" : "PK");
      foreach (var fk in foreignKeys.Where(f => string.Equals(f[3], c.Name, StringComparison.OrdinalIgnoreCase)))
        keys.Add($"→ {fk[2]}" + (fk[4] != null ? $".{fk[4]}" : ""));
      rows.Add(
      [
        number, new Cell(c.Name, CellKind.Text), type,
        c.NotNull || c.PrimaryKey > 0 ? new Cell("not null", CellKind.Text) : new Cell("", CellKind.Null),
        c.Default != null ? new Cell(c.Default, CellKind.Temporal) : new Cell("", CellKind.Null),
        new Cell(string.Join(", ", keys), CellKind.Boolean),
      ]);
    }
    var settings = print.With(t, console.OutIsTerminal ? Terminal.Width : 0);
    settings.ShowTypes = false;
    settings.Mode = OutputMode.Table;
    ResultPrinter.PrintCells(columns, rows, stdout, settings);

    var sb = new StringBuilder();
    if (indexes.Count > 0)
    {
      sb.Append(t.Paint(t.Header, "Indexes")).Append('\n');
      var width = indexes.Max(r => Terminal.DisplayWidth(r[1])) + 2;
      foreach (var r in indexes)
      {
        var parts = SchemaCache.Query(session, $"PRAGMA index_info({SqlScanner.QuoteName(r[1])})").Select(x => x[2] ?? "<expression>");
        var flags = new List<string>();
        if (r[2] == "1")
          flags.Add("unique");
        if (r[3] is "pk")
          flags.Add("primary key");
        else if (r[3] is "u")
          flags.Add("from a UNIQUE constraint");
        if (r[4] == "1")
          flags.Add("partial");
        sb.Append("  ").Append(t.Paint(t.Accent, Terminal.Pad(r[1], width))).Append('(').Append(string.Join(", ", parts)).Append(')');
        if (flags.Count > 0)
          sb.Append(t.Paint(t.Muted, "  " + string.Join(", ", flags)));
        sb.Append('\n');
      }
    }
    if (foreignKeys.Count > 0)
    {
      sb.Append(t.Paint(t.Header, "Foreign keys")).Append('\n');
      foreach (var group in foreignKeys.GroupBy(f => f[0]))
      {
        var list = group.ToList();
        var from = string.Join(", ", list.Select(f => f[3]));
        var to = string.Join(", ", list.Select(f => f[4] ?? "?"));
        sb.Append("  ").Append(from).Append(t.Paint(t.Muted, " → ")).Append(t.Paint(t.Accent, list[0][2])).Append('(').Append(to).Append(')');
        var actions = new List<string>();
        if (list[0][6] is { } onDelete && onDelete != "NO ACTION")
          actions.Add("ON DELETE " + onDelete);
        if (list[0][5] is { } onUpdate && onUpdate != "NO ACTION")
          actions.Add("ON UPDATE " + onUpdate);
        if (actions.Count > 0)
          sb.Append(t.Paint(t.Muted, "  " + string.Join(" ", actions)));
        sb.Append('\n');
      }
    }
    if (o.IsView && o.Sql != null)
      sb.Append(SqlScanner.Highlight(o.Sql, t)).Append(";\n");
    stdout.Write(sb.ToString());
  }

  void Indexes(string table)
  {
    var rows = SchemaRows().Where(r => r[0] == "index" && (table == null || Matches(r[2], table))).ToList();
    if (rows.Count == 0)
    {
      Note(table == null ? "No indexes." : $"No indexes on {table}.");
      return;
    }
    var t = theme;
    var width = rows.Max(r => Terminal.DisplayWidth(r[1])) + 2;
    var sb = new StringBuilder();
    foreach (var r in rows)
    {
      sb.Append(t.Paint(t.Accent, Terminal.Pad(r[1], width)));
      sb.Append(r[3] != null ? SqlScanner.Highlight(r[3], t) : t.Paint(t.Muted, $"on {r[2]}, made for a key constraint"));
      sb.Append('\n');
    }
    stdout.Write(sb.ToString());
  }

  // ───────────────────────────── Output ─────────────────────────────

  static string ModeName(OutputMode mode) => mode switch
  {
    OutputMode.JsonLines => "jsonl",
    _ => mode.ToString().ToLowerInvariant(),
  };

  internal static OutputMode? ParseMode(string name) => name.ToLowerInvariant() switch
  {
    "table" or "box" or "duckbox" => OutputMode.Table,
    "ascii" => OutputMode.Ascii,
    "markdown" or "md" => OutputMode.Markdown,
    "csv" => OutputMode.Csv,
    "tsv" or "tabs" => OutputMode.Tsv,
    "json" => OutputMode.Json,
    "jsonl" or "ndjson" or "jsonlines" => OutputMode.JsonLines,
    "line" or "lines" or "vertical" => OutputMode.Line,
    "list" => OutputMode.List,
    "insert" => OutputMode.Insert,
    _ => null,
  };

  void Mode(List<string> args)
  {
    if (args.Count == 0)
    {
      stdout.Write($"Output mode is {theme.Paint(theme.Accent, ModeName(print.Mode))}. " +
          theme.Paint(theme.Muted, "Modes: " + string.Join(" ", CommandTable.Modes)) + "\n");
      return;
    }
    var mode = ParseMode(args[0]) ?? throw new ShellException($"unknown mode {args[0]}; modes are {string.Join(", ", CommandTable.Modes)}");
    print.Mode = mode;
    if (mode == OutputMode.Insert && args.Count > 1)
      print.InsertTable = args[1];
    Success($"Output mode is {ModeName(mode)}" + (mode == OutputMode.Insert ? $" into {print.InsertTable}" : ""));
  }

  void CloseOutput()
  {
    outputFile?.Dispose();
    outputFile = null;
    outputPath = null;
    outputOnce = false;
  }

  void CloseOnce()
  {
    if (outputOnce)
      CloseOutput();
  }

  void Output(string path, bool once)
  {
    CloseOutput();
    if (path == null || path is "stdout" or "-")
    {
      if (once)
        throw new ShellException("usage: .once FILE");
      Success("Results go to the screen");
      return;
    }
    var full = ExpandHome(path);
    outputFile = new StreamWriter(full, append: false, new UTF8Encoding(false));
    outputPath = path;
    outputOnce = once;
    Success(once ? $"The next result goes to {path}" : $"Results go to {path}; .output alone returns them to the screen");
  }

  // ───────────────────────────── Data ─────────────────────────────

  void Import(string path, string table)
  {
    if (session.ReadOnly)
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.ReadOnly, "attempt to write a readonly database");
    var progress = new ImportProgress();
    var file = Path.GetFileName(path);
    var watch = Stopwatch.StartNew();
    ImportResult result;
    try
    {
      using var status = LiveStatus.Start(stdout, theme, glyphs, decorate, _ =>
      {
        var total = Math.Max(1, progress.TotalBytes);
        var fraction = (double)Interlocked.Read(ref progress.Bytes) / total;
        return theme.Paint(theme.Muted, progress.Phase + " ") + Terminal.Truncate(file, 30, glyphs.Ellipsis) + " " +
            LiveStatus.Bar(fraction, 24, glyphs, theme) + $" {fraction * 100:0}%" +
            theme.Paint(theme.Muted, $" {glyphs.Dot} {Terminal.Count(Interlocked.Read(ref progress.Rows), "row")}");
      }, delay: 200);
      result = CsvImport.Run(session, schema, path, table, progress, stop.Token);
    }
    finally
    {
      schema.Invalidate();
    }
    watch.Stop();
    if (result.CreatedSql != null && decorate)
    {
      // CREATE TABLE name (columns): the columns and their inferred types.
      var columns = result.CreatedSql[result.CreatedSql.IndexOf('(')..];
      Success($"Created table {theme.Paint(theme.Accent, result.Table)} {SqlScanner.Highlight(columns, theme)}");
    }
    var rate = watch.Elapsed.TotalSeconds > 0.5 ? $" {glyphs.Dot} {result.Rows / watch.Elapsed.TotalSeconds:N0} rows/s" : "";
    Success($"Imported {Terminal.Count(result.Rows, "row")} into {theme.Paint(theme.Accent, result.Table)}" +
        theme.Paint(theme.Muted, $" {glyphs.Dot} {Terminal.FormatElapsed(watch.Elapsed)}{rate}"));
  }

  /// <summary>
  /// Writes the schema and rows as SQL that rebuilds them: tables, their rows, then indexes,
  /// views and triggers, so that indexes build once and triggers do not fire on the rows.
  /// </summary>
  void Dump(string table)
  {
    static string DumpLiteral(in SqlValue value) =>
        value is { Type: SqlType.Text, IsNull: false } && Expressions.UnicodeLiterals.NeedsEscapes(value.Span)
            ? Encoding.UTF8.GetString(Expressions.UnicodeLiterals.Quote(value.Span))
            : ValueFormat.Literal(value);

    var rows = SchemaRows();
    var tables = rows.Where(r => r[0] == "table" && (table == null || r[1].Equals(table, StringComparison.OrdinalIgnoreCase))).ToList();
    if (table != null && tables.Count == 0)
      throw new ShellException($"no such table: {table}");
    var names = tables.Select(r => r[1]).ToHashSet(StringComparer.OrdinalIgnoreCase);
    var (target, toTerminal, t) = ResultTarget();
    var sb = new StringBuilder();
    void Flush(bool force = false)
    {
      if (!force && sb.Length < 1 << 16)
        return;
      target.Write(sb.ToString());
      sb.Clear();
    }
    string Sql(string text) => toTerminal ? SqlScanner.Highlight(text, t) : text;
    sb.Append(t.Paint(t.Comment, $"-- ZoneTree.Sql {EngineVersion} dump of {Location}, {DateTime.Now:yyyy-MM-dd HH:mm}")).Append('\n');
    sb.Append(Sql("PRAGMA foreign_keys = OFF;")).Append('\n');
    sb.Append(Sql("BEGIN;")).Append('\n');
    foreach (var r in tables)
    {
      sb.Append(Sql(SqlScanner.DumpTableSql(r[3]) + ";")).Append('\n');
      var quoted = SqlScanner.QuoteName(r[1]);
      // Generated columns are computed again on insert; naming them would be an error.
      var generated = SqlScanner.GeneratedColumns(r[3]);
      var stored = schema.Find(r[1])?.Columns.Where(c => !generated.Contains(c.Name)).Select(c => SqlScanner.QuoteName(c.Name)).ToList() ?? [];
      if (stored.Count == 0)
        continue;
      using var statement = session.Prepare($"SELECT {string.Join(", ", stored)} FROM {quoted}");
      string prefix = null;
      while (statement.Step())
      {
        prefix ??= $"INSERT INTO {quoted} ({string.Join(", ", Enumerable.Range(0, statement.ColumnCount).Select(c => SqlScanner.QuoteName(statement.GetName(c))))}) VALUES (";
        var line = new StringBuilder(prefix);
        for (var c = 0; c < statement.ColumnCount; ++c)
        {
          if (c > 0)
            line.Append(", ");
          line.Append(DumpLiteral(statement.GetValue(c)));
        }
        line.Append(");");
        sb.Append(Sql(line.ToString())).Append('\n');
        Flush();
      }
    }
    // MAX(id) misses deleted rows. Scope the replacement to each exported
    // table so loading a partial dump into SQLite leaves other sequences alone.
    using (var sequences = session.Prepare("PRAGMA sequence_list"))
    {
      while (sequences.Step())
      {
        var name = sequences.GetValue(0);
        if (!names.Contains(name.TextValue))
          continue;
        var literal = DumpLiteral(name);
        var value = sequences.GetValue(1).Int64.ToString(CultureInfo.InvariantCulture);
        sb.Append(Sql($"DELETE FROM sqlite_sequence WHERE name = {literal};")).Append('\n');
        sb.Append(Sql($"INSERT INTO sqlite_sequence VALUES({literal},{value});")).Append('\n');
        Flush();
      }
    }
    foreach (var r in rows.Where(r => r[0] == "index" && r[3] != null && names.Contains(r[2])))
      sb.Append(Sql(r[3] + ";")).Append('\n');
    if (table == null)
    {
      foreach (var r in rows.Where(r => r[0] == "view" && r[3] != null))
        sb.Append(Sql(r[3] + ";")).Append('\n');
    }
    foreach (var r in rows.Where(r => r[0] == "trigger" && r[3] != null && names.Contains(r[2])))
      sb.Append(Sql(r[3] + ";")).Append('\n');
    sb.Append(Sql("COMMIT;")).Append('\n');
    sb.Append(Sql("PRAGMA foreign_keys = ON;")).Append('\n');
    Flush(force: true);
    target.Flush();
    var file = outputFile != null ? outputPath : null;
    CloseOnce();
    if (file != null)
      Success($"Dumped {Terminal.Count(tables.Count, "table")} to {file}");
  }

  // ───────────────────────────── Database ─────────────────────────────

  /// <summary>Opens a database directory, or connects to a server's address, then closes what was open.</summary>
  void OpenCommand(string target)
  {
    if (target != null && ServerAddress.IsAddress(target))
    {
      var (nextServer, nextSession) = Connect(ServerAddress.Parse(target), readOnly: false);
      CloseTarget();
      server = nextServer;
      session = nextSession;
      directory = null;
      created = false;
    }
    else
    {
      if (target is ":memory:")
        target = null;
      var next = OpenDatabase(target, false, options.Synchronous, out var nextCreated, out var nextDirectory);
      CloseTarget();
      database = next;
      session = new EmbeddedSession(database.OpenSession());
      directory = nextDirectory;
      created = nextCreated;
    }
    options.ReadOnly = false;
    schema.Invalidate();
    if (decorate)
      OpenedMessage();
  }

  /// <summary>Closes the session, and the database or the server connection it was on.</summary>
  void CloseTarget()
  {
    CloseSession();
    server?.Dispose();
    server = null;
    database?.Dispose();
    database = null;
  }

  void Info()
  {
    var t = theme;
    var rows = new List<(string, string)>();
    if (server != null)
    {
      rows.Add(("Server", ServerAddress.Url(server.Options, null)));
      rows.Add(("Database", session switch
      {
        RemoteSession { Database: { } name } => name,
        RemoteSession => "the server's default database",
        _ => "none: .use NAME opens one",
      }));
    }
    else
      rows.Add(("Database", directory == null ? "in memory (nothing is saved)" : DisplayPath(directory)));
    if (directory != null)
    {
      long bytes = 0;
      var files = 0;
      try
      {
        foreach (var f in new DirectoryInfo(directory).EnumerateFiles("*", SearchOption.AllDirectories))
        {
          bytes += f.Length;
          ++files;
        }
      }
      catch (Exception e) when (e is IOException or UnauthorizedAccessException)
      {
      }
      rows.Add(("Size", $"{Terminal.FormatBytes(bytes)} in {Terminal.Count(files, "file")}"));
    }
    var open = session is not NoDatabaseSession;
    if (open)
    {
      var schemaRows = SchemaRows();
      int Count(string type) => schemaRows.Count(r => r[0] == type);
      rows.Add(("Objects", $"{Terminal.Count(Count("table"), "table")} {glyphs.Dot} {Terminal.Count(Count("index"), "index", "indexes")} {glyphs.Dot} {Terminal.Count(Count("view"), "view")} {glyphs.Dot} {Terminal.Count(Count("trigger"), "trigger")}"));
    }
    rows.Add(("Engine", server != null
        ? $"ZoneTree.Sql {EngineVersion} on ZoneTree.Sql.Server {ShortVersion(server.Client.ServerVersion)}, protocol {server.Client.ProtocolVersion}"
        : $"ZoneTree.Sql {Version()} on ZoneTree"));
    rows.Add(("Dialect", "SQLite SQL with strict types"));
    if (open)
    {
      var foreignKeys = SchemaCache.Query(session, "PRAGMA foreign_keys")[0][0] == "1";
      // A server's session has its own durability setting; a database of the shell's own, its options'.
      var synchronous = server != null
          ? SchemaCache.Query(session, "PRAGMA synchronous")[0][0] switch { "0" => "off", "1" => "normal", _ => "full" }
          : database.Options.Synchronous.ToString().ToLowerInvariant();
      rows.Add(("Settings", $"{(session.ReadOnly ? "read-only" : "read-write")} {glyphs.Dot} synchronous {synchronous} {glyphs.Dot} foreign keys {(foreignKeys ? "on" : "off")}"));
      var transaction = session.InTransaction ? "in a transaction" : "no open transaction";
      rows.Add(("Session", session is RemoteSession remote ? $"{remote.Id} on the server {glyphs.Dot} {transaction}" : transaction));
    }
    rows.Add(("Output", $"{ModeName(print.Mode)}{(outputPath != null ? " to " + outputPath : "")} {glyphs.Dot} max rows {(print.MaxRows == 0 ? "all" : print.MaxRows.ToString(CultureInfo.InvariantCulture))} {glyphs.Dot} timer {(timer ? "on" : "off")}"));
    rows.Add(("History", Environment.GetEnvironmentVariable("ZTSQL_HISTORY") ?? "~/.ztsql_history"));
    var width = rows.Max(r => r.Item1.Length) + 2;
    var sb = new StringBuilder();
    foreach (var (key, value) in rows)
      sb.Append(t.Paint(t.Muted, key.PadRight(width))).Append(value).Append('\n');
    stdout.Write(sb.ToString());
  }

  void Checkpoint()
  {
    if (server != null)
      throw new ShellException(".checkpoint works on a database this shell opened; a server checkpoints its databases itself");
    var watch = Stopwatch.StartNew();
    using (LiveStatus.Start(stdout, theme, glyphs, decorate, e => theme.Paint(theme.Muted, $"Checkpoint {glyphs.Dot} {Terminal.FormatElapsed(e)}")))
      database.Checkpoint();
    Success("Memory segments are on disk" + theme.Paint(theme.Muted, $" {glyphs.Dot} {Terminal.FormatElapsed(watch.Elapsed)}"));
  }

  /// <summary>
  /// Backs the database up while sessions go on: the copy holds it at one commit, and opens as any database. A
  /// database of the shell's own goes to a new path; a server's, to a backup the server places and names.
  /// </summary>
  void BackupCommand(List<string> args)
  {
    var (targets, flags) = Split(args, "--single-file", "--directory");
    if (targets.Count > 1 || flags.Count > 1)
      throw new ShellException("usage: .backup [TARGET] [--single-file | --directory]");
    bool? singleFile = flags.Contains("--single-file") ? true : flags.Contains("--directory") ? false : null;
    ResetStop();
    var watch = Stopwatch.StartNew();
    string where;
    using (LiveStatus.Start(stdout, theme, glyphs, decorate,
        e => theme.Paint(theme.Muted, $"Backing up {glyphs.Dot} {Terminal.FormatElapsed(e)} {glyphs.Dot} Ctrl+C stops it")))
    {
      if (server != null)
      {
        if (session is not RemoteSession { Database: { } name })
          throw new ShellException(".backup backs up the database the shell opened by name: .use NAME first");
        where = Remote.Wait(server.Client.Admin.BackupDatabaseAsync(name, targets.FirstOrDefault(), singleFile, stop.Token));
      }
      else
      {
        if (targets.Count == 0)
          throw new ShellException("usage: .backup PATH [--single-file | --directory], where nothing is yet");
        where = Path.GetFullPath(ExpandHome(targets[0]));
        Remote.Wait(database.BackupAsync(where, singleFile, stop.Token));
      }
    }
    Success($"Backed up to {theme.Paint(theme.Accent, server != null ? where : DisplayPath(where))}" +
        theme.Paint(theme.Muted, $" {glyphs.Dot} {Terminal.FormatElapsed(watch.Elapsed)}"));
  }

  void HistoryCommand(string count)
  {
    var n = count != null && int.TryParse(count, out var parsed) ? parsed : 20;
    var start = Math.Max(0, history.Count - n);
    var sb = new StringBuilder();
    var width = history.Count.ToString(CultureInfo.InvariantCulture).Length;
    for (var i = start; i < history.Count; ++i)
    {
      var entry = history[i];
      var newline = entry.IndexOf('\n');
      var shown = newline < 0 ? entry : entry[..newline] + " " + glyphs.Ellipsis;
      sb.Append(theme.Paint(theme.Muted, (i + 1).ToString(CultureInfo.InvariantCulture).PadLeft(width))).Append("  ")
          .Append(IsCommandLine(shown) ? theme.Paint(theme.Accent, shown) : SqlScanner.Highlight(shown, theme)).Append('\n');
    }
    if (sb.Length == 0)
      Note("The history is empty.");
    stdout.Write(sb.ToString());
  }
}
