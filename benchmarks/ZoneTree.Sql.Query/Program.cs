using System.Diagnostics;
using System.Globalization;
using SQLitePCL;
using ZoneTree.Sql;
using ZoneTree.Sql.Query;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
try
{
  var phase = args[0];
  var ids = args[1].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
    .ToHashSet(StringComparer.OrdinalIgnoreCase);
  var queries = Query.All.Where(q => ids.Count == 0 || ids.Contains(q.Id)).ToArray();
  if (queries.Length < ids.Count)
    throw new ArgumentException("Valid queries: " + string.Join(", ", Query.All.Select(q => q.Id)));
  if (phase == "list")
  {
    if (args.Length > 2 && args[2] is "first" or "readers")
    {
      queries = queries.Where(q => q.Representative).ToArray();
      if (queries.Length == 0 || (ids.Count > 0 && ids.Count != queries.Length))
        throw new ArgumentException("The first and readers phases cover S3, N4 and E1.");
    }
    Console.WriteLine(string.Join(" ", queries.Select(q => q.Id)));
    return 0;
  }
  var zoneOnly = args.Contains("--zonetree-only");
  var sqliteOnly = args.Contains("--sqlite-only");
  if (zoneOnly && sqliteOnly)
    throw new ArgumentException("Choose only one engine.");
  bool[] engines = zoneOnly ? [true] : sqliteOnly ? [false] : [true, false];
  if (!zoneOnly)
  {
    if (phase == "memory")
      SqliteAllocations.Install();
    Batteries_V2.Init();
  }
  Directory.CreateDirectory("results");
  using var report = new StreamWriter($"results/{phase}.csv") { AutoFlush = true };
  using var plans = phase == "check" ? new StreamWriter("results/plans.txt") : null;
  var comparison = zoneOnly ? "ZoneTree.Sql only" : $"SQLite {raw.sqlite3_libversion().utf8_to_string()}";
  var settings = sqliteOnly ? "" : $" / ZoneTree.Sql default parallelism {new ZoneTreeSqlOptions().MaxDegreeOfParallelism}";
  Console.WriteLine($"{phase} / {comparison} / server GC {System.Runtime.GCSettings.IsServerGC}{settings}");
  void Write(string line)
  {
    Console.WriteLine(line);
    report.WriteLine(line);
  }
  Write(phase switch
  {
    "check" => "query,inputs,min_rows,max_rows",
    "memory" => "query,mode,engine,executions,allocated_bytes_per_query",
    _ => "query,mode,engine,readers,executions,median_us,p95_us,queries_per_second"
  });
  foreach (var group in queries.GroupBy(q => q.Database))
  {
    var path = Path.Combine("databases", group.Key);
    var sqlite = Path.Combine(path, "sqlite.db");
    ZoneTreeSqlDatabase Open() => ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions
    {
      DataDirectory = Path.Combine(path, "zt"), ReadOnly = true
    });
    if (phase == "first")
    {
      foreach (var q in group.Where(q => q.Representative))
        foreach (var zone in engines)
        {
          var times = new long[21];
          long sum = 0;
          for (var i = 0; i < times.Length; i++)
          {
            using var db = zone ? Open() : null;
            using var connection = zone ? new Connection(db) : new Connection(sqlite);
            using var run = new Execution(connection, q, false);
            var start = Stopwatch.GetTimestamp();
            sum += run.Run(i % q.Inputs.Length);
            times[i] = Stopwatch.GetTimestamp() - start;
          }
          GC.KeepAlive(sum);
          Write(Stats(q, false, zone, 1, times, times.Sum()));
        }
      continue;
    }

    using var database = sqliteOnly ? null : Open();
    Connection Connect(bool zone) => zone ? new Connection(database) : new Connection(sqlite);
    if (phase == "readers")
    {
      foreach (var q in group.Where(q => q.Representative))
        foreach (var count in new[] { 1, 2, 4, 8, 16, 20 })
          foreach (var zone in engines)
            Write(Readers(q, zone, count, () => Connect(zone)));
      continue;
    }

    using var zt = sqliteOnly ? null : Connect(true);
    using var lite = zoneOnly ? null : Connect(false);
    foreach (var q in group)
    {
      try
      {
        if (phase == "check")
        {
          Write(Validate(q, zt, lite, plans));
          continue;
        }
        foreach (var prepared in new[] { true, false })
          foreach (var zone in engines.Length == 1 ? engines : new[] { prepared, !prepared })
          {
            using var execution = new Execution(zone ? zt : lite, q, prepared);
            // Warm every distinct input for both prepared statements and literal SQL.
            for (var i = 0; i < q.Inputs.Length; ++i)
              execution.Run(i);
            Write(phase == "memory" ? Allocations(q, prepared, zone, execution) :
              Warm(q, prepared, zone, execution));
          }
      }
      catch (Exception e)
      {
        throw new InvalidOperationException($"{q.Id}: {e.Message}", e);
      }
    }
  }
  return 0;
}
catch (Exception error)
{
  Console.Error.WriteLine(error);
  return 1;
}

static string Validate(Query q, Connection zone, Connection sqlite, StreamWriter plans)
{
  plans.WriteLine($"\n{q.Id}\n{q.Literals[0]}");
  foreach (var db in new[] { zone, sqlite })
  {
    if (db == null)
      continue;
    plans.WriteLine(db == zone ? "ZoneTree.Sql" : "SQLite");
    using var plan = db.Prepare("EXPLAIN QUERY PLAN " + q.Literals[0]);
    var lines = new List<string>();
    plan.Read([], lines);
    foreach (var line in lines)
      plans.WriteLine(line);
  }

  var min = int.MaxValue;
  var max = 0;
  using var zp = zone == null ? null : new Execution(zone, q, true);
  using var sp = sqlite == null ? null : new Execution(sqlite, q, true);
  using var za = zone == null ? null : new Execution(zone, q, false);
  using var sa = sqlite == null ? null : new Execution(sqlite, q, false);
  var reference = sp ?? zp;
  for (var i = 0; i < q.Inputs.Length; ++i)
  {
    List<string> Rows(Execution run)
    {
      var rows = new List<string>();
      run.Run(i, rows);
      if (!q.Ordered)
        rows.Sort(StringComparer.Ordinal);
      return rows;
    }
    var expected = Rows(reference);
    if (q.Id == "S2" ? expected.Count != 0 : expected.Count == 0)
      throw new InvalidOperationException($"Unexpected row count for {q.Literals[i]}");
    min = Math.Min(min, expected.Count);
    max = Math.Max(max, expected.Count);
    foreach (var (run, name) in new[] { (zp, "ZoneTree prepared"), (za, "ZoneTree ad hoc"), (sa, "SQLite ad hoc") })
    {
      if (run == null || run == reference)
        continue;
      var actual = Rows(run);
      if (expected.Count != actual.Count)
        throw new InvalidOperationException($"{name}: expected {expected.Count} rows, got {actual.Count} for {q.Literals[i]}");
      for (var j = 0; j < actual.Count; j++)
        if (expected[j] != actual[j])
          throw new InvalidOperationException($"{name}: row {j}, expected {expected[j]}, got {actual[j]} for {q.Literals[i]}");
    }
  }
  return $"{q.Id},{q.Inputs.Length},{min},{max}";
}

static string Label(Query q, bool prepared, bool zone) =>
  $"{q.Id},{(prepared ? "prepared" : "adhoc")},{(zone ? "ZoneTree" : "SQLite")}";

static string Allocations(Query q, bool prepared, bool zone, Execution execution)
{
  var n = q.Inputs.Length;
  var count = Math.Max(n, Math.Min(512, q.Trials / 10) / n * n);
  long Bytes() => zone ? GC.GetTotalAllocatedBytes(true) : Interlocked.Read(ref SqliteAllocations.Bytes);
  var before = Bytes();
  for (var i = 0; i < count; i++)
    execution.Run(i % n);
  var bytes = Bytes() - before;
  return $"{Label(q, prepared, zone)},{count},{(double)bytes / count:F1}";
}

static string Warm(Query q, bool prepared, bool zone, Execution execution)
{
  var times = new long[q.Trials];
  long sum = 0;
  for (var i = 0; i < times.Length; i++)
  {
    var index = i % q.Inputs.Length;
    var start = Stopwatch.GetTimestamp();
    sum += execution.Run(index);
    times[i] = Stopwatch.GetTimestamp() - start;
  }
  GC.KeepAlive(sum);
  return Stats(q, prepared, zone, 1, times, times.Sum());
}

static string Readers(Query q, bool zone, int count, Func<Connection> connect)
{
  // Open sequentially so SQLite connections do not race to initialize WAL state.
  // Each reader owns its session until all timed work has finished.
  var trials = q.Id switch { "E1" => 50000, "N4" => 3000, _ => 12000 };
  var times = new long[trials * count];
  var started = new long[count];
  var finished = new long[count];
  var connections = new Connection[count];
  var executions = new Execution[count];
  var errors = new Exception[count];
  using var gate = new Barrier(count);
  try
  {
    for (var i = 0; i < count; i++)
    {
      connections[i] = connect();
      executions[i] = new Execution(connections[i], q, true);
      for (var j = 0; j < q.Inputs.Length; ++j)
        executions[i].Run(j);
    }
    var threads = Enumerable.Range(0, count).Select(worker => new Thread(() =>
    {
      var execution = executions[worker];
      gate.SignalAndWait();
      try
      {
        long sum = 0;
        started[worker] = Stopwatch.GetTimestamp();
        for (var i = 0; i < trials; i++)
        {
          var index = (i + worker) % q.Inputs.Length;
          var start = Stopwatch.GetTimestamp();
          sum += execution.Run(index);
          times[worker * trials + i] = Stopwatch.GetTimestamp() - start;
        }
        finished[worker] = Stopwatch.GetTimestamp();
        GC.KeepAlive(sum);
      }
      catch (Exception e)
      {
        errors[worker] = e;
      }
    })).ToArray();
    foreach (var thread in threads)
      thread.Start();
    foreach (var thread in threads)
      thread.Join();
    if (errors.Any(e => e != null))
      throw new AggregateException(errors.Where(e => e != null));
  }
  finally
  {
    foreach (var execution in executions)
      execution?.Dispose();
    foreach (var connection in connections)
      connection?.Dispose();
  }
  return Stats(q, true, zone, count, times, finished.Max() - started.Min());
}

static string Stats(Query q, bool prepared, bool zone, int readers, long[] times, long ticks)
{
  Array.Sort(times);
  var median = (times[(times.Length - 1) / 2] + times[times.Length / 2]) * 0.5;
  var p95 = times[(int)Math.Ceiling(times.Length * 0.95) - 1];
  var us = 1e6 / Stopwatch.Frequency;
  var rate = (double)times.Length * Stopwatch.Frequency / ticks;
  return $"{Label(q, prepared, zone)},{readers},{times.Length},{median * us:F3},{p95 * us:F3},{rate:F1}";
}
