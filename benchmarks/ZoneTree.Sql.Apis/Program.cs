// ZoneTree.Sql through its four APIs (native, ADO.NET, Dapper and the mapper) and nothing else, so the API is the
// only difference between the columns:
// - Every API runs the same SQL text on its own new database, opened through the same connection string.
// - Every read turns every column it selects into a .NET value, strings included, and the APIs must return the
//   same sums from those values. Every write must change one row, and the APIs must leave the same table.
// - Reads run for a fixed time after a warm-up, several times: a cell shows the median rate and ± half the
//   spread of the runs. Writes change the table, so they run a fixed number of operations once.
// A run that breaks a rule prints CHECK FAILED and exits with 1.
//
// DOTNET_TieredCompilation=0 dotnet run --project benchmarks/ZoneTree.Sql.Apis -c Release -- 1000000 100000
// DOTNET_TieredCompilation=0 dotnet run --project benchmarks/ZoneTree.Sql.Apis -c Release -- [rows] [writes] [native,ado,dapper,mapper]
//     [--threads 16] [--seconds 1] [--warmup 0.5] [--repeats 3]
//
// The databases go under ZTSQL_BENCH_DATA when it is set, else next to the binary.

using System.Diagnostics;
using System.Globalization;
using ZoneTree.Sql;
using ZoneTree.Sql.Apis;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

var rows = 1_000_000;
var writes = 100_000;
var apis = Api.Names;
var threads = 16;
var seconds = 1.0;
var warmup = 0.5;
var repeats = 3;
var positional = 0;
for (var i = 0; i < args.Length; ++i)
{
  switch (args[i])
  {
    case "--threads": threads = int.Parse(args[++i]); break;
    case "--seconds": seconds = double.Parse(args[++i]); break;
    case "--warmup": warmup = double.Parse(args[++i]); break;
    case "--repeats": repeats = int.Parse(args[++i]); break;
    default:
      switch (positional++)
      {
        case 0: rows = int.Parse(args[i]); break;
        case 1: writes = int.Parse(args[i]); break;
        case 2: apis = args[i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries); break;
        default: Console.Error.WriteLine($"Unexpected argument {args[i]}."); return 2;
      }
      break;
  }
}
if (apis.FirstOrDefault(a => !Api.Names.Contains(a)) is { } unknown)
{
  Console.Error.WriteLine($"Unknown API {unknown}. Use {string.Join(",", Api.Names)}.");
  return 2;
}

var root = Path.Combine(Environment.GetEnvironmentVariable("ZTSQL_BENCH_DATA") is { Length: > 0 } benchData
    ? benchData : Path.Combine(AppContext.BaseDirectory, "bench-data"), "apis");

// The keys of the reads: op i reads key i mod 65,536, the same keys for every API.
const int KeyMask = (1 << 16) - 1;
var random = new Random(7);
var ids = new long[KeyMask + 1];
for (var i = 0; i < ids.Length; ++i)
  ids[i] = random.NextInt64(1, rows + 1L);
var emails = ids.Select(id => $"user{id}@example.com").ToArray();
var loaded = Data.Generate(rows, 42, 1);
var inserted = Data.Generate(writes, 43, rows + 1L);
var warmRows = Data.Generate(Math.Min(1_000, writes), 44, rows + writes + 1L);

Read[] reads =
[
  new("point select by primary key", (api, i) => api.GetById(ids[i & KeyMask]), 10_000),
  new("point select by unique index", (api, i) => api.GetByEmail(emails[i & KeyMask]), 10_000),
  new("index range, LIMIT 50", (api, i) => api.Range(Data.Countries[(uint)i / 5 % Data.Countries.Length], (uint)i % 5, 50), 1_000),
];
Read[] parallelReads = [reads[0], reads[2]];

var workloads = new List<string>();
var cells = new Dictionary<(string, string), string>();
var checkNames = new List<string>();
var checks = new Dictionary<(string, string), string>();
var failures = new List<string>();

void Cell(string workload, string api, string text)
{
  if (!workloads.Contains(workload))
    workloads.Add(workload);
  cells[(workload, api)] = text;
}

void Check(string check, string api, string value)
{
  if (!checkNames.Contains(check))
    checkNames.Add(check);
  checks[(check, api)] = value;
}

void Expect(string check, string api, long changed, long expected)
{
  Check(check, api, changed.ToString("N0"));
  if (changed != expected)
    failures.Add($"{api} {check}: {changed:N0}, expected {expected:N0}");
}

foreach (var name in apis)
{
  var directory = Path.Combine(root, name);
  if (Directory.Exists(directory))
    Directory.Delete(directory, true);
  var connectionString = $"Data Source={directory};Pooling=False";
  using (var main = Measure.Open(connectionString))
  {
    var session = main.NativeSession;
    session.Execute(Sql.Create);
    foreach (var index in Sql.Indexes)
      session.Execute(index);
    var api = Api.Create(name, main);

    Console.Error.WriteLine($"{name}: bulk insert");
    Measure.Collect();
    var start = Stopwatch.GetTimestamp();
    var changed = api.BulkLoad(loaded);
    Cell("bulk insert, one transaction", name, Measure.Rate(rows, start));
    Expect("bulk insert rows changed", name, changed, rows);
    session.Database.Checkpoint();

    Console.Error.WriteLine($"{name}: reads");
    foreach (var read in reads)
    {
      long sum = 0;
      for (var i = 0; i < read.CheckOps; ++i)
        sum += read.Op(api, i);
      Check($"{read.Name} sum of {read.CheckOps:N0}", name, sum.ToString("N0"));
      Measure.Single(api, read.Op, warmup);
      var rates = new List<double>();
      for (var r = 0; r < repeats; ++r)
      {
        Measure.Collect();
        rates.Add(Measure.Single(api, read.Op, seconds));
      }
      Cell(read.Name, name, Measure.Median(rates));
    }

    var connections = new List<ZoneTreeSqlConnection>();
    try
    {
      for (var t = 0; t < threads; ++t)
        connections.Add(Measure.Open(connectionString));
      var workers = connections.Select(c => Api.Create(name, c)).ToArray();
      foreach (var read in parallelReads)
      {
        Measure.Parallel(workers, read.Op, warmup);
        var rates = new List<double>();
        for (var r = 0; r < repeats; ++r)
        {
          Measure.Collect();
          rates.Add(Measure.Parallel(workers, read.Op, seconds));
        }
        Cell($"{read.Name}, {threads} threads", name, Measure.Median(rates));
      }
    }
    finally
    {
      foreach (var connection in connections)
        connection.Dispose();
    }

    Console.Error.WriteLine($"{name}: writes");
    // Warm the write paths on rows of their own, and take them out again.
    foreach (var p in warmRows)
      api.Insert(p);
    foreach (var p in warmRows)
      api.Update(p.Id, 0);
    foreach (var p in warmRows)
      api.Delete(p.Id);

    Measure.Collect();
    changed = 0;
    start = Stopwatch.GetTimestamp();
    foreach (var p in inserted)
      changed += api.Insert(p);
    Cell("autocommit insert, 3 indexes", name, Measure.Rate(writes, start));
    Expect("autocommit insert rows changed", name, changed, writes);

    Measure.Collect();
    changed = 0;
    start = Stopwatch.GetTimestamp();
    for (var i = 0; i < writes; ++i)
      changed += api.Update(ids[i & KeyMask], i);
    Cell("autocommit update of an indexed column", name, Measure.Rate(writes, start));
    Expect("autocommit update rows changed", name, changed, writes);

    Measure.Collect();
    changed = 0;
    start = Stopwatch.GetTimestamp();
    for (var i = 0; i < writes; ++i)
      changed += api.Delete(rows + 1L + i);
    Cell("autocommit delete by primary key", name, Measure.Rate(writes, start));
    Expect("autocommit delete rows changed", name, changed, writes);

    using var state = session.Prepare(Sql.State);
    state.Step();
    Check("table after the writes", name, $"{state.GetInt64(0):N0} rows, {state.GetInt64(1):N0} reputation, {state.GetInt64(2):N0} characters");
  }
  Measure.Collect();
  Directory.Delete(directory, true);
}

foreach (var check in checkNames)
{
  var values = apis.Select(a => checks.GetValueOrDefault((check, a))).ToArray();
  if (values.Distinct().Count() > 1)
    failures.Add($"{check}: " + string.Join(", ", apis.Select((a, i) => $"{a} {values[i]}")));
}

Console.WriteLine($"ZoneTree.Sql APIs: rows={rows:N0} writes={writes:N0} threads={threads} seconds={seconds} warmup={warmup} repeats={repeats}");
var width = workloads.Max(w => w.Length) + 2;
Console.WriteLine("workload".PadRight(width) + string.Concat(apis.Select(a => a.PadLeft(20))));
foreach (var workload in workloads)
  Console.WriteLine(workload.PadRight(width) + string.Concat(apis.Select(a => cells[(workload, a)].PadLeft(20))));
Console.WriteLine($"Operations per second. Reads: median of {repeats} runs of {seconds} s, ± half their spread. Writes: one run.");
if (failures.Count > 0)
{
  foreach (var failure in failures)
    Console.WriteLine("CHECK FAILED " + failure);
  return 1;
}
Console.WriteLine("Checks passed: every API read the same values and left the same table.");
return 0;

/// <summary>A read workload: op i of an API, and how many ops the APIs must agree on.</summary>
sealed record Read(string Name, Func<IApi, int, long> Op, int CheckOps);

static class Measure
{
  /// <summary>Takes every read sum, so the JIT cannot drop a read.</summary>
  static long sink;

  static volatile bool stopping;

  public static ZoneTreeSqlConnection Open(string connectionString)
  {
    var connection = new ZoneTreeSqlConnection(connectionString);
    connection.Open();
    return connection;
  }

  public static void Collect()
  {
    GC.Collect();
    GC.WaitForPendingFinalizers();
    GC.Collect();
  }

  public static string Rate(long ops, long start) => (ops / Stopwatch.GetElapsedTime(start).TotalSeconds).ToString("N0");

  public static string Median(List<double> rates)
  {
    rates.Sort();
    var middle = rates.Count / 2;
    var median = rates.Count % 2 == 1 ? rates[middle] : (rates[middle - 1] + rates[middle]) / 2;
    var spread = (rates[^1] - rates[0]) / 2 / median * 100;
    return $"{median:N0} ±{spread:0}%";
  }

  /// <summary>Ops per second of one API on this thread for the given time.</summary>
  public static double Single(IApi api, Func<IApi, int, long> op, double seconds)
  {
    long sum = 0;
    var n = 0;
    var limit = (long)(seconds * Stopwatch.Frequency);
    var start = Stopwatch.GetTimestamp();
    long now;
    do
    {
      for (var k = 0; k < 16; ++k)
        sum += op(api, n++);
      now = Stopwatch.GetTimestamp();
    } while (now - start < limit);
    Interlocked.Add(ref sink, sum);
    return n / ((now - start) / (double)Stopwatch.Frequency);
  }

  /// <summary>Ops per second of all workers, one thread each, from a common start for the given time.</summary>
  public static double Parallel(IApi[] workers, Func<IApi, int, long> op, double seconds)
  {
    var done = new long[workers.Length];
    var threads = new Thread[workers.Length];
    stopping = false;
    using var ready = new CountdownEvent(workers.Length);
    using var go = new ManualResetEventSlim();
    for (var t = 0; t < workers.Length; ++t)
    {
      var id = t;
      threads[t] = new Thread(() =>
      {
        var api = workers[id];
        long sum = 0;
        long n = 0;
        // Each thread starts at its own key.
        var i = id * 7_919;
        ready.Signal();
        go.Wait();
        while (!stopping)
        {
          for (var k = 0; k < 16; ++k)
            sum += op(api, i++);
          n += 16;
        }
        done[id] = n;
        Interlocked.Add(ref sink, sum);
      });
      threads[t].Start();
    }
    ready.Wait();
    var start = Stopwatch.GetTimestamp();
    go.Set();
    Thread.Sleep(TimeSpan.FromSeconds(seconds));
    stopping = true;
    foreach (var thread in threads)
      thread.Join();
    return done.Sum() / Stopwatch.GetElapsedTime(start).TotalSeconds;
  }
}
