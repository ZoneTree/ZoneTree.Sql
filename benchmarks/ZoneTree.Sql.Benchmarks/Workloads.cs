using System.Diagnostics;
using SQLitePCL;

namespace ZoneTree.Sql.Benchmarks;

/// <summary>A prepared statement of either engine, for the workloads below.</summary>
public interface IWStatement
{
  void Bind(int index, long value);

  void Bind(int index, string value);

  bool Step();

  long Long(int column);

  string Text(int column);

  void Reset();

  /// <summary>Runs a statement that returns no rows.</summary>
  void Run();
}

/// <summary>A connection of either engine, for the workloads below.</summary>
public interface IWDatabase : IDisposable
{
  string Name { get; }

  void Exec(string sql);

  IWStatement Prepare(string sql);

  long Scalar(string sql);

  /// <summary>Runs a body in a write transaction and commits it, running it again on a conflict. Returns the attempts.</summary>
  int Write(Action body);

  /// <summary>Another connection to the same database, for another thread.</summary>
  IWDatabase Connect();

  /// <summary>Writes memory to disk and settles background work.</summary>
  void Settle();
}

sealed class ZtWDatabase : IWDatabase
{
  readonly ZoneTreeSqlDatabase database;

  readonly ZoneTreeSqlSession session;

  readonly bool owner;

  readonly List<ZoneTreeSqlStatement> statements = [];

  public ZtWDatabase(string directory, bool serialized)
  {
    database = ZoneTreeSqlDatabase.Open(BenchStorage.Apply(new ZoneTreeSqlOptions
    {
      DataDirectory = directory,
      WriteConcurrency = serialized ? WriteConcurrency.Serialized : WriteConcurrency.Optimistic,
    }));
    owner = true;
    session = database.OpenSession();
  }

  ZtWDatabase(ZoneTreeSqlDatabase database)
  {
    this.database = database;
    session = database.OpenSession();
  }

  public string Name => "zonetree-sql";

  public void Exec(string sql) => session.Execute(sql);

  public IWStatement Prepare(string sql)
  {
    var s = session.Prepare(sql);
    statements.Add(s);
    return new Statement(s);
  }

  public long Scalar(string sql)
  {
    using var s = session.Prepare(sql);
    return s.Step() ? s.GetInt64(0) : 0;
  }

  public int Write(Action body)
  {
    var attempts = 0;
    session.Execute(_ =>
    {
      if (++attempts > 1)
      {
        foreach (var s in statements)
          s.Reset();
      }
      body();
    }, int.MaxValue);
    return attempts;
  }

  public IWDatabase Connect() => new ZtWDatabase(database);

  public void Settle() => database.Checkpoint();

  public void Dispose()
  {
    foreach (var s in statements)
      s.Dispose();
    session.Dispose();
    if (owner)
      database.Dispose();
  }

  sealed class Statement(ZoneTreeSqlStatement s) : IWStatement
  {
    public void Bind(int index, long value) => s.Bind(index, value);

    public void Bind(int index, string value) => s.Bind(index, value);

    public bool Step() => s.Step();

    public long Long(int column) => s.GetInt64(column);

    public string Text(int column) => s.GetString(column);

    public void Reset() => s.Reset();

    public void Run() => s.Execute();
  }
}

sealed class SqliteBusyException(string message) : Exception(message);

sealed class SqliteWDatabase : IWDatabase
{
  readonly sqlite3 db;

  readonly string path;

  readonly List<sqlite3_stmt> statements = [];

  public SqliteWDatabase(string path)
  {
    this.path = path;
    var rc = raw.sqlite3_open_v2(path, out db, raw.SQLITE_OPEN_READWRITE | raw.SQLITE_OPEN_CREATE | raw.SQLITE_OPEN_NOMUTEX, null);
    if (rc != raw.SQLITE_OK)
      throw new InvalidOperationException($"sqlite3_open_v2: {rc}");
    // As the OLTP benchmarks: WAL, NORMAL, a 1 GB page cache and memory map.
    Exec("PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA cache_size=-1048576; PRAGMA mmap_size=1073741824; PRAGMA temp_store=MEMORY;");
    raw.sqlite3_busy_timeout(db, 60_000);
  }

  public string Name => "sqlite";

  internal Exception Error(int rc)
  {
    var message = raw.sqlite3_errmsg(db).utf8_to_string();
    return (rc & 0xff) is raw.SQLITE_BUSY or raw.SQLITE_LOCKED ? new SqliteBusyException(message) : new InvalidOperationException(message);
  }

  public void Exec(string sql)
  {
    var rc = raw.sqlite3_exec(db, sql);
    if (rc != raw.SQLITE_OK)
      throw Error(rc);
  }

  public IWStatement Prepare(string sql)
  {
    if (raw.sqlite3_prepare_v2(db, sql, out var s) != raw.SQLITE_OK)
      throw new InvalidOperationException(raw.sqlite3_errmsg(db).utf8_to_string());
    statements.Add(s);
    return new Statement(this, s);
  }

  public long Scalar(string sql)
  {
    if (raw.sqlite3_prepare_v2(db, sql, out var s) != raw.SQLITE_OK)
      throw new InvalidOperationException(raw.sqlite3_errmsg(db).utf8_to_string());
    try
    {
      return raw.sqlite3_step(s) == raw.SQLITE_ROW ? raw.sqlite3_column_int64(s, 0) : 0;
    }
    finally
    {
      raw.sqlite3_finalize(s);
    }
  }

  /// <summary>BEGIN IMMEDIATE: SQLite's single writer waits for the lock rather than failing at its first write.</summary>
  public int Write(Action body)
  {
    for (var attempts = 1; ; ++attempts)
    {
      Exec("BEGIN IMMEDIATE");
      try
      {
        body();
        Exec("COMMIT");
        return attempts;
      }
      catch (SqliteBusyException)
      {
        raw.sqlite3_exec(db, "ROLLBACK");
        foreach (var s in statements)
          raw.sqlite3_reset(s);
      }
      catch
      {
        raw.sqlite3_exec(db, "ROLLBACK");
        throw;
      }
    }
  }

  public IWDatabase Connect() => new SqliteWDatabase(path);

  public void Settle() => Exec("PRAGMA wal_checkpoint(TRUNCATE)");

  public void Dispose()
  {
    foreach (var s in statements)
      raw.sqlite3_finalize(s);
    raw.sqlite3_close_v2(db);
  }

  sealed class Statement(SqliteWDatabase owner, sqlite3_stmt s) : IWStatement
  {
    public void Bind(int index, long value) => raw.sqlite3_bind_int64(s, index, value);

    public void Bind(int index, string value) => raw.sqlite3_bind_text(s, index, value);

    public bool Step()
    {
      var rc = raw.sqlite3_step(s);
      if (rc == raw.SQLITE_ROW)
        return true;
      if (rc == raw.SQLITE_DONE)
        return false;
      var e = owner.Error(rc);
      raw.sqlite3_reset(s);
      throw e;
    }

    public long Long(int column) => raw.sqlite3_column_int64(s, column);

    public string Text(int column) => raw.sqlite3_column_text(s, column).utf8_to_string();

    public void Reset() => raw.sqlite3_reset(s);

    public void Run()
    {
      var rc = raw.sqlite3_step(s);
      if (rc is raw.SQLITE_DONE or raw.SQLITE_ROW)
      {
        raw.sqlite3_reset(s);
        return;
      }
      var e = owner.Error(rc);
      raw.sqlite3_reset(s);
      throw e;
    }
  }
}

/// <summary>
/// The plan's workloads beyond O1-O7: O8 (bank transfers, TPC-C-like new-order/payment),
/// O9 (durable commits), O10 (mixed reads and writes), O11 (hot-row counters), L1 (open
/// time), L2 (first query in a new process), L3 (peak memory, disk size) and L4 (CREATE
/// INDEX, DELETE of every row, DROP TABLE).
/// </summary>
/// <remarks>
///   workloads [rows] [ops] [o8,o9,o10,o11,l1,l2,l3,l4] [zonetree-sql,sqlite]
/// Every write workload ends with a check that fails loudly when an engine lost or doubled
/// a write: transfers conserve money, TPC-C's consistency conditions hold, counters count.
/// </remarks>
public static class Workloads
{
  const string CrashLoad = "w-crash-load", FirstQuery = "w-first-query", Memory = "w-memory";

  public static bool Handles(string command) => command is "workloads" or CrashLoad or FirstQuery or Memory;

  enum Unit
  {
    Rate,
    Milliseconds,
    Megabytes,
  }

  static readonly List<(string Workload, string Engine, double Value, Unit Unit)> results = [];

  static readonly List<string> notes = [];

  static void Report(string workload, string engine, double value, Unit unit) => results.Add((workload, engine, value, unit));

  static void Note(string text) => notes.Add(text);

  public static void Run(string dataRoot, string[] args)
  {
    if (args[0] != "workloads" && args[1] == "sqlite")
      Batteries_V2.Init();
    switch (args[0])
    {
      case CrashLoad:
        ChildCrashLoad(args[1], args[2], int.Parse(args[3]));
        return;
      case FirstQuery:
        ChildFirstQuery(args[1], args[2]);
        return;
      case Memory:
        ChildMemory(args[1], args[2], int.Parse(args[3]));
        return;
    }
    var rows = args.Length > 1 ? int.Parse(args[1]) : 1_000_000;
    var ops = args.Length > 2 ? int.Parse(args[2]) : 100_000;
    var which = (args.Length > 3 ? args[3] : "o8,o9,o10,o11,l1,l2,l3,l4").Split(',').ToHashSet();
    var engines = (args.Length > 4 ? args[4] : "zonetree-sql,sqlite").Split(',');
    if (engines.Contains("sqlite"))
      Batteries_V2.Init();
    var root = Path.Combine(dataRoot, "workloads");
    if (Directory.Exists(root))
      Directory.Delete(root, true);
    foreach (var engine in engines)
    {
      var dir = Path.Combine(root, engine);
      if (which.Overlaps(["o8", "o10", "l1", "l2"]))
        Accounts(engine, Path.Combine(dir, "accounts"), rows, ops, which);
      if (which.Contains("o8"))
        Tpcc.Run(engine, Path.Combine(dir, "tpcc"), ops / 2);
      if (which.Contains("o9"))
        Durable(engine, Path.Combine(dir, "durable"), Math.Clamp(ops / 50, 200, 2000));
      if (which.Contains("o11"))
        HotRows(engine, dir, ops);
      if (which.Contains("l1"))
        OpenAfterCrash(engine, Path.Combine(dir, "crash"), rows);
      if (which.Contains("l3"))
        PeakMemory(engine, Path.Combine(dir, "memory"), rows);
      if (which.Contains("l4"))
        IndexAndDrop(engine, Path.Combine(dir, "ddl"), rows);
      if (Directory.Exists(dir))
        Directory.Delete(dir, true);
      if (engine == "zonetree-sql")
        ZoneTreeSqlConnection.ClearAllPools();
      GC.Collect();
    }
    Print(engines);
    if (Directory.Exists(root))
      Directory.Delete(root, true);
  }

  static void Print(string[] engines)
  {
    Console.WriteLine($"{"workload",-58}{engines.Select(e => $"{e,18}").Aggregate("", string.Concat)}{(engines.Length == 2 ? $"{"zt better",11}" : "")}");
    foreach (var workload in results.Select(r => r.Workload).Distinct())
    {
      Console.Write($"{workload,-58}");
      var values = new List<(double Value, Unit Unit)>();
      foreach (var engine in engines)
      {
        var hit = results.Where(r => r.Workload == workload && r.Engine == engine).ToList();
        if (hit.Count == 0)
        {
          Console.Write($"{"-",18}");
          continue;
        }
        var (_, _, value, unit) = hit[0];
        values.Add((value, unit));
        Console.Write(unit switch
        {
          Unit.Rate => $"{value,12:N0} ops/s",
          Unit.Milliseconds => $"{value,15:N1} ms",
          _ => $"{value,15:N1} MB",
        });
      }
      if (engines.Length == 2 && values.Count == 2)
      {
        var ratio = values[0].Unit == Unit.Rate ? values[0].Value / values[1].Value : values[1].Value / values[0].Value;
        Console.Write($"{ratio,10:N2}x");
      }
      Console.WriteLine();
    }
    if (BenchStorage.Report)
      foreach (var hit in results)
        Console.WriteLine($"DETAIL|{hit.Workload}|{hit.Value:R}");
    foreach (var note in notes)
      Console.WriteLine(note);
  }

  static IWDatabase Open(string engine, string dir, bool serialized = false)
  {
    Directory.CreateDirectory(dir);
    return engine switch
    {
      "zonetree-sql" => new ZtWDatabase(dir, serialized),
      "sqlite" => new SqliteWDatabase(Path.Combine(dir, "db.sqlite")),
      _ => throw new ArgumentException(engine),
    };
  }

  static bool IsBusy(Exception e) => e is SqliteBusyException || e is ZoneTreeSqlException { Code: ZoneTreeSqlErrorCode.Busy };

  /// <summary>Runs an autocommit statement, again after the engine gave up waiting. Returns the extra runs.</summary>
  static int Autocommit(IWStatement s)
  {
    for (var extra = 0; ; ++extra)
    {
      try
      {
        s.Run();
        return extra;
      }
      catch (Exception e) when (IsBusy(e))
      {
        s.Reset();
      }
    }
  }

  static TimeSpan Parallel(int threads, Action<int> body)
  {
    using var start = new ManualResetEventSlim(false);
    using var ready = new CountdownEvent(threads);
    var list = new List<Thread>();
    Exception failure = null;
    for (var t = 0; t < threads; ++t)
    {
      var id = t;
      var thread = new Thread(() =>
      {
        ready.Signal();
        start.Wait();
        try
        {
          body(id);
        }
        catch (Exception e)
        {
          failure ??= e;
        }
      });
      thread.Start();
      list.Add(thread);
    }
    ready.Wait();
    var sw = Stopwatch.StartNew();
    start.Set();
    foreach (var thread in list)
      thread.Join();
    if (failure != null)
      throw new InvalidOperationException("a worker failed", failure);
    return sw.Elapsed;
  }

  static void Check(string engine, string what, long actual, long expected)
  {
    if (actual != expected)
      Note($"CHECK FAILED {engine}: {what}: {actual:N0}, expected {expected:N0}");
  }

  // Accounts: O8 bank transfers, O10 mixed reads and writes, then L1 and L2 on the same files.

  const string AccountsTable = "CREATE TABLE accounts (id INTEGER PRIMARY KEY, balance INTEGER NOT NULL, owner TEXT NOT NULL)";

  const long OpeningBalance = 1_000;

  static void LoadAccounts(IWDatabase db, int rows)
  {
    db.Exec(AccountsTable);
    var insert = db.Prepare("INSERT INTO accounts (id, balance, owner) VALUES (?1, ?2, ?3)");
    for (var first = 1; first <= rows; first += 10_000)
    {
      var last = Math.Min(rows, first + 9_999);
      db.Write(() =>
      {
        for (var id = first; id <= last; ++id)
        {
          insert.Bind(1, id);
          insert.Bind(2, OpeningBalance);
          insert.Bind(3, $"owner {id:D10} of an account in the workload");
          insert.Run();
        }
      });
    }
  }

  static void Accounts(string engine, string dir, int rows, int ops, HashSet<string> which)
  {
    using (var db = Open(engine, dir))
    {
      LoadAccounts(db, rows);
      db.Settle();
      long writes = 0;
      if (which.Contains("o8"))
      {
        foreach (var threads in new[] { 1, 16 })
        {
          var workers = Enumerable.Range(0, threads).Select(_ => db.Connect()).ToArray();
          var per = ops / threads;
          var retries = new long[threads];
          var elapsed = Parallel(threads, t =>
          {
            var w = workers[t];
            var read = w.Prepare("SELECT balance FROM accounts WHERE id = ?1");
            var write = w.Prepare("UPDATE accounts SET balance = ?2 WHERE id = ?1");
            var r = new Random(1000 + t);
            for (var i = 0; i < per; ++i)
            {
              var a = r.Next(1, rows + 1);
              var b = r.Next(1, rows);
              if (b >= a)
                ++b;
              var amount = r.Next(1, 100);
              retries[t] += w.Write(() =>
              {
                read.Bind(1, a);
                read.Step();
                var balanceA = read.Long(0);
                read.Reset();
                read.Bind(1, b);
                read.Step();
                var balanceB = read.Long(0);
                read.Reset();
                if (balanceA < amount)
                  return;
                write.Bind(1, a);
                write.Bind(2, balanceA - amount);
                write.Run();
                write.Bind(1, b);
                write.Bind(2, balanceB + amount);
                write.Run();
              }) - 1;
            }
          });
          foreach (var w in workers)
            w.Dispose();
          Report($"O8 bank transfer (read 2, update 2), {threads} thread{(threads > 1 ? "s" : "")}", engine, per * threads / elapsed.TotalSeconds, Unit.Rate);
          if (retries.Sum() > 0)
            Note($"  {engine} O8 bank, {threads} threads: {retries.Sum():N0} retried transactions");
          Check(engine, $"O8 bank, {threads} threads: total balance", db.Scalar("SELECT sum(balance) FROM accounts"), rows * OpeningBalance);
        }
      }
      if (which.Contains("o10"))
      {
        foreach (var writePercent in new[] { 5, 50 })
        {
          const int threads = 16;
          var workers = Enumerable.Range(0, threads).Select(_ => db.Connect()).ToArray();
          // Each client runs the base count, so the timing spans more than one pause or late thread.
          var per = ops;
          var written = new long[threads];
          var extra = new long[threads];
          var elapsed = Parallel(threads, t =>
          {
            var w = workers[t];
            var read = w.Prepare("SELECT balance, owner FROM accounts WHERE id = ?1");
            var write = w.Prepare("UPDATE accounts SET balance = balance + 1 WHERE id = ?1");
            var r = new Random(2000 + t + writePercent);
            long sum = 0;
            for (var i = 0; i < per; ++i)
            {
              var id = r.Next(1, rows + 1);
              if (r.Next(100) < writePercent)
              {
                write.Bind(1, id);
                extra[t] += Autocommit(write);
                ++written[t];
              }
              else
              {
                read.Bind(1, id);
                if (read.Step())
                  sum += read.Long(0) + read.Text(1).Length;
                read.Reset();
              }
            }
          });
          foreach (var w in workers)
            w.Dispose();
          writes += written.Sum();
          Report($"O10 mixed {100 - writePercent}/{writePercent} reads/writes, 16 threads", engine, per * threads / elapsed.TotalSeconds, Unit.Rate);
          if (extra.Sum() > 0)
            Note($"  {engine} O10 {100 - writePercent}/{writePercent}: {extra.Sum():N0} statements gave up waiting and ran again");
          Check(engine, $"O10 {100 - writePercent}/{writePercent}: total balance", db.Scalar("SELECT sum(balance) FROM accounts"), rows * OpeningBalance + writes);
        }
      }
      db.Settle();
    }
    if (which.Contains("l1"))
    {
      // Empty: a database with one empty table.
      var empty = Path.Combine(Path.GetDirectoryName(dir), "empty");
      using (var db = Open(engine, empty))
        db.Exec(AccountsTable);
      Report("L1 open and first point query, empty", engine, OpenTime(engine, empty, 5), Unit.Milliseconds);
      Report($"L1 open and first point query, {rows:N0} rows", engine, OpenTime(engine, dir, 5), Unit.Milliseconds);
    }
    if (which.Contains("l2"))
    {
      var times = Enumerable.Range(0, 3).Select(_ => Child(FirstQuery, [engine, dir], tiered: true).Elapsed.TotalMilliseconds).Order().ToList();
      Report("L2 new process: open, one point query, exit (JIT)", engine, times[1], Unit.Milliseconds);
      // The same in a NativeAOT binary: benchmarks/ZoneTree.Sql.FirstQuery, published.
      if (Environment.GetEnvironmentVariable("ZTSQL_FIRST_QUERY_AOT") is { Length: > 0 } aot)
      {
        var aotTimes = Enumerable.Range(0, 3).Select(_ => Native(aot, [engine, dir]).TotalMilliseconds).Order().ToList();
        Report("L2 new process: open, one point query, exit (NativeAOT)", engine, aotTimes[1], Unit.Milliseconds);
      }
    }
  }

  /// <summary>The median time to open a database and run its first point query.</summary>
  static double OpenTime(string engine, string dir, int repeats)
  {
    var times = new List<double>();
    for (var i = 0; i < repeats + 1; ++i)
    {
      // Open and the first query; closing is not counted.
      var sw = Stopwatch.StartNew();
      using var db = Open(engine, dir);
      PointQuery(db);
      if (i > 0)
        times.Add(sw.Elapsed.TotalMilliseconds);
    }
    times.Sort();
    return times[times.Count / 2];
  }

  static long PointQuery(IWDatabase db)
  {
    var s = db.Prepare("SELECT balance FROM accounts WHERE id = 1");
    var result = s.Step() ? s.Long(0) : -1;
    s.Reset();
    return result;
  }

  /// <summary>Runs this program again with a child command; returns its wall time and output.</summary>
  static (TimeSpan Elapsed, string Output) Child(string command, string[] arguments, bool tiered = false, bool serverGc = true)
  {
    var info = new ProcessStartInfo(Environment.ProcessPath) { RedirectStandardOutput = true, UseShellExecute = false };
    info.ArgumentList.Add(typeof(Workloads).Assembly.Location);
    info.ArgumentList.Add(command);
    foreach (var a in arguments)
      info.ArgumentList.Add(a);
    if (tiered)
      info.Environment.Remove("DOTNET_TieredCompilation");
    if (!serverGc)
      info.Environment["DOTNET_gcServer"] = "0";
    var sw = Stopwatch.StartNew();
    using var process = Process.Start(info);
    var output = process.StandardOutput.ReadToEnd();
    process.WaitForExit();
    return (sw.Elapsed, output);
  }

  /// <summary>Runs a native binary; returns its wall time.</summary>
  static TimeSpan Native(string path, string[] arguments)
  {
    var info = new ProcessStartInfo(path) { RedirectStandardOutput = true, UseShellExecute = false };
    foreach (var a in arguments)
      info.ArgumentList.Add(a);
    var sw = Stopwatch.StartNew();
    using var process = Process.Start(info);
    process.StandardOutput.ReadToEnd();
    process.WaitForExit();
    return sw.Elapsed;
  }

  static void ChildFirstQuery(string engine, string dir)
  {
    using var db = Open(engine, dir);
    Console.WriteLine(PointQuery(db));
  }

  /// <summary>L1 after a crash: a child loads in transactions of 10K rows, then kills itself.</summary>
  static void OpenAfterCrash(string engine, string dir, int rows)
  {
    Child(CrashLoad, [engine, dir, rows.ToString()]);
    var sw = Stopwatch.StartNew();
    long found;
    using (var db = Open(engine, dir))
    {
      found = PointQuery(db);
      Report($"L1 open and first point query after a kill, {rows:N0} rows", engine, sw.Elapsed.TotalMilliseconds, Unit.Milliseconds);
    }
    Check(engine, "L1 after a kill: account 1", found, OpeningBalance);
    using (var db = Open(engine, dir))
      Check(engine, "L1 after a kill: accounts", db.Scalar("SELECT count(*) FROM accounts"), rows);
  }

  static void ChildCrashLoad(string engine, string dir, int rows)
  {
    var db = Open(engine, dir);
    LoadAccounts(db, rows);
    Console.Out.Flush();
    Process.GetCurrentProcess().Kill();
  }

  // O8, TPC-C-like: new-order and payment, half each, on 16 warehouses.

  static class Tpcc
  {
    const int Warehouses = 16, Districts = 10, Customers = 3000, Items = 100_000;

    const int CLast = 157, CId = 259, CItem = 7911;

    static readonly string[] Syllables = ["BAR", "OUGHT", "ABLE", "PRI", "PRES", "ESE", "ANTI", "CALLY", "ATION", "EING"];

    static readonly string[] Schema =
    [
      "CREATE TABLE warehouse (w_id INTEGER PRIMARY KEY, w_name TEXT NOT NULL, w_tax INTEGER NOT NULL, w_ytd INTEGER NOT NULL)",
      "CREATE TABLE district (d_w_id INTEGER NOT NULL, d_id INTEGER NOT NULL, d_name TEXT NOT NULL, d_tax INTEGER NOT NULL, " +
          "d_ytd INTEGER NOT NULL, d_next_o_id INTEGER NOT NULL, PRIMARY KEY (d_w_id, d_id)) WITHOUT ROWID",
      "CREATE TABLE customer (c_w_id INTEGER NOT NULL, c_d_id INTEGER NOT NULL, c_id INTEGER NOT NULL, c_first TEXT NOT NULL, " +
          "c_last TEXT NOT NULL, c_credit TEXT NOT NULL, c_discount INTEGER NOT NULL, c_balance INTEGER NOT NULL, " +
          "c_ytd_payment INTEGER NOT NULL, c_payment_cnt INTEGER NOT NULL, c_data TEXT NOT NULL, PRIMARY KEY (c_w_id, c_d_id, c_id)) WITHOUT ROWID",
      "CREATE INDEX customer_last ON customer (c_w_id, c_d_id, c_last, c_first)",
      "CREATE TABLE item (i_id INTEGER PRIMARY KEY, i_name TEXT NOT NULL, i_price INTEGER NOT NULL, i_data TEXT NOT NULL)",
      "CREATE TABLE stock (s_w_id INTEGER NOT NULL, s_i_id INTEGER NOT NULL, s_quantity INTEGER NOT NULL, s_dist TEXT NOT NULL, " +
          "s_ytd INTEGER NOT NULL, s_order_cnt INTEGER NOT NULL, s_remote_cnt INTEGER NOT NULL, s_data TEXT NOT NULL, " +
          "PRIMARY KEY (s_w_id, s_i_id)) WITHOUT ROWID",
      "CREATE TABLE orders (o_w_id INTEGER NOT NULL, o_d_id INTEGER NOT NULL, o_id INTEGER NOT NULL, o_c_id INTEGER NOT NULL, " +
          "o_entry_d INTEGER NOT NULL, o_ol_cnt INTEGER NOT NULL, o_all_local INTEGER NOT NULL, PRIMARY KEY (o_w_id, o_d_id, o_id)) WITHOUT ROWID",
      "CREATE TABLE new_order (no_w_id INTEGER NOT NULL, no_d_id INTEGER NOT NULL, no_o_id INTEGER NOT NULL, " +
          "PRIMARY KEY (no_w_id, no_d_id, no_o_id)) WITHOUT ROWID",
      "CREATE TABLE order_line (ol_w_id INTEGER NOT NULL, ol_d_id INTEGER NOT NULL, ol_o_id INTEGER NOT NULL, ol_number INTEGER NOT NULL, " +
          "ol_i_id INTEGER NOT NULL, ol_supply_w_id INTEGER NOT NULL, ol_quantity INTEGER NOT NULL, ol_amount INTEGER NOT NULL, " +
          "ol_dist_info TEXT NOT NULL, PRIMARY KEY (ol_w_id, ol_d_id, ol_o_id, ol_number)) WITHOUT ROWID",
      "CREATE TABLE history (h_c_id INTEGER NOT NULL, h_c_d_id INTEGER NOT NULL, h_c_w_id INTEGER NOT NULL, h_d_id INTEGER NOT NULL, " +
          "h_w_id INTEGER NOT NULL, h_date INTEGER NOT NULL, h_amount INTEGER NOT NULL, h_data TEXT NOT NULL)",
    ];

    static string LastName(int n) => Syllables[n / 100] + Syllables[n / 10 % 10] + Syllables[n % 10];

    static int NURand(Random r, int a, int x, int y, int c) => (((r.Next(0, a + 1) | r.Next(x, y + 1)) + c) % (y - x + 1)) + x;

    static string Letters(Random r, int min, int max)
    {
      var chars = new char[r.Next(min, max + 1)];
      for (var i = 0; i < chars.Length; ++i)
        chars[i] = (char)('a' + r.Next(26));
      return new string(chars);
    }

    static void Batched(IWDatabase db, int count, Action<int> row)
    {
      for (var first = 0; first < count; first += 10_000)
      {
        var last = Math.Min(count, first + 10_000);
        db.Write(() =>
        {
          for (var i = first; i < last; ++i)
            row(i);
        });
      }
    }

    static void Load(IWDatabase db)
    {
      foreach (var sql in Schema)
        db.Exec(sql);
      var r = new Random(77);
      var item = db.Prepare("INSERT INTO item VALUES (?1, ?2, ?3, ?4)");
      Batched(db, Items, i =>
      {
        item.Bind(1, i + 1);
        item.Bind(2, Letters(r, 14, 24));
        item.Bind(3, r.Next(100, 10_001));
        item.Bind(4, Letters(r, 26, 50));
        item.Run();
      });
      var warehouse = db.Prepare("INSERT INTO warehouse VALUES (?1, ?2, ?3, ?4)");
      var district = db.Prepare("INSERT INTO district VALUES (?1, ?2, ?3, ?4, ?5, 1)");
      var customer = db.Prepare("INSERT INTO customer VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, 1000, 1, ?9)");
      var stock = db.Prepare("INSERT INTO stock VALUES (?1, ?2, ?3, ?4, 0, 0, 0, ?5)");
      for (var w = 1; w <= Warehouses; ++w)
      {
        var wid = w;
        db.Write(() =>
        {
          warehouse.Bind(1, wid);
          warehouse.Bind(2, Letters(r, 6, 10));
          warehouse.Bind(3, r.Next(0, 2001));
          warehouse.Bind(4, 30_000_000);
          warehouse.Run();
          for (var d = 1; d <= Districts; ++d)
          {
            district.Bind(1, wid);
            district.Bind(2, d);
            district.Bind(3, Letters(r, 6, 10));
            district.Bind(4, r.Next(0, 2001));
            district.Bind(5, 3_000_000);
            district.Run();
          }
        });
        Batched(db, Districts * Customers, i =>
        {
          var c = i % Customers + 1;
          customer.Bind(1, wid);
          customer.Bind(2, i / Customers + 1);
          customer.Bind(3, c);
          customer.Bind(4, Letters(r, 8, 16));
          customer.Bind(5, LastName(c <= 1000 ? c - 1 : NURand(r, 255, 0, 999, CLast)));
          customer.Bind(6, r.Next(10) == 0 ? "BC" : "GC");
          customer.Bind(7, r.Next(0, 5001));
          customer.Bind(8, -1000);
          customer.Bind(9, Letters(r, 100, 200));
          customer.Run();
        });
        Batched(db, Items, i =>
        {
          stock.Bind(1, wid);
          stock.Bind(2, i + 1);
          stock.Bind(3, r.Next(10, 101));
          stock.Bind(4, Letters(r, 24, 24));
          stock.Bind(5, Letters(r, 26, 50));
          stock.Run();
        });
      }
    }

    sealed class Terminal(IWDatabase db)
    {
      readonly IWStatement wTax = db.Prepare("SELECT w_tax FROM warehouse WHERE w_id = ?1");
      readonly IWStatement dRead = db.Prepare("SELECT d_tax, d_next_o_id FROM district WHERE d_w_id = ?1 AND d_id = ?2");
      readonly IWStatement dNext = db.Prepare("UPDATE district SET d_next_o_id = ?3 WHERE d_w_id = ?1 AND d_id = ?2");
      readonly IWStatement cRead = db.Prepare("SELECT c_discount, c_last, c_credit FROM customer WHERE c_w_id = ?1 AND c_d_id = ?2 AND c_id = ?3");
      readonly IWStatement oInsert = db.Prepare("INSERT INTO orders (o_w_id, o_d_id, o_id, o_c_id, o_entry_d, o_ol_cnt, o_all_local) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7)");
      readonly IWStatement noInsert = db.Prepare("INSERT INTO new_order (no_w_id, no_d_id, no_o_id) VALUES (?1, ?2, ?3)");
      readonly IWStatement iRead = db.Prepare("SELECT i_price, i_name, i_data FROM item WHERE i_id = ?1");
      readonly IWStatement sRead = db.Prepare("SELECT s_quantity, s_dist, s_data FROM stock WHERE s_w_id = ?1 AND s_i_id = ?2");
      readonly IWStatement sUpdate = db.Prepare("UPDATE stock SET s_quantity = ?3, s_ytd = s_ytd + ?4, s_order_cnt = s_order_cnt + 1, s_remote_cnt = s_remote_cnt + ?5 WHERE s_w_id = ?1 AND s_i_id = ?2");
      readonly IWStatement olInsert = db.Prepare("INSERT INTO order_line (ol_w_id, ol_d_id, ol_o_id, ol_number, ol_i_id, ol_supply_w_id, ol_quantity, ol_amount, ol_dist_info) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9)");
      readonly IWStatement wYtd = db.Prepare("UPDATE warehouse SET w_ytd = w_ytd + ?2 WHERE w_id = ?1");
      readonly IWStatement wName = db.Prepare("SELECT w_name FROM warehouse WHERE w_id = ?1");
      readonly IWStatement dYtd = db.Prepare("UPDATE district SET d_ytd = d_ytd + ?3 WHERE d_w_id = ?1 AND d_id = ?2");
      readonly IWStatement dName = db.Prepare("SELECT d_name FROM district WHERE d_w_id = ?1 AND d_id = ?2");
      readonly IWStatement cByLast = db.Prepare("SELECT c_id FROM customer WHERE c_w_id = ?1 AND c_d_id = ?2 AND c_last = ?3 ORDER BY c_first");
      readonly IWStatement cPay = db.Prepare("UPDATE customer SET c_balance = c_balance - ?4, c_ytd_payment = c_ytd_payment + ?4, c_payment_cnt = c_payment_cnt + 1 WHERE c_w_id = ?1 AND c_d_id = ?2 AND c_id = ?3");
      readonly IWStatement hInsert = db.Prepare("INSERT INTO history (h_c_id, h_c_d_id, h_c_w_id, h_d_id, h_w_id, h_date, h_amount, h_data) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8)");

      static void One(IWStatement s)
      {
        if (!s.Step())
          throw new InvalidOperationException("a TPC-C row is missing");
      }

      static int Other(Random r, int w)
      {
        var o = r.Next(1, Warehouses);
        return o >= w ? o + 1 : o;
      }

      public int NewOrder(Random r, int w)
      {
        var d = r.Next(1, Districts + 1);
        var c = NURand(r, 1023, 1, Customers, CId);
        var count = r.Next(5, 16);
        var items = new int[count];
        var supply = new int[count];
        var quantity = new int[count];
        var allLocal = 1;
        for (var i = 0; i < count; ++i)
        {
          items[i] = NURand(r, 8191, 1, Items, CItem);
          supply[i] = r.Next(100) == 0 ? Other(r, w) : w;
          quantity[i] = r.Next(1, 11);
          if (supply[i] != w)
            allLocal = 0;
        }
        var now = DateTime.UtcNow.Ticks;
        return db.Write(() =>
        {
          wTax.Bind(1, w);
          One(wTax);
          wTax.Reset();
          dRead.Bind(1, w);
          dRead.Bind(2, d);
          One(dRead);
          var order = dRead.Long(1);
          dRead.Reset();
          dNext.Bind(1, w);
          dNext.Bind(2, d);
          dNext.Bind(3, order + 1);
          dNext.Run();
          cRead.Bind(1, w);
          cRead.Bind(2, d);
          cRead.Bind(3, c);
          One(cRead);
          var discount = cRead.Long(0);
          cRead.Reset();
          oInsert.Bind(1, w);
          oInsert.Bind(2, d);
          oInsert.Bind(3, order);
          oInsert.Bind(4, c);
          oInsert.Bind(5, now);
          oInsert.Bind(6, count);
          oInsert.Bind(7, allLocal);
          oInsert.Run();
          noInsert.Bind(1, w);
          noInsert.Bind(2, d);
          noInsert.Bind(3, order);
          noInsert.Run();
          for (var i = 0; i < count; ++i)
          {
            iRead.Bind(1, items[i]);
            One(iRead);
            var price = iRead.Long(0);
            iRead.Reset();
            sRead.Bind(1, supply[i]);
            sRead.Bind(2, items[i]);
            One(sRead);
            var stock = sRead.Long(0);
            var dist = sRead.Text(1);
            sRead.Reset();
            stock = stock >= quantity[i] + 10 ? stock - quantity[i] : stock - quantity[i] + 91;
            sUpdate.Bind(1, supply[i]);
            sUpdate.Bind(2, items[i]);
            sUpdate.Bind(3, stock);
            sUpdate.Bind(4, quantity[i]);
            sUpdate.Bind(5, supply[i] != w ? 1 : 0);
            sUpdate.Run();
            olInsert.Bind(1, w);
            olInsert.Bind(2, d);
            olInsert.Bind(3, order);
            olInsert.Bind(4, i + 1);
            olInsert.Bind(5, items[i]);
            olInsert.Bind(6, supply[i]);
            olInsert.Bind(7, quantity[i]);
            olInsert.Bind(8, quantity[i] * price * (10_000 - discount) / 10_000);
            olInsert.Bind(9, dist);
            olInsert.Run();
          }
        });
      }

      public int Payment(Random r, int w)
      {
        var d = r.Next(1, Districts + 1);
        int cw = w, cd = d;
        if (r.Next(100) < 15)
        {
          cw = Other(r, w);
          cd = r.Next(1, Districts + 1);
        }
        var byLast = r.Next(100) < 60;
        var last = byLast ? LastName(NURand(r, 255, 0, 999, CLast)) : null;
        var id = byLast ? 0 : NURand(r, 1023, 1, Customers, CId);
        var amount = r.Next(100, 500_001);
        var now = DateTime.UtcNow.Ticks;
        return db.Write(() =>
        {
          wYtd.Bind(1, w);
          wYtd.Bind(2, amount);
          wYtd.Run();
          wName.Bind(1, w);
          One(wName);
          var warehouse = wName.Text(0);
          wName.Reset();
          dYtd.Bind(1, w);
          dYtd.Bind(2, d);
          dYtd.Bind(3, amount);
          dYtd.Run();
          dName.Bind(1, w);
          dName.Bind(2, d);
          One(dName);
          var district = dName.Text(0);
          dName.Reset();
          var customer = id;
          if (byLast)
          {
            var ids = new List<long>();
            cByLast.Bind(1, cw);
            cByLast.Bind(2, cd);
            cByLast.Bind(3, last);
            while (cByLast.Step())
              ids.Add(cByLast.Long(0));
            cByLast.Reset();
            customer = (int)ids[(ids.Count - 1) / 2];
          }
          cPay.Bind(1, cw);
          cPay.Bind(2, cd);
          cPay.Bind(3, customer);
          cPay.Bind(4, amount);
          cPay.Run();
          hInsert.Bind(1, customer);
          hInsert.Bind(2, cd);
          hInsert.Bind(3, cw);
          hInsert.Bind(4, d);
          hInsert.Bind(5, w);
          hInsert.Bind(6, now);
          hInsert.Bind(7, amount);
          hInsert.Bind(8, warehouse + "    " + district);
          hInsert.Run();
        });
      }
    }

    public static void Run(string engine, string dir, int transactions)
    {
      using var db = Open(engine, dir);
      var sw = Stopwatch.StartNew();
      Load(db);
      db.Settle();
      Note($"  {engine} O8 TPC-C-like load ({Warehouses} warehouses, {Warehouses * Items + Items + Warehouses * Districts * Customers:N0} rows): {sw.Elapsed.TotalSeconds:N1} s");
      foreach (var threads in new[] { 1, 16 })
      {
        var connections = Enumerable.Range(0, threads).Select(_ => db.Connect()).ToArray();
        var terminals = connections.Select(c => new Terminal(c)).ToArray();
        var per = transactions / threads;
        var retries = new long[threads];
        var elapsed = Parallel(threads, t =>
        {
          var r = new Random(3000 + t + threads);
          var terminal = terminals[t];
          for (var i = 0; i < per; ++i)
          {
            // Each of 16 terminals has a home warehouse, as in TPC-C; one terminal serves all of them.
            var w = threads == Warehouses ? t + 1 : r.Next(1, Warehouses + 1);
            retries[t] += (r.Next(2) == 0 ? terminal.NewOrder(r, w) : terminal.Payment(r, w)) - 1;
          }
        });
        foreach (var c in connections)
          c.Dispose();
        Report($"O8 TPC-C-like new-order/payment, {threads} thread{(threads > 1 ? "s" : "")}", engine, per * threads / elapsed.TotalSeconds, Unit.Rate);
        if (retries.Sum() > 0)
          Note($"  {engine} O8 TPC-C-like, {threads} threads: {retries.Sum():N0} retried transactions");
      }
      // TPC-C's consistency conditions 1-4, as they apply without delivery.
      Check(engine, "TPC-C W_YTD = sum(D_YTD)", db.Scalar("SELECT sum(w_ytd) FROM warehouse"), db.Scalar("SELECT sum(d_ytd) FROM district"));
      var orders = db.Scalar("SELECT count(*) FROM orders");
      Check(engine, "TPC-C sum(D_NEXT_O_ID - 1) = orders", db.Scalar("SELECT sum(d_next_o_id - 1) FROM district"), orders);
      Check(engine, "TPC-C new orders = orders", db.Scalar("SELECT count(*) FROM new_order"), orders);
      Check(engine, "TPC-C sum(O_OL_CNT) = order lines", db.Scalar("SELECT sum(o_ol_cnt) FROM orders"), db.Scalar("SELECT count(*) FROM order_line"));
    }
  }

  // O9: autocommit inserts with synchronous=FULL on both engines.

  static void Durable(string engine, string dir, int ops)
  {
    using var db = Open(engine, dir);
    db.Exec("CREATE TABLE log (id INTEGER PRIMARY KEY, payload TEXT NOT NULL)");
    foreach (var threads in new[] { 1, 16 })
    {
      var count = threads == 1 ? ops : ops * 2;
      var workers = Enumerable.Range(0, threads).Select(_ => db.Connect()).ToArray();
      var per = count / threads;
      var first = db.Scalar("SELECT count(*) FROM log");
      var elapsed = Parallel(threads, t =>
      {
        var w = workers[t];
        w.Exec("PRAGMA synchronous=FULL");
        var insert = w.Prepare("INSERT INTO log (id, payload) VALUES (?1, ?2)");
        for (var i = 0; i < per; ++i)
        {
          insert.Bind(1, first + (long)t * per + i + 1);
          insert.Bind(2, "a durable event of the workload, about eighty bytes long in all, as a log would hold");
          Autocommit(insert);
        }
      });
      foreach (var w in workers)
        w.Dispose();
      Report($"O9 durable autocommit insert (synchronous=FULL), {threads} thread{(threads > 1 ? "s" : "")}", engine, per * threads / elapsed.TotalSeconds, Unit.Rate);
    }
  }

  // O11: counter updates on 10 rows.

  static void HotRows(string engine, string dir, int ops)
  {
    var modes = engine == "zonetree-sql" ? new[] { true, false } : [false];
    foreach (var serialized in modes)
    {
      var mode = engine == "zonetree-sql" ? (serialized ? "serialized" : "optimistic") : "";
      using var db = Open(engine, Path.Combine(dir, "counters" + mode), serialized);
      db.Exec("CREATE TABLE counters (id INTEGER PRIMARY KEY, n INTEGER NOT NULL)");
      db.Write(() =>
      {
        for (var i = 1; i <= 10; ++i)
          db.Exec($"INSERT INTO counters VALUES ({i}, 0)");
      });
      long total = 0;
      foreach (var threads in new[] { 1, 16 })
      {
        var workers = Enumerable.Range(0, threads).Select(_ => db.Connect()).ToArray();
        var per = ops / threads;
        var extra = new long[threads];
        var elapsed = Parallel(threads, t =>
        {
          var update = workers[t].Prepare("UPDATE counters SET n = n + 1 WHERE id = ?1");
          var r = new Random(4000 + t);
          for (var i = 0; i < per; ++i)
          {
            update.Bind(1, r.Next(1, 11));
            extra[t] += Autocommit(update);
          }
        });
        foreach (var w in workers)
          w.Dispose();
        total += per * threads;
        var label = $"O11 hot-row counters (10 rows), {threads} thread{(threads > 1 ? "s" : "")}";
        if (engine == "zonetree-sql" && !serialized)
          label += ", optimistic";
        Report(label, engine, per * threads / elapsed.TotalSeconds, Unit.Rate);
        if (engine == "sqlite")
          Report(label + ", optimistic", engine, per * threads / elapsed.TotalSeconds, Unit.Rate);
        if (extra.Sum() > 0)
          Note($"  {engine} {mode} O11, {threads} threads: {extra.Sum():N0} statements gave up waiting and ran again");
        Check(engine, $"O11 {mode} {threads} threads: counted", db.Scalar("SELECT sum(n) FROM counters"), total);
      }
    }
  }

  // L3: peak memory and disk size, each engine in its own process.

  static long PeakResidentBytes()
  {
    foreach (var line in File.ReadLines("/proc/self/status"))
    {
      if (line.StartsWith("VmHWM:"))
        return long.Parse(line.AsSpan(6).Trim().TrimEnd("kB").Trim()) * 1024;
    }
    return Process.GetCurrentProcess().PeakWorkingSet64;
  }

  static long DirectoryBytes(string dir) =>
      new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);

  static void LoadProfiles(IWDatabase db, string table, int rows)
  {
    db.Exec(Schema.Create.Replace("profiles", table));
    foreach (var index in Schema.Indexes)
      db.Exec(index.Replace("profiles", table));
    var insert = db.Prepare(Schema.Insert.Replace("profiles", table));
    for (var first = 0; first < rows; first += 10_000)
    {
      var batch = OltpBenchmark.Generate(Math.Min(10_000, rows - first), 42 + first, first + 1);
      db.Write(() =>
      {
        foreach (var p in batch)
        {
          insert.Bind(1, p.Id);
          insert.Bind(2, p.Email);
          insert.Bind(3, p.Country);
          insert.Bind(4, p.Status);
          insert.Bind(5, p.Created);
          insert.Bind(6, p.Reputation);
          insert.Bind(7, p.Name);
          insert.Bind(8, p.Bio);
          insert.Run();
        }
      });
    }
  }

  static void ChildMemory(string engine, string dir, int rows)
  {
    using var db = Open(engine, dir);
    LoadProfiles(db, "profiles", rows);
    var loaded = (Peak: PeakResidentBytes(), Disk: DirectoryBytes(dir));
    db.Settle();
    Console.WriteLine($"{loaded.Peak} {loaded.Disk} {PeakResidentBytes()} {DirectoryBytes(dir)}");
  }

  static void PeakMemory(string engine, string dir, int rows)
  {
    var variants = engine == "zonetree-sql" ? new[] { true, false } : [true];
    foreach (var serverGc in variants)
    {
      var output = Child(Memory, [engine, dir, rows.ToString()], serverGc: serverGc).Output.Trim().Split(' ').Select(long.Parse).ToArray();
      Directory.Delete(dir, true);
      const double MB = 1024 * 1024;
      var suffix = serverGc ? "" : ", workstation GC";
      Report($"L3 peak memory, load of {rows:N0} profiles{suffix}", engine, output[2] / MB, Unit.Megabytes);
      if (!serverGc)
        continue;
      Report($"L3 disk after load of {rows:N0} profiles", engine, output[1] / MB, Unit.Megabytes);
      Report($"L3 disk after settling", engine, output[3] / MB, Unit.Megabytes);
    }
  }

  // L4: CREATE INDEX, DELETE of every row and DROP TABLE on loaded tables.

  static void IndexAndDrop(string engine, string dir, int rows)
  {
    using var db = Open(engine, dir);
    LoadProfiles(db, "profiles", rows);
    LoadProfiles(db, "profiles2", rows);
    db.Settle();
    var sw = Stopwatch.StartNew();
    db.Exec("CREATE INDEX profiles_created ON profiles (created)");
    Report($"L4 CREATE INDEX on {rows:N0} rows", engine, sw.Elapsed.TotalMilliseconds, Unit.Milliseconds);
    sw.Restart();
    db.Exec("DELETE FROM profiles2");
    Report($"L4 DELETE of all {rows:N0} rows, 3 indexes", engine, sw.Elapsed.TotalMilliseconds, Unit.Milliseconds);
    sw.Restart();
    db.Exec("DROP TABLE profiles");
    Report($"L4 DROP TABLE of {rows:N0} rows, 4 indexes", engine, sw.Elapsed.TotalMilliseconds, Unit.Milliseconds);
    Check(engine, "L4 rows left after DELETE", db.Scalar("SELECT count(*) FROM profiles2"), 0);
  }
}
