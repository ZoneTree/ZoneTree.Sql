using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>
/// The administration statements reach the session's host with their arguments, synchronously and asynchronously;
/// they fail without a host, and in a transaction; the statement's interrupt, timeout and async token cancel them.
/// </summary>
public sealed class AdministrationStatementTests : SqlTestBase
{
  RecordingHost host;

  [SetUp]
  public void SetHost()
  {
    host = new RecordingHost();
    Session.Administration = host;
  }

  [Test]
  public void EachStatementCallsItsHostMethodWithItsArguments()
  {
    var statements = new (string Sql, string Call)[]
    {
      ("CREATE DATABASE shop", "CreateDatabase(shop, False, False)"),
      ("CREATE DATABASE IF NOT EXISTS \"my-shop\" SINGLE FILE", "CreateDatabase(my-shop, True, True)"),
      ("DROP DATABASE shop", "DropDatabase(shop, False)"),
      ("DROP DATABASE IF EXISTS shop", "DropDatabase(shop, True)"),
      ("ALTER DATABASE shop SET OFFLINE", "AlterDatabaseOffline(shop, True)"),
      ("ALTER DATABASE shop SET ONLINE", "AlterDatabaseOffline(shop, False)"),
      ("BACKUP DATABASE shop", "BackupDatabase(shop, <null>, <null>)"),
      ("BACKUP DATABASE shop TO 'nightly' AS SINGLE FILE", "BackupDatabase(shop, nightly, True)"),
      ("BACKUP DATABASE shop AS DIRECTORY", "BackupDatabase(shop, <null>, False)"),
      ("CREATE USER ada PASSWORD 'v1'", "CreateUser(ada, v1, False)"),
      ("CREATE USER app WITH CERTIFICATE ADMIN", "CreateUser(app, <null>, True)"),
      ("ALTER USER ada PASSWORD 'v2'", "AlterUserLogin(ada, v2)"),
      ("ALTER USER app WITH CERTIFICATE", "AlterUserLogin(app, <null>)"),
      ("ALTER USER ada ADMIN", "AlterUserAdmin(ada, True)"),
      ("ALTER USER ada NOADMIN", "AlterUserAdmin(ada, False)"),
      ("DROP USER ada", "DropUser(ada, False)"),
      ("DROP USER IF EXISTS ada", "DropUser(ada, True)"),
      ("GRANT READ ON DATABASE shop TO ada", "Grant(ada, shop, Read)"),
      ("GRANT OWNER ON ALL DATABASES TO ada", "Grant(ada, <null>, Owner)"),
      ("REVOKE ON DATABASE shop FROM ada", "Revoke(ada, shop)"),
      ("REVOKE ON ALL DATABASES FROM ada", "Revoke(ada, <null>)"),
      ("KILL SESSION 42", "KillSession(42)"),
      ("KILL 43", "KillSession(43)"),
      ("SHUTDOWN", "Shutdown(<null>)"),
      ("SHUTDOWN WITH TIMEOUT 2.5", "Shutdown(00:00:02.5000000)"),
    };
    foreach (var (sql, call) in statements)
    {
      using var statement = Session.Prepare(sql);
      Assert.That(statement.Kind, Is.EqualTo(ZoneTreeSqlStatementKind.Administration), sql);
      statement.Execute();
      Assert.That(host.Calls.Last(), Is.EqualTo(call), sql);
    }
    Assert.That(host.Calls, Has.Count.EqualTo(statements.Length));
  }

  [Test]
  public async Task TheAsyncMethodsCallTheHostToo()
  {
    await Session.ExecuteAsync("CREATE DATABASE shop");
    using var grant = Session.Prepare("GRANT WRITE ON DATABASE shop TO ada");
    Assert.That(await grant.ExecuteAsync(), Is.Zero);
    using var kill = Session.Prepare("KILL SESSION 7");
    Assert.That(await kill.StepAsync(), Is.False);
    Assert.That(host.Calls, Is.EqualTo(new[] { "CreateDatabase(shop, False, False)", "Grant(ada, shop, Write)", "KillSession(7)" }));
  }

  [Test]
  public async Task ParametersTakeTheirBoundValues()
  {
    using (var create = Session.Prepare("CREATE USER ada PASSWORD ? ADMIN"))
    {
      Assert.That(create.ParameterCount, Is.EqualTo(1));
      create.Bind(1, "v1");
      create.Execute();
      create.Reset();
      create.Bind(1, "v2");
      await create.ExecuteAsync();
    }
    using (var alter = Session.Prepare("ALTER USER ada PASSWORD :verifier"))
    {
      alter.Bind(":verifier", "v3");
      alter.Execute();
    }
    using (var backup = Session.Prepare("BACKUP DATABASE shop TO @name AS SINGLE FILE"))
    {
      backup.Bind("@name", "nightly");
      Assert.That(backup.Step(), Is.True);
    }
    using (var kill = Session.Prepare("KILL SESSION ?"))
    {
      kill.Bind(1, 42L);
      await kill.ExecuteAsync();
    }
    using (var shutdown = Session.Prepare("SHUTDOWN WITH TIMEOUT ?1"))
    {
      shutdown.Bind(1, 0.25);
      Assert.That(shutdown.Step(), Is.True);
      shutdown.Reset();
      shutdown.Bind(1, 30L);
      Assert.That(await shutdown.StepAsync(), Is.True);
    }
    Assert.That(host.Calls, Is.EqualTo(new[]
    {
      "CreateUser(ada, v1, True)", "CreateUser(ada, v2, True)", "AlterUserLogin(ada, v3)", "BackupDatabase(shop, nightly, True)",
      "KillSession(42)", "Shutdown(00:00:00.2500000)", "Shutdown(00:00:30)",
    }));

    // A value the literal could not be fails before the host is called, and a password's message never shows it.
    string Fails(string sql, object value)
    {
      using var statement = Session.Prepare(sql);
      statement.Bind(1, value);
      return Assert.Throws<ZoneTreeSqlException>(() => statement.Execute()).Message;
    }
    Assert.That(Fails("CREATE USER ada PASSWORD ?", null), Is.EqualTo("PASSWORD takes a TEXT value: ?1 is NULL"));
    Assert.That(Fails("ALTER USER ada PASSWORD ?", 7L), Is.EqualTo("PASSWORD takes a TEXT value: ?1 is INTEGER"));
    Assert.That(Fails("BACKUP DATABASE shop TO ?", new byte[] { 1 }), Is.EqualTo("BACKUP DATABASE ... TO takes a TEXT value: ?1 is BLOB"));
    Assert.That(Fails("KILL SESSION ?", -1L), Is.EqualTo("KILL SESSION takes a session's id, an integer from 0: ?1 is -1"));
    Assert.That(Fails("KILL SESSION ?", "42"), Is.EqualTo("KILL SESSION takes a session's id, an integer from 0: ?1 is TEXT"));
    Assert.That(Fails("SHUTDOWN WITH TIMEOUT ?", 2147483.648), Is.EqualTo("SHUTDOWN WITH TIMEOUT takes seconds, from 0 to 2147483.647: ?1 is 2147483.648"));
    Assert.That(Fails("SHUTDOWN WITH TIMEOUT ?", double.NaN), Does.StartWith("SHUTDOWN WITH TIMEOUT takes seconds"));
    Assert.That(Fails("SHUTDOWN WITH TIMEOUT ?", null), Does.EndWith("?1 is NULL"));
    Assert.That(host.Calls, Has.Count.EqualTo(7));
  }

  [Test]
  public async Task BackupAndShutdownReturnOneRow()
  {
    host.Location = "/backups/shop-1";
    host.Interrupted = 3;
    Assert.That(Query("BACKUP DATABASE shop"), Is.EqualTo("/backups/shop-1"));
    Assert.That(Query("SHUTDOWN WITH TIMEOUT 1"), Is.EqualTo("3"));

    using var backup = Session.Prepare("BACKUP DATABASE shop TO 'x'");
    Assert.That(backup.ColumnCount, Is.Zero, "Its columns come once it runs, as a PRAGMA's do.");
    Assert.That(await backup.StepAsync(), Is.True);
    Assert.That((backup.ColumnCount, backup.GetName(0), backup.GetColumnType(0)), Is.EqualTo((1, "location", SqlType.Text)));
    Assert.That(backup.GetString(0), Is.EqualTo("/backups/shop-1"));
    Assert.That(await backup.StepAsync(), Is.False);
    backup.Reset();
    Assert.That(backup.Step(), Is.True, "It runs again.");
    Assert.That(backup.Step(), Is.False);

    using var shutdown = Session.Prepare("SHUTDOWN");
    Assert.That(shutdown.Step(), Is.True);
    Assert.That((shutdown.GetName(0), shutdown.GetColumnType(0), shutdown.GetInt64(0)), Is.EqualTo(("interrupted", SqlType.Integer, 3L)));
    Assert.That(shutdown.Step(), Is.False);

    // A host that says nothing of where the backup is gives NULL.
    host.Location = null;
    Assert.That(Query("BACKUP DATABASE shop"), Is.EqualTo("NULL"));
    Assert.That(Session.ExecuteScalar("SHUTDOWN"), Is.EqualTo(3L));
  }

  [Test]
  public async Task ReaderReturnsHostResultsInScriptOrder([Values] bool useAsync)
  {
    using var connection = new ZoneTreeSqlConnection("Data Source=:memory:");
    connection.Open();
    connection.NativeSession.Administration = host;
    host.Interrupted = 3;
    using var command = connection.CreateCommand();
    command.CommandText = "BACKUP DATABASE shop; SELECT 42; SHUTDOWN";
    using var reader = useAsync ? await command.ExecuteReaderAsync() : command.ExecuteReader();
    Assert.That(reader.Read(), Is.True);
    Assert.That(reader.GetName(0), Is.EqualTo("location"));
    Assert.That(reader.GetString(0), Is.EqualTo(host.Location));
    Assert.That(host.Calls, Has.Count.EqualTo(1));
    Assert.That(useAsync ? await reader.NextResultAsync() : reader.NextResult(), Is.True);
    Assert.That(reader.Read() && reader.GetInt64(0) == 42, Is.True);
    Assert.That(useAsync ? await reader.NextResultAsync() : reader.NextResult(), Is.True);
    Assert.That(reader.Read() && reader.GetInt64(0) == 3, Is.True);
    Assert.That(host.Calls, Has.Count.EqualTo(2));
    Assert.That(useAsync ? await reader.NextResultAsync() : reader.NextResult(), Is.False);
    Assert.That(reader.HasRows, Is.False);
  }

  [Test]
  public void WithoutAHostEachStatementIsNotSupported()
  {
    string[] statements =
    [
      "CREATE DATABASE shop", "DROP DATABASE shop", "ALTER DATABASE shop SET OFFLINE", "ALTER DATABASE shop SET ONLINE",
      "BACKUP DATABASE shop", "CREATE USER ada PASSWORD 'v'", "ALTER USER ada ADMIN",
      "ALTER USER ada WITH CERTIFICATE", "DROP USER ada", "GRANT READ ON DATABASE shop TO ada", "REVOKE ON ALL DATABASES FROM ada",
      "KILL SESSION 1", "SHUTDOWN",
    ];
    // No host, and a host that implements none of them.
    foreach (var administration in new IZoneTreeSqlAdministration[] { null, new EmptyHost() })
    {
      Session.Administration = administration;
      foreach (var sql in statements)
      {
        var e = Assert.Throws<ZoneTreeSqlException>(() => Exec(sql), sql);
        Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Error), sql);
        Assert.That(e.Message, Does.Match("^(CREATE|DROP|BACKUP|ALTER|GRANT|REVOKE|KILL|SHUTDOWN)[A-Z ]* is not supported: it administers a server"), sql);
        e = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await Session.ExecuteAsync(sql), sql);
        Assert.That(e.Message, Does.Contain("is not supported"), sql);
      }
    }
    // The session goes on.
    Assert.That(Query("SELECT 1"), Is.EqualTo("1"));
  }

  [Test]
  public async Task InATransactionTheyFailBeforeTheHostIsCalled()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY)");
    Exec("BEGIN");
    Exec("INSERT INTO t VALUES (1)");
    var e = Assert.Throws<ZoneTreeSqlException>(() => Exec("CREATE DATABASE shop"));
    Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Error));
    Assert.That(e.Message, Is.EqualTo("CREATE DATABASE cannot run inside a transaction"));
    e = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await Session.ExecuteAsync("SHUTDOWN"));
    Assert.That(e.Message, Is.EqualTo("SHUTDOWN cannot run inside a transaction"));
    Assert.That(Session.InTransaction, Is.True, "The transaction goes on, as after any failed statement.");
    Exec("COMMIT");
    Assert.That(Query("SELECT count(*) FROM t"), Is.EqualTo("1"));

    // The transaction of a body run atomically, as a server runs an atomic batch.
    e = Assert.Throws<ZoneTreeSqlException>(() => Session.Execute(s => s.Execute("KILL SESSION 3")));
    Assert.That(e.Message, Is.EqualTo("KILL SESSION cannot run inside a transaction"));
    e = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await Session.ExecuteAsync(async s => await s.ExecuteAsync("DROP USER ada")));
    Assert.That(e.Message, Is.EqualTo("DROP USER cannot run inside a transaction"));
    Assert.That(host.Calls, Is.Empty);

    // Outside one they run.
    await Session.ExecuteAsync("KILL SESSION 3");
    Assert.That(host.Calls, Is.EqualTo(new[] { "KillSession(3)" }));
  }

  [Test]
  public void TheHostsErrorIsTheStatements()
  {
    host.Failure = new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Auth, "user 'ada' is not an administrator");
    var e = Assert.Throws<ZoneTreeSqlException>(() => Exec("DROP DATABASE shop"));
    Assert.That(e, Is.SameAs(host.Failure));
    e = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await Session.ExecuteAsync("BACKUP DATABASE shop"));
    Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Auth));
    host.Failure = null;
    using var statement = Session.Prepare("BACKUP DATABASE shop");
    host.Failure = new ZoneTreeSqlException(ZoneTreeSqlErrorCode.IoErr, "the disk is full");
    Assert.That(() => statement.Step(), Throws.TypeOf<ZoneTreeSqlException>().With.Property("Code").EqualTo(ZoneTreeSqlErrorCode.IoErr));
    host.Failure = null;
    statement.Reset();
    Assert.That(statement.Step(), Is.True, "After a failure it runs again.");
  }

  [Test]
  public async Task TheAsyncMethodsAwaitTheHostAndTheSynchronousOnesWaitForIt()
  {
    var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    host.Backup = _ => gate.Task;
    using var statement = Session.Prepare("BACKUP DATABASE shop");
    var step = statement.StepAsync().AsTask();
    await Task.Delay(50);
    Assert.That(step.IsCompleted, Is.False, "The async method awaits the host without holding the thread.");
    gate.SetResult("/b/1");
    Assert.That(await step, Is.True);
    Assert.That(statement.GetString(0), Is.EqualTo("/b/1"));
    statement.Reset();

    var later = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    host.Backup = _ => later.Task;
    _ = Task.Run(async () =>
    {
      await Task.Delay(100);
      later.SetResult("/b/2");
    });
    Assert.That(statement.Step(), Is.True, "The synchronous method waits for the host.");
    Assert.That(statement.GetString(0), Is.EqualTo("/b/2"));
  }

  [Test]
  public void AnInterruptStopsALongBackup()
  {
    host.Backup = async token =>
    {
      await Task.Delay(Timeout.Infinite, token);
      return "never";
    };
    var started = host.Started;
    _ = Task.Run(async () =>
    {
      await started.WaitAsync();
      Session.Interrupt();
    });
    var e = Assert.Throws<ZoneTreeSqlException>(() => Exec("BACKUP DATABASE shop"));
    Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Interrupt));
    Assert.That(e.Message, Is.EqualTo("interrupted"));
    Assert.That(host.Cancelled, Is.EqualTo(1));

    _ = Task.Run(async () =>
    {
      await started.WaitAsync();
      Session.Interrupt();
    });
    e = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await Session.ExecuteAsync("BACKUP DATABASE shop"));
    Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Interrupt));
    Assert.That(host.Cancelled, Is.EqualTo(2));

    // An interrupt that came while nothing ran stops nothing, as for any statement.
    host.Backup = null;
    Session.Interrupt();
    Assert.That(Query("BACKUP DATABASE shop"), Is.EqualTo("/backups/shop"));
  }

  [Test]
  public async Task TheTimeoutAndTheAsyncTokenStopALongBackup()
  {
    host.Backup = async token =>
    {
      await Task.Delay(Timeout.Infinite, token);
      return "never";
    };
    using var statement = Session.Prepare("BACKUP DATABASE shop");
    statement.Timeout = TimeSpan.FromMilliseconds(100);
    var e = Assert.Throws<ZoneTreeSqlException>(() => statement.Step());
    Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Interrupt));
    Assert.That(e.Message, Does.StartWith("timed out"));
    statement.Reset();
    e = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await statement.ExecuteAsync());
    Assert.That(e.Message, Does.StartWith("timed out"));

    statement.Reset();
    statement.Timeout = TimeSpan.Zero;
    using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
    e = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await statement.StepAsync(cancel.Token));
    Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Interrupt));
    Assert.That(e.Message, Is.EqualTo("interrupted"));
    Assert.That(host.Cancelled, Is.EqualTo(3));

    // A timeout longer than a timer takes never comes.
    host.Backup = null;
    statement.Reset();
    statement.Timeout = TimeSpan.FromDays(60);
    Assert.That(statement.Step(), Is.True);
    statement.Reset();
    Assert.That(await statement.StepAsync(), Is.True);
    statement.Reset();

    // A token cancelled before the statement starts runs nothing.
    var calls = host.Calls.Count;
    e = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await Session.ExecuteAsync("KILL SESSION 1", cancel.Token));
    Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Interrupt));
    Assert.That(host.Calls, Has.Count.EqualTo(calls));
  }

  /// <summary>Records each call: the method and its arguments.</summary>
  sealed class RecordingHost : IZoneTreeSqlAdministration
  {
    public readonly List<string> Calls = [];

    public string Location = "/backups/shop";

    public long Interrupted;

    public ZoneTreeSqlException Failure;

    public int Cancelled;

    /// <summary>What a backup does instead of returning <see cref="Location"/> at once.</summary>
    public Func<CancellationToken, Task<string>> Backup;

    /// <summary>Released as each backup starts.</summary>
    public readonly SemaphoreSlim Started = new(0);

    ValueTask Record(string call)
    {
      Calls.Add(call);
      return Failure != null ? ValueTask.FromException(Failure) : ValueTask.CompletedTask;
    }

    static string Text(object value) => value?.ToString() ?? "<null>";

    public ValueTask CreateDatabaseAsync(string name, bool ifNotExists, bool singleFile, CancellationToken cancellationToken) =>
        Record($"CreateDatabase({name}, {ifNotExists}, {singleFile})");

    public ValueTask DropDatabaseAsync(string name, bool ifExists, CancellationToken cancellationToken) => Record($"DropDatabase({name}, {ifExists})");

    public ValueTask AlterDatabaseOfflineAsync(string name, bool isOffline, CancellationToken cancellationToken) =>
        Record($"AlterDatabaseOffline({name}, {isOffline})");

    public async ValueTask<string> BackupDatabaseAsync(string name, string backup, bool? singleFile, CancellationToken cancellationToken)
    {
      await Record($"BackupDatabase({name}, {Text(backup)}, {Text(singleFile)})");
      Started.Release();
      if (Backup == null)
        return Location;
      try
      {
        return await Backup(cancellationToken);
      }
      catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
      {
        ++Cancelled;
        throw;
      }
    }

    public ValueTask CreateUserAsync(string name, string password, bool isAdmin, CancellationToken cancellationToken) =>
        Record($"CreateUser({name}, {Text(password)}, {isAdmin})");

    public ValueTask AlterUserLoginAsync(string name, string password, CancellationToken cancellationToken) =>
        Record($"AlterUserLogin({name}, {Text(password)})");

    public ValueTask AlterUserAdminAsync(string name, bool isAdmin, CancellationToken cancellationToken) => Record($"AlterUserAdmin({name}, {isAdmin})");

    public ValueTask DropUserAsync(string name, bool ifExists, CancellationToken cancellationToken) => Record($"DropUser({name}, {ifExists})");

    public ValueTask GrantAsync(string user, string database, ZoneTreeSqlDatabaseRole role, CancellationToken cancellationToken) =>
        Record($"Grant({user}, {Text(database)}, {role})");

    public ValueTask RevokeAsync(string user, string database, CancellationToken cancellationToken) => Record($"Revoke({user}, {Text(database)})");

    public ValueTask KillSessionAsync(long id, CancellationToken cancellationToken) => Record($"KillSession({id})");

    public async ValueTask<long> ShutdownAsync(TimeSpan? timeout, CancellationToken cancellationToken)
    {
      await Record($"Shutdown({Text(timeout)})");
      return Interrupted;
    }
  }

  /// <summary>A host that implements none of the statements.</summary>
  sealed class EmptyHost : IZoneTreeSqlAdministration;
}
