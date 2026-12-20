namespace ZoneTree.Sql.Cli;

/// <summary>A dot command of the shell.</summary>
sealed record CommandInfo(string Name, string Arguments, string Description, string Group, params string[] Aliases)
{
  /// <summary>A command of the server's: on a database of the shell's own there is none.</summary>
  public bool ServerOnly => Group == "Server";
}

static class CommandTable
{
  public static readonly CommandInfo[] All =
  [
    new("tables", "[PATTERN]", "List tables and views", "Schema"),
    new("schema", "[PATTERN]", "Show CREATE statements", "Schema"),
    new("describe", "NAME", "Show a table's columns, keys and indexes", "Schema", "d"),
    new("indexes", "[TABLE]", "List indexes", "Schema"),

    new("mode", "[MODE] [TABLE]", "Output mode: table ascii markdown csv tsv json jsonl line list insert", "Output"),
    new("maxrows", "[N]", "Rows a table shows; the middle is elided (0 shows all)", "Output"),
    new("types", "on|off", "Show column types under table headers", "Output"),
    new("headers", "on|off", "Column names in csv, tsv and list output", "Output"),
    new("nullvalue", "TEXT", "Text shown for NULL", "Output"),
    new("timer", "on|off", "Show how long statements take", "Output"),
    new("output", "[FILE]", "Write results to a file; no FILE returns to the screen", "Output"),
    new("once", "FILE", "Write the next result to a file", "Output"),

    new("read", "FILE", "Run the SQL and commands in a file", "Data"),
    new("import", "FILE [TABLE]", "Load a CSV or TSV file; a new table gets inferred types", "Data"),
    new("dump", "[TABLE]", "Print the database, or a table, as SQL", "Data"),

    new("open", "DIRECTORY|ADDRESS", "Close this database and open another (:memory: for none), or connect to a server", "Database"),
    new("info", "", "Show where the database is and what it holds", "Database"),
    new("checkpoint", "", "Move memory segments to disk", "Database"),
    new("backup", "[TARGET] [--single-file | --directory]", "Back up the database while it is used: to a new database at the path TARGET, or on a server, as the backup TARGET", "Database"),

    new("databases", "", "List the server's databases, their sessions, and which are offline", "Server"),
    new("use", "[DATABASE]", "Open a session on a database of the server; alone, on this one again", "Server"),
    new("create-database", "NAME [--single-file]", "Create a database; in one file with --single-file", "Server"),
    new("drop-database", "NAME", "Drop a database: its sessions end, and it is deleted", "Server"),
    new("users", "", "List the users, their roles, and who administers", "Server"),
    new("set-user", "NAME [--admin] [--role DB=read|write|owner ...] [--keep-password | --certificate]", "Add or change a user; asks for its new password twice, or logs it in by client certificate", "Server"),
    new("remove-user", "NAME", "Remove a user; its sessions end", "Server"),
    new("verifier", "[USER]", "Make the SCRAM-SHA-256 verifier of a password typed twice, for CREATE USER and ALTER USER ... PASSWORD", "Server"),
    new("sessions", "", "List the server's sessions and what they run", "Server"),
    new("kill", "ID", "End a session, interrupting its statement", "Server"),
    new("drain", "[SECONDS]", "Let work finish, then end every session; the server opens no more", "Server"),

    new("echo", "on|off", "Print statements before running them", "Shell"),
    new("bail", "on|off", "Stop a script at its first error", "Shell"),
    new("history", "[N]", "Show recent inputs", "Shell"),
    new("clear", "", "Clear the screen", "Shell"),
    new("help", "[COMMAND]", "Show commands, or one command", "Shell", "?"),
    new("exit", "[CODE]", "Leave the shell", "Shell", "quit", "q"),
  ];

  public static CommandInfo Find(string name)
  {
    name = name.TrimStart('.', '\\').ToLowerInvariant();
    return All.FirstOrDefault(c => c.Name == name || c.Aliases.Contains(name));
  }

  public static readonly string[] Modes = ["table", "ascii", "markdown", "csv", "tsv", "json", "jsonl", "line", "list", "insert"];
}

/// <summary>
/// Completes what is being typed: dot commands and their arguments, file names, and in SQL
/// the tables, columns, functions, keywords and types that fit where the cursor is.
/// </summary>
sealed class Completer
{
  static readonly HashSet<string> TableKeywords = new(StringComparer.OrdinalIgnoreCase) { "FROM", "JOIN", "INTO", "UPDATE", "TABLE", "EXISTS" };

  static readonly HashSet<string> ClauseKeywords = new(StringComparer.OrdinalIgnoreCase)
  {
    "SELECT", "FROM", "JOIN", "WHERE", "GROUP", "ORDER", "HAVING", "SET", "ON", "VALUES", "LIMIT", "INTO", "UPDATE", "RETURNING", "USING",
  };

  readonly SchemaCache schema;

  readonly Func<CommandInfo, bool> available;

  /// <summary>Completes for a schema; <paramref name="available"/> chooses the commands offered, every one by default.</summary>
  public Completer(SchemaCache schema, Func<CommandInfo, bool> available = null)
  {
    this.schema = schema;
    this.available = available ?? (_ => true);
  }

  public Completion Complete(string input, int cursor)
  {
    var trimmed = input.TrimStart();
    if (trimmed.StartsWith('.') || trimmed.StartsWith('\\'))
      return CompleteCommand(input, cursor);
    return CompleteSql(input, cursor);
  }

  // ───────────────────────────── Commands ─────────────────────────────

  Completion CompleteCommand(string input, int cursor)
  {
    var leading = input.Length - input.TrimStart().Length;
    if (cursor < leading)
      return null;
    var before = input[leading..cursor];
    var space = before.LastIndexOf(' ');
    if (space < 0)
    {
      var completion = new Completion { Start = leading, End = cursor };
      foreach (var c in CommandTable.All)
      {
        if (available(c) && ("." + c.Name).StartsWith(before, StringComparison.OrdinalIgnoreCase))
          completion.Candidates.Add(new Candidate("." + c.Name, CandidateKind.Command));
      }
      return completion;
    }
    var parts = before.Split(' ', StringSplitOptions.RemoveEmptyEntries);
    var command = CommandTable.Find(parts[0]);
    if (command == null)
      return null;
    var argument = before.EndsWith(' ') ? parts.Length - 1 : parts.Length - 2;
    var start = leading + space + 1;
    var word = input[start..cursor];
    var result = new Completion { Start = start, End = cursor };
    switch (command.Name)
    {
      case "read":
      case "output":
      case "once":
        AddFiles(result, word, directoriesOnly: false);
        break;
      case "open":
        AddFiles(result, word, directoriesOnly: true);
        break;
      case "import":
        if (argument == 0)
          AddFiles(result, word, directoriesOnly: false);
        else
          AddObjects(result, word, viewsToo: false);
        break;
      case "schema":
      case "describe":
      case "indexes":
      case "dump":
      case "tables":
        AddObjects(result, word, viewsToo: command.Name != "dump");
        break;
      case "mode":
        if (argument == 0)
          AddWords(result, word, CommandTable.Modes, CandidateKind.Keyword);
        break;
      case "types":
      case "headers":
      case "timer":
      case "echo":
      case "bail":
        AddWords(result, word, ["on", "off"], CandidateKind.Keyword);
        break;
      case "help":
        AddWords(result, word, CommandTable.All.Where(available).Select(c => c.Name), CandidateKind.Command);
        break;
    }
    return result;
  }

  static void AddWords(Completion completion, string word, IEnumerable<string> words, CandidateKind kind)
  {
    foreach (var w in words)
    {
      if (w.StartsWith(word, StringComparison.OrdinalIgnoreCase))
        completion.Candidates.Add(new Candidate(w, kind));
    }
  }

  void AddObjects(Completion completion, string word, bool viewsToo)
  {
    foreach (var o in schema.Objects)
    {
      if ((viewsToo || !o.IsView) && o.Name.StartsWith(word, StringComparison.OrdinalIgnoreCase))
        completion.Candidates.Add(new Candidate(o.Name, o.IsView ? CandidateKind.View : CandidateKind.Table));
    }
  }

  static void AddFiles(Completion completion, string word, bool directoriesOnly)
  {
    try
    {
      var expanded = word.StartsWith('~')
          ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + word[1..]
          : word;
      var slash = Math.Max(word.LastIndexOf('/'), word.LastIndexOf(Path.DirectorySeparatorChar));
      var typedDirectory = slash >= 0 ? word[..(slash + 1)] : "";
      var expandedSlash = Math.Max(expanded.LastIndexOf('/'), expanded.LastIndexOf(Path.DirectorySeparatorChar));
      var directory = expandedSlash >= 0 ? expanded[..(expandedSlash + 1)] : ".";
      var prefix = expandedSlash >= 0 ? expanded[(expandedSlash + 1)..] : expanded;
      if (!Directory.Exists(directory))
        return;
      var entries = new DirectoryInfo(directory).EnumerateFileSystemInfos()
          .Where(e => e.Name.StartsWith(prefix, StringComparison.Ordinal) && (prefix.StartsWith('.') || !e.Name.StartsWith('.')))
          .OrderBy(e => e.Name, StringComparer.Ordinal)
          .Take(500);
      foreach (var e in entries)
      {
        var isDirectory = e is DirectoryInfo;
        if (directoriesOnly && !isDirectory)
          continue;
        completion.Candidates.Add(new Candidate(typedDirectory + e.Name + (isDirectory ? "/" : ""), isDirectory ? CandidateKind.Directory : CandidateKind.File));
      }
    }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
    {
    }
  }

  // ───────────────────────────── SQL ─────────────────────────────

  Completion CompleteSql(string input, int cursor)
  {
    var tokens = SqlScanner.Tokenize(input);
    // No completion inside strings, quoted names and comments.
    foreach (var t in tokens)
    {
      if (t.Start < cursor && (cursor < t.End || (t.Unterminated && cursor == t.End) || (t.Kind == SqlTokenKind.LineComment && cursor == t.End)) &&
          t.Kind is SqlTokenKind.String or SqlTokenKind.Blob or SqlTokenKind.QuotedName or SqlTokenKind.LineComment or SqlTokenKind.BlockComment)
        return null;
    }
    var start = cursor;
    while (start > 0 && (SqlScanner.IsWordPart(input[start - 1]) || input[start - 1] == '.'))
      --start;
    var word = input[start..cursor];
    var references = References(input, tokens);
    var dot = word.LastIndexOf('.');
    if (dot >= 0)
    {
      var qualifier = word[..dot];
      var prefix = word[(dot + 1)..];
      var completion = new Completion { Start = start + dot + 1, End = cursor };
      var target = references.TryGetValue(qualifier, out var o) ? o : schema.Find(qualifier);
      if (target != null)
      {
        foreach (var c in target.Columns)
        {
          if (c.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            completion.Candidates.Add(new Candidate(SqlScanner.QuoteName(c.Name), CandidateKind.Column));
        }
      }
      return completion;
    }

    var result = new Completion { Start = start, End = cursor };
    var previous = tokens.LastOrDefault(t => t.End <= start && !t.IsTrivia);
    var previousWord = previous.Kind == SqlTokenKind.Word && previous.Length > 0 ? input.Substring(previous.Start, previous.Length) : null;
    var lastClause = tokens.LastOrDefault(t => t.End <= start && t.Kind == SqlTokenKind.Word && ClauseKeywords.Contains(input.Substring(t.Start, t.Length)));
    var clause = lastClause.Length > 0 ? input.Substring(lastClause.Start, lastClause.Length).ToUpperInvariant() : null;
    var tableContext = (previousWord != null && TableKeywords.Contains(previousWord)) ||
        (previous.Kind == SqlTokenKind.Comma && clause is "FROM" or "JOIN");
    var lower = word.Any(char.IsLower);
    string Case(string text) => lower ? text.ToLowerInvariant() : text.ToUpperInvariant();
    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    void Add(string text, CandidateKind kind)
    {
      if (text.StartsWith(word, StringComparison.OrdinalIgnoreCase) && seen.Add(text))
        result.Candidates.Add(new Candidate(text, kind));
    }

    if (tableContext)
    {
      foreach (var o in schema.Objects)
        Add(SqlScanner.QuoteName(o.Name), o.IsView ? CandidateKind.View : CandidateKind.Table);
      if (word.Length > 0)
      {
        foreach (var f in new[] { "json_each", "json_tree", "generate_series" })
          Add(Case(f), CandidateKind.Function);
      }
      return result;
    }

    // Columns of the tables the statement names, or of every table while it names none.
    var sources = references.Values.Distinct().ToList();
    if (sources.Count == 0 && word.Length > 0)
      sources = [.. schema.Objects];
    foreach (var o in sources)
    {
      foreach (var c in o.Columns)
        Add(SqlScanner.QuoteName(c.Name), CandidateKind.Column);
    }
    foreach (var o in schema.Objects)
      Add(SqlScanner.QuoteName(o.Name), o.IsView ? CandidateKind.View : CandidateKind.Table);
    if (word.Length == 0)
      return result;
    foreach (var f in SqlScanner.Functions.Order(StringComparer.Ordinal))
      Add(Case(f), CandidateKind.Function);
    foreach (var k in SqlScanner.Keywords.Concat(SqlScanner.Constants).Order(StringComparer.Ordinal))
      Add(Case(k), CandidateKind.Keyword);
    foreach (var t in SqlScanner.Types.Order(StringComparer.Ordinal))
      Add(Case(t), CandidateKind.Type);
    return result;
  }

  /// <summary>The tables and views a statement names, by name and by alias.</summary>
  Dictionary<string, SchemaObject> References(string input, List<SqlToken> tokens)
  {
    var map = new Dictionary<string, SchemaObject>(StringComparer.OrdinalIgnoreCase);
    var significant = tokens.Where(t => !t.IsTrivia).ToList();
    for (var i = 0; i < significant.Count; ++i)
    {
      var t = significant[i];
      if (t.Kind is not (SqlTokenKind.Word or SqlTokenKind.QuotedName))
        continue;
      // A column of a qualified name is not a table.
      if (i > 0 && significant[i - 1].Kind == SqlTokenKind.Dot)
        continue;
      var name = SqlScanner.Unquote(input.Substring(t.Start, t.Length));
      var o = schema.Find(name);
      if (o == null)
        continue;
      map[name] = o;
      var next = i + 1 < significant.Count ? significant[i + 1] : default;
      if (next.Kind == SqlTokenKind.Word && input.Substring(next.Start, next.Length).Equals("AS", StringComparison.OrdinalIgnoreCase))
        next = i + 2 < significant.Count ? significant[i + 2] : default;
      if (next.Length > 0 && next.Kind is SqlTokenKind.Word or SqlTokenKind.QuotedName)
      {
        var alias = SqlScanner.Unquote(input.Substring(next.Start, next.Length));
        if (!SqlScanner.IsKeyword(alias))
          map[alias] = o;
      }
    }
    return map;
  }
}
