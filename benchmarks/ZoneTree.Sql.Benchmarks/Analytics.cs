using System.Diagnostics;
using System.Text;
using SQLitePCL;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Benchmarks;

/// <summary>
/// Analytics workloads A1–A4, A6 and A7 (docs/plan.md) over a fact table and a dimension.
/// </summary>
public static class Analytics
{
  public const string CreateFacts =
      "CREATE TABLE facts (id INTEGER PRIMARY KEY, dim INTEGER NOT NULL, grp INTEGER NOT NULL, hi INTEGER NOT NULL, " +
      "amount REAL NOT NULL, qty INTEGER NOT NULL, label TEXT NOT NULL)";

  public const string CreateDims = "CREATE TABLE dims (id INTEGER PRIMARY KEY, region TEXT NOT NULL, weight INTEGER NOT NULL)";

  public const string InsertFact = "INSERT INTO facts VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7)";

  public const string InsertDim = "INSERT INTO dims VALUES (?1, ?2, ?3)";

  public static readonly (string Id, string Sql)[] Queries =
  [
    ("A1 count, sum, avg, min, max", "SELECT count(*), sum(qty), avg(amount), min(amount), max(qty) FROM facts"),
    ("A2 GROUP BY, 10 groups", "SELECT grp, count(*), sum(amount) FROM facts GROUP BY grp"),
    ("A2 GROUP BY, rows/10 groups", "SELECT hi, count(*), sum(qty) FROM facts GROUP BY hi"),
    ("A3 top 100 by a column", "SELECT id, amount FROM facts ORDER BY amount DESC LIMIT 100"),
    ("A3 full sort of 1M rows", "SELECT id, amount FROM facts WHERE id <= 1000000 ORDER BY amount"),
    ("A4 fact join dimension, GROUP BY", "SELECT d.region, count(*), sum(f.amount) FROM facts f JOIN dims d ON d.id = f.dim WHERE d.weight > 50 GROUP BY d.region"),
    ("A6 count(DISTINCT)", "SELECT count(DISTINCT hi) FROM facts"),
    ("A6 row_number() OVER (PARTITION BY)", "SELECT max(rn) FROM (SELECT row_number() OVER (PARTITION BY grp ORDER BY amount) AS rn FROM facts)"),
    ("A7 LIKE 'prefix%'", "SELECT count(*) FROM facts WHERE label LIKE 'qu%'"),
    ("A7 LIKE '%infix%'", "SELECT count(*) FROM facts WHERE label LIKE '%zap%'"),
  ];

  static readonly string[] Words = ["alpha", "bravo", "quartz", "delta", "echo", "zapper", "golf", "hotel", "quiver", "juliet", "kilo", "lima"];

  static readonly string[] Regions = ["north", "south", "east", "west", "central", "coast", "plains", "hills"];

  public const int Dimensions = 100_000;

  /// <summary>The deterministic fact row number i (1-based).</summary>
  public static (long Id, long Dim, long Grp, long Hi, double Amount, long Qty, string Label) Fact(Random r, long id, int rows, StringBuilder sb)
  {
    sb.Clear();
    sb.Append(Words[r.Next(Words.Length)]).Append(' ').Append(Words[r.Next(Words.Length)]).Append(' ').Append(r.Next(1000));
    return (id, r.Next(1, Dimensions + 1), r.Next(10), r.Next(Math.Max(1, rows / 10)), Math.Round(r.NextDouble() * 1000, 2), r.Next(1, 100), sb.ToString());
  }

  public static (long Id, string Region, long Weight) Dim(Random r, long id) => (id, Regions[r.Next(Regions.Length)], r.Next(100));

  interface IEngine : IDisposable
  {
    void Load(int rows);

    void Stabilize();

    /// <summary>Runs a query to the end; returns a checksum of its numeric columns and text lengths.</summary>
    double Run(string sql, out long rowCount);
  }

  sealed class ZoneTreeSql : IEngine
  {
    readonly ZoneTreeSqlDatabase db;

    readonly ZoneTreeSqlSession session;

    public ZoneTreeSql(string directory)
    {
      db = ZoneTreeSqlDatabase.Open(Options(directory));
      session = db.OpenSession();
    }

    public void Load(int rows)
    {
      session.Execute(CreateFacts);
      session.Execute(CreateDims);
      var r = new Random(1);
      using var dim = session.Prepare(InsertDim);
      session.Execute("BEGIN");
      for (var i = 1; i <= Dimensions; ++i)
      {
        var d = Dim(r, i);
        dim.Bind(1, d.Id);
        dim.Bind(2, d.Region);
        dim.Bind(3, d.Weight);
        dim.Execute();
      }
      using var fact = session.Prepare(InsertFact);
      var sb = new StringBuilder();
      for (var i = 1; i <= rows; ++i)
      {
        var f = Fact(r, i, rows, sb);
        fact.Bind(1, f.Id);
        fact.Bind(2, f.Dim);
        fact.Bind(3, f.Grp);
        fact.Bind(4, f.Hi);
        fact.Bind(5, f.Amount);
        fact.Bind(6, f.Qty);
        fact.Bind(7, f.Label);
        fact.Execute();
      }
      session.Execute("COMMIT");
    }

    public void Stabilize() => db.Checkpoint();

    public double Run(string sql, out long rowCount)
    {
      using var s = session.Prepare(sql);
      double sum = 0;
      rowCount = 0;
      while (s.Step())
      {
        ++rowCount;
        for (var c = 0; c < s.ColumnCount; ++c)
        {
          var v = s.GetValue(c);
          sum += v.IsNull ? 0 : v.Type switch
          {
            SqlType.Text => v.Span.Length,
            SqlType.Real => v.Double,
            _ => v.Int64,
          };
        }
      }
      return sum;
    }

    public void Dispose()
    {
      session.Dispose();
      db.Dispose();
    }
  }

  sealed class SqliteRaw : IEngine
  {
    readonly sqlite3 db;

    public SqliteRaw(string path)
    {
      raw.sqlite3_open_v2(path, out db, raw.SQLITE_OPEN_READWRITE | raw.SQLITE_OPEN_CREATE | raw.SQLITE_OPEN_NOMUTEX, null);
      Exec("PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA cache_size=-1048576; PRAGMA mmap_size=1073741824; PRAGMA temp_store=MEMORY;");
    }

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

    public void Load(int rows)
    {
      Exec(CreateFacts);
      Exec(CreateDims);
      var r = new Random(1);
      Exec("BEGIN");
      var dim = Prepare(InsertDim);
      for (var i = 1; i <= Dimensions; ++i)
      {
        var d = Dim(r, i);
        raw.sqlite3_bind_int64(dim, 1, d.Id);
        raw.sqlite3_bind_text(dim, 2, d.Region);
        raw.sqlite3_bind_int64(dim, 3, d.Weight);
        raw.sqlite3_step(dim);
        raw.sqlite3_reset(dim);
      }
      raw.sqlite3_finalize(dim);
      var fact = Prepare(InsertFact);
      var sb = new StringBuilder();
      for (var i = 1; i <= rows; ++i)
      {
        var f = Fact(r, i, rows, sb);
        raw.sqlite3_bind_int64(fact, 1, f.Id);
        raw.sqlite3_bind_int64(fact, 2, f.Dim);
        raw.sqlite3_bind_int64(fact, 3, f.Grp);
        raw.sqlite3_bind_int64(fact, 4, f.Hi);
        raw.sqlite3_bind_double(fact, 5, f.Amount);
        raw.sqlite3_bind_int64(fact, 6, f.Qty);
        raw.sqlite3_bind_text(fact, 7, f.Label);
        raw.sqlite3_step(fact);
        raw.sqlite3_reset(fact);
      }
      raw.sqlite3_finalize(fact);
      Exec("COMMIT");
    }

    public void Stabilize() => Exec("PRAGMA wal_checkpoint(TRUNCATE)");

    public double Run(string sql, out long rowCount)
    {
      var s = Prepare(sql);
      double sum = 0;
      rowCount = 0;
      while (raw.sqlite3_step(s) == raw.SQLITE_ROW)
      {
        ++rowCount;
        var n = raw.sqlite3_column_count(s);
        for (var c = 0; c < n; ++c)
        {
          sum += raw.sqlite3_column_type(s, c) switch
          {
            raw.SQLITE_TEXT => raw.sqlite3_column_bytes(s, c),
            raw.SQLITE_FLOAT => raw.sqlite3_column_double(s, c),
            raw.SQLITE_NULL => 0,
            _ => raw.sqlite3_column_int64(s, c),
          };
        }
      }
      raw.sqlite3_finalize(s);
      return sum;
    }

    public void Dispose() => raw.sqlite3_close_v2(db);
  }

  static ZoneTreeSqlOptions Options(string directory) => BenchStorage.Apply(new()
  {
    DataDirectory = directory,
    DiskSegmentOptions =
    {
      CompressionMethod = Environment.GetEnvironmentVariable("ZTSQL_COMPRESS") != "0" ? ZoneTree.Options.CompressionMethod.Zstd : ZoneTree.Options.CompressionMethod.None,
    },
  });

  /// <summary>The raw iterator over the fact rows against the A1 statement, ZoneTree only.</summary>
  public static void Scan(string root, int rows)
  {
    if (Directory.Exists(root))
      Directory.Delete(root, true);
    var dir = Path.Combine(root, "zt");
    using (var e = new ZoneTreeSql(dir))
    {
      e.Load(rows);
      e.Stabilize();
    }
    using var db = ZoneTreeSqlDatabase.Open(Options(dir));
    using var session = db.OpenSession();
    var table = db.Catalog.Tables["facts"];
    var b = new Storage.KeyBuilder();
    b.WriteInt64(table.StorageId);
    var lower = b.ToKey();
    b.AppendPrefixEnd();
    var upper = b.ToKey();
    {
      var m = db.Store.Tree.Maintenance.ZoneTree.Maintenance;
      var seg = m.DiskSegment;
      Console.WriteLine($"disk segment {seg?.GetType().Name} length {seg?.Length:N0}, bottom {m.BottomSegments.Count}, read-only {m.ReadOnlySegments.Count}, mutable {m.MutableSegment.Length:N0}");
      var first = seg.GetFirstGreaterOrEqualPosition(ZoneTree.Transactional.Versioning.VersionedKey<Storage.StoreKey>.Data(in lower, long.MaxValue));
      var last = seg.GetFirstGreaterOrEqualPosition(ZoneTree.Transactional.Versioning.VersionedKey<Storage.StoreKey>.Data(in upper, long.MaxValue));
      Console.WriteLine($"positions {first:N0} .. {last:N0}");
      using var p = session.Prepare("EXPLAIN QUERY PLAN SELECT count(*), sum(qty) FROM facts");
      while (p.Step())
        Console.WriteLine(string.Join(" | ", Enumerable.Range(0, p.ColumnCount).Select(c => p.GetValue(c).ToString())));
    }
    for (var round = 0; round < 1; ++round)
    {
      var sw = Stopwatch.StartNew();
      long n = 0, bytes = 0;
      using (var tx = new Transactions.Transaction(db.Store, readOnly: true, snapshotIsolation: false, recordUndo: false))
      using (var it = tx.CreateIterator(false, 0, false))
      {
        it.Seek(lower);
        while (it.Next())
        {
          var k = it.CurrentKey;
          if (Storage.StoreKey.Compare(in k, in upper) >= 0)
            break;
          bytes += it.CurrentValue.Length;
          ++n;
        }
      }
      var raw = sw.Elapsed.TotalNanoseconds / n;
      sw.Restart();
      using (var tx = new Transactions.Transaction(db.Store, readOnly: true, snapshotIsolation: false, recordUndo: false))
      using (var it = tx.CreateIterator(false, 64, Environment.GetEnvironmentVariable("ZTSQL_CONTRIBUTE") == "1"))
      {
        it.Seek(lower);
        while (it.Next())
        {
          var k = it.CurrentKey;
          if (Storage.StoreKey.Compare(in k, in upper) >= 0)
            break;
          bytes += it.CurrentValue.Length;
        }
      }
      var prefetch = sw.Elapsed.TotalNanoseconds / n;
      sw.Restart();
      using (var s = session.Prepare("SELECT count(*), sum(qty), avg(amount), min(amount), max(qty) FROM facts"))
      {
        s.Step();
        bytes += s.GetInt64(0);
      }
      var a1 = sw.Elapsed.TotalNanoseconds / n;
      sw.Restart();
      using (var s = session.Prepare("SELECT count(*) FROM facts"))
      {
        s.Step();
        bytes += s.GetInt64(0);
      }
      var count = sw.Elapsed.TotalNanoseconds / n;
      Console.WriteLine($"per row: raw iterator {raw:N1} ns, with prefetch 64 {prefetch:N1} ns, A1 statement {a1:N1} ns, count(*) {count:N1} ns ({bytes})");
    }
    // Warm: the A1 statement above left the blocks in the block cache. Best of five, on one
    // thread and in parallel.
    {
      const string A1 = "SELECT count(*), sum(qty), avg(amount), min(amount), max(qty) FROM facts";
      double Best(Func<double> run)
      {
        var best = double.MaxValue;
        for (var i = 0; i < 5; ++i)
          best = Math.Min(best, run());
        return best;
      }
      long scanned = 0, sink = 0;
      using var tx = new Transactions.Transaction(db.Store, readOnly: true, snapshotIsolation: false, recordUndo: false);
      double Raw()
      {
        var sw = Stopwatch.StartNew();
        long m = 0;
        using var it = tx.CreateIterator(false, 0, true);
        it.Seek(lower);
        while (it.Next())
        {
          var k = it.CurrentKey;
          if (Storage.StoreKey.Compare(in k, in upper) >= 0)
            break;
          sink += it.CurrentValue.Length;
          ++m;
        }
        scanned = m;
        return sw.Elapsed.TotalNanoseconds / m;
      }
      double Statement(string sql)
      {
        var sw = Stopwatch.StartNew();
        using var s = session.Prepare(sql);
        s.Step();
        sink += s.GetInt64(0);
        return sw.Elapsed.TotalNanoseconds / scanned;
      }
      var raw = Best(Raw);
      var parallel = Best(() => Statement(A1));
      var degree = db.Options.MaxDegreeOfParallelism;
      db.Options.MaxDegreeOfParallelism = 1;
      var serial = Best(() => Statement("/* serial */ " + A1));
      db.Options.MaxDegreeOfParallelism = degree;
      Console.WriteLine($"warm per row: raw iterator {raw:N1} ns, A1 on one thread {serial:N1} ns, A1 parallel {parallel:N1} ns ({sink})");
    }
  }

  public static void Run(string root, int rows, string[] engines, int repeats)
  {
    var results = new Dictionary<string, Dictionary<string, (double Ms, double Checksum, long Rows)>>();
    foreach (var name in engines)
    {
      if (Directory.Exists(root))
        Directory.Delete(root, true);
      Directory.CreateDirectory(root);
      IEngine engine = name switch
      {
        "zonetree-sql-native" => new ZoneTreeSql(Path.Combine(root, "zt")),
        "sqlite-raw" => new SqliteRaw(Path.Combine(root, "sqlite.db")),
        _ => throw new ArgumentException(name),
      };
      using (engine)
      {
        var sw = Stopwatch.StartNew();
        engine.Load(rows);
        engine.Stabilize();
        Console.WriteLine($"{name}: loaded {rows:N0} rows in {sw.Elapsed.TotalSeconds:N1} s");
        var r = results[name] = [];
        foreach (var (id, sql) in Queries)
        {
          engine.Run(sql, out _);
          var best = double.MaxValue;
          double checksum = 0;
          long count = 0;
          for (var i = 0; i < repeats; ++i)
          {
            sw.Restart();
            checksum = engine.Run(sql, out count);
            best = Math.Min(best, sw.Elapsed.TotalMilliseconds);
          }
          r[id] = (best, checksum, count);
          if (BenchStorage.Report)
            Console.WriteLine($"ANALYTICS|{id}|{best:R}|{checksum:R}|{count}");
        }
      }
      GC.Collect();
    }
    Console.WriteLine($"rows={rows:N0}, best of {repeats}");
    Console.Write($"{"workload",-40}");
    foreach (var e in engines)
      Console.Write($"{e,22}");
    if (engines.Length == 2)
      Console.Write($"{"speedup",10}");
    Console.WriteLine();
    foreach (var (id, _) in Queries)
    {
      Console.Write($"{id,-40}");
      foreach (var e in engines)
        Console.Write($"{results[e][id].Ms,19:N1} ms");
      if (engines.Length == 2)
        Console.Write($"{results[engines[1]][id].Ms / results[engines[0]][id].Ms,9:N2}x");
      Console.WriteLine();
    }
    foreach (var (id, _) in Queries)
    {
      var first = results[engines[0]][id];
      foreach (var e in engines.Skip(1))
      {
        var other = results[e][id];
        var tolerance = 1e-9 * Math.Max(1, Math.Abs(first.Checksum));
        if (first.Rows != other.Rows || Math.Abs(first.Checksum - other.Checksum) > tolerance)
          Console.WriteLine($"CHECKSUM MISMATCH {id}: {engines[0]} {first.Rows} rows {first.Checksum:R}, {e} {other.Rows} rows {other.Checksum:R}");
      }
    }
  }
}
