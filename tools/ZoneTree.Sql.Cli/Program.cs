using System.Text;
using ZoneTree.Sql;
using ZoneTree.Sql.Cli;

Terminal.Initialize();
var utf8 = new UTF8Encoding(false);
var stdout = TextWriter.Synchronized(new StreamWriter(Console.OpenStandardOutput(), utf8, 1 << 16) { AutoFlush = false });
var stderr = TextWriter.Synchronized(new StreamWriter(Console.OpenStandardError(), utf8) { AutoFlush = true });

ShellOptions options;
try
{
  options = Arguments.Parse(args, out var action);
  if (action == Arguments.Action.Help)
  {
    stdout.Write(Arguments.Help(Terminal.WantsColors(Console.IsOutputRedirected) ? Theme.Colored : Theme.Plain));
    stdout.Flush();
    return 0;
  }
  if (action == Arguments.Action.Version)
  {
    stdout.Write($"ztsql {typeof(ZoneTreeSqlDatabase).Assembly.GetName().Version?.ToString(3)}\n");
    stdout.Flush();
    return 0;
  }
}
catch (ShellException e)
{
  var t = Terminal.WantsColors(Console.IsErrorRedirected) ? Theme.Colored : Theme.Plain;
  stderr.Write(t.Paint(t.Error, "ztsql: " + e.Message) + "\n" + t.Paint(t.Muted, "Run ztsql --help for usage.") + "\n");
  return 2;
}

var console = new ShellConsole
{
  Out = stdout,
  Error = stderr,
  In = Console.IsInputRedirected ? new StreamReader(Console.OpenStandardInput(), utf8) : Console.In,
  InIsTerminal = !Console.IsInputRedirected,
  OutIsTerminal = !Console.IsOutputRedirected,
  ErrorIsTerminal = !Console.IsErrorRedirected,
  ReadPassword = Console.IsInputRedirected ? null : prompt => Terminal.ReadSecret(prompt, stderr),
};
var exitCode = Run(options, console);
if (options.MemoryStats)
{
  // Count every managed thread through database close, before the diagnostic GC.
  var allocated = GC.GetTotalAllocatedBytes(precise: true);
  var live = GC.GetTotalMemory(forceFullCollection: true);
  stderr.WriteLine(FormattableString.Invariant($"ztsql managed bytes allocated={allocated} live_after_gc={live}"));
}
return exitCode;

static int Run(ShellOptions options, ShellConsole console)
{
  using var shell = new Shell(options, console);
  try
  {
    shell.Open();
  }
  catch (Exception e) when (e is ShellException or ZoneTreeSqlException or IOException or UnauthorizedAccessException)
  {
    var t = Terminal.WantsColors(Console.IsErrorRedirected) ? Theme.Colored : Theme.Plain;
    console.Error.Write(t.Paint(t.Error, "ztsql: " + e.Message) + "\n");
    return 1;
  }
  return shell.Run();
}

namespace ZoneTree.Sql.Cli
{
  static class Arguments
  {
    public enum Action
    {
      Run,
      Help,
      Version,
    }

    static readonly HashSet<string> SqlWords = new(StringComparer.OrdinalIgnoreCase)
    {
      "SELECT", "INSERT", "UPDATE", "DELETE", "CREATE", "DROP", "ALTER", "WITH", "VALUES", "PRAGMA", "EXPLAIN", "BEGIN", "REPLACE",
    };

    public static ShellOptions Parse(string[] args, out Action action)
    {
      action = Action.Run;
      var options = new ShellOptions();
      var memory = false;
      var positional = new List<string>();
      string Value(ref int i, string name) =>
          i + 1 < args.Length ? args[++i] : throw new ShellException($"{name} needs a value");
      for (var i = 0; i < args.Length; ++i)
      {
        var arg = args[i];
        switch (arg)
        {
          case "-h":
          case "--help":
          case "-?":
            action = Action.Help;
            return options;
          case "-v":
          case "--version":
            action = Action.Version;
            return options;
          case "-c":
          case "--command":
            options.Scripts.Add((false, Value(ref i, arg)));
            break;
          case "-f":
          case "--file":
            options.Scripts.Add((true, Value(ref i, arg)));
            break;
          case "-i":
          case "--interactive":
            options.Interactive = true;
            break;
          case "-m":
          case "--mode":
            {
              var mode = Value(ref i, arg);
              options.Mode = Shell.ParseMode(mode) ?? throw new ShellException($"unknown mode {mode}; modes are {string.Join(", ", CommandTable.Modes)}");
              break;
            }
          case "--csv":
          case "--tsv":
          case "--json":
          case "--jsonl":
          case "--markdown":
          case "--line":
          case "--table":
            options.Mode = Shell.ParseMode(arg[2..]);
            break;
          case "-r":
          case "--readonly":
          case "--read-only":
            options.ReadOnly = true;
            break;
          case "--memory":
            memory = true;
            break;
          case "--memory-stats":
            options.MemoryStats = true;
            break;
          case "--server":
            {
              if (options.Server != null)
                throw new ShellException("give one server");
              options.Server = ServerAddress.FromConnectionString(Value(ref i, arg));
              break;
            }
          case "--sync":
          case "--synchronous":
            {
              var value = Value(ref i, arg).ToLowerInvariant();
              options.Synchronous = value switch
              {
                "off" => SynchronousMode.Off,
                "normal" => SynchronousMode.Normal,
                "full" => SynchronousMode.Full,
                _ => throw new ShellException($"--sync takes off, normal or full, not {value}"),
              };
              break;
            }
          case "--bail":
            options.Bail = true;
            break;
          case "--no-header":
          case "--noheader":
            options.NoHeader = true;
            break;
          case "--color":
            options.Colors = true;
            break;
          case "--no-color":
            options.Colors = false;
            break;
          case "--ascii":
            options.Ascii = true;
            break;
          case "-q":
          case "--quiet":
            options.Quiet = true;
            break;
          case "--":
            positional.AddRange(args[(i + 1)..]);
            i = args.Length;
            break;
          default:
            if (arg.StartsWith('-') && arg.Length > 1)
              throw new ShellException($"unknown option {arg}");
            positional.Add(arg);
            break;
        }
      }
      if (positional.Count > 0 && ServerAddress.IsAddress(positional[0]))
      {
        if (options.Server != null)
          throw new ShellException("give one server: an address or --server");
        options.Server = ServerAddress.Parse(positional[0]);
        positional.RemoveAt(0);
      }
      if (options.Server != null && memory)
        throw new ShellException("--memory opens a database in this process; it does not go with a server");
      if (!memory && options.Server == null && positional.Count > 0)
      {
        var first = positional[0];
        if (first == ":memory:")
        {
          positional.RemoveAt(0);
        }
        else
        {
          // `ztsql "SELECT 1"` would make a directory named after the query: say what was meant instead.
          var word = first.TrimStart().Split([' ', '\t', '\n', ';', '('], 2)[0];
          if (SqlWords.Contains(word) && first.Trim().Contains(' ') && !Directory.Exists(first))
            throw new ShellException($"the first argument is the database directory, and \"{Shorten(first)}\" looks like SQL; for an in-memory database use: ztsql --memory \"{Shorten(first)}\"");
          options.Directory = first;
          positional.RemoveAt(0);
        }
      }
      options.Scripts.InsertRange(0, positional.Select(p => (false, p)));
      return options;
    }

    static string Shorten(string text) => text.Length > 40 ? text[..40] + "…" : text;

    public static string Help(Theme t)
    {
      string H(string text) => t.Paint(t.Header, text);
      string A(string text) => t.Paint(t.Accent, text);
      string M(string text) => t.Paint(t.Muted, text);
      return $"""
        {t.Paint(t.Prompt, "ztsql")} {M("— an interactive shell for ZoneTree.Sql databases")}

        {H("Usage")}
          ztsql [options] [DIRECTORY] [SQL...]
          ztsql [options] zt://[USER@]HOST[:PORT][/DATABASE] [SQL...]
          ztsql [options] zt+unix://[USER@]/PATH/TO/SOCKET?database=NAME [SQL...]
          ztsql [options] --server CONNECTION-STRING [SQL...]

          Opens the database in DIRECTORY, creating it when the directory is new or empty,
          and starts the shell. SQL arguments run and exit. Without DIRECTORY the database
          lives in memory. With a server's address, the shell runs on a database of a
          ZoneTree.Sql server (port 9663 by default); a USER's password comes from
          ZTSQL_PASSWORD, or the shell asks for it. Addresses take connection string keys
          as a query, such as ?tls=VerifyFull&tlsrootcertificate=ca.pem.

        {H("Options")}
          {A("-c, --command SQL")}    Run SQL or a dot command, then exit; repeatable
          {A("-f, --file FILE")}      Run a script of SQL and dot commands; - reads standard input
          {A("-i, --interactive")}    Start the shell after -c and -f
          {A("-m, --mode MODE")}      table ascii markdown csv tsv json jsonl line list insert
          {A("--csv, --json, ...")}   Shortcuts for --mode
          {A("-r, --readonly")}       Open the database read-only
          {A("--memory")}             Use an in-memory database
          {A("--memory-stats")}       Report managed allocation and live bytes after a final GC on stderr
          {A("--server STRING")}      Connect to a server: Server=HOST;Database=NAME;User=NAME;Tls=MODE
          {A("--sync MODE")}          Commit durability: off, normal (default) or full
          {A("--bail")}               Stop at the first error
          {A("--no-header")}          CSV, TSV and list output without column names
          {A("--color, --no-color")}  Force colors on or off; NO_COLOR is honored
          {A("--ascii")}              Draw tables and symbols with ASCII only
          {A("-q, --quiet")}          No banner, status lines or timings
          {A("-v, --version")}        Show the version
          {A("-h, --help")}           Show this help

        {H("Examples")}
          ztsql ./shop                                  {M("Start the shell on ./shop")}
          ztsql ./shop "SELECT * FROM orders LIMIT 5"   {M("Run a query and exit")}
          ztsql ./shop -f schema.sql                    {M("Run a script")}
          ztsql ./shop --csv "SELECT * FROM orders" > orders.csv
          ztsql ./shop -c ".import orders.csv"          {M("Load a CSV file into a new table")}
          ztsql ./shop -c .dump > shop.sql              {M("Back up as SQL")}
          ztsql zt://admin@db.example.com/shop          {M("Start the shell on a server's database")}
          ztsql zt+unix://admin@/run/ztsqld/ztsqld.sock {M("Administer a local server: .databases, .users")}

        In the shell, .help lists the commands and keys.

        """;
    }
  }
}
