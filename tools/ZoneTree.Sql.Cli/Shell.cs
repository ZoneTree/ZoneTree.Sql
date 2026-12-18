using System.Diagnostics;
using System.Reflection;
using System.Text;
using ZoneTree.Sql.Client;
using ZoneTree.Sql.Execution;
using ZoneTree.Sql.Parsing;

namespace ZoneTree.Sql.Cli;

/// <summary>What the command line asked for.</summary>
sealed class ShellOptions
{
  /// <summary>The database directory, or null for an in-memory database.</summary>
  public string Directory { get; set; }

  /// <summary>The server to connect to, instead of a directory: from a zt:// or zt+unix:// address, or --server.</summary>
  public ZoneTreeSqlClientOptions Server { get; set; }

  public bool ReadOnly { get; set; }

  public SynchronousMode? Synchronous { get; set; }

  public OutputMode? Mode { get; set; }

  /// <summary>Forces colors on or off; null decides by the terminal.</summary>
  public bool? Colors { get; set; }

  public bool Ascii { get; set; }

  public bool Quiet { get; set; }

  public bool MemoryStats { get; set; }

  public bool Bail { get; set; }

  public bool NoHeader { get; set; }

  /// <summary>Starts the interactive shell after the scripts.</summary>
  public bool Interactive { get; set; }

  /// <summary>SQL and files to run, in order.</summary>
  public List<(bool IsFile, string Text)> Scripts { get; } = [];
}

/// <summary>The terminal or streams the shell talks to.</summary>
sealed class ShellConsole
{
  public TextWriter Out { get; init; }

  public TextWriter Error { get; init; }

  public TextReader In { get; init; }

  public bool InIsTerminal { get; init; }

  public bool OutIsTerminal { get; init; }

  public bool ErrorIsTerminal { get; init; }

  /// <summary>
  /// Asks for a password without showing it: takes the prompt, returns what was typed, or null when it was
  /// cancelled. Null when there is no terminal to ask on.
  /// </summary>
  public Func<string, string> ReadPassword { get; init; }
}

/// <summary>
/// The ztsql shell: runs SQL and dot commands from the terminal, files and the command line
/// against one open database, and prints what they return.
/// </summary>
sealed partial class Shell : IDisposable, ILineEditorHost
{
  readonly ShellOptions options;

  readonly ShellConsole console;

  readonly TextWriter stdout;

  readonly TextWriter stderr;

  /// <summary>Styles for what goes to standard output, and to standard error.</summary>
  readonly Theme theme;

  readonly Theme errorTheme;

  readonly Glyphs glyphs;

  readonly PrintSettings print = new();

  readonly SchemaCache schema;

  readonly Completer completer;

  /// <summary>Status lines, footers and timings: on for a terminal unless --quiet.</summary>
  readonly bool decorate;

  /// <summary>The database this process opened; null on a server.</summary>
  ZoneTreeSqlDatabase database;

  /// <summary>The server the shell is connected to; null for a database this process opened.</summary>
  RemoteServer server;

  /// <summary>The session SQL runs in: the database's, or the server's.</summary>
  ShellSession session;

  /// <summary>The database directory, full path, or null in memory.</summary>
  string directory;

  bool created;

  History history = History.InMemory();

  TextWriter outputFile;

  string outputPath;

  bool outputOnce;

  bool timer = true;

  bool echo;

  bool bail;

  bool lastFailed;

  int errors;

  int? exitCode;

  /// <summary>Running an input, a script or the command line's work: Ctrl+C stops it.</summary>
  volatile bool busy;

  /// <summary>Cancelled by Ctrl+C: scripts and imports, which run many statements, stop at it.</summary>
  CancellationTokenSource stop = new();

  DateTime interruptArmed;

  /// <summary>The progress line of the script being run, which stops when anything else prints.</summary>
  LiveStatus scriptStatus;

  public Shell(ShellOptions options, ShellConsole console)
  {
    this.options = options;
    this.console = console;
    stdout = console.Out;
    stderr = console.Error;
    var colors = options.Colors ?? Terminal.WantsColors(!console.OutIsTerminal);
    theme = colors ? Theme.Colored : Theme.Plain;
    errorTheme = (options.Colors ?? Terminal.WantsColors(!console.ErrorIsTerminal)) ? Theme.Colored : Theme.Plain;
    glyphs = options.Ascii || (console.OutIsTerminal && !Terminal.SupportsUnicode()) ? Glyphs.Ascii : Glyphs.Unicode;
    decorate = console.OutIsTerminal && !options.Quiet;
    bail = options.Bail;
    print.Glyphs = glyphs;
    print.Mode = options.Mode ?? OutputMode.Table;
    print.Headers = !options.NoHeader;
    schema = new SchemaCache(() => session);
    completer = new Completer(schema, IsAvailable);
  }

  /// <summary>
  /// Opens the database the options name, or connects to their server. Errors are ShellExceptions with a
  /// message for people, and ZoneTreeSqlExceptions from the server.
  /// </summary>
  public void Open()
  {
    if (options.Server != null)
    {
      (server, session) = Connect(options.Server, options.ReadOnly);
      return;
    }
    database = OpenDatabase(options.Directory, options.ReadOnly, options.Synchronous, out created, out directory);
    session = new EmbeddedSession(database.OpenSession());
  }

  internal ShellSession Session => session;

  /// <summary>Commands that work where the shell is: the server's on a server, .checkpoint on a database of its own.</summary>
  bool IsAvailable(CommandInfo command) => server != null ? command.Name != "checkpoint" : !command.ServerOnly;

  static string ExpandHome(string path) =>
      path == "~" || path.StartsWith("~/", StringComparison.Ordinal)
          ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + path[1..]
          : path;

  /// <summary>
  /// Opens or creates a database. A new or empty directory gets a new database; a directory
  /// that holds other files is refused, so a mistyped path cannot litter a folder.
  /// </summary>
  static ZoneTreeSqlDatabase OpenDatabase(string path, bool readOnly, SynchronousMode? synchronous, out bool created, out string fullPath)
  {
    created = false;
    fullPath = null;
    var sync = synchronous ?? SynchronousMode.Normal;
    if (path == null)
      return ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { InMemory = true, Synchronous = sync });
    var full = Path.GetFullPath(ExpandHome(path));
    if (File.Exists(full))
      throw new ShellException($"{path} is a file; a ZoneTree.Sql database is a directory");
    var exists = System.IO.Directory.Exists(full);
    var isDatabase = exists && (System.IO.Directory.Exists(Path.Combine(full, "data")) || File.Exists(Path.Combine(full, "LOCK")));
    if (exists && !isDatabase && System.IO.Directory.EnumerateFileSystemEntries(full).Any())
      throw new ShellException($"{path} is not empty and holds no ZoneTree.Sql database; choose a new or empty directory");
    if (readOnly && !isDatabase)
      throw new ShellException($"there is no database in {path} to open read-only");
    try
    {
      var db = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { DataDirectory = full, ReadOnly = readOnly, Synchronous = sync });
      created = !isDatabase;
      fullPath = full;
      return db;
    }
    catch (IOException e)
    {
      throw new ShellException($"cannot open {path}: {e.Message}");
    }
    catch (UnauthorizedAccessException e)
    {
      throw new ShellException($"cannot open {path}: {e.Message}");
    }
  }

  // ───────────────────────────── Running ─────────────────────────────

  /// <summary>Runs the scripts, then the interactive shell or standard input; returns the exit code.</summary>
  public int Run()
  {
    Console.CancelKeyPress += OnCancelKeyPress;
    try
    {
      busy = true;
      foreach (var (isFile, text) in options.Scripts)
      {
        var ok = isFile ? RunFile(text) : RunScript(new StringReader(text), null, null);
        if ((!ok && bail) || exitCode != null || stop.IsCancellationRequested)
          break;
      }
      if (exitCode == null && !stop.IsCancellationRequested)
      {
        var hasScripts = options.Scripts.Count > 0;
        if (console.InIsTerminal && (!hasScripts || options.Interactive))
        {
          busy = false;
          RunInteractive();
          exitCode ??= 0;
        }
        else if (!hasScripts)
        {
          RunScript(console.In, "standard input", null);
        }
      }
    }
    finally
    {
      busy = false;
      Console.CancelKeyPress -= OnCancelKeyPress;
      stdout.Flush();
    }
    return exitCode ?? (errors > 0 ? 1 : 0);
  }

  /// <summary>
  /// Ctrl+C while work runs interrupts the statement and stops the script or import around it.
  /// A second press within 3 seconds, while the work still runs, quits.
  /// </summary>
  void OnCancelKeyPress(object sender, ConsoleCancelEventArgs e)
  {
    // Output to a file or pipe gets no escape sequences or messages: Ctrl+C quits at once.
    if (!console.OutIsTerminal)
      return;
    var now = DateTime.UtcNow;
    if (!busy || now - interruptArmed < TimeSpan.FromSeconds(3))
    {
      lock (stdout)
      {
        stdout.Write("\r\u001b[K\u001b[?25h");
        stdout.Flush();
      }
      return;
    }
    interruptArmed = now;
    e.Cancel = true;
    Interrupt();
  }

  /// <summary>Interrupts the statement running, and stops the script or import around it.</summary>
  internal void Interrupt()
  {
    stop.Cancel();
    session?.Interrupt();
  }

  /// <summary>After work that Ctrl+C stopped, the next work starts uncancelled.</summary>
  void ResetStop()
  {
    if (stop.IsCancellationRequested)
      stop = new CancellationTokenSource();
  }

  void RunInteractive()
  {
    history = History.Load();
    var editor = new LineEditor(this, history, stdout, theme, glyphs);
    if (!options.Quiet)
      Banner();
    while (exitCode == null)
    {
      stdout.Flush();
      var input = editor.ReadInput();
      if (input == null)
        break;
      if (input.Trim().Length == 0)
        continue;
      history.Add(input);
      busy = true;
      try
      {
        RunInput(input);
      }
      finally
      {
        busy = false;
        ResetStop();
      }
    }
    if (exitCode == null && decorate)
      stdout.Write(theme.Paint(theme.Muted, "Bye.") + "\n");
  }

  internal void RunInput(string input)
  {
    var trimmed = input.Trim();
    if (IsCommandLine(trimmed))
      RunCommand(trimmed);
    else if (IsExitWord(trimmed))
      exitCode = 0;
    else
      ExecuteSql(input, fromScript: false, out _);
    stdout.Flush();
  }

  static bool IsCommandLine(string line)
  {
    var t = line.TrimStart();
    return t.Length > 1 && t[0] is '.' or '\\' && (char.IsLetter(t[1]) || t[1] == '?');
  }

  static bool IsExitWord(string text) => text.TrimEnd(';').Trim().ToLowerInvariant() is "exit" or "quit";

  bool RunFile(string path)
  {
    if (path == "-")
      return RunScript(console.In, "standard input", null);
    var full = ExpandHome(path);
    if (!File.Exists(full))
    {
      ReportError(new ShellException($"no such file: {path}"), null, false);
      return false;
    }
    using var stream = File.OpenRead(full);
    using var reader = new StreamReader(stream, detectEncodingFromByteOrderMarks: true);
    var length = Math.Max(1, stream.Length);
    return RunScript(reader, Path.GetFileName(full), () => (double)stream.Position / length);
  }

  /// <summary>
  /// Runs SQL and dot commands line by line. A named script runs quietly: no status line
  /// per statement, a progress line while nothing else prints, and a summary at the end.
  /// </summary>
  bool RunScript(TextReader reader, string name, Func<double> fraction)
  {
    var quiet = name != null;
    var errorsBefore = errors;
    long statements = 0;
    var watch = Stopwatch.StartNew();
    var pending = new StringBuilder();
    var tokens = new List<SqlToken>();
    var script = new SqlScript();
    var previousStatus = scriptStatus;
    var status = LiveStatus.Start(stdout, theme, glyphs, quiet && decorate, elapsed =>
    {
      var bar = fraction == null ? "" : " " + LiveStatus.Bar(fraction(), 20, glyphs, theme) + $" {fraction() * 100:0}%";
      return theme.Paint(theme.Muted, "Running ") + Terminal.Truncate(name, 30, glyphs.Ellipsis) + bar +
          theme.Paint(theme.Muted, $" {glyphs.Dot} {Terminal.Count(statements, "statement")} {glyphs.Dot} {Terminal.FormatElapsed(elapsed)}");
    }, delay: 500);
    scriptStatus = status;
    InsertBatch batch = null;
    try
    {
      var file = fraction != null && reader is StreamReader { BaseStream.CanSeek: true } stream
          ? new ScriptFile(stream) : null;
      var streamInserts = file != null;
      long lineNumber = 0;
      ReadOnlyMemory<char>? lookahead = null;
      while (exitCode == null && !stop.IsCancellationRequested)
      {
        var input = lookahead ?? (file == null ? reader.ReadLine()?.AsMemory() : file.ReadLine());
        lookahead = null;
        ++lineNumber;
        var returning = false;
        var insert = input.HasValue && pending.Length == 0 && SqlScanner.IsInsertLine(input.Value.Span, out returning);
        if (insert && streamInserts && !returning && !echo && session is RemoteSession { InTransaction: true } remote)
        {
          var run = new InsertRun(file, input.Value);
          (long Completed, ZoneTreeSqlException Error) result;
          try
          {
            result = remote.ImportInserts(run.Next);
          }
          catch (Exception e) when (IsReportable(e))
          {
            // An interrupted transport has no confirmed prefix. Never replay it or reach COMMIT.
            stop.Cancel();
            ReportError(e, null, false);
            return false;
          }
          statements += result.Completed;
          if (result.Error == null)
          {
            lineNumber += result.Completed - 1;
            lookahead = run.Lookahead;
            lastFailed = false;
            continue;
          }
          // The producer can be far ahead of the failed statement. Reposition once
          // on error, then use the ordinary path for the rest of this file.
          streamInserts = false;
          lineNumber += result.Completed;
          ++statements;
          var failedSql = !bail || result.Error is SqlSyntaxException ? file.Reposition(lineNumber) : null;
          CloseOnce();
          ReportError(result.Error, failedSql, false);
          if (bail)
            return false;
          continue;
        }
        // Only read ahead in files. A caller on stdin may be waiting for this statement.
        if (insert && file != null && session is EmbeddedSession { InTransaction: true } && !echo)
        {
          batch ??= new InsertBatch();
          batch.Add(input.Value);
          if (batch.Full && !RunInserts(batch, ref statements))
            return false;
          continue;
        }
        if (batch is { Count: > 0 } && !RunInserts(batch, ref statements))
          return false;
        batch?.EndRun();
        if (!input.HasValue)
          break;
        if (insert)
        {
          ++statements;
          if (!RunStatement(input.Value[..^1].TrimEnd(), "INSERT", quiet, false) && bail)
            return false;
          continue;
        }
        var line = input.Value.ToString();
        if (pending.Length == 0 && IsCommandLine(line))
        {
          status.Stop();
          RunCommand(line.Trim());
          if (lastFailed && bail)
            return false;
          continue;
        }
        script.Append(line, pending.Length, tokens);
        pending.Append(line).Append('\n');
        if (!script.IsComplete)
          continue;
        if (script.Statements.Count > 0)
        {
          var ok = ExecuteSql(pending.ToString(), quiet, out var count, script);
          statements += count;
          if (!ok && bail)
            return false;
          script.Statements.Clear();
        }
        pending.Clear();
      }
      if (exitCode == null && pending.Length > 0 && !stop.IsCancellationRequested)
      {
        script.Finish(pending.Length);
        var ok = ExecuteSql(pending.ToString(), quiet, out var count, script);
        statements += count;
        if (!ok && bail)
          return false;
      }
    }
    finally
    {
      batch?.Dispose();
      status.Dispose();
      scriptStatus = previousStatus;
      stdout.Flush();
    }
    var failed = errors - errorsBefore;
    if (quiet && decorate)
    {
      var summary = stop.IsCancellationRequested
          ? $"Stopped {name} after {Terminal.Count(statements, "statement")}"
          : $"Ran {Terminal.Count(statements, "statement")} from {name}";
      var time = timer ? theme.Paint(theme.Muted, $" {glyphs.Dot} {Terminal.FormatElapsed(watch.Elapsed)}") : "";
      if (failed == 0 && !stop.IsCancellationRequested)
        stdout.Write(theme.Paint(theme.Success, glyphs.Check) + " " + summary + time + "\n");
      else if (failed == 0)
        stdout.Write(theme.Paint(theme.Warning, glyphs.Warn) + " " + summary + time + "\n");
      else
        stdout.Write(theme.Paint(theme.Warning, glyphs.Warn) + " " + summary + ", " + theme.Paint(theme.Error, Terminal.Count(failed, "error")) + time + "\n");
      stdout.Flush();
    }
    return failed == 0;
  }

  /// <summary>Runs the statements of SQL text, stopping at the first error.</summary>
  bool ExecuteSql(string text, bool fromScript, out int executed, SqlScript script = null)
  {
    executed = 0;
    script ??= SqlScanner.Analyze(text);
    for (var i = 0; i < script.Statements.Count; ++i)
    {
      var (start, end, firstWordLength) = script.Statements[i];
      var sql = text[start..end].TrimEnd();
      ++executed;
      if (!RunStatement(sql.AsMemory(), sql[..firstWordLength].ToUpperInvariant(), fromScript, script.Statements.Count > 1))
      {
        var skipped = script.Statements.Count - i - 1;
        if (skipped > 0 && decorate)
          stdout.Write(theme.Paint(theme.Muted, $"  Skipped {Terminal.Count(skipped, "statement")} after the error.") + "\n");
        return false;
      }
    }
    return true;
  }

  static readonly HashSet<string> ReadOnlyStatements = new(StringComparer.Ordinal) { "SELECT", "VALUES", "EXPLAIN", "INSERT", "UPDATE", "DELETE", "REPLACE" };

  bool RunStatement(ReadOnlyMemory<char> sql, string first, bool fromScript, bool inBatch, ShellStatement prepared = null)
  {
    if (echo)
    {
      scriptStatus?.Stop();
      stdout.Write(SqlScanner.Highlight(sql.ToString(), theme) + ";\n");
    }
    var start = decorate ? Stopwatch.GetTimestamp() : 0;
    using var status = decorate && scriptStatus is not { IsRunning: true }
        ? LiveStatus.Start(stdout, theme, glyphs, true,
            elapsed => theme.Paint(theme.Muted, $"Running {glyphs.Dot} {Terminal.FormatElapsed(elapsed)} {glyphs.Dot} Ctrl+C stops it"))
        : null;
    try
    {
      // ExecuteSql has already separated the statements, including trigger bodies.
      // The batch owns its prepared statement and binds it again for the next row.
      using var owned = prepared == null ? session.Prepare(sql.ToString()) : null;
      var statement = prepared ?? owned;
      var hasRow = statement.Step();
      if (statement.ColumnCount > 0)
      {
        scriptStatus?.Stop();
        PrintRows(statement, hasRow, first, status, start);
      }
      else if (!fromScript && decorate)
      {
        var elapsed = Stopwatch.GetElapsedTime(start);
        status?.Stop();
        Status(SqlScanner.LeadingWords(sql.ToString(), 6), session.Changes, elapsed);
      }
      lastFailed = false;
      return true;
    }
    catch (Exception e) when (IsReportable(e))
    {
      status?.Stop();
      CloseOnce();
      ReportError(e, sql.ToString(), inBatch);
      return false;
    }
    finally
    {
      if (!ReadOnlyStatements.Contains(first))
        schema.Invalidate();
    }
  }

  static bool IsReportable(Exception e) =>
      e is ZoneTreeSqlException or ShellException or IOException or UnauthorizedAccessException or FormatException or
          NotSupportedException or InvalidOperationException or ArgumentException or OverflowException;

  (TextWriter Writer, bool Terminal, Theme Theme) ResultTarget() =>
      outputFile != null ? (outputFile, false, Theme.Plain) : (stdout, console.OutIsTerminal, theme);

  void PrintRows(ShellStatement statement, bool hasRow, string first, LiveStatus status, long start)
  {
    var (target, toTerminal, targetTheme) = ResultTarget();
    var settings = print.With(targetTheme, toTerminal ? Terminal.Width : 0);
    if (!toTerminal)
      settings.MaxRows = 0;
    var plan = first == "EXPLAIN" && statement.ColumnCount == 4 && statement.GetName(3) == "detail" &&
        settings.Mode is OutputMode.Table or OutputMode.Ascii;
    PrintSummary summary = null;
    Action beforeOutput = status == null ? static () => { } : status.Stop;
    if (plan)
      ResultPrinter.PrintPlan(statement, hasRow, target, settings, beforeOutput);
    else
      summary = ResultPrinter.Print(statement, hasRow, target, settings, beforeOutput);
    var elapsed = decorate ? Stopwatch.GetElapsedTime(start) : default;
    target.Flush();
    var file = outputFile != null ? outputPath : null;
    CloseOnce();
    if (!decorate)
      return;
    var parts = new List<string>();
    if (summary != null)
    {
      var rows = Terminal.Count(summary.Rows, "row");
      if (summary.ShownRows < summary.Rows)
        rows += $" ({summary.ShownRows:N0} shown)";
      parts.Add(rows);
      if (summary.ShownColumns < summary.Columns)
        parts.Add($"{summary.Columns} columns ({summary.ShownColumns} shown)");
    }
    if (file != null)
      parts.Add("written to " + file);
    if (timer)
      parts.Add(Terminal.FormatElapsed(elapsed));
    if (parts.Count > 0)
      stdout.Write(theme.Paint(theme.Muted, string.Join($" {glyphs.Dot} ", parts)) + "\n");
  }

  void Status(List<string> words, long changes, TimeSpan elapsed)
  {
    if (!decorate)
      return;
    var time = timer ? theme.Paint(theme.Muted, $" {glyphs.Dot} {Terminal.FormatElapsed(elapsed)}") : "";
    stdout.Write(theme.Paint(theme.Success, glyphs.Check) + " " + Describe(words, changes) + time + "\n");
  }

  /// <summary>What a statement that returned no rows did, from its first words.</summary>
  internal static string Describe(List<string> words, long changes)
  {
    var first = words.Count > 0 ? words[0] : "";
    string Rows(string verb) => $"{Terminal.Count(changes, "row")} {verb}";
    switch (first)
    {
      case "INSERT":
      case "REPLACE":
        return Rows("inserted");
      case "UPDATE":
        return Rows("updated");
      case "DELETE":
        return Rows("deleted");
      case "WITH":
        return Rows("changed");
      case "CREATE":
      case "DROP":
      case "ALTER":
        {
          var noun = words.Skip(1).FirstOrDefault(w => w is "TABLE" or "INDEX" or "VIEW" or "TRIGGER" or "DATABASE" or "USER") ?? "TABLE";
          var verb = first switch { "CREATE" => "created", "DROP" => "dropped", _ => "altered" };
          return char.ToUpperInvariant(noun[0]) + noun[1..].ToLowerInvariant() + " " + verb;
        }
      case "BEGIN":
        return "Transaction started";
      case "COMMIT":
      case "END":
        return "Transaction committed";
      case "ROLLBACK":
        return words.Contains("TO") ? "Rolled back to the savepoint" : "Transaction rolled back";
      case "SAVEPOINT":
        return "Savepoint created";
      case "RELEASE":
        return "Savepoint released";
      case "ANALYZE":
        return "Statistics updated";
      case "VACUUM":
        return words.Contains("INTO") ? "Database copied" : "Database compacted";
      case "GRANT":
        return "Role granted";
      case "REVOKE":
        return "Role revoked";
      case "KILL":
        return "Session ended";
      default:
        return "Done";
    }
  }

  // ───────────────────────────── Messages ─────────────────────────────

  void Success(string message)
  {
    if (decorate)
      stdout.Write(theme.Paint(theme.Success, glyphs.Check) + " " + message + "\n");
  }

  void Note(string message)
  {
    if (decorate)
      stdout.Write(theme.Paint(theme.Muted, message) + "\n");
  }

  void Warn(string message)
  {
    stdout.Flush();
    var writer = decorate ? stdout : stderr;
    var t = decorate ? theme : errorTheme;
    writer.Write(t.Paint(t.Warning, glyphs.Warn + " " + message) + "\n");
    writer.Flush();
  }

  void ReportError(Exception e, string sql, bool showStatement)
  {
    ++errors;
    lastFailed = true;
    scriptStatus?.Stop();
    stdout.Flush();
    var t = errorTheme;
    var sb = new StringBuilder();
    var cross = t.Paint(t.Error, glyphs.Cross) + " ";
    switch (e)
    {
      case SqlSyntaxException syntax:
        {
          var message = syntax.Message;
          var suffix = message.LastIndexOf(" (line ", StringComparison.Ordinal);
          if (suffix > 0)
            message = message[..suffix];
          sb.Append(cross).Append(t.Paint(t.Error, "Syntax error: " + message)).Append('\n');
          if (sql != null)
            AppendCaret(sb, sql, syntax.Position, t);
          break;
        }
      case ZoneTreeSqlException { Code: ZoneTreeSqlErrorCode.Interrupt }:
        sb.Append(cross).Append(t.Paint(t.Error, "Interrupted")).Append('\n');
        break;
      case ZoneTreeSqlException z:
        {
          sb.Append(cross).Append(t.Paint(t.Error, z.Message)).Append('\n');
          var suggestion = Suggest(z.Message);
          if (suggestion != null)
            sb.Append("  ").Append(t.Paint(t.Muted, "Did you mean ")).Append(t.Paint(t.Accent, suggestion)).Append(t.Paint(t.Muted, "?")).Append('\n');
          // A statement that lost its connection lost its session with it.
          if (z.Code == ZoneTreeSqlErrorCode.Connection && server != null && sql != null)
            sb.Append("  ").Append(t.Paint(t.Muted, "This session is gone; .use opens a new one.")).Append('\n');
          else if (z.IsTransient && z.Code != ZoneTreeSqlErrorCode.Connection)
            sb.Append("  ").Append(t.Paint(t.Muted, "Another transaction got in the way; running it again may succeed.")).Append('\n');
          if (showStatement && sql != null)
            sb.Append("  ").Append(t.Paint(t.Muted, "in ")).Append(SqlScanner.Highlight(FirstLine(sql), t)).Append('\n');
          break;
        }
      case ShellException or IOException or UnauthorizedAccessException or FormatException:
        sb.Append(cross).Append(t.Paint(t.Error, e.Message)).Append('\n');
        break;
      default:
        sb.Append(cross).Append(t.Paint(t.Error, $"{e.GetType().Name}: {e.Message}")).Append('\n');
        if (Environment.GetEnvironmentVariable("ZTSQL_DEBUG") == "1")
          sb.Append(t.Paint(t.Muted, e.StackTrace ?? "")).Append('\n');
        break;
    }
    stderr.Write(sb.ToString());
    stderr.Flush();
  }

  static string FirstLine(string sql)
  {
    var line = sql.Split('\n')[0].Trim();
    var more = sql.Contains('\n');
    if (line.Length > 70)
    {
      line = line[..70];
      more = true;
    }
    return more ? line + " …" : line;
  }

  /// <summary>The line of a syntax error, with its number when the statement has more than one, and a caret under the token.</summary>
  void AppendCaret(StringBuilder sb, string sql, int position, Theme t)
  {
    position = Math.Clamp(position, 0, sql.Length);
    var lineStart = position == 0 ? 0 : sql.LastIndexOf('\n', position - 1) + 1;
    var lineEnd = sql.IndexOf('\n', position);
    if (lineEnd < 0)
      lineEnd = sql.Length;
    var lineNumber = sql[..lineStart].Count(c => c == '\n') + 1;
    var multiLine = sql.Contains('\n');
    var gutter = multiLine ? lineNumber.ToString(System.Globalization.CultureInfo.InvariantCulture) + " " : "";
    // A long line shows the part around the error that fits the terminal.
    var room = Math.Max(20, (console.ErrorIsTerminal ? Terminal.Width : 120) - gutter.Length - 7);
    var from = Math.Max(lineStart, position - room * 2 / 3);
    var to = Math.Min(lineEnd, from + room);
    from = Math.Max(lineStart, Math.Min(from, to - room));
    var text = sql[from..to].Replace('\t', ' ').TrimEnd('\r');
    var prefix = from > lineStart ? "…" : "";
    var token = SqlScanner.Tokenize(sql).FirstOrDefault(k => k.Start == position);
    var length = Math.Clamp(token.Length, 1, Math.Max(1, to - position));
    sb.Append("  ").Append(t.Paint(t.Muted, gutter + glyphs.Continuation)).Append(' ').Append(prefix)
        .Append(SqlScanner.Highlight(text, t)).Append(from < to && to < lineEnd ? "…" : "").Append('\n');
    var column = Terminal.DisplayWidth(prefix + sql[from..position].Replace('\t', ' '));
    sb.Append("  ").Append(new string(' ', Terminal.DisplayWidth(gutter))).Append(t.Paint(t.Muted, glyphs.Continuation)).Append(' ')
        .Append(new string(' ', column)).Append(t.Paint(t.Error, new string('^', length))).Append('\n');
  }

  /// <summary>The closest name to the one an error says does not exist.</summary>
  string Suggest(string message)
  {
    static string After(string message, string prefix) =>
        message.StartsWith(prefix, StringComparison.Ordinal) ? message[prefix.Length..].Trim() : null;
    try
    {
      if (After(message, "no such table: ") is { } table)
      {
        if (table.StartsWith("main.", StringComparison.OrdinalIgnoreCase))
          table = table[5..];
        return Closest(table, schema.Objects.Select(o => o.Name));
      }
      if (After(message, "no such column: ") is { } column)
      {
        var dot = column.LastIndexOf('.');
        IEnumerable<SchemaObject> sources = schema.Objects;
        if (dot > 0)
        {
          var owner = schema.Find(column[..dot]);
          if (owner != null)
            sources = [owner];
          column = column[(dot + 1)..];
        }
        return Closest(column, sources.SelectMany(o => o.Columns.Select(c => c.Name)));
      }
      if (After(message, "no such function: ") is { } function)
        return Closest(function, SqlScanner.Functions);
    }
    catch (ZoneTreeSqlException)
    {
    }
    return null;
  }

  internal static string Closest(string name, IEnumerable<string> candidates)
  {
    string best = null;
    var bestDistance = int.MaxValue;
    foreach (var c in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
    {
      var d = Distance(name.ToLowerInvariant(), c.ToLowerInvariant());
      if (d < bestDistance)
      {
        best = c;
        bestDistance = d;
      }
    }
    return bestDistance > 0 && bestDistance <= Math.Max(1, name.Length / 3) ? best : null;
  }

  /// <summary>Edits between two names, a swap of neighbors counting as one: nmae is one edit from name.</summary>
  static int Distance(string a, string b)
  {
    var d = new int[a.Length + 1, b.Length + 1];
    for (var i = 0; i <= a.Length; ++i)
      d[i, 0] = i;
    for (var j = 0; j <= b.Length; ++j)
      d[0, j] = j;
    for (var i = 1; i <= a.Length; ++i)
    {
      for (var j = 1; j <= b.Length; ++j)
      {
        var cost = a[i - 1] == b[j - 1] ? 0 : 1;
        d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + cost);
        if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1])
          d[i, j] = Math.Min(d[i, j], d[i - 2, j - 2] + 1);
      }
    }
    return d[a.Length, b.Length];
  }

  // ───────────────────────────── The banner and prompt ─────────────────────────────

  static string Version() =>
      ShortVersion(typeof(ZoneTreeSqlDatabase).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

  static string ShortVersion(string version)
  {
    version ??= "";
    var plus = version.IndexOf('+');
    return plus >= 0 ? version[..plus] : version;
  }

  /// <summary>The version of ZoneTree.Sql that runs the SQL: this process's, or the server's.</summary>
  string EngineVersion => server != null ? ShortVersion(server.Client.EngineVersion) : Version();

  /// <summary>Where the database is, for people: its directory, or its server's address.</summary>
  string Location => server != null ? ServerAddress.Url(server.Options, (session as RemoteSession)?.Database) : DisplayPath(directory);

  internal static string DisplayPath(string full)
  {
    if (full == null)
      return ":memory:";
    var cwd = Path.TrimEndingDirectorySeparator(Environment.CurrentDirectory);
    if (full.StartsWith(cwd + Path.DirectorySeparatorChar, StringComparison.Ordinal))
      return "." + Path.DirectorySeparatorChar + full[(cwd.Length + 1)..];
    var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    if (!string.IsNullOrEmpty(home) && full.StartsWith(home + Path.DirectorySeparatorChar, StringComparison.Ordinal))
      return "~" + full[home.Length..];
    return full;
  }

  string ObjectCounts()
  {
    var tables = schema.Objects.Count(o => !o.IsView);
    var views = schema.Objects.Count(o => o.IsView);
    var text = Terminal.Count(tables, "table");
    if (views > 0)
      text += ", " + Terminal.Count(views, "view");
    return text;
  }

  void Banner()
  {
    var engine = server != null
        ? $"ZoneTree.Sql.Server {ShortVersion(server.Client.ServerVersion)} {glyphs.Dot} ZoneTree.Sql {EngineVersion}"
        : $"ZoneTree.Sql {Version()}";
    stdout.Write(theme.Paint(theme.Prompt, "ztsql") + theme.Paint(theme.Muted, $" {glyphs.Dot} {engine} {glyphs.Dot} SQLite syntax, strict types") + "\n");
    OpenedMessage();
    // As many tips as fit on one line.
    var tips = new[] { "Statements end with ;", ".help lists commands", "Tab completes", "Ctrl+R searches history", "Ctrl+D exits" };
    var line = "";
    foreach (var tip in tips)
    {
      var longer = line.Length == 0 ? tip : line + $" {glyphs.Dot} " + tip;
      if (Terminal.DisplayWidth(longer) >= Terminal.Width)
        break;
      line = longer;
    }
    stdout.Write(theme.Paint(theme.Muted, line) + "\n\n");
  }

  void OpenedMessage()
  {
    if (server != null)
    {
      var where = theme.Paint(theme.Accent, ServerAddress.Where(server.Options));
      switch (session)
      {
        case RemoteSession { Database: { } name } remote:
          stdout.Write(theme.Paint(theme.Success, glyphs.Check) + " Connected to " + theme.Paint(theme.Accent, name) + " at " + where +
              theme.Paint(theme.Muted, $" {glyphs.Dot} {ObjectCounts()}" + (remote.ReadOnly ? $" {glyphs.Dot} read-only" : "")) + "\n");
          break;
        case RemoteSession remote:
          stdout.Write(theme.Paint(theme.Success, glyphs.Check) + " Connected to " + where + ", its default database" +
              theme.Paint(theme.Muted, $" {glyphs.Dot} {ObjectCounts()}" + (remote.ReadOnly ? $" {glyphs.Dot} read-only" : "")) + "\n");
          break;
        default:
          stdout.Write(theme.Paint(theme.Warning, glyphs.Warn) + " Connected to " + where + " without a database: it has no default one. " +
              theme.Paint(theme.Muted, ".use NAME opens one; .databases lists them.") + "\n");
          break;
      }
      return;
    }
    if (directory == null)
    {
      stdout.Write(theme.Paint(theme.Warning, glyphs.Warn) + " In-memory database: nothing is saved. " +
          theme.Paint(theme.Muted, "Use .open DIRECTORY or start ztsql with a directory to keep your data.") + "\n");
    }
    else if (created)
    {
      stdout.Write(theme.Paint(theme.Success, glyphs.Check) + " Created a new database in " + theme.Paint(theme.Accent, DisplayPath(directory)) + "\n");
    }
    else
    {
      stdout.Write(theme.Paint(theme.Success, glyphs.Check) + " Opened " + theme.Paint(theme.Accent, DisplayPath(directory)) +
          theme.Paint(theme.Muted, $" {glyphs.Dot} {ObjectCounts()}" + (session.ReadOnly ? $" {glyphs.Dot} read-only" : "")) + "\n");
    }
  }

  string DatabaseName => server != null
      ? (session as RemoteSession)?.Database ?? (server.Options.UnixSocket is { Length: > 0 } socket ? Path.GetFileName(socket) : server.Options.Host)
      : directory == null ? "memory" : Path.GetFileName(Path.TrimEndingDirectorySeparator(directory));

  public (string Text, int Width) Prompt()
  {
    var name = DatabaseName;
    var transaction = session.InTransaction ? " (tx)" : "";
    var arrow = " " + glyphs.Arrow + " ";
    var text = theme.Paint(theme.Prompt, name) + theme.Paint(theme.Transaction, transaction) +
        theme.Paint(lastFailed ? theme.Error : theme.PromptArrow, arrow);
    return (text, Terminal.DisplayWidth(name + transaction + arrow));
  }

  public (string Text, int Width) ContinuationPrompt(int width) =>
      (new string(' ', Math.Max(0, width - 2)) + theme.Paint(theme.Border, glyphs.Continuation) + " ", Math.Max(2, width));

  public bool IsComplete(string input)
  {
    var trimmed = input.Trim();
    return trimmed.Length == 0 || IsCommandLine(trimmed) || IsExitWord(trimmed) || SqlScanner.Analyze(input).IsComplete;
  }

  public string[] Styles(string input)
  {
    if (!IsCommandLine(input))
      return SqlScanner.Styles(input, theme);
    var styles = new string[input.Length];
    var start = input.Length - input.TrimStart().Length;
    var end = start;
    while (end < input.Length && !char.IsWhiteSpace(input[end]))
      ++end;
    if (theme.Colors)
      Array.Fill(styles, theme.Accent, start, end - start);
    return styles;
  }

  public Completion Complete(string input, int cursor) => completer.Complete(input, cursor);

  public void Dispose()
  {
    CloseOutput();
    CloseSession();
    server?.Dispose();
    server = null;
    CloseDatabase();
    stdout.Flush();
  }

  /// <summary>Ends the session, rolling back its open transaction.</summary>
  void CloseSession()
  {
    if (session == null)
      return;
    try
    {
      if (session.InTransaction)
      {
        Warn("The open transaction was rolled back.");
        session.Rollback();
      }
    }
    catch (ZoneTreeSqlException) when (server != null)
    {
      // The session or its connection is gone, and the server rolled the transaction back with it.
    }
    session.Dispose();
    session = null;
  }

  // ───────────────────────────── Servers ─────────────────────────────

  /// <summary>
  /// Connects to a server and opens a session on the address's database. A user without a password in the address
  /// takes it from ZTSQL_PASSWORD, or is asked for it. Without a database, when the server has no default one, the
  /// shell connects without a session: the server's commands work, and .use opens one.
  /// </summary>
  (RemoteServer, ShellSession) Connect(ZoneTreeSqlClientOptions address, bool readOnly)
  {
    if (readOnly)
      address.ReadOnly = true;
    // What .sessions shows for the shell's sessions.
    address.ApplicationName ??= "ztsql";
    RemoteServer next;
    if (string.IsNullOrEmpty(address.User) || address.Password != null)
      next = RemoteServer.Connect(address);
    else if (address.TlsClientCertificate == null && string.IsNullOrEmpty(address.UnixSocket)
        || Environment.GetEnvironmentVariable("ZTSQL_PASSWORD") is { Length: > 0 })
    {
      address.Password = Password(address);
      next = RemoteServer.Connect(address);
    }
    else
    {
      // A client certificate may be the whole login (a certificate-only user), and so may a Unix socket's peer
      // check of who runs ztsql: the password is asked for only when the server wants one.
      try
      {
        next = RemoteServer.Connect(address);
      }
      catch (ZoneTreeSqlException e) when (e.Code == ZoneTreeSqlErrorCode.Perm)
      {
        // Without a terminal to ask on, this says how to give the password.
        address.Password = Password(address);
        next = RemoteServer.Connect(address);
      }
    }
    try
    {
      return (next, OpenRemote(next, address.Database, defaultOptional: address.Database == null));
    }
    catch
    {
      next.Dispose();
      throw;
    }
  }

  /// <summary>Opens a session on a database of the server, with the shell's settings.</summary>
  ShellSession OpenRemote(RemoteServer on, string database, bool defaultOptional = false)
  {
    RemoteSession opened;
    try
    {
      opened = on.Open(database, on.Options.ReadOnly);
    }
    catch (ZoneTreeSqlException e) when (defaultOptional && database == null && e.Code == ZoneTreeSqlErrorCode.CantOpen)
    {
      return new NoDatabaseSession();
    }
    if (options.Synchronous is { } synchronous)
    {
      try
      {
        opened.Execute($"PRAGMA synchronous = {synchronous.ToString().ToLowerInvariant()}");
      }
      catch
      {
        opened.Dispose();
        throw;
      }
    }
    return opened;
  }

  string Password(ZoneTreeSqlClientOptions address)
  {
    var password = Environment.GetEnvironmentVariable("ZTSQL_PASSWORD");
    if (!string.IsNullOrEmpty(password))
      return password;
    if (console.ReadPassword == null)
      throw new ShellException($"user {address.User} needs a password: set ZTSQL_PASSWORD, or run ztsql in a terminal to type it");
    stdout.Flush();
    return console.ReadPassword($"Password for {address.User} at {ServerAddress.Where(address)}: ") ?? throw new ShellException("cancelled");
  }

  /// <summary>Set by Ctrl+C while closing waits for a merge: the merge was asked to stop.</summary>
  volatile bool mergeStopped;

  /// <summary>
  /// Closes the database, which waits for a merge that is running. On a terminal the wait shows a status line
  /// at once, and Ctrl+C stops the merge: the database still closes cleanly, and the records it was merging stay
  /// in memory until a later merge takes them, as <see cref="ZoneTreeSqlMaintenance.TryCancelBackgroundThreads"/> tells. A second
  /// Ctrl+C quits without waiting.
  /// </summary>
  void CloseDatabase()
  {
    if (database == null)
      return;
    if (!decorate || !database.Maintenance.IsMerging)
    {
      database.Dispose();
      return;
    }
    void StopMerge(object sender, ConsoleCancelEventArgs e)
    {
      if (mergeStopped)
        return;
      e.Cancel = true;
      mergeStopped = true;
      database.Maintenance.TryCancelBackgroundThreads();
    }
    Console.CancelKeyPress += StopMerge;
    try
    {
      using (LiveStatus.Start(stdout, theme, glyphs, true, elapsed => theme.Paint(theme.Muted, mergeStopped
          ? $"Closing {glyphs.Dot} stopping the merge {glyphs.Dot} {Terminal.FormatElapsed(elapsed)}"
          : $"Closing {glyphs.Dot} finishing a merge {glyphs.Dot} {Terminal.FormatElapsed(elapsed)} {glyphs.Dot} Ctrl+C stops it"), delay: 0))
        database.Dispose();
    }
    finally
    {
      Console.CancelKeyPress -= StopMerge;
    }
    if (mergeStopped)
      Note("The merge stopped.");
  }
}
