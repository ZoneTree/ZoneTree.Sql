using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using ZoneTree.Sql.Cli;
using ZoneTree.Sql.Client;
using ZoneTree.Sql.Server;

namespace ZoneTree.Sql.Cli.Tests;

/// <summary>
/// ztsql on a server: an in-process ZoneTreeSqlServer on a Unix socket, serving in-memory databases to an
/// administrator and to a user who is not one.
/// </summary>
public class RemoteShellTests
{
  const string Admin = "root";
  const string AdminPassword = "root-secret";
  const string User = "ada";
  const string UserPassword = "ada-secret";

  // A statement that only an interrupt stops.
  const string Endless = "WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM c WHERE x < 1000000000000) SELECT count(*) FROM c";

  sealed record Outcome(int Code, string Out, string Error);

  Host host;
  ZoneTreeSqlServer server;
  string socket;
  string directory;
  string passwordVariable;

  [SetUp]
  public Task SetUp()
  {
    // The tests give passwords themselves.
    passwordVariable = Environment.GetEnvironmentVariable("ZTSQL_PASSWORD");
    Environment.SetEnvironmentVariable("ZTSQL_PASSWORD", null);
    return Start(null);
  }

  async Task Start(Action<ZoneTreeSqlServerOptions> configure)
  {
    directory = Path.Combine(Path.GetTempPath(), $"ztsql-remote-{Guid.NewGuid():N}");
    Directory.CreateDirectory(directory);
    // A socket's path holds at most 107 bytes.
    socket = Path.Combine(Path.GetTempPath(), $"zt-{Guid.NewGuid():N}"[..11] + ".sock");
    host = new Host();
    host.Users[Admin] = ZoneTreeSqlServerUser.Create(Admin, AdminPassword, null, isAdmin: true);
    host.Users[User] = ZoneTreeSqlServerUser.Create(User, UserPassword, new Dictionary<string, ZoneTreeSqlRole> { ["main"] = ZoneTreeSqlRole.Write });
    var options = new ZoneTreeSqlServerOptions { Users = host, Administration = host };
    options.EndPoints.Add(new UnixDomainSocketEndPoint(socket));
    // Two databases: a session that names none has no default one.
    options.Databases["main"] = host.Open("main");
    options.Databases["spare"] = host.Open("spare");
    configure?.Invoke(options);
    server = await ZoneTreeSqlServer.StartAsync(options);
  }

  [TearDown]
  public async Task TearDown()
  {
    await Stop();
    Environment.SetEnvironmentVariable("ZTSQL_PASSWORD", passwordVariable);
  }

  async Task Stop()
  {
    await server.DisposeAsync();
    host.Dispose();
    File.Delete(socket);
    if (Directory.Exists(directory))
      Directory.Delete(directory, true);
  }

  string Address(string user = Admin, string database = "main") =>
      $"zt+unix://{user}@{socket}" + (database != null ? $"?database={database}" : "");

  /// <summary>Answers password prompts in turn, and keeps the prompts.</summary>
  sealed class Answers(params string[] answers)
  {
    readonly Queue<string> queue = new(answers);

    public List<string> Prompts { get; } = [];

    public string Read(string prompt)
    {
      Prompts.Add(prompt);
      return queue.Count > 0 ? queue.Dequeue() : throw new AssertionException($"unexpected prompt: {prompt}");
    }
  }

  static Shell Create(string input, Answers answers, StringWriter output, StringWriter error, params string[] args) =>
      new(Arguments.Parse(args, out _), new ShellConsole
      {
        Out = output,
        Error = error,
        In = new StringReader(input ?? ""),
        ReadPassword = answers != null ? answers.Read : null,
      });

  /// <summary>Runs ztsql as a pipe would: no terminal, so no colors, banner or status lines.</summary>
  static Outcome Run(string input, Answers answers, params string[] args)
  {
    var output = new StringWriter();
    var error = new StringWriter();
    int code;
    using (var shell = Create(input, answers, output, error, args))
    {
      shell.Open();
      code = shell.Run();
    }
    return new Outcome(code, output.ToString().Replace("\r\n", "\n"), error.ToString().Replace("\r\n", "\n"));
  }

  Outcome RunAsAdmin(string input, params string[] args) => Run(input, new Answers(AdminPassword), [Address(), .. args]);

  async Task<ZoneTreeSqlClient> Connect(string user = Admin, string password = AdminPassword, string application = null) =>
      await ZoneTreeSqlClient.ConnectAsync(new ZoneTreeSqlClientOptions { UnixSocket = socket, User = user, Password = password, ApplicationName = application });

  async Task<object> Scalar(string database, string sql)
  {
    await using var client = await Connect();
    await using var session = await client.OpenSessionAsync(database);
    return await session.ExecuteScalarAsync(sql);
  }

  static async Task Until(Func<Task<bool>> condition, string what)
  {
    var deadline = DateTime.UtcNow.AddSeconds(20);
    while (!await condition())
    {
      if (DateTime.UtcNow > deadline)
        Assert.Fail($"Timed out waiting until {what}.");
      await Task.Delay(10);
    }
  }

  // ───────────────────────────── Addresses ─────────────────────────────

  [Test]
  public void ReadsServerAddresses()
  {
    ZoneTreeSqlClientOptions Server(params string[] args) => Arguments.Parse(args, out _).Server;
    Assert.Multiple(() =>
    {
      var tcp = Server("zt://db.example.com/shop");
      Assert.That((tcp.Host, tcp.Port, tcp.Database, tcp.User, tcp.UnixSocket), Is.EqualTo(("db.example.com", 9663, "shop", (string)null, (string)null)));
      var user = Server("zt://ada@db.example.com:1234/shop");
      Assert.That((user.Host, user.Port, user.Database, user.User), Is.EqualTo(("db.example.com", 1234, "shop", "ada")));
      var v6 = Server("zt://[::1]:9000/shop");
      Assert.That((v6.Host, v6.Port, v6.Database), Is.EqualTo(("::1", 9000, "shop")));
      Assert.That(Server("zt://localhost").Database, Is.Null);
      Assert.That(Server("zt://localhost/").Database, Is.Null);
      var unix = Server("zt+unix:///run/ztsqld/ztsqld.sock?database=shop");
      Assert.That((unix.UnixSocket, unix.Database, unix.User), Is.EqualTo(("/run/ztsqld/ztsqld.sock", "shop", (string)null)));
      var keys = Server("zt+unix://admin@/run/x.sock?database=shop&applicationname=me&Read%20Only=true");
      Assert.That((keys.UnixSocket, keys.User, keys.ApplicationName, keys.ReadOnly), Is.EqualTo(("/run/x.sock", "admin", "me", true)));
      // On Windows a socket's path is a drive's, and ztsql reads back the address it writes.
      var windows = Server(@"zt+unix://root@C:\Users\me\AppData\Local\Temp\zt.sock?database=main");
      Assert.That((windows.UnixSocket, windows.User, windows.Database), Is.EqualTo((@"C:\Users\me\AppData\Local\Temp\zt.sock", "root", "main")));
      Assert.That(ServerAddress.Url(windows, "main"), Is.EqualTo(@"zt+unix://root@C:\Users\me\AppData\Local\Temp\zt.sock?database=main"));
      var slashes = Server("zt+unix://ada@example.com@C:/run/zt.sock");
      Assert.That((slashes.UnixSocket, slashes.User), Is.EqualTo(("C:/run/zt.sock", "ada@example.com")));
      Assert.That(Server(@"zt+unix://C:\zt.sock").UnixSocket, Is.EqualTo(@"C:\zt.sock"));
      Assert.That(Server("zt://h/shop?tls=VerifyCA").Tls, Is.EqualTo(ZoneTreeSqlTlsMode.VerifyCA));
      var connectionString = Server("--server", "Server=h:99;Database=shop;User=ada;Tls=Require");
      Assert.That((connectionString.Host, connectionString.Port, connectionString.Database, connectionString.User, connectionString.Tls),
          Is.EqualTo(("h", 99, "shop", "ada", ZoneTreeSqlTlsMode.Require)));

      // What follows the address is SQL, as after a directory.
      var options = Arguments.Parse(["zt://h/shop", "SELECT 1", "--csv"], out _);
      Assert.That(options.Scripts, Is.EqualTo(new[] { (false, "SELECT 1") }));
      Assert.That(options.Directory, Is.Null);
      Assert.That(Arguments.Parse(["--server", "Server=h", "SELECT 1"], out _).Scripts, Is.EqualTo(new[] { (false, "SELECT 1") }));
    });

    string Refused(params string[] args) => Assert.Throws<ShellException>(() => Arguments.Parse(args, out _)).Message;
    Assert.Multiple(() =>
    {
      var password = Refused("zt://ada:hunter2@h/shop");
      Assert.That(password, Does.Contain("takes no password").And.Contain("ZTSQL_PASSWORD").And.Not.Contain("hunter2"));
      Assert.That(Refused("zt://h/shop?password=hunter2"), Does.Contain("takes no password").And.Not.Contain("hunter2"));
      Assert.That(Refused("zt://h:99999/shop"), Does.Contain("is not a port"));
      Assert.That(Refused("zt://h/shop?bogus=1"), Does.Contain("bogus"));
      Assert.That(Refused("zt://h/shop?tls=sometimes"), Does.Contain("zt://h/shop"));
      Assert.That(Refused("zt+unix://h/run/x.sock"), Does.Contain("zt+unix://[USER@]/PATH/TO/SOCKET"));
      Assert.That(Refused("zt+unix://root@C:"), Does.Contain("zt+unix://[USER@]/PATH/TO/SOCKET"));
      Assert.That(Refused(@"zt+unix://ada:pw@C:\zt.sock"), Does.Contain("takes no password").And.Not.Contain("pw@"));
      Assert.That(Refused("zt:///shop"), Does.Contain("no host"));
      Assert.That(Refused("--server", "Bogus=1"), Is.EqualTo("--server: Unknown connection string key 'bogus'."));
      Assert.That(Refused("--memory", "zt://h/shop"), Does.Contain("--memory"));
      Assert.That(Refused("--server", "Server=h", "zt://h/shop"), Does.Contain("one server"));
    });
  }

  // ───────────────────────────── The shell ─────────────────────────────

  /// <summary>A script of statements, errors, output modes and schema commands, which prints the same on a server as on a database of the shell's own.</summary>
  const string Script = """
      CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT NOT NULL, price DECIMAL(10,2), ok BOOLEAN, born DATE, at TIMESTAMP, tm TIME, u UUID, b BLOB, r REAL);
      CREATE INDEX t_name ON t(name);
      CREATE VIEW cheap AS SELECT id, name FROM t WHERE price < 10;
      INSERT INTO t VALUES (1, 'it''s', 9.99, TRUE, '2024-02-29', '2024-01-01 10:00:00', '23:59:59', '6f9619ff-8b86-d011-b42d-00cf4fc964ff', X'00FF10', 0.1),
        (2, 'line
      two 日本', 12.50, FALSE, NULL, NULL, NULL, NULL, NULL, 1e300), (3, 'c', NULL, NULL, NULL, NULL, NULL, NULL, X'', -0.0);
      SELECT * FROM t ORDER BY id;
      SELECT * FORM t;
      SELECT * FROM tt;
      SELECT nmae FROM t;
      .mode csv
      SELECT * FROM t ORDER BY id;
      .mode tsv
      SELECT * FROM t ORDER BY id;
      .mode json
      SELECT * FROM t ORDER BY id;
      .mode jsonl
      SELECT id, name FROM t ORDER BY id;
      .mode line
      SELECT * FROM t WHERE id = 1;
      .mode list
      .headers off
      SELECT id, name FROM t ORDER BY id;
      .headers on
      .mode markdown
      SELECT id, price FROM t ORDER BY id;
      .mode insert copy
      SELECT * FROM t ORDER BY id;
      .mode ascii
      SELECT count(*) AS n, sum(price) AS total FROM t;
      .mode table
      SELECT 1 AS one, 'x' AS x, NULL AS missing;
      SELECT * FROM cheap;
      SELECT * FROM t WHERE 0;
      EXPLAIN QUERY PLAN SELECT name FROM t WHERE name = 'c';
      .tables
      .schema
      .indexes
      .describe t
      .describe cheap
      .dump t
      INSERT INTO t (id, name) VALUES (1, 'again');
      UPDATE t SET name = 'C' WHERE id = 3 RETURNING id, name;
      BEGIN;
      DELETE FROM t;
      ROLLBACK;
      SELECT count(*) FROM t;
      """;

  [Test]
  public void PrintsWhatAnEmbeddedDatabasePrints()
  {
    var embedded = Run(Script, null, "--memory");
    var remote = RunAsAdmin(Script);
    Assert.That(embedded.Error, Does.Contain("Syntax error").And.Contain("Did you mean t?").And.Contain("Did you mean name?").And.Contain("UNIQUE constraint failed"));
    Assert.That(embedded.Out, Does.Contain("QUERY PLAN\n└── ").And.Contain("cheap"));
    // The dump's first line names where it came from.
    Assert.That(Lines(remote.Out), Is.EqualTo(Lines(embedded.Out)));
    Assert.That(remote.Error, Is.EqualTo(embedded.Error));
    Assert.That(remote.Code, Is.EqualTo(embedded.Code));

    static IEnumerable<string> Lines(string text) => text.Split('\n').Where(l => !l.StartsWith("-- ZoneTree.Sql ", StringComparison.Ordinal));
  }

  [Test]
  public void StreamedSignedValuesAndExpressionsMatchSequentialExecution()
  {
    var file = Path.Combine(directory, "signed.sql");
    var sql = new StringBuilder("CREATE TABLE t(i INTEGER PRIMARY KEY, d DECIMAL(20,4));\nBEGIN;\n");
    for (var i = 1; i <= 512; ++i)
      sql.AppendLine(i == 257
          ? "INSERT INTO t VALUES(-257, -2 + 5);"
          : $"INSERT INTO t VALUES(-{i}, -123456789012345.6789);");
    sql.AppendLine("COMMIT;\nSELECT i,d FROM t ORDER BY i;");
    File.WriteAllText(file, sql.ToString());
    var expected = Run(sql.ToString(), null, "--memory", "--csv", "--no-header");
    var result = RunAsAdmin(null, "--csv", "--no-header", "-f", file);
    Assert.That(result, Is.EqualTo(expected));
    Assert.That(result.Code, Is.Zero, result.Error);
    Assert.That(result.Out, Does.Contain("-256,-123456789012345.6789").And.Contain("-257,3.0000"));
  }

  [Test]
  public void InsertStreamsStopAtCommandsResultsAndTransactionBoundaries()
  {
    var file = Path.Combine(directory, "stream.sql");
    var sql = new StringBuilder("""
        CREATE TABLE t(id INTEGER PRIMARY KEY, s TEXT, d DATE);
        CREATE TABLE log(id INTEGER);
        CREATE TRIGGER log_row AFTER INSERT ON t BEGIN INSERT INTO log VALUES (new.id); END;
        BEGIN;

        """);
    for (var i = 1; i <= 5000; ++i)
      sql.AppendLine($"INSERT INTO t VALUES ({i},'café;''東京','2024-02-29');");
    sql.AppendLine("""
        .headers off
        INSERT INTO t VALUES (5001,'end',NULL) RETURNING id;
        INSERT INTO t VALUES (5002,'next',NULL);
        SELECT count(*),sum(id) FROM log;
        ROLLBACK;
        SELECT count(*) FROM t;
        """);
    File.WriteAllText(file, sql.ToString());
    var result = RunAsAdmin(null, "--bail", "-m", "list", "-f", file);
    Assert.That(result.Error, Is.Empty);
    Assert.That(result.Out, Is.EqualTo("5001\n5002|12512503\n0\n"));
  }

  [TestCase(true)]
  [TestCase(false)]
  public void FailedStreamKeepsTheExecutedPrefixAndHonorsBail(bool bail)
  {
    var file = Path.Combine(directory, "failure.sql");
    var sql = new StringBuilder("CREATE TABLE t(id INTEGER PRIMARY KEY);\nBEGIN;\n");
    for (var i = 1; i <= 512; ++i)
      sql.AppendLine($"INSERT INTO t VALUES ({i});");
    sql.AppendLine("INSERT INTO t VALUES (1);");
    sql.AppendLine("INSERT INTO t VALUES (513);");
    sql.AppendLine("COMMIT;");
    File.WriteAllText(file, sql.ToString(), Encoding.Unicode);
    var result = RunAsAdmin(null, "-c", bail ? ".bail on" : ".bail off", "-f", file);
    Assert.That(result.Code, Is.EqualTo(1));
    Assert.That(result.Error, Does.Contain("UNIQUE constraint failed"));
    Assert.That(result.Error.Contains("rolled back"), Is.EqualTo(bail));
    Assert.That(RunAsAdmin(null, "--csv", "--no-header", "SELECT count(*) FROM t").Out, Is.EqualTo(bail ? "0\n" : "513\n"));
  }

  [Test]
  public void NumberTypeAppliesToStreamedDdlAndStaysOnItsConnection()
  {
    var file = Path.Combine(directory, "salaries.sql");
    File.WriteAllText(file, """
        BEGIN;
        CREATE TABLE salaries(salary NUMBER);
        INSERT INTO salaries VALUES(91000);
        COMMIT;
        """);
    var import = RunAsAdmin(null, "--bail", "-m", "list", "--no-header", "-c", "PRAGMA number_type = INTEGER",
        "-f", file, "-c", "SELECT typeof(salary),salary FROM salaries");
    Assert.That(import.Error, Is.Empty);
    Assert.That(import.Out, Is.EqualTo("integer|91000\n"));
    var fresh = RunAsAdmin(null, "--bail", "-m", "list", "--no-header", "-c", "PRAGMA number_type", "-c", ".dump");
    Assert.That(fresh.Error, Is.Empty);
    Assert.That(fresh.Out, Does.StartWith("DEFAULT\n").And.Contain("CREATE TABLE salaries(salary INTEGER);"));
  }

  [Test]
  public void StreamsEscapedRowsAndSqliteSequenceRestoration()
  {
    var file = Path.Combine(directory, "sqlite.sql");
    var sql = new StringBuilder("BEGIN; CREATE TABLE t(id INTEGER PRIMARY KEY AUTOINCREMENT, s NTEXT);\n");
    for (var i = 1; i <= 300; ++i)
      sql.AppendLine($"INSERT INTO t VALUES({i}," + (i == 42 ? @"unistr('a\u000ab')" : "'text'") + ");");
    sql.AppendLine("""
        PRAGMA writable_schema=ON;
        CREATE TABLE IF NOT EXISTS sqlite_sequence(name,seq);
        DELETE FROM sqlite_sequence;
        INSERT INTO sqlite_sequence VALUES('t',4500);
        PRAGMA writable_schema=OFF;
        COMMIT;
        SELECT hex(s) FROM t WHERE id=42;
        INSERT INTO t(s) VALUES('next') RETURNING id;
        """);
    File.WriteAllText(file, sql.ToString());
    var result = RunAsAdmin(null, "--bail", "-m", "list", "--no-header", "-f", file);
    Assert.That(result.Error, Is.Empty);
    Assert.That(result.Out, Is.EqualTo("610A62\n4501\n"));
  }

  [Test]
  public void ServerDumpRestoresTheLastDeletedIdOnAnotherDatabase()
  {
    var dump = RunAsAdmin(null, "--bail", "-c", """
        CREATE TABLE t(id INTEGER PRIMARY KEY AUTOINCREMENT);
        INSERT INTO t VALUES(301);
        DELETE FROM t;
        """, "-c", ".dump");
    Assert.That(dump.Error, Is.Empty);
    Assert.That(dump.Out, Does.Contain("INSERT INTO sqlite_sequence VALUES('t',301);"));

    var file = Path.Combine(directory, "dump.sql");
    File.WriteAllText(file, dump.Out + "INSERT INTO t DEFAULT VALUES RETURNING id;\n");
    var result = Run(null, new Answers(AdminPassword), Address(database: "spare"),
        "--bail", "-m", "list", "--no-header", "-f", file);
    Assert.That(result.Error, Is.Empty);
    Assert.That(result.Out, Is.EqualTo("302\n"));
  }

  [Test]
  public void ImportsAndDumpsThroughTheServer()
  {
    var csv = Path.Combine(directory, "people.csv");
    var text = new StringBuilder("id,name,score,born\n");
    // More rows than one batch of inserts holds.
    for (var i = 1; i <= 10_000; ++i)
      text.Append(i).Append(",\"name ").Append(i).Append(", the ").Append(i % 7).Append("\",").Append(i * 0.5).Append(',').Append(i % 3 == 0 ? "" : "2024-01-0" + (1 + i % 9)).Append('\n');
    File.WriteAllText(csv, text.ToString());

    var import = RunAsAdmin(null, "--csv", "-c", $".import {csv} people",
        "-c", "CREATE TABLE big (id INTEGER, v TEXT)", "-c", "INSERT INTO big VALUES (1, hex(randomblob(800000)))",
        "-c", "SELECT count(*), sum(id), count(born), typeof(max(born)), typeof(max(score)) FROM people");
    Assert.That(import.Error, Is.Empty);
    Assert.That(import.Out, Is.EqualTo("count(*),sum(id),count(born),typeof(max(born)),typeof(max(score))\n10000,50005000,6667,date,real\n"));

    // The same file into an existing table, as an embedded shell imports it: the header is skipped.
    var again = RunAsAdmin(null, "--csv", "--no-header", "-c", $".import {csv} people", "-c", "SELECT count(*) FROM people");
    Assert.That((again.Error, again.Out), Is.EqualTo(("", "20000\n")));

    var dump = RunAsAdmin(null, "-c", ".dump");
    Assert.That(dump.Error, Is.Empty);
    Assert.That(dump.Out, Does.StartWith($"-- ZoneTree.Sql ").And.Contain($"dump of zt+unix://root@{socket}?database=main"));
    Assert.That(dump.Out.Split('\n').Max(l => l.Length), Is.GreaterThan(1_600_000), "the large value travels as a reference, and is read whole");

    // The dump rebuilds the database on another one, through the server.
    Assert.That(RunAsAdmin(null, "-c", ".create-database copy").Error, Is.Empty);
    var dumpFile = Path.Combine(directory, "main.sql");
    File.WriteAllText(dumpFile, dump.Out);
    var load = Run(null, new Answers(AdminPassword), Address(database: "copy"), "-f", dumpFile);
    Assert.That(load.Error, Is.Empty);
    const string Query = "SELECT p.*, (SELECT length(v) FROM big) AS big FROM people p ORDER BY id, rowid";
    Assert.That(RunAsAdmin(null, "--json", Query).Out, Is.EqualTo(Run(null, new Answers(AdminPassword), Address(database: "copy"), "--json", Query).Out));
    var copy = Run(null, new Answers(AdminPassword), Address(database: "copy"), "-c", ".dump");
    Assert.That(copy.Out.Split('\n').Skip(1), Is.EqualTo(dump.Out.Split('\n').Skip(1)));
  }

  [Test]
  public async Task AFailedImportLeavesNothingOnTheServer()
  {
    var csv = Path.Combine(directory, "broken.csv");
    var text = new StringBuilder("a,b\n");
    for (var i = 1; i < 6000; ++i)
      text.Append(i).Append(",x\n");
    text.Append("6000\n");
    File.WriteAllText(csv, text.ToString());
    var result = RunAsAdmin(null, "-c", $".import {csv} broken");
    Assert.That(result.Error, Does.Contain("line 6001: expected 2 fields, found 1"));
    Assert.That(await Scalar("main", "SELECT count(*) FROM sqlite_schema WHERE name = 'broken'"), Is.EqualTo(0L));

    // Into a table that exists, the rows before the error went to the server in batches: they roll back.
    result = RunAsAdmin(null, "-c", "CREATE TABLE broken (a INTEGER, b TEXT)", "-c", $".import {csv} broken");
    Assert.That(result.Error, Does.Contain("line 6001: expected 2 fields, found 1"));
    Assert.That(await Scalar("main", "SELECT count(*) FROM broken"), Is.EqualTo(0L));

    // A row the table refuses fails its batch, which names its lines; the transaction rolls back.
    File.WriteAllText(csv, "id,v\n1,a\n2,b\n2,c\n");
    result = RunAsAdmin(null, "-c", "CREATE TABLE keyed (id INTEGER PRIMARY KEY, v TEXT)", "-c", $".import {csv} keyed");
    Assert.That(result.Error, Does.Contain("lines 2-4: UNIQUE constraint failed"));
    Assert.That(await Scalar("main", "SELECT count(*) FROM keyed"), Is.EqualTo(0L));
  }

  [Test]
  public async Task TransactionsSpanStatements()
  {
    var output = new StringWriter();
    var error = new StringWriter();
    using (var shell = Create(null, new Answers(AdminPassword), output, error, Address()))
    {
      shell.Open();
      shell.RunInput("CREATE TABLE t (x INTEGER);");
      shell.RunInput("BEGIN;");
      Assert.That(shell.Prompt().Text, Does.Contain("main (tx)"));
      shell.RunInput("INSERT INTO t VALUES (1);");
      Assert.That(await Scalar("main", "SELECT count(*) FROM t"), Is.EqualTo(0L), "uncommitted");
      shell.RunInput("COMMIT;");
      Assert.That(shell.Prompt().Text, Does.Not.Contain("(tx)"));
      Assert.That(await Scalar("main", "SELECT count(*) FROM t"), Is.EqualTo(1L));
      shell.RunInput("BEGIN;");
      shell.RunInput("INSERT INTO t VALUES (2);");
    }
    // Closing the shell rolls back its open transaction, and says so.
    Assert.That(error.ToString(), Does.Contain("The open transaction was rolled back."));
    Assert.That(await Scalar("main", "SELECT count(*) FROM t"), Is.EqualTo(1L));
  }

  [Test]
  public async Task CtrlCInterruptsAStatementAndTheSessionGoesOn()
  {
    var output = new StringWriter();
    var error = new StringWriter();
    using var shell = Create(null, new Answers(AdminPassword), output, error, Address(), "--csv", "-c", "BEGIN", "-c", "CREATE TABLE t (x INTEGER)", "-c", Endless);
    shell.Open();
    var run = Task.Run(shell.Run);
    await using var admin = await Connect();
    await Until(async () => (await admin.Admin.ListSessionsAsync()).Any(s => s.Statement == Endless), "the statement runs");
    shell.Interrupt();
    Assert.That(await run.WaitAsync(TimeSpan.FromSeconds(20)), Is.EqualTo(1));
    Assert.That(error.ToString(), Does.Contain("Interrupted"));
    // The interrupted statement's transaction stays open, and the session takes the next statement.
    Assert.That(shell.Prompt().Text, Does.Contain("(tx)"));
    shell.RunInput("SELECT count(*) AS n FROM t;");
    Assert.That(output.ToString(), Does.EndWith("n\n0\n"));
    Assert.That((await admin.Admin.ListSessionsAsync()).Single(s => s.User == Admin && s.Database == "main").StatementDuration, Is.Null);
  }

  [Test]
  public async Task CtrlCInterruptsAResultThatStreams()
  {
    // Rows a few at a time: the result goes on in a cursor stream. slow() sleeps on every 16th row: the engine runs it
    // a chunk (2048 rows) at a time before the first batch goes, and Windows sleeps 15.6 ms for Thread.Sleep(1), so a
    // sleep on every row held the first batch back 32 s there. The rows stream for 7 s on Linux, 100 s on Windows.
    await Stop();
    var calls = 0;
    await Start(options =>
    {
      options.FirstBatchBytes = 1;
      options.StreamBatchBytes = 1;
      var main = options.Databases["main"];
      main.CreateFunction("slow", 1, Types.SqlType.Integer, arguments =>
      {
        if (Interlocked.Increment(ref calls) % 16 == 0)
          Thread.Sleep(1);
        return arguments[0];
      }, deterministic: false);
      using var session = main.OpenSession();
      session.Execute("CREATE TABLE n (x INTEGER); INSERT INTO n WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM c WHERE x < 100000) SELECT x FROM c");
    });
    const string Slow = "SELECT slow(x) AS x FROM n";
    var output = new StringWriter();
    var error = new StringWriter();
    using var shell = Create(null, new Answers(AdminPassword), output, error, Address(), "--csv", "-c", Slow);
    shell.Open();
    var run = Task.Run(shell.Run);
    await using var admin = await Connect();
    await Until(async () => (await admin.Admin.ListSessionsAsync()).Any(s => s.User == Admin && s.OpenCursors > 0), "the result streams");
    // Ctrl+C while the rows stream, not in the moment the stream opens: the client reports a cancelled opening
    // as a lost connection (ClientExecution.ReadStreamAsync), a bug of its own.
    await Task.Delay(500);
    shell.Interrupt();
    Assert.That(await run.WaitAsync(TimeSpan.FromSeconds(20)), Is.EqualTo(1));
    Assert.That(error.ToString(), Does.Contain("Interrupted"));
    shell.RunInput("SELECT 42 AS answer;");
    Assert.That(output.ToString(), Does.EndWith("answer\n42\n"));
    var own = (await admin.Admin.ListSessionsAsync()).Single(s => s.User == Admin && s.Database == "main");
    Assert.That((own.OpenCursors, own.StatementDuration), Is.EqualTo((0, (TimeSpan?)null)), "the cursor closed");
  }

  // ───────────────────────────── Passwords ─────────────────────────────

  [Test]
  public void AsksForThePasswordOrTakesItFromTheEnvironment()
  {
    var answers = new Answers(AdminPassword);
    Assert.That(Run(null, answers, Address(), "--csv", "SELECT 1 AS one").Out, Is.EqualTo("one\n1\n"));
    Assert.That(answers.Prompts, Is.EqualTo(new[] { $"Password for root at {socket}: " }));

    Environment.SetEnvironmentVariable("ZTSQL_PASSWORD", AdminPassword);
    Assert.That(Run(null, null, Address(), "--csv", "SELECT 2 AS two").Out, Is.EqualTo("two\n2\n"));
    Environment.SetEnvironmentVariable("ZTSQL_PASSWORD", null);
    Assert.That(Assert.Throws<ShellException>(() => Run(null, null, Address(), "SELECT 1")).Message,
        Does.Contain("user root needs a password: set ZTSQL_PASSWORD"));
    // A password in the connection string is the client's to use.
    Assert.That(Run(null, null, "--csv", "--server", $"Unix Socket={socket};Database=main;User={User};Password={UserPassword}", "SELECT 3 AS three").Out,
        Is.EqualTo("three\n3\n"));
    var wrong = Assert.Throws<ZoneTreeSqlException>(() => Run(null, new Answers("wrong"), Address(), "SELECT 1"));
    Assert.That(wrong.Message, Does.Contain("authentication failed for user 'root'"));
    Assert.That(Assert.Throws<ShellException>(() => Run(null, new Answers([null]), Address(), "SELECT 1")).Message, Is.EqualTo("cancelled"));
  }

  // ───────────────────────────── Administration ─────────────────────────────

  [Test]
  public async Task AnAdministratorManagesDatabases()
  {
    var result = RunAsAdmin("""
        .mode csv
        .databases
        .create-database shop
        .create-database archive --single-file
        .databases
        .use shop
        CREATE TABLE products (name TEXT);
        INSERT INTO products VALUES ('Keyboard');
        .use main
        SELECT count(*) AS main_tables FROM sqlite_schema;
        .use shop
        .drop-database shop
        SELECT 1;
        .use
        .use archive
        SELECT 'archive' AS here;
        """);
    Assert.That(result.Out, Is.EqualTo("name,sessions,state\nmain,1,online\nspare,0,online\n" +
        "name,sessions,state\narchive,0,online\nmain,1,online\nshop,0,online\nspare,0,online\n" +
        "main_tables\n0\nhere\narchive\n"));
    Assert.That(host.Created, Is.EqualTo(new[] { ("shop", false), ("archive", true) }));
    Assert.That(host.Dropped, Is.EqualTo(new[] { "shop" }));
    // Dropping the shell's database leaves it without one.
    Assert.That(result.Error, Does.Contain("no database is open: .use NAME opens one").And.Contain("usage: .use DATABASE"));
    await using var admin = await Connect();
    Assert.That((await admin.Admin.ListDatabasesAsync()).Select(d => d.Name), Is.EqualTo(new[] { "archive", "main", "spare" }));
  }

  [Test]
  public void ConnectsWithoutADatabaseWhenTheServerHasNoDefault()
  {
    var result = Run("SELECT 1;\n.use spare\nSELECT 'spare' AS here;\n", new Answers(AdminPassword), Address(database: null), "--csv");
    Assert.That(result.Error, Does.Contain("no database is open"));
    Assert.That(result.Out, Is.EqualTo("here\nspare\n"));
    var missing = Assert.Throws<ZoneTreeSqlException>(() => Run(null, new Answers(AdminPassword), Address(database: "nope"), "SELECT 1"));
    Assert.That(missing.Message, Does.Contain("no database named 'nope'"));
  }

  [Test]
  public async Task AnAdministratorManagesUsers()
  {
    var result = Run("""
        .mode csv
        .users
        .set-user bob --role main=read spare=write
        .set-user carol --admin
        .users
        """, new Answers(AdminPassword, "bob-1", "bob-1", "carol-1", "carol-1"), Address());
    Assert.That(result.Error, Is.Empty);
    Assert.That(result.Out, Is.EqualTo("name,admin,login,roles\nada,false,password,main=write\nroot,true,password,\n" +
        "name,admin,login,roles\nada,false,password,main=write\nbob,false,password,\"main=read, spare=write\"\ncarol,true,password,\nroot,true,password,\n"));

    // bob reads main and writes spare, with the password the administrator typed.
    var bob = Run(null, new Answers("bob-1"), Address("bob"), "--csv", "--no-header", "SELECT 1", "CREATE TABLE t (x INTEGER)");
    Assert.That(bob.Out, Is.EqualTo("1\n"));
    Assert.That(bob.Error, Does.Contain("readonly"));
    Assert.That(Run(null, new Answers("bob-1"), Address("bob", "spare"), "CREATE TABLE t (x INTEGER)").Error, Is.Empty);

    // Roles change without the password; typed twice, it must match.
    result = Run(".set-user bob --role main=write --keep-password\n.set-user bob\n.mode csv\n.users\n",
        new Answers(AdminPassword, "new", "different"), Address());
    Assert.That(result.Error, Does.Contain("the passwords differ; the user is unchanged"));
    Assert.That(result.Out, Does.Contain("bob,false,password,main=write\n"));
    Assert.That(Run(null, new Answers("bob-1"), Address("bob"), "CREATE TABLE b (x INTEGER)").Error, Is.Empty);

    result = RunAsAdmin(".remove-user bob\n");
    Assert.That(result.Error, Is.Empty);
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Run(null, new Answers("bob-1"), Address("bob"), "SELECT 1")).Message, Does.Contain("authentication failed"));
    await using var admin = await Connect();
    Assert.That((await admin.Admin.ListUsersAsync()).Select(u => u.Name), Is.EqualTo(new[] { "ada", "carol", "root" }));
  }

  [Test]
  public async Task AnAdministratorManagesTheServerThroughSqlWithAVerifierTheShellMakes()
  {
    // The password stays in the shell: .verifier prints what the server keeps of it.
    var answers = new Answers(AdminPassword, "bob-1", "bob-1");
    var made = Run(".verifier bob\n", answers, Address());
    Assert.That(made.Error, Is.Empty);
    Assert.That(answers.Prompts, Is.EqualTo(new[] { $"Password for root at {socket}: ", "Password for bob: ", "Type it again: " }));
    var verifier = made.Out.Trim();
    Assert.That(verifier, Does.Match(@"^SCRAM-SHA-256\$4096:[A-Za-z0-9+/=]+\$[A-Za-z0-9+/=]+:[A-Za-z0-9+/=]+$"));
    Assert.That(Run(".verifier\n", new Answers(AdminPassword, "a", "b"), Address()).Error, Does.Contain("the passwords differ"));

    var result = RunAsAdmin($"""
        CREATE DATABASE shop;
        CREATE USER bob PASSWORD '{verifier}';
        GRANT WRITE ON DATABASE shop TO bob;
        .mode csv
        SELECT name, login FROM zt_users() ORDER BY name;
        SELECT * FROM zt_grants();
        CREATE USER bob PASSWORD 'bob-1';
        """);
    Assert.That(result.Out, Is.EqualTo("name,login\nada,password\nbob,password\nroot,password\nuser,database,role\nada,main,write\nbob,shop,write\n"));
    Assert.That(result.Error, Does.Contain("PASSWORD takes a SCRAM-SHA-256 verifier"));
    Assert.That(result.Error, Does.Not.Contain("bob-1"));
    Assert.That(host.Created, Is.EqualTo(new[] { ("shop", false) }));
    Assert.That(Run(null, new Answers("bob-1"), Address("bob", "shop"), "CREATE TABLE t (x INTEGER)").Error, Is.Empty, "bob logs in with the password typed into .verifier.");

    // A user who is not an administrator is refused, as by the dot commands.
    var refused = Run(null, new Answers(UserPassword), Address(User), "SELECT * FROM zt_sessions()");
    Assert.That(refused.Error, Does.Contain("not an administrator"));
    await using var admin = await Connect();
    Assert.That((await admin.Admin.ListUsersAsync()).Select(u => u.Name), Is.EqualTo(new[] { "ada", "bob", "root" }));
  }

  [Test]
  public async Task AnAdministratorSeesAndEndsSessions()
  {
    await using var ada = await Connect(User, UserPassword, "billing");
    await using var adaSession = await ada.OpenSessionAsync("main");
    await adaSession.ExecuteAsync("CREATE TABLE t (x INTEGER)");
    await adaSession.BeginTransactionAsync();

    var output = new StringWriter();
    var error = new StringWriter();
    using var shell = Create(null, new Answers(AdminPassword), output, error, Address(), "--csv");
    shell.Open();
    shell.RunInput(".sessions");
    var lines = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
    Assert.That(lines[0], Is.EqualTo("id,user,database,application,client,age,cursors,state,statement"));
    var adaLine = lines.Single(l => l.StartsWith($"{adaSession.Id},ada,main,billing,", StringComparison.Ordinal));
    Assert.That(adaLine, Does.Contain(",0,\"idle, in a transaction "));
    Assert.That(lines.Count(l => l.Contains(",root,main,ztsql,", StringComparison.Ordinal)), Is.EqualTo(1));

    var own = lines.Single(l => l.Contains(",root,main,ztsql,", StringComparison.Ordinal)).Split(',')[0];
    shell.RunInput($".kill {own}");
    Assert.That(error.ToString(), Does.Contain($"session {own} is this shell's own"));
    shell.RunInput($".kill {adaSession.Id}");
    shell.RunInput(".kill 999999");
    Assert.That(error.ToString(), Does.Contain("999999"));
    var ended = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await adaSession.ExecuteAsync("INSERT INTO t VALUES (1)"));
    Assert.That(ended.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Connection));
    Assert.That(ended.Message, Does.Contain("an administrator ended it"));
  }

  [Test]
  public async Task AnAdministratorDrainsTheServer()
  {
    await using var ada = await Connect(User, UserPassword);
    await using var adaSession = await ada.OpenSessionAsync("main");
    var result = RunAsAdmin("BEGIN;\n.drain 1\nROLLBACK;\n.drain 5\nSELECT 1;\n.use main\n");
    Assert.That(result.Error, Does.Contain("COMMIT or ROLLBACK first"));
    Assert.That(result.Error, Does.Contain("no database is open"));
    Assert.That(result.Error, Does.Contain("shutting down").And.Not.Contain("Another transaction"));
    Assert.That(server.SessionCount, Is.Zero);
    var refused = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await ada.OpenSessionAsync("main"));
    Assert.That(refused.Message, Does.Contain("shutting down"));
  }

  [Test]
  public void BackupCopiesTheShellsDatabaseOnline()
  {
    // A database of the shell's own goes to a new path, and opens as any database.
    var data = Path.Combine(directory, "shop");
    var copy = Path.Combine(directory, "shop-copy");
    var result = Run(null, null, data, "-c", "CREATE TABLE t (x INTEGER)", "-c", "INSERT INTO t VALUES (1), (2)", "-c", $".backup {copy}",
        "-c", $".backup {copy}");
    Assert.That(result.Error, Does.Contain("exists"), "A backup goes where nothing is.");
    using (var opened = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { DataDirectory = copy }))
    using (var session = opened.OpenSession())
      Assert.That(session.ExecuteScalar("SELECT sum(x) FROM t"), Is.EqualTo(3L));
    Assert.That(Run(null, null, "--memory", "-c", ".backup").Error, Does.Contain("usage: .backup PATH"));

    // On a server, the server places the backup; the shell names its own database.
    RunAsAdmin("CREATE TABLE t (x INTEGER); INSERT INTO t VALUES (5);\n");
    var refused = RunAsAdmin(".backup nightly\n");
    Assert.That(refused.Error, Does.Contain("keeps no backups"));
    host.BackupDirectory = Path.Combine(directory, "backups");
    Directory.CreateDirectory(host.BackupDirectory);
    var remote = RunAsAdmin(".backup nightly --directory\n");
    Assert.That(remote.Error, Is.Empty);
    using (var opened = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { DataDirectory = Path.Combine(host.BackupDirectory, "nightly") }))
    using (var session = opened.OpenSession())
      Assert.That(session.ExecuteScalar("SELECT x FROM t"), Is.EqualTo(5L));
    Assert.That(Run(".backup\n", new Answers(AdminPassword), Address(database: null)).Error, Does.Contain(".use NAME first"));
    Assert.That(RunAsAdmin(".backup a b\n").Error, Does.Contain("usage: .backup"));
  }

  [Test]
  public void OnlyAnAdministratorAdministers()
  {
    string[] commands =
    [
      ".databases", ".create-database x", ".drop-database main", ".users", ".set-user x --keep-password", ".remove-user root",
      ".sessions", ".kill 999", ".drain 1",
    ];
    var result = Run(string.Join("\n", commands) + "\nSELECT 'still here' AS ok;\n", new Answers(UserPassword), Address(User), "--csv");
    var refusals = result.Error.Split('\n').Count(l => l.Contains("user 'ada' is not an administrator", StringComparison.Ordinal));
    Assert.That(refusals, Is.EqualTo(commands.Length), result.Error);
    Assert.That(result.Out, Is.EqualTo("ok\nstill here\n"));
    Assert.That(result.Code, Is.EqualTo(1));
  }

  [Test]
  public void HelpListsTheServersCommandsOnAServer()
  {
    var remote = RunAsAdmin(".help\n").Out;
    Assert.That(remote, Does.Contain("\nServer\n").And.Contain(".databases").And.Contain(".drain [SECONDS]").And.Contain(".set-user NAME [--admin]"));
    Assert.That(remote, Does.Not.Contain(".checkpoint"));
    var embedded = Run(".help\n.databases\n", null, "--memory");
    Assert.That(embedded.Out, Does.Not.Contain("\nServer\n").And.Not.Contain(".databases").And.Contain(".checkpoint"));
    Assert.That(embedded.Error, Does.Contain(".databases works on a server"));
    Assert.That(RunAsAdmin(".checkpoint\n").Error, Does.Contain("a server checkpoints its databases itself"));
  }

  [Test]
  public void InfoDescribesTheServer()
  {
    var info = RunAsAdmin(".info\n").Out;
    Assert.That(info, Does.Match($@"(?m)^Server\s+zt\+unix://root@{System.Text.RegularExpressions.Regex.Escape(socket)}$"));
    Assert.That(info, Does.Match(@"(?m)^Database\s+main$"));
    Assert.That(info, Does.Match(@"(?m)^Engine\s+ZoneTree\.Sql \S+ on ZoneTree\.Sql\.Server \S+, protocol \d+$"));
    Assert.That(info, Does.Match(@"(?m)^Settings\s+read-write . synchronous normal . foreign keys (on|off)$"));
    Assert.That(Run(".info\n", new Answers(AdminPassword), Address(), "-r").Out, Does.Match(@"(?m)^Settings\s+read-only "));
    // --sync sets the session's durability on the server.
    Assert.That(Run(".info\n", new Answers(AdminPassword), Address(), "--sync", "full").Out, Does.Match(@"(?m)^Settings\s+read-write . synchronous full "));
  }

  [Test]
  public async Task ConnectsOverTcpWithTls()
  {
    using var certificate = SelfSigned("localhost");
    var pem = Path.Combine(directory, "root.pem");
    File.WriteAllText(pem, certificate.ExportCertificatePem());
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    var options = new ZoneTreeSqlServerOptions { TlsCertificate = certificate };
    options.EndPoints.Add(new IPEndPoint(IPAddress.Loopback, 0));
    options.Databases["main"] = database;
    await using var tls = await ZoneTreeSqlServer.StartAsync(options);
    var port = ((IPEndPoint)tls.LocalEndPoints[0]).Port;

    var verified = Run(null, null, "--csv", "--server", $"Server=localhost:{port};Database=main;Tls=VerifyFull;Tls Root Certificate={pem}", "SELECT 41 + 1 AS answer");
    Assert.That((verified.Error, verified.Out), Is.EqualTo(("", "answer\n42\n")));
    var url = Run(null, null, "--csv", $"zt://localhost:{port}/main?tls=VerifyFull&tlsrootcertificate={Uri.EscapeDataString(pem)}", "SELECT 43 AS answer");
    Assert.That((url.Error, url.Out), Is.EqualTo(("", "answer\n43\n")));
    // Without the root, the server's certificate is not trusted.
    Assert.Throws<ZoneTreeSqlException>(() => Run(null, null, "--server", $"Server=localhost:{port};Database=main;Tls=VerifyFull;Connect Timeout=5", "SELECT 1"));
  }

  [Test]
  public async Task AClientCertificateCanBeTheWholeLogin()
  {
    using var authority = Authority("ztsql clients");
    using var serverCertificate = Issue(authority, "localhost", "1.3.6.1.5.5.7.3.1");
    using var appCertificate = Issue(authority, "app", ClientAuthentication);
    using var adaCertificate = Issue(authority, User, ClientAuthentication);
    var root = Path.Combine(directory, "root.pem");
    File.WriteAllText(root, authority.ExportCertificatePem());
    string Pfx(string name, X509Certificate2 certificate)
    {
      var file = Path.Combine(directory, name + ".pfx");
      File.WriteAllBytes(file, certificate.Export(X509ContentType.Pkcs12));
      return file;
    }
    var appFile = Pfx("app", appCertificate);
    var adaFile = Pfx(User, adaCertificate);
    host.Users["app"] = ZoneTreeSqlServerUser.CreateForCertificate("app", new Dictionary<string, ZoneTreeSqlRole> { ["main"] = ZoneTreeSqlRole.Read });
    // TCP binds users to their certificates; the administrator comes through a Unix socket, with a password.
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    var options = new ZoneTreeSqlServerOptions
    {
      Users = host,
      Administration = host,
      TlsCertificate = serverCertificate,
      TlsClientCertificateMode = ZoneTreeSqlClientCertificateMode.VerifyFull,
    };
    options.TlsClientCertificateRoots.Add(X509CertificateLoader.LoadCertificate(authority.RawData));
    options.EndPoints.Add(new IPEndPoint(IPAddress.Loopback, 0));
    var adminSocket = Path.Combine(Path.GetTempPath(), $"zt-{Guid.NewGuid():N}"[..11] + ".sock");
    options.EndPoints.Add(new UnixDomainSocketEndPoint(adminSocket));
    options.Databases["main"] = database;
    await using var bound = await ZoneTreeSqlServer.StartAsync(options);
    var port = ((IPEndPoint)bound.LocalEndPoints[0]).Port;
    string Server(string user, string certificate) =>
        $"Server=localhost:{port};Database=main;User={user};Tls Root Certificate={root};Tls Client Certificate={certificate}";

    // The certificate is app's whole login: nothing is asked.
    var app = Run(null, null, "--csv", "--server", Server("app", appFile), "SELECT 42 AS answer");
    Assert.That((app.Error, app.Out), Is.EqualTo(("", "answer\n42\n")));
    // ada has a password too, asked for once the server wants it.
    var answers = new Answers(UserPassword);
    var ada = Run(null, answers, "--csv", "--server", Server(User, adaFile), "SELECT 43 AS answer");
    Assert.That((ada.Error, ada.Out), Is.EqualTo(("", "answer\n43\n")));
    Assert.That(answers.Prompts, Has.Count.EqualTo(1));

    // An administrator makes certificate users, and .users tells them apart.
    var admin = Run(".set-user bot --certificate --role main=write\n.mode csv\n.users\n", new Answers(AdminPassword),
        $"zt+unix://{Admin}@{adminSocket}?database=main");
    Assert.That(admin.Error, Is.Empty);
    Assert.That(admin.Out, Does.Contain("app,false,certificate,main=read\n").And.Contain("bot,false,certificate,main=write\n")
        .And.Contain($"{User},false,password,main=write\n"));
    File.Delete(adminSocket);
  }

  [Test]
  public async Task APeerLoginNeedsNoPassword()
  {
    if (!OperatingSystem.IsLinux())
    {
      Assert.Ignore("Peer credentials are Linux's.");
      return;
    }
    // The user running the tests logs in as itself; the kernel tells the server who that is.
    var me = Environment.UserName;
    host.Users[me] = ZoneTreeSqlServerUser.Create(me, "unused-secret", new Dictionary<string, ZoneTreeSqlRole> { ["main"] = ZoneTreeSqlRole.Read });
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    var peerSocket = Path.Combine(Path.GetTempPath(), $"zt-{Guid.NewGuid():N}"[..11] + ".sock");
    var options = new ZoneTreeSqlServerOptions { Users = host, UnixPeerLogins = true };
    options.EndPoints.Add(new UnixDomainSocketEndPoint(peerSocket));
    options.Databases["main"] = database;
    await using (await ZoneTreeSqlServer.StartAsync(options))
    {
      var answers = new Answers();
      var result = Run(null, answers, "--csv", $"zt+unix://{me}@{peerSocket}?database=main", "SELECT 7 AS n");
      Assert.That((result.Error, result.Out), Is.EqualTo(("", "n\n7\n")));
      Assert.That(answers.Prompts, Is.Empty);
      // Another user's name is refused, even with its password.
      var other = Assert.Throws<ZoneTreeSqlException>(() => Run(null, new Answers(AdminPassword), $"zt+unix://{Admin}@{peerSocket}?database=main", "SELECT 1"));
      Assert.That(other.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Perm));
    }
    File.Delete(peerSocket);
  }

  [Test]
  public void ACertificateUserNeedsAServerThatBindsThem()
  {
    var result = RunAsAdmin(".set-user bot --certificate\n.set-user bot --certificate --keep-password\n");
    Assert.That(result.Error, Does.Contain("does not bind users to client certificates"));
    Assert.That(result.Error, Does.Contain("give one of them"));
  }

  const string ClientAuthentication = "1.3.6.1.5.5.7.3.2";

  static X509Certificate2 Authority(string name)
  {
    using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256);
    request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
    request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
    request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
    using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
    return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.Exportable);
  }

  /// <summary>A certificate the authority signs for a name, as a DNS name, for a usage (server or client authentication).</summary>
  static X509Certificate2 Issue(X509Certificate2 authority, string name, string usage)
  {
    using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256);
    var san = new SubjectAlternativeNameBuilder();
    san.AddDnsName(name);
    request.CertificateExtensions.Add(san.Build());
    request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
    request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
    request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(usage)], false));
    request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(authority, true, false));
    var serial = RandomNumberGenerator.GetBytes(16);
    serial[0] &= 0x7F;
    using var issued = request.Create(authority, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1), serial);
    using var withKey = issued.CopyWithPrivateKey(key);
    return X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.Exportable);
  }

  static X509Certificate2 SelfSigned(string name)
  {
    using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256);
    var san = new SubjectAlternativeNameBuilder();
    san.AddDnsName(name);
    request.CertificateExtensions.Add(san.Build());
    request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
    request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
    using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
    return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.Exportable);
  }

  /// <summary>The server's host: in-memory databases, and users in memory.</summary>
  sealed class Host : IZoneTreeSqlServerAdministration, IZoneTreeSqlUserStore, IDisposable
  {
    readonly ConcurrentDictionary<string, ZoneTreeSqlDatabase> databases = new(StringComparer.OrdinalIgnoreCase);

    public ConcurrentDictionary<string, ZoneTreeSqlServerUser> Users { get; } = new(StringComparer.Ordinal);

    public List<(string Name, bool SingleFile)> Created { get; } = [];

    public List<string> Dropped { get; } = [];

    public ZoneTreeSqlDatabase Open(string name) => databases[name] = ZoneTreeSqlDatabase.OpenInMemory();

    public ValueTask<ZoneTreeSqlDatabase> CreateDatabaseAsync(string name, bool singleFile, CancellationToken cancellationToken)
    {
      Created.Add((name, singleFile));
      return ValueTask.FromResult(Open(name));
    }

    public ValueTask DropDatabaseAsync(string name, ZoneTreeSqlDatabase database, CancellationToken cancellationToken)
    {
      Dropped.Add(name);
      databases.TryRemove(name, out _);
      database.Dispose();
      return ValueTask.CompletedTask;
    }

    public ValueTask<IReadOnlyList<ZoneTreeSqlServerUser>> ListUsersAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult<IReadOnlyList<ZoneTreeSqlServerUser>>(Users.Values.ToList());

    public ValueTask SetUserAsync(ZoneTreeSqlServerUser user, CancellationToken cancellationToken)
    {
      Users[user.Name] = user;
      return ValueTask.CompletedTask;
    }

    public ValueTask<bool> RemoveUserAsync(string name, CancellationToken cancellationToken) => ValueTask.FromResult(Users.TryRemove(name, out _));

    /// <summary>Where backups go; none refuses them.</summary>
    public string BackupDirectory { get; set; }

    public async ValueTask<string> BackupDatabaseAsync(string name, ZoneTreeSqlDatabase database, string backup, bool? singleFile,
        CancellationToken cancellationToken)
    {
      if (BackupDirectory == null)
        throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Error, "The server's host keeps no backups.");
      var path = Path.Combine(BackupDirectory, backup ?? name + "-backup");
      await database.BackupAsync(path, singleFile, cancellationToken);
      return path;
    }

    public ValueTask<ZoneTreeSqlServerUser> FindAsync(string name, CancellationToken cancellationToken) =>
        ValueTask.FromResult(name != null && Users.TryGetValue(name, out var user) ? user : null);

    public void Dispose()
    {
      foreach (var database in databases.Values)
        database.Dispose();
    }
  }
}
