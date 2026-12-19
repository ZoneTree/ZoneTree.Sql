using System.Diagnostics;
using System.Text;
using SQLitePCL;
using ZoneTree.Sql;

namespace ZoneTree.Sql.Benchmarks;

/// <summary>One profile row of the OLTP workload, shaped like ZoneTree's profile-store benchmark.</summary>
public sealed record Profile(long Id, string Email, string Country, long Status, long Created, long Reputation, string Name, string Bio);

/// <summary>The OLTP operations each engine implements with prepared statements.</summary>
public interface IOltpEngine : IDisposable
{
  string Name { get; }

  void BulkLoad(IReadOnlyList<Profile> rows);

  void Insert(Profile p);

  long GetById(long id);

  long GetByEmail(string email);

  long QueryCountryStatus(string country, long status, int limit);

  void UpdateReputation(long id, long reputation);

  void Delete(long id);

  /// <summary>Settles background work before reads, as ZoneTree's profile-store benchmark does.</summary>
  void Stabilize();

  /// <summary>An engine of the same database for another thread.</summary>
  IOltpEngine OpenWorker();
}

public static class Schema
{
  public const string Create =
      "CREATE TABLE profiles (id INTEGER PRIMARY KEY, email TEXT NOT NULL, country TEXT NOT NULL, status INTEGER NOT NULL, " +
      "created INTEGER NOT NULL, reputation INTEGER NOT NULL, name TEXT NOT NULL, bio TEXT NOT NULL)";

  public static readonly string[] Indexes =
  [
    "CREATE UNIQUE INDEX profiles_email ON profiles (email)",
    "CREATE INDEX profiles_country_status ON profiles (country, status)",
    "CREATE INDEX profiles_reputation ON profiles (reputation)",
  ];

  public const string Insert = "INSERT INTO profiles (id, email, country, status, created, reputation, name, bio) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8)";

  public const string GetById = "SELECT email, name, reputation FROM profiles WHERE id = ?1";

  public const string GetByEmail = "SELECT id, name FROM profiles WHERE email = ?1";

  public const string QueryCountryStatus = "SELECT id, name, reputation FROM profiles WHERE country = ?1 AND status = ?2 ORDER BY id LIMIT ?3";

  public const string Update = "UPDATE profiles SET reputation = ?2 WHERE id = ?1";

  public const string Delete = "DELETE FROM profiles WHERE id = ?1";
}

public sealed class ZoneTreeSqlEngine : IOltpEngine
{
  readonly ZoneTreeSqlDatabase database;

  readonly ZoneTreeSqlSession session;

  readonly ZoneTreeSqlStatement insert, byId, byEmail, query, update, delete;

  readonly bool owner;

  public ZoneTreeSqlEngine(string directory)
  {
    var compress = Environment.GetEnvironmentVariable("ZTSQL_COMPRESS") != "0";
    var block = int.TryParse(Environment.GetEnvironmentVariable("ZTSQL_BLOCK"), out var b) ? b : 4 << 20;
    // ZTSQL_DISK_SEGMENT_MAX: ZoneTree's disk segment limit, for reads over bottom segments.
    var diskSegmentMax = int.TryParse(Environment.GetEnvironmentVariable("ZTSQL_DISK_SEGMENT_MAX"), out var max) ? max : ZoneTree.Options.DefaultValues.DiskSegmentMaxItemCount;
    database = ZoneTreeSqlDatabase.Open(BenchStorage.Apply(new ZoneTreeSqlOptions
    {
      DataDirectory = directory,
      DiskSegmentOptions =
      {
        CompressionMethod = compress ? ZoneTree.Options.CompressionMethod.Zstd : ZoneTree.Options.CompressionMethod.None,
        CompressionBlockSize = block,
      },
      DiskSegmentMaxItemCount = diskSegmentMax,
    }));
    owner = true;
    session = database.OpenSession();
    session.Execute(Schema.Create);
    foreach (var index in Schema.Indexes)
      session.Execute(index);
    insert = session.Prepare(Schema.Insert);
    byId = session.Prepare(Schema.GetById);
    byEmail = session.Prepare(Schema.GetByEmail);
    query = session.Prepare(Schema.QueryCountryStatus);
    update = session.Prepare(Schema.Update);
    delete = session.Prepare(Schema.Delete);
  }

  ZoneTreeSqlEngine(ZoneTreeSqlDatabase database)
  {
    this.database = database;
    session = database.OpenSession();
    insert = session.Prepare(Schema.Insert);
    byId = session.Prepare(Schema.GetById);
    byEmail = session.Prepare(Schema.GetByEmail);
    query = session.Prepare(Schema.QueryCountryStatus);
    update = session.Prepare(Schema.Update);
    delete = session.Prepare(Schema.Delete);
  }

  public string Name => "zonetree-sql-native";

  void BindInsert(Profile p)
  {
    insert.Bind(1, p.Id);
    insert.Bind(2, p.Email);
    insert.Bind(3, p.Country);
    insert.Bind(4, p.Status);
    insert.Bind(5, p.Created);
    insert.Bind(6, p.Reputation);
    insert.Bind(7, p.Name);
    insert.Bind(8, p.Bio);
  }

  public void BulkLoad(IReadOnlyList<Profile> rows)
  {
    session.Execute("BEGIN");
    foreach (var p in rows)
    {
      BindInsert(p);
      insert.Execute();
    }
    session.Execute("COMMIT");
  }

  public void Insert(Profile p)
  {
    BindInsert(p);
    insert.Execute();
  }

  public long GetById(long id)
  {
    byId.Bind(1, id);
    long result = 0;
    while (byId.Step())
      result += byId.GetUtf8(1).Length + byId.GetInt64(2);
    byId.Reset();
    return result;
  }

  public long GetByEmail(string email)
  {
    byEmail.Bind(1, email);
    long result = 0;
    while (byEmail.Step())
      result += byEmail.GetInt64(0);
    byEmail.Reset();
    return result;
  }

  public long QueryCountryStatus(string country, long status, int limit)
  {
    query.Bind(1, country);
    query.Bind(2, status);
    query.Bind(3, limit);
    long result = 0;
    while (query.Step())
      result += query.GetInt64(0) + query.GetInt64(2);
    query.Reset();
    return result;
  }

  public void UpdateReputation(long id, long reputation)
  {
    update.Bind(1, id);
    update.Bind(2, reputation);
    update.Execute();
  }

  public void Delete(long id)
  {
    delete.Bind(1, id);
    delete.Execute();
  }

  public void Stabilize()
  {
    database.Checkpoint();
    if (Environment.GetEnvironmentVariable("ZTSQL_DISK_SEGMENT_MAX") != null)
    {
      var maintenance = database.Store.Tree.Maintenance.ZoneTree.Maintenance;
      Console.WriteLine($"disk segment {maintenance.DiskSegment.Length:N0} records, bottom segments: " +
          string.Join(", ", maintenance.BottomSegments.Select(x => x.Length.ToString("N0"))));
    }
  }

  public IOltpEngine OpenWorker() => new ZoneTreeSqlEngine(database);

  public void Dispose()
  {
    session.Dispose();
    if (owner)
      database.Dispose();
  }
}

public sealed class SqliteRawEngine : IOltpEngine
{
  readonly sqlite3 db;

  readonly sqlite3_stmt insert, byId, byEmail, query, update, delete;

  readonly string path;

  public SqliteRawEngine(string path) : this(path, create: true)
  {
  }

  SqliteRawEngine(string path, bool create)
  {
    this.path = path;
    raw.sqlite3_open_v2(path, out db, raw.SQLITE_OPEN_READWRITE | raw.SQLITE_OPEN_CREATE | raw.SQLITE_OPEN_NOMUTEX, null);
    Exec("PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA cache_size=-1048576; PRAGMA mmap_size=1073741824; PRAGMA temp_store=MEMORY;");
    if (create)
    {
      Exec(Schema.Create);
      foreach (var index in Schema.Indexes)
        Exec(index);
    }
    insert = Prepare(Schema.Insert);
    byId = Prepare(Schema.GetById);
    byEmail = Prepare(Schema.GetByEmail);
    query = Prepare(Schema.QueryCountryStatus);
    update = Prepare(Schema.Update);
    delete = Prepare(Schema.Delete);
  }

  public string Name => "sqlite-raw";

  void Exec(string sql)
  {
    if (raw.sqlite3_exec(db, sql) != raw.SQLITE_OK)
      throw new InvalidOperationException(raw.sqlite3_errmsg(db).utf8_to_string());
  }

  sqlite3_stmt Prepare(string sql)
  {
    if (raw.sqlite3_prepare_v2(db, sql, out var s) != raw.SQLITE_OK)
      throw new InvalidOperationException(raw.sqlite3_errmsg(db).utf8_to_string());
    return s;
  }

  void BindInsert(Profile p)
  {
    raw.sqlite3_bind_int64(insert, 1, p.Id);
    raw.sqlite3_bind_text(insert, 2, p.Email);
    raw.sqlite3_bind_text(insert, 3, p.Country);
    raw.sqlite3_bind_int64(insert, 4, p.Status);
    raw.sqlite3_bind_int64(insert, 5, p.Created);
    raw.sqlite3_bind_int64(insert, 6, p.Reputation);
    raw.sqlite3_bind_text(insert, 7, p.Name);
    raw.sqlite3_bind_text(insert, 8, p.Bio);
  }

  void Run(sqlite3_stmt s)
  {
    var rc = raw.sqlite3_step(s);
    if (rc != raw.SQLITE_DONE)
      throw new InvalidOperationException(raw.sqlite3_errmsg(db).utf8_to_string());
    raw.sqlite3_reset(s);
  }

  public void BulkLoad(IReadOnlyList<Profile> rows)
  {
    Exec("BEGIN");
    foreach (var p in rows)
    {
      BindInsert(p);
      Run(insert);
    }
    Exec("COMMIT");
  }

  public void Insert(Profile p)
  {
    BindInsert(p);
    Run(insert);
  }

  public long GetById(long id)
  {
    raw.sqlite3_bind_int64(byId, 1, id);
    long result = 0;
    while (raw.sqlite3_step(byId) == raw.SQLITE_ROW)
      result += raw.sqlite3_column_bytes(byId, 1) + raw.sqlite3_column_int64(byId, 2);
    raw.sqlite3_reset(byId);
    return result;
  }

  public long GetByEmail(string email)
  {
    raw.sqlite3_bind_text(byEmail, 1, email);
    long result = 0;
    while (raw.sqlite3_step(byEmail) == raw.SQLITE_ROW)
      result += raw.sqlite3_column_int64(byEmail, 0);
    raw.sqlite3_reset(byEmail);
    return result;
  }

  public long QueryCountryStatus(string country, long status, int limit)
  {
    raw.sqlite3_bind_text(query, 1, country);
    raw.sqlite3_bind_int64(query, 2, status);
    raw.sqlite3_bind_int64(query, 3, limit);
    long result = 0;
    while (raw.sqlite3_step(query) == raw.SQLITE_ROW)
      result += raw.sqlite3_column_int64(query, 0) + raw.sqlite3_column_int64(query, 2);
    raw.sqlite3_reset(query);
    return result;
  }

  public void UpdateReputation(long id, long reputation)
  {
    raw.sqlite3_bind_int64(update, 1, id);
    raw.sqlite3_bind_int64(update, 2, reputation);
    Run(update);
  }

  public void Delete(long id)
  {
    raw.sqlite3_bind_int64(delete, 1, id);
    Run(delete);
  }

  public void Stabilize() => Exec("PRAGMA wal_checkpoint(TRUNCATE)");

  public IOltpEngine OpenWorker() => new SqliteRawEngine(path, create: false);

  public void Dispose()
  {
    foreach (var s in new[] { insert, byId, byEmail, query, update, delete })
      raw.sqlite3_finalize(s);
    raw.sqlite3_close_v2(db);
  }
}

public static class OltpBenchmark
{
  static readonly string[] Countries = Enumerable.Range(0, 40).Select(i => "C" + i.ToString("00")).ToArray();

  static TimeSpan Parallel(int threads, Action<int> body)
  {
    using var start = new ManualResetEventSlim(false);
    using var ready = new CountdownEvent(threads);
    var list = new List<Thread>();
    for (var t = 0; t < threads; ++t)
    {
      var id = t;
      var thread = new Thread(() =>
      {
        ready.Signal();
        start.Wait();
        body(id);
      });
      thread.Start();
      list.Add(thread);
    }
    ready.Wait();
    var sw = Stopwatch.StartNew();
    start.Set();
    foreach (var thread in list)
      thread.Join();
    return sw.Elapsed;
  }

  public static Profile[] Generate(int count, int seed, long firstId = 1)
  {
    var r = new Random(seed);
    var rows = new Profile[count];
    var sb = new StringBuilder();
    for (var i = 0; i < count; ++i)
    {
      var id = firstId + i;
      sb.Clear();
      for (var k = 0; k < 60; ++k)
        sb.Append((char)('a' + r.Next(26)));
      rows[i] = new Profile(
          id,
          $"user{id}@example.com",
          Countries[r.Next(Countries.Length)],
          r.Next(5),
          1_700_000_000_000 + r.Next(100_000_000),
          r.Next(1_000_000),
          "Name " + id,
          sb.ToString());
    }
    return rows;
  }

  public static Dictionary<string, (long Ops, TimeSpan Time, long Checksum)> Run(IOltpEngine engine, int rows, int ops)
  {
    var results = new Dictionary<string, (long, TimeSpan, long)>();
    var data = Generate(rows, 42);
    var r = new Random(7);
    var ids = Enumerable.Range(0, ops).Select(_ => (long)r.Next(1, rows + 1)).ToArray();

    var sw = Stopwatch.StartNew();
    engine.BulkLoad(data);
    results["O7 bulk insert (one transaction)"] = (rows, sw.Elapsed, 0);
    sw.Restart();
    engine.Stabilize();
    results["   stabilize after load (reported)"] = (1, sw.Elapsed, 0);

    long checksum = 0;
    // Warm-up: each read phase runs once unmeasured, for every engine, so caches are warm
    // for all of them (SQLite's page cache is warm from the load; ZoneTree's block cache
    // is empty after the merge rewrote the files).
    for (var i = 0; i < ops; ++i)
      engine.GetById(ids[i]);
    for (var i = 0; i < ops; ++i)
      engine.GetByEmail($"user{ids[i]}@example.com");
    for (var i = 0; i < Math.Max(1, ops / 10); ++i)
      engine.QueryCountryStatus(Countries[i % Countries.Length], i % 5, 50);
    sw.Restart();
    for (var i = 0; i < ops; ++i)
      checksum += engine.GetById(ids[i]);
    results["O1 point select by primary key"] = (ops, sw.Elapsed, checksum);

    checksum = 0;
    var emails = ids.Select(id => $"user{id}@example.com").ToArray();
    sw.Restart();
    for (var i = 0; i < ops; ++i)
      checksum += engine.GetByEmail(emails[i]);
    results["O2 point select by unique index"] = (ops, sw.Elapsed, checksum);

    checksum = 0;
    sw.Restart();
    for (var i = 0; i < ops; ++i)
      checksum += engine.QueryCountryStatus(Countries[i % Countries.Length], i % 5, 50);
    results["O3 index range, LIMIT 50"] = (ops, sw.Elapsed, checksum);

    int[] clients = BenchStorage.Report && Environment.ProcessorCount != 16 ? [16, Environment.ProcessorCount] : [16];
    foreach (var threads in clients)
    {
      // Each client runs every operation of the one-client test, from its own starting point: a total
      // split across clients timed a millisecond or two, which one pause or late thread decided.
      var workers = Enumerable.Range(0, threads).Select(_ => engine.OpenWorker()).ToArray();
      var sums = new long[threads];
      var elapsed = Parallel(threads, t =>
      {
        long sum = 0;
        var start = t * (ops / threads);
        for (var i = 0; i < ops; ++i)
          sum += workers[t].GetById(ids[(start + i) % ops]);
        sums[t] = sum;
      });
      results[$"O1 point select by primary key, {threads} threads"] = ((long)ops * threads, elapsed, sums.Sum());
      elapsed = Parallel(threads, t =>
      {
        long sum = 0;
        var start = t * (ops / threads);
        for (var i = 0; i < ops; ++i)
          sum += workers[t].QueryCountryStatus(Countries[(start + i) % Countries.Length], i % 5, 50);
        sums[t] = sum;
      });
      results[$"O3 index range, LIMIT 50, {threads} threads"] = ((long)ops * threads, elapsed, sums.Sum());
      foreach (var w in workers)
        w.Dispose();
    }

    var extra = Generate(ops, 43, rows + 1);
    sw.Restart();
    foreach (var p in extra)
      engine.Insert(p);
    results["O4 autocommit insert, 3 indexes"] = (ops, sw.Elapsed, 0);

    sw.Restart();
    for (var i = 0; i < ops; ++i)
      engine.UpdateReputation(ids[i], i);
    results["O5 autocommit update of an indexed column"] = (ops, sw.Elapsed, 0);

    sw.Restart();
    for (var i = 0; i < ops; ++i)
      engine.Delete(rows + 1 + i);
    results["O6 autocommit delete by primary key"] = (ops, sw.Elapsed, 0);
    return results;
  }
}
