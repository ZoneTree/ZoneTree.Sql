using System.Globalization;
using System.Security.Cryptography;
using ZoneTree.Sql.Client;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Cli;

/// <summary>
/// Server addresses: <c>zt://[USER@]HOST[:PORT][/DATABASE]</c>, <c>zt+unix://[USER@]/PATH/TO/SOCKET?database=NAME</c>,
/// and the client's connection strings. A query string sets connection string keys, as <c>?tls=VerifyCA</c>. On Windows
/// a socket's path is a drive's, as <c>zt+unix://[USER@]C:\PATH\TO\SOCKET?database=NAME</c>.
/// </summary>
static class ServerAddress
{
  const string Scheme = "zt://";

  const string UnixScheme = "zt+unix://";

  public static bool IsAddress(string text) =>
      text.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase) || text.StartsWith(UnixScheme, StringComparison.OrdinalIgnoreCase);

  /// <summary>The client options of an address; errors are ShellExceptions that say what is wrong.</summary>
  public static ZoneTreeSqlClientOptions Parse(string url)
  {
    var unix = url.StartsWith(UnixScheme, StringComparison.OrdinalIgnoreCase);
    var rest = url[(unix ? UnixScheme : Scheme).Length..];
    var builder = new ZoneTreeSqlClientConnectionStringBuilder();
    string query = null;
    var question = rest.IndexOf('?');
    if (question >= 0)
    {
      query = rest[(question + 1)..];
      rest = rest[..question];
    }
    // A Windows socket's path, C:\ or C:/, starts where a Unix path's slash would.
    var drive = unix ? WindowsDrive(rest) : -1;
    var slash = drive >= 0 ? drive : rest.IndexOf('/');
    var authority = slash < 0 ? rest : rest[..slash];
    var path = slash < 0 ? "" : rest[slash..];
    var at = authority.LastIndexOf('@');
    if (at >= 0)
    {
      var user = authority[..at];
      if (user.Contains(':'))
        throw new ShellException($"{Redact(url)}: an address takes no password; ztsql reads it from ZTSQL_PASSWORD, or asks for it");
      if (user.Length > 0)
        builder.User = Decode(user);
      authority = authority[(at + 1)..];
    }
    if (unix)
    {
      if (authority.Length > 0 || path.Length <= 1)
        throw new ShellException($"{url}: a Unix socket's address is zt+unix://[USER@]/PATH/TO/SOCKET?database=NAME");
      builder.UnixSocket = Decode(path);
    }
    else
    {
      var host = authority;
      string port = null;
      if (host.StartsWith('['))
      {
        var close = host.IndexOf(']');
        if (close < 0 || (close + 1 < host.Length && host[close + 1] != ':'))
          throw new ShellException($"{url}: an IPv6 address goes in brackets, as zt://[::1]:9663/shop");
        if (close + 1 < host.Length)
          port = host[(close + 2)..];
        host = host[1..close];
      }
      else
      {
        var colon = host.LastIndexOf(':');
        if (colon >= 0)
        {
          port = host[(colon + 1)..];
          host = host[..colon];
        }
      }
      if (host.Length == 0)
        throw new ShellException($"{url}: the address has no host; for example zt://localhost/shop");
      // The connection string reads host:port, so an IPv6 address keeps its brackets.
      builder.Server = host.Contains(':') ? $"[{host}]" : Decode(host);
      if (port != null)
      {
        if (!int.TryParse(port, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number is < 1 or > 65535)
          throw new ShellException($"{url}: {port} is not a port");
        builder.Port = number;
      }
      var database = Decode(path.TrimStart('/'));
      if (database.Length > 0)
        builder.Database = database;
    }
    if (query != null)
    {
      foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
      {
        var equals = pair.IndexOf('=');
        var key = Decode(equals < 0 ? pair : pair[..equals]);
        var value = equals < 0 ? "true" : Decode(pair[(equals + 1)..]);
        if (key.Replace(" ", "", StringComparison.Ordinal).ToLowerInvariant() is "password" or "pwd")
          throw new ShellException($"{Redact(url)}: an address takes no password; ztsql reads it from ZTSQL_PASSWORD, or asks for it");
        try
        {
          builder[key] = value;
        }
        catch (ArgumentException e)
        {
          throw new ShellException($"{url}: {Message(e)}");
        }
      }
    }
    return Options(builder, url);
  }

  /// <summary>The client options of a connection string, as ZoneTreeSqlClientOptions.Parse reads it.</summary>
  public static ZoneTreeSqlClientOptions FromConnectionString(string connectionString)
  {
    ZoneTreeSqlClientConnectionStringBuilder builder;
    try
    {
      builder = new ZoneTreeSqlClientConnectionStringBuilder(connectionString);
    }
    catch (ArgumentException e)
    {
      throw new ShellException($"--server: {Message(e)}");
    }
    return Options(builder, "--server");
  }

  static ZoneTreeSqlClientOptions Options(ZoneTreeSqlClientConnectionStringBuilder builder, string what)
  {
    try
    {
      return builder.ToOptions();
    }
    catch (ArgumentException e)
    {
      throw new ShellException($"{what}: {Message(e)}");
    }
    catch (Exception e) when (e is CryptographicException or IOException or UnauthorizedAccessException)
    {
      throw new ShellException($"{what}: cannot read the TLS root certificate {builder.TlsRootCertificate}: {e.Message}");
    }
  }

  static string Decode(string text) => Uri.UnescapeDataString(text);

  /// <summary>
  /// Where a Windows path (C:\ or C:/) starts in a zt+unix:// address's rest, or -1: at the start or after the user's
  /// @. A user name holds no colon, so the first colon is the drive's.
  /// </summary>
  static int WindowsDrive(string rest)
  {
    var colon = rest.IndexOf(':');
    var start = colon - 1;
    var drive = start >= 0 && char.IsAsciiLetter(rest[start]) && (start == 0 || rest[start - 1] == '@');
    return drive && colon + 1 < rest.Length && (rest[colon + 1] is '\\' or '/') ? start : -1;
  }

  /// <summary>An argument error's message, without the parameter it names: people gave a key, not a parameter.</summary>
  static string Message(ArgumentException e) =>
      e.ParamName != null ? e.Message.Replace($" (Parameter '{e.ParamName}')", "", StringComparison.Ordinal) : e.Message;

  /// <summary>An address with its password, if it has one, left out.</summary>
  static string Redact(string url)
  {
    var at = url.LastIndexOf('@');
    var colon = url.IndexOf(':', url.IndexOf("//", StringComparison.Ordinal) + 2);
    return at > 0 && colon > 0 && colon < at ? url[..colon] + url[at..] : url.Split('?')[0];
  }

  /// <summary>Where the server is: host:port, or the socket's path.</summary>
  public static string Where(ZoneTreeSqlClientOptions options) =>
      !string.IsNullOrEmpty(options.UnixSocket)
          ? options.UnixSocket
          : (options.Host.Contains(':') ? $"[{options.Host}]" : options.Host) + ":" + options.Port.ToString(CultureInfo.InvariantCulture);

  /// <summary>The address of a database on the server, as zt:// or zt+unix:// writes it, without a password.</summary>
  public static string Url(ZoneTreeSqlClientOptions options, string database)
  {
    var user = string.IsNullOrEmpty(options.User) ? "" : Uri.EscapeDataString(options.User) + "@";
    if (!string.IsNullOrEmpty(options.UnixSocket))
      return UnixScheme + user + options.UnixSocket + (database != null ? "?database=" + Uri.EscapeDataString(database) : "");
    return Scheme + user + Where(options) + (database != null ? "/" + Uri.EscapeDataString(database) : "");
  }
}

/// <summary>Waits for the client's asynchronous work: the shell runs one thing at a time, and the client needs no waiting thread.</summary>
static class Remote
{
  public static T Wait<T>(ValueTask<T> task)
  {
    if (task.IsCompletedSuccessfully)
      return task.Result;
    try
    {
      return task.AsTask().GetAwaiter().GetResult();
    }
    catch (OperationCanceledException e)
    {
      throw Interrupted(e);
    }
  }

  public static void Wait(ValueTask task)
  {
    if (task.IsCompletedSuccessfully)
      return;
    try
    {
      task.AsTask().GetAwaiter().GetResult();
    }
    catch (OperationCanceledException e)
    {
      throw Interrupted(e);
    }
  }

  /// <summary>Work that Ctrl+C cancelled fails as an interrupted embedded statement does.</summary>
  public static ZoneTreeSqlException Interrupted(Exception inner = null) => new(ZoneTreeSqlErrorCode.Interrupt, "interrupted", inner);
}

/// <summary>A connection to a server: the client, which carries the shell's session and the administration.</summary>
sealed class RemoteServer : IDisposable
{
  RemoteServer(ZoneTreeSqlClient client) => Client = client;

  public ZoneTreeSqlClient Client { get; }

  public ZoneTreeSqlClientOptions Options => Client.Options;

  public static RemoteServer Connect(ZoneTreeSqlClientOptions options) => new(Remote.Wait(ZoneTreeSqlClient.ConnectAsync(options)));

  /// <summary>Opens a session on a database; null names the server's default database.</summary>
  public RemoteSession Open(string database, bool readOnly) =>
      new(Remote.Wait(Client.OpenSessionAsync(database, readOnly)), database);

  public void Dispose() => Remote.Wait(Client.DisposeAsync());
}

/// <summary>A session of a server's, which the shell uses as it uses an embedded one.</summary>
sealed class RemoteSession(ZoneTreeSqlClientSession session, string database) : ShellSession
{
  CancellationTokenSource interrupt = new();

  /// <summary>The database the session opened, as it was named; null for the server's default database.</summary>
  public string Database => database;

  /// <summary>The session's id on the server, as .sessions lists it.</summary>
  public long Id => session.Id;

  /// <summary>
  /// The cancellation of work that starts now. Ctrl+C that came while nothing ran is not for it, as an embedded
  /// session's interrupt is not: the cancelled source is replaced.
  /// </summary>
  internal CancellationToken Start()
  {
    var source = interrupt;
    if (source.IsCancellationRequested)
      Volatile.Write(ref interrupt, source = new CancellationTokenSource());
    return source.Token;
  }

  /// <summary>The cancellation of the work running.</summary>
  internal CancellationToken Token => Volatile.Read(ref interrupt).Token;

  public override ShellStatement Prepare(string sql) => new RemoteStatement(this, session.Prepare(sql));

  /// <summary>The shell gives statements one at a time; a text of several runs as one, each statement's rows in turn.</summary>
  public override List<ShellStatement> PrepareScript(string sql) => [Prepare(sql)];

  public override List<(string Name, string DeclaredType)> Columns(string query)
  {
    // A server's statement knows its columns once it ran; the query runs without rows.
    using var statement = Prepare(query + " LIMIT 0");
    statement.Step();
    var columns = new List<(string, string)>(statement.ColumnCount);
    for (var c = 0; c < statement.ColumnCount; ++c)
      columns.Add((statement.GetName(c), statement.GetDeclaredType(c)));
    return columns;
  }

  public override RowInserter PrepareInsert(string sql) => new Inserter(this, session, sql);

  public override void Execute(string sql)
  {
    var statement = session.Prepare(sql);
    try
    {
      Remote.Wait(statement.ExecuteAsync(Start()));
    }
    finally
    {
      Remote.Wait(statement.DisposeAsync());
    }
  }

  public override void BeginTransaction() => Remote.Wait(session.BeginTransactionAsync(Start()));

  public override void Commit() => Remote.Wait(session.CommitAsync(Start()));

  public override void Rollback() => Remote.Wait(session.RollbackAsync(Start()));

  public override long Changes => session.Changes;

  public override bool InTransaction => session.InTransaction;

  /// <summary>Asked of the server: the user's role or PRAGMA query_only may make the session read-only.</summary>
  public override bool ReadOnly
  {
    get
    {
      using var statement = Prepare("PRAGMA query_only");
      return statement.Step() && statement.GetInt64(0) != 0;
    }
  }

  public override void Interrupt() => Volatile.Read(ref interrupt).Cancel();

  /// <summary>Ends the session on the server, which rolls back its open transaction.</summary>
  public override void Dispose() => Remote.Wait(session.DisposeAsync());

  /// <summary>
  /// Inserts rows in batches, each one round trip with the values of up to <see cref="BatchRows"/> rows or about
  /// <see cref="BatchBytes"/> of them. The statements of a batch share one text, so the server prepares it once.
  /// </summary>
  sealed class Inserter(RemoteSession owner, ZoneTreeSqlClientSession session, string sql) : RowInserter
  {
    const int BatchRows = 4096;

    const int BatchBytes = 1 << 20;

    readonly List<ZoneTreeSqlClientStatement> rows = [];

    readonly ZoneTreeSqlClientStatementBatch batch = session.CreateBatch();

    int count;

    long bytes;

    int firstLine;

    int lastLine;

    ZoneTreeSqlClientStatement Row()
    {
      if (count == rows.Count)
        rows.Add(session.Prepare(sql));
      return rows[count];
    }

    public override void Bind(int index, object value)
    {
      Row().Bind(index, value);
      bytes += value is byte[] blob ? blob.Length : 16;
    }

    public override void Bind(int index, string value)
    {
      Row().Bind(index, value);
      bytes += value.Length;
    }

    public override void BindNull(int index)
    {
      Row().BindNull(index);
      ++bytes;
    }

    public override void Add(int line)
    {
      Row();
      if (count == 0)
        firstLine = line;
      lastLine = line;
      ++count;
      if (count == BatchRows || bytes >= BatchBytes)
        Flush();
    }

    public override void Flush()
    {
      if (count == 0)
        return;
      if (batch.Statements.Count != count)
      {
        batch.Clear();
        for (var i = 0; i < count; ++i)
          batch.Add(rows[i]);
      }
      try
      {
        Remote.Wait(batch.ExecuteAsync(owner.Start()));
      }
      catch (ZoneTreeSqlException e) when (e.Code is not (ZoneTreeSqlErrorCode.Interrupt or ZoneTreeSqlErrorCode.Connection))
      {
        // A batch's error does not say which of its rows failed.
        throw new ShellException((firstLine == lastLine ? $"line {firstLine}: " : $"lines {firstLine}-{lastLine}: ") + e.Message);
      }
      count = 0;
      bytes = 0;
    }

    public override void Dispose()
    {
    }
  }
}

sealed class RemoteStatement(RemoteSession owner, ZoneTreeSqlClientStatement statement) : ShellStatement
{
  bool started;

  public override bool Step()
  {
    var token = started ? owner.Token : owner.Start();
    started = true;
    // Rows of a batch are already here, so Ctrl+C stops at the next one, not at the next batch.
    if (token.IsCancellationRequested)
      throw Remote.Interrupted();
    var step = statement.StepAsync(token);
    return step.IsCompletedSuccessfully ? step.Result : Remote.Wait(step);
  }

  public override int ColumnCount => statement.ColumnCount;

  public override string GetName(int column) => statement.GetName(column);

  public override string GetDeclaredType(int column) => statement.GetDeclaredType(column);

  public override SqlType GetColumnType(int column) => statement.GetColumnType(column);

  public override SqlValue GetValue(int column) => statement.GetValue(column);

  public override bool IsNull(int column) => statement.IsNull(column);

  public override long GetInt64(int column) => statement.GetInt64(column);

  public override string GetString(int column) => statement.GetString(column);

  /// <summary>Ends the execution: a cursor the server holds open for it closes.</summary>
  public override void Dispose() => Remote.Wait(statement.DisposeAsync());
}

/// <summary>A connection to a server without a database open: SQL fails, and the server's commands work.</summary>
sealed class NoDatabaseSession : ShellSession
{
  static ZoneTreeSqlException None() =>
      new(ZoneTreeSqlErrorCode.CantOpen, "no database is open: .use NAME opens one, and .databases lists them");

  public override ShellStatement Prepare(string sql) => throw None();

  public override List<ShellStatement> PrepareScript(string sql) => throw None();

  public override List<(string Name, string DeclaredType)> Columns(string query) => throw None();

  public override RowInserter PrepareInsert(string sql) => throw None();

  public override void Execute(string sql) => throw None();

  public override void BeginTransaction() => throw None();

  public override void Commit() => throw None();

  public override void Rollback() => throw None();

  public override long Changes => 0;

  public override bool InTransaction => false;

  public override bool ReadOnly => false;

  public override void Interrupt()
  {
  }

  public override void Dispose()
  {
  }
}
