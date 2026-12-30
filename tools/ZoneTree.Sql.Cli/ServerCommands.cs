using System.Diagnostics;
using System.Globalization;
using ZoneTree.Sql.Client;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Cli;

/// <summary>
/// The server's dot commands: its databases, users and sessions, through the client's administration, which only an
/// administrator may use; and .use, which opens a session on another of its databases. Lists print as results, in
/// the output mode.
/// </summary>
sealed partial class Shell
{
  static readonly SqlValue OfflineState = SqlValue.Text("offline");
  static readonly SqlValue OnlineState = SqlValue.Text("online");

  void ServerCommand(string name, List<string> args)
  {
    var admin = server.Client.Admin;
    // Ctrl+C stops waiting for the server.
    var cancel = stop.Token;
    switch (name)
    {
      case "databases":
        {
          var databases = Remote.Wait(admin.ListDatabasesAsync(cancel));
          PrintList([("name", SqlType.Text), ("sessions", SqlType.Integer), ("state", SqlType.Text)],
              databases.Select(d => new[] { SqlValue.Text(d.Name), SqlValue.Integer(d.Sessions), d.IsOffline ? OfflineState : OnlineState }));
          break;
        }
      case "use":
        Use(args.FirstOrDefault());
        break;
      case "create-database":
        {
          var (names, flags) = Split(args, "--single-file");
          if (names.Count != 1)
            throw new ShellException("usage: .create-database NAME [--single-file]");
          var singleFile = flags.Contains("--single-file");
          Remote.Wait(admin.CreateDatabaseAsync(names[0], singleFile, cancel));
          Success($"Created database {theme.Paint(theme.Accent, names[0])}{(singleFile ? " in one file" : "")}" +
              theme.Paint(theme.Muted, $" {glyphs.Dot} .use {names[0]} opens it"));
          break;
        }
      case "drop-database":
        {
          var (names, _) = Split(args);
          if (names.Count != 1)
            throw new ShellException("usage: .drop-database NAME");
          Remote.Wait(admin.DropDatabaseAsync(names[0], cancel));
          Success($"Dropped database {theme.Paint(theme.Accent, names[0])}");
          if (session is RemoteSession { Database: { } current } && current.Equals(names[0], StringComparison.OrdinalIgnoreCase))
          {
            // The server ended this shell's session with its database.
            Detach();
            Note("This shell's session was on it; .use NAME opens another database.");
          }
          break;
        }
      case "users":
        {
          var users = Remote.Wait(admin.ListUsersAsync(cancel));
          // A user logs in with a password, or with a client certificate alone.
          PrintList([("name", SqlType.Text), ("admin", SqlType.Boolean), ("login", SqlType.Text), ("roles", SqlType.Text)],
              users.Select(u => new[]
              {
                SqlValue.Text(u.Name), SqlValue.Boolean(u.IsAdmin), SqlValue.Text(u.IsCertificateOnly ? "certificate" : "password"),
                SqlValue.Text(Roles(u.Roles)),
              }));
          break;
        }
      case "set-user":
        SetUser(args);
        break;
      case "remove-user":
        {
          var (names, _) = Split(args);
          if (names.Count != 1)
            throw new ShellException("usage: .remove-user NAME");
          Remote.Wait(admin.RemoveUserAsync(names[0], cancel));
          Success($"Removed user {theme.Paint(theme.Accent, names[0])}; its sessions ended");
          break;
        }
      case "verifier":
        Verifier(args);
        break;
      case "sessions":
        Sessions();
        break;
      case "kill":
        {
          if (args.Count != 1 || !long.TryParse(args[0], NumberStyles.None, CultureInfo.InvariantCulture, out var id))
            throw new ShellException("usage: .kill ID, an id .sessions lists");
          if (session is RemoteSession own && own.Id == id)
            throw new ShellException($"session {id} is this shell's own; .exit ends it");
          Remote.Wait(admin.KillSessionAsync(id, cancel));
          Success($"Ended session {id}");
          break;
        }
      case "drain":
        Drain(args.FirstOrDefault());
        break;
    }
  }

  /// <summary>A command's words and its options, which must be among <paramref name="known"/>.</summary>
  static (List<string> Words, HashSet<string> Options) Split(List<string> args, params string[] known)
  {
    var words = new List<string>();
    var options = new HashSet<string>(StringComparer.Ordinal);
    foreach (var arg in args)
    {
      if (!arg.StartsWith("--", StringComparison.Ordinal))
        words.Add(arg);
      else if (known.Contains(arg))
        options.Add(arg);
      else
        throw new ShellException($"unknown option {arg}" + (known.Length > 0 ? $"; the options are {string.Join(", ", known)}" : ""));
    }
    return (words, options);
  }

  /// <summary>Rows the shell made, printed as a statement's are: in the output mode, to the output file.</summary>
  void PrintList(IReadOnlyList<(string Name, SqlType Type)> columns, IEnumerable<SqlValue[]> rows)
  {
    using var statement = new RowsStatement(columns, rows.ToList());
    var start = Stopwatch.GetTimestamp();
    PrintRows(statement, statement.Step(), "", null, start);
  }

  static string RoleName(ZoneTreeSqlClientRole role) => role switch
  {
    ZoneTreeSqlClientRole.Read => "read",
    ZoneTreeSqlClientRole.Write => "write",
    ZoneTreeSqlClientRole.Owner => "owner",
    _ => "none",
  };

  /// <summary>A user's roles as .set-user takes them: shop=write, *=read.</summary>
  static string Roles(IReadOnlyDictionary<string, ZoneTreeSqlClientRole> roles) =>
      string.Join(", ", roles.OrderBy(r => r.Key, StringComparer.OrdinalIgnoreCase).Select(r => $"{r.Key}={RoleName(r.Value)}"));

  /// <summary>Opens a session on a database of the server, then ends the one the shell had; alone, on the same database again.</summary>
  void Use(string name)
  {
    if (name == null && session is not RemoteSession)
      throw new ShellException("usage: .use DATABASE; .databases lists them");
    name ??= ((RemoteSession)session).Database;
    var next = OpenRemote(server, name);
    CloseSession();
    session = next;
    schema.Invalidate();
    if (decorate)
      OpenedMessage();
  }

  /// <summary>The server ended the shell's session: the shell stays connected, without a database.</summary>
  void Detach()
  {
    CloseSession();
    session = new NoDatabaseSession();
    schema.Invalidate();
  }

  void SetUser(List<string> args)
  {
    string name = null;
    var isAdmin = false;
    var keepPassword = false;
    var certificate = false;
    var roles = new Dictionary<string, ZoneTreeSqlClientRole>(StringComparer.OrdinalIgnoreCase);
    for (var i = 0; i < args.Count; ++i)
    {
      switch (args[i])
      {
        case "--admin":
          isAdmin = true;
          break;
        case "--keep-password":
          keepPassword = true;
          break;
        case "--certificate":
          certificate = true;
          break;
        case "--role":
          {
            // --role a=read b=write, or --role a=read --role b=write.
            var any = false;
            while (i + 1 < args.Count && !args[i + 1].StartsWith("--", StringComparison.Ordinal) && args[i + 1].Contains('='))
            {
              var (database, role) = ParseRole(args[++i]);
              roles[database] = role;
              any = true;
            }
            if (!any)
              throw new ShellException("--role takes DATABASE=read|write|owner; * is every database");
            break;
          }
        default:
          if (args[i].StartsWith("--", StringComparison.Ordinal))
            throw new ShellException($"unknown option {args[i]}; the options are --admin, --role DATABASE=ROLE, --keep-password and --certificate");
          if (name != null)
            throw new ShellException(SetUserUsage);
          name = args[i];
          break;
      }
    }
    if (name == null)
      throw new ShellException(SetUserUsage);
    if (certificate && keepPassword)
      throw new ShellException("--certificate leaves the user without a password, and --keep-password keeps it: give one of them");
    if (certificate)
      Remote.Wait(server.Client.Admin.SetCertificateUserAsync(name, isAdmin, roles, stop.Token));
    else
      Remote.Wait(server.Client.Admin.SetUserAsync(name, keepPassword ? null : NewPassword(name), isAdmin, roles, stop.Token));
    var what = new List<string>();
    if (isAdmin)
      what.Add("administrator");
    if (roles.Count > 0)
      what.Add(Roles(roles));
    if (what.Count == 0)
      what.Add("no roles");
    if (keepPassword)
      what.Add("password kept");
    if (certificate)
      what.Add("logs in with a client certificate that names it");
    Success($"Set user {theme.Paint(theme.Accent, name)}" + theme.Paint(theme.Muted, $" {glyphs.Dot} {string.Join($" {glyphs.Dot} ", what)}"));
  }

  const string SetUserUsage = "usage: .set-user NAME [--admin] [--role DATABASE=read|write|owner ...] [--keep-password | --certificate]";

  static (string Database, ZoneTreeSqlClientRole Role) ParseRole(string text)
  {
    var equals = text.LastIndexOf('=');
    var database = text[..equals];
    var role = text[(equals + 1)..].ToLowerInvariant() switch
    {
      "read" => ZoneTreeSqlClientRole.Read,
      "write" => ZoneTreeSqlClientRole.Write,
      "owner" => ZoneTreeSqlClientRole.Owner,
      _ => throw new ShellException($"{text}: a role is read, write or owner"),
    };
    if (database.Length == 0)
      throw new ShellException($"{text}: name the database, or * for every database");
    return (database, role);
  }

  /// <summary>A new password, typed twice without showing it.</summary>
  string NewPassword(string user)
  {
    if (console.ReadPassword == null)
      throw new ShellException(".set-user asks for the new password, which needs a terminal; --keep-password changes the rest only");
    stdout.Flush();
    var password = console.ReadPassword($"New password for {user}: ") ?? throw new ShellException("cancelled; the user is unchanged");
    if (password.Length == 0)
      throw new ShellException("a password cannot be empty; the user is unchanged");
    var again = console.ReadPassword("Type it again: ") ?? throw new ShellException("cancelled; the user is unchanged");
    if (again != password)
      throw new ShellException("the passwords differ; the user is unchanged");
    return password;
  }

  /// <summary>
  /// Prints the SCRAM-SHA-256 verifier of a password typed twice, which SQL's CREATE USER and ALTER USER take as
  /// PASSWORD: the password stays in the shell, and the server keeps the verifier.
  /// </summary>
  void Verifier(List<string> args)
  {
    var (names, _) = Split(args);
    if (names.Count > 1)
      throw new ShellException("usage: .verifier [USER]");
    if (console.ReadPassword == null)
      throw new ShellException(".verifier asks for the password, which needs a terminal");
    stdout.Flush();
    var password = console.ReadPassword(names.Count == 1 ? $"Password for {names[0]}: " : "Password: ") ?? throw new ShellException("cancelled");
    if (password.Length == 0)
      throw new ShellException("a password cannot be empty");
    if (console.ReadPassword("Type it again: ") != password)
      throw new ShellException("the passwords differ");
    stdout.WriteLine(ZoneTreeSqlClientAdmin.CreatePasswordVerifier(password));
    var user = names.Count == 1 ? names[0] : "NAME";
    Note($"CREATE USER {user} PASSWORD '...' or ALTER USER {user} PASSWORD '...' takes it; it lets nobody log in, but keep it as secret as a password's hash.");
  }

  void Sessions()
  {
    var sessions = Remote.Wait(server.Client.Admin.ListSessionsAsync(stop.Token));
    static SqlValue Text(string text) => text == null ? SqlValue.NullOf(SqlType.Text) : SqlValue.Text(text);
    string State(ZoneTreeSqlClientSessionInfo s)
    {
      var parts = new List<string>();
      parts.Add(s.StatementDuration is { } running ? "running " + Terminal.FormatElapsed(running) : "idle");
      if (s.TransactionAge is { } transaction)
        parts.Add("in a transaction " + Terminal.FormatElapsed(transaction));
      if (s.ReadOnly)
        parts.Add("read-only");
      return string.Join(", ", parts);
    }
    // A narrow terminal hides middle columns first: those that matter least are there.
    PrintList(
    [
      ("id", SqlType.Integer), ("user", SqlType.Text), ("database", SqlType.Text), ("application", SqlType.Text), ("client", SqlType.Text),
      ("age", SqlType.Text), ("cursors", SqlType.Integer), ("state", SqlType.Text), ("statement", SqlType.Text),
    ], sessions.Select(s => new[]
    {
      SqlValue.Integer(s.Id), Text(s.User), Text(s.Database), Text(s.ApplicationName), Text(s.ClientAddress),
      SqlValue.Text(Terminal.FormatElapsed(s.Age)), SqlValue.Integer(s.OpenCursors), SqlValue.Text(State(s)), Text(s.Statement),
    }));
    if (session is RemoteSession own)
      Note($"This shell's session is {own.Id}.");
  }

  void Drain(string argument)
  {
    var seconds = 0.0;
    if (argument != null && (!double.TryParse(argument, NumberStyles.Float, CultureInfo.InvariantCulture, out seconds) || seconds < 0))
      throw new ShellException("usage: .drain [SECONDS], how long running work may take before it is rolled back; the server's own timeout by default");
    // A drain waits for open transactions, and this shell waits for the drain.
    if (session.InTransaction)
      throw new ShellException("this shell's transaction is open, and the drain would wait for it; COMMIT or ROLLBACK first");
    var watch = Stopwatch.StartNew();
    int? interrupted;
    using (LiveStatus.Start(stdout, theme, glyphs, decorate, elapsed =>
        theme.Paint(theme.Muted, $"Draining {glyphs.Dot} {Terminal.FormatElapsed(elapsed)} {glyphs.Dot} Ctrl+C stops waiting")))
      interrupted = Remote.Wait(server.Client.Admin.DrainAsync(TimeSpan.FromSeconds(seconds), stop.Token));
    // The drain ended every session, this shell's too.
    Detach();
    var rolledBack = interrupted is > 0 ? $" {glyphs.Dot} {Terminal.Count(interrupted.Value, "session")} interrupted and rolled back" : "";
    Success("The server drained: its sessions ended, and it takes no more connections" +
        theme.Paint(theme.Muted, $"{rolledBack} {glyphs.Dot} {Terminal.FormatElapsed(watch.Elapsed)}"));
  }
}
