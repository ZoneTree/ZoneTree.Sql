using System.Diagnostics;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using ZoneTree;
using ZoneTree.Composite;
using ZoneTree.Options;
using ZoneTree.Transactional;

// The engine floor: what ZoneTree's MVCC tree and SQLite cost per operation on this
// machine, before any SQL layer exists. Run with DOTNET_TieredCompilation=0.
var rows = args.Length > 0 ? int.Parse(args[0]) : 1_000_000;
var zoneOnly = args.Contains("--zonetree-only");
var sqliteOnly = args.Contains("--sqlite-only");
if (sqliteOnly && (zoneOnly || args.Contains("keys")))
  throw new ArgumentException("SQLite cannot run the ZoneTree key benchmarks.");
var root = Path.Combine(AppContext.BaseDirectory, "floor-data");
if (Directory.Exists(root))
  Directory.Delete(root, true);
Directory.CreateDirectory(root);
if (!zoneOnly)
  Batteries_V2.Init();
if (args.Length > 1 && args[1] == "keys")
{
  KeyExperiment.Run(root, rows);
  Directory.Delete(root, true);
  return;
}

var value = new byte[100];
new Random(7).NextBytes(value);
var randomIds = new long[rows];
{
  var r = new Random(11);
  for (var i = 0; i < rows; ++i)
    randomIds[i] = r.NextInt64(1, rows + 1);
}

static void Report(string name, long ops, TimeSpan time)
{
  var nsPerOp = time.TotalNanoseconds / ops;
  Console.WriteLine($"{name,-48} {ops,10:N0} ops {time.TotalMilliseconds,10:N0} ms {ops / time.TotalSeconds,14:N0}/s {nsPerOp,10:N1} ns/op");
}

static TimeSpan Parallel16(int threads, long opsPerThread, Action<int, long> body)
{
  var start = new ManualResetEventSlim(false);
  var ready = new CountdownEvent(threads);
  var list = new List<Thread>();
  for (var t = 0; t < threads; ++t)
  {
    var id = t;
    var th = new Thread(() =>
    {
      ready.Signal();
      start.Wait();
      body(id, opsPerThread);
    });
    th.Start();
    list.Add(th);
  }
  ready.Wait();
  var sw = Stopwatch.StartNew();
  start.Set();
  foreach (var th in list)
    th.Join();
  return sw.Elapsed;
}

ITransactionalZoneTree<byte[], byte[]> OpenZoneTree(string name)
{
  return new ZoneTreeFactory<byte[], byte[]>()
      .SetDataDirectory(Path.Combine(root, name))
      .ConfigureWriteAheadLogOptions(x =>
      {
        x.Mode = WriteAheadLogMode.Shared;
        x.CompressionMethod = CompressionMethod.None;
      })
      .OpenOrCreateTransactional();
}

static byte[] Key(long storageId, long id) => CompositeKey.Create(storageId, id);

// ---------------- ZoneTree MVCC ----------------
if (!sqliteOnly)
{
  Console.WriteLine($"--- ZoneTree MVCC, {rows:N0} rows, 100-byte values, Shared WAL ---");
  using var tree = OpenZoneTree("zt-autocommit");
  using var maintainer = tree.CreateMaintainer();
  var n = Math.Min(rows, 300_000);
  var sw = Stopwatch.StartNew();
  for (var i = 1; i <= n; ++i)
  {
    using var tx = tree.BeginTransaction();
    tx.Upsert(Key(1, i), value);
    tx.TryCommit();
  }
  Report("zt autocommit insert, 1 key, serializable", n, sw.Elapsed);

  sw.Restart();
  for (var i = 1; i <= n; ++i)
  {
    using var tx = tree.BeginTransaction(TransactionIsolationLevel.Snapshot);
    tx.Upsert(Key(2, i), value);
    tx.TryCommit();
  }
  Report("zt autocommit insert, 1 key, snapshot", n, sw.Elapsed);

  sw.Restart();
  for (var i = 1; i <= n; ++i)
  {
    using var tx = tree.BeginTransaction(TransactionIsolationLevel.Snapshot);
    tx.Upsert(Key(3, i), value);
    for (var k = 0; k < 4; ++k)
    {
      var ik = CompositeKey.Create(10 + k, i * 7919L % 1_000_003, i);
      tx.Upsert(ik, [1]);
    }
    tx.TryCommit();
  }
  Report("zt autocommit insert, row + 4 index keys", n, sw.Elapsed);

  sw.Restart();
  for (var i = 1; i <= n; ++i)
  {
    using var tx = tree.BeginTransaction(TransactionIsolationLevel.Snapshot);
    var k1 = CompositeKey.Create(20, (long)i);
    tx.TryGetForUpdate(k1, out _);
    tx.Upsert(k1, value);
    tx.TryCommit();
  }
  Report("zt autocommit insert, get-for-update + write", n, sw.Elapsed);
}

if (!sqliteOnly)
{
  using var tree = OpenZoneTree("zt-bulk");
  using var maintainer = tree.CreateMaintainer();
  var sw = Stopwatch.StartNew();
  using (var tx = tree.BeginTransaction(TransactionIsolationLevel.Snapshot))
  {
    for (var i = 1; i <= rows; ++i)
      tx.Upsert(Key(1, i), value);
    tx.Commit();
  }
  Report("zt bulk insert, one transaction", rows, sw.Elapsed);

  var keys = new byte[rows][];
  for (var i = 0; i < rows; ++i)
    keys[i] = Key(1, randomIds[i]);

  void PointReads(string label)
  {
    var sw = Stopwatch.StartNew();
    var found = 0;
    for (var i = 0; i < rows; ++i)
    {
      using var rt = tree.BeginReadOnlyTransaction();
      if (rt.TryGet(keys[i], out _))
        ++found;
    }
    Report(label + ", 1 thread", rows, sw.Elapsed);
    if (found != rows)
      throw new Exception("missing rows");

    var per = rows / 16;
    var t = Parallel16(16, per, (id, count) =>
    {
      for (var i = 0; i < count; ++i)
      {
        using var rt = tree.BeginReadOnlyTransaction();
        rt.TryGet(keys[(id * per + i) % rows], out _);
      }
    });
    Report(label + ", 16 threads", per * 16, t);
  }

  PointReads("zt point read, read-only txn, memory");

  {
    var sw2 = Stopwatch.StartNew();
    for (var i = 0; i < rows; ++i)
    {
      var k = Key(1, randomIds[i]);
      using var rt = tree.BeginReadOnlyTransaction();
      rt.TryGet(k, out _);
    }
    Report("zt point read incl. key encode, memory", rows, sw2.Elapsed);
  }

  void Scans(string label)
  {
    var sw = Stopwatch.StartNew();
    long count = 0;
    using (var rt = tree.BeginReadOnlyTransaction())
    {
      using var it = rt.CreateIterator(new TransactionIteratorOptions { DiskSegmentPrefetchSize = 64, ContributeToTheBlockCache = false });
      while (it.Next())
        count += it.CurrentValue.Length;
    }
    Report(label + ", read-only txn iterator", rows, sw.Elapsed);

    sw.Restart();
    using (var tx = tree.BeginTransaction())
    {
      using var it = tx.CreateIterator(new TransactionIteratorOptions { DiskSegmentPrefetchSize = 64, ContributeToTheBlockCache = false });
      while (it.Next())
        count += it.CurrentValue.Length;
      tx.Rollback();
    }
    Report(label + ", serializable txn iterator", rows, sw.Elapsed);

    sw.Restart();
    using (var it = tree.Maintenance.ZoneTree.CreateIterator(new IteratorOptions { IteratorType = IteratorType.NoRefresh, DiskSegmentPrefetchSize = 64, ContributeToTheBlockCache = false }))
    {
      while (it.Next())
        count += it.CurrentValue.Value?.Length ?? 0;
    }
    Report(label + ", raw storage iterator", rows, sw.Elapsed);
  }

  Scans("zt scan, memory");

  var m = (IMaintainer)maintainer;
  maintainer.EvictToDisk();
  maintainer.WaitForBackgroundThreadsAsync().GetAwaiter().GetResult();
  PointReads("zt point read, read-only txn, disk");
  Scans("zt scan, disk");
}

if (zoneOnly)
{
  Directory.Delete(root, true);
  return;
}

// ---------------- SQLite raw ----------------
Console.WriteLine($"--- SQLite raw (SQLitePCLRaw), WAL, synchronous=NORMAL ---");
{
  var path = Path.Combine(root, "sqlite-raw.db");
  raw.sqlite3_open(path, out var db);
  void Exec(sqlite3 d, string sql)
  {
    if (raw.sqlite3_exec(d, sql) != raw.SQLITE_OK)
      throw new Exception(raw.sqlite3_errmsg(d).utf8_to_string());
  }
  void Pragmas(sqlite3 d)
  {
    Exec(d, "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA cache_size=-1048576; PRAGMA mmap_size=1073741824; PRAGMA temp_store=MEMORY;");
  }
  Pragmas(db);
  Exec(db, "CREATE TABLE t(id INTEGER PRIMARY KEY, v BLOB NOT NULL)");
  Exec(db, "CREATE TABLE a(id INTEGER PRIMARY KEY, v BLOB NOT NULL)");
  Exec(db, "CREATE TABLE b(id INTEGER PRIMARY KEY, v BLOB NOT NULL, i1 INTEGER, i2 INTEGER, i3 INTEGER, i4 INTEGER)");
  Exec(db, "CREATE INDEX b1 ON b(i1); CREATE INDEX b2 ON b(i2); CREATE INDEX b3 ON b(i3); CREATE INDEX b4 ON b(i4);");

  var n = Math.Min(rows, 100_000);
  raw.sqlite3_prepare_v2(db, "INSERT INTO a(id, v) VALUES(?, ?)", out var ins);
  var sw = Stopwatch.StartNew();
  for (var i = 1; i <= n; ++i)
  {
    raw.sqlite3_bind_int64(ins, 1, i);
    raw.sqlite3_bind_blob(ins, 2, value);
    if (raw.sqlite3_step(ins) != raw.SQLITE_DONE)
      throw new Exception("insert");
    raw.sqlite3_reset(ins);
  }
  Report("sqlite autocommit insert, no index", n, sw.Elapsed);
  raw.sqlite3_finalize(ins);

  raw.sqlite3_prepare_v2(db, "INSERT INTO b(id, v, i1, i2, i3, i4) VALUES(?, ?, ?, ?, ?, ?)", out ins);
  sw.Restart();
  for (var i = 1; i <= n; ++i)
  {
    raw.sqlite3_bind_int64(ins, 1, i);
    raw.sqlite3_bind_blob(ins, 2, value);
    for (var k = 0; k < 4; ++k)
      raw.sqlite3_bind_int64(ins, 3 + k, (i * 7919L + k) % 1_000_003);
    if (raw.sqlite3_step(ins) != raw.SQLITE_DONE)
      throw new Exception("insert");
    raw.sqlite3_reset(ins);
  }
  Report("sqlite autocommit insert, 4 indexes", n, sw.Elapsed);
  raw.sqlite3_finalize(ins);

  raw.sqlite3_prepare_v2(db, "INSERT INTO t(id, v) VALUES(?, ?)", out ins);
  sw.Restart();
  Exec(db, "BEGIN");
  for (var i = 1; i <= rows; ++i)
  {
    raw.sqlite3_bind_int64(ins, 1, i);
    raw.sqlite3_bind_blob(ins, 2, value);
    raw.sqlite3_step(ins);
    raw.sqlite3_reset(ins);
  }
  Exec(db, "COMMIT");
  Report("sqlite bulk insert, one transaction", rows, sw.Elapsed);
  raw.sqlite3_finalize(ins);

  raw.sqlite3_prepare_v2(db, "SELECT v FROM t WHERE id = ?", out var sel);
  sw.Restart();
  long total = 0;
  for (var i = 0; i < rows; ++i)
  {
    raw.sqlite3_bind_int64(sel, 1, randomIds[i]);
    if (raw.sqlite3_step(sel) == raw.SQLITE_ROW)
      total += raw.sqlite3_column_bytes(sel, 0);
    raw.sqlite3_reset(sel);
  }
  Report("sqlite point read, 1 thread", rows, sw.Elapsed);
  raw.sqlite3_finalize(sel);

  var per = rows / 16;
  var t16 = Parallel16(16, per, (id, count) =>
  {
    raw.sqlite3_open_v2(path, out var c, raw.SQLITE_OPEN_READWRITE | raw.SQLITE_OPEN_NOMUTEX, null);
    Pragmas(c);
    raw.sqlite3_prepare_v2(c, "SELECT v FROM t WHERE id = ?", out var s);
    for (var i = 0; i < count; ++i)
    {
      raw.sqlite3_bind_int64(s, 1, randomIds[(id * per + i) % rows]);
      raw.sqlite3_step(s);
      raw.sqlite3_reset(s);
    }
    raw.sqlite3_finalize(s);
    raw.sqlite3_close_v2(c);
  });
  Report("sqlite point read, 16 threads", per * 16, t16);

  raw.sqlite3_prepare_v2(db, "SELECT v FROM t", out var scan);
  sw.Restart();
  long cnt = 0;
  while (raw.sqlite3_step(scan) == raw.SQLITE_ROW)
    cnt += raw.sqlite3_column_bytes(scan, 0);
  Report("sqlite scan, step + column", rows, sw.Elapsed);
  raw.sqlite3_finalize(scan);

  raw.sqlite3_prepare_v2(db, "SELECT count(*), sum(length(v)) FROM t", out scan);
  sw.Restart();
  raw.sqlite3_step(scan);
  Report("sqlite count(*), sum(length(v))", rows, sw.Elapsed);
  raw.sqlite3_finalize(scan);
  raw.sqlite3_close_v2(db);
}

// ---------------- Microsoft.Data.Sqlite ----------------
Console.WriteLine($"--- Microsoft.Data.Sqlite (ADO.NET) ---");
{
  var path = Path.Combine(root, "sqlite-raw.db");
  using var conn = new SqliteConnection($"Data Source={path}");
  conn.Open();
  using (var p = conn.CreateCommand())
  {
    p.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA cache_size=-1048576; PRAGMA mmap_size=1073741824;";
    p.ExecuteNonQuery();
  }
  using var cmd = conn.CreateCommand();
  cmd.CommandText = "SELECT v FROM t WHERE id = $id";
  var prm = cmd.Parameters.Add("$id", SqliteType.Integer);
  cmd.Prepare();
  var sw = Stopwatch.StartNew();
  for (var i = 0; i < rows; ++i)
  {
    prm.Value = randomIds[i];
    using var r = cmd.ExecuteReader();
    r.Read();
    r.GetFieldValue<byte[]>(0);
  }
  Report("ado sqlite point read, prepared, 1 thread", rows, sw.Elapsed);

  sw.Restart();
  var n = Math.Min(rows, 200_000);
  for (var i = 0; i < n; ++i)
  {
    using var c2 = conn.CreateCommand();
    c2.CommandText = "SELECT v FROM t WHERE id = $id";
    c2.Parameters.AddWithValue("$id", randomIds[i]);
    using var r = c2.ExecuteReader();
    r.Read();
    r.GetFieldValue<byte[]>(0);
  }
  Report("ado sqlite point read, new command (Dapper-like)", n, sw.Elapsed);

  using var insert = conn.CreateCommand();
  insert.CommandText = "INSERT INTO a(id, v) VALUES($id, $v)";
  var pid = insert.Parameters.Add("$id", SqliteType.Integer);
  var pv = insert.Parameters.Add("$v", SqliteType.Blob);
  insert.Prepare();
  n = Math.Min(rows, 100_000);
  sw.Restart();
  for (var i = 0; i < n; ++i)
  {
    pid.Value = 10_000_000L + i;
    pv.Value = value;
    insert.ExecuteNonQuery();
  }
  Report("ado sqlite autocommit insert, no index", n, sw.Elapsed);
}

Directory.Delete(root, true);
