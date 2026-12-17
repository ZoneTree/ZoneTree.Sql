using SQLitePCL;
using ZoneTree.Sql.Benchmarks;

if (BenchStorage.Report && (args.Length == 0 || !args[0].StartsWith("w-")))
  Console.WriteLine($"CPUs={Environment.ProcessorCount} DOP={Environment.ProcessorCount} " +
      $"serverGC={System.Runtime.GCSettings.IsServerGC} dynamicCode={System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported} " +
      $"singleFile={BenchStorage.SingleFile}");

string[] Engines()
{
  var names = (args.Length > 2 ? args[2] : "zonetree-sql-native,sqlite-raw").Split(',');
  if (names.Any(name => name.StartsWith("sqlite-")))
    Batteries_V2.Init();
  return names;
}

// Benchmark data goes under ZTSQL_BENCH_DATA when it is set (a path on disk: /tmp may be
// RAM), else next to the binary.
var dataRoot = Environment.GetEnvironmentVariable("ZTSQL_BENCH_DATA") is { Length: > 0 } benchData
    ? benchData
    : Path.Combine(AppContext.BaseDirectory, "bench-data");

// O8-O11 and L1-L4: workloads [rows] [ops] [o8,o9,o10,o11,l1,l2,l3,l4] [zonetree-sql,sqlite]
if (args.Length > 0 && Workloads.Handles(args[0]))
{
  Workloads.Run(dataRoot, args);
  return;
}

// OLTP benchmarks O1-O7 against SQLite. Run with DOTNET_TieredCompilation=0.
//   dotnet run -c Release -- [rows] [ops] [engines: zonetree-sql-native,sqlite-raw]
if (args.Length > 0 && args[0] == "scan")
{
  ZoneTree.Sql.Benchmarks.Analytics.Scan(dataRoot, args.Length > 1 ? int.Parse(args[1]) : 2_000_000);
  return;
}
if (args.Length > 0 && args[0] == "tpch-explain")
{
  // tpch-explain [scale] [queries, as 1,5,9]
  ZoneTree.Sql.Benchmarks.Tpch.Explain(
      dataRoot,
      args.Length > 1 ? double.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture) : 0.1,
      args.Length > 2 ? args[2].Split(',').Select(int.Parse).ToArray() : []);
  return;
}
if (args.Length > 0 && args[0] == "tpch")
{
  // tpch [scale] [engines] [repeats] [queries, as 1,5,9]
  ZoneTree.Sql.Benchmarks.Tpch.Run(
      dataRoot,
      args.Length > 1 ? double.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture) : 0.1,
      Engines(),
      args.Length > 3 ? int.Parse(args[3]) : 1,
      args.Length > 4 ? args[4].Split(',').Select(int.Parse).ToArray() : []);
  return;
}
if (args.Length > 0 && args[0] == "analytics")
{
  // analytics [rows] [engines] [repeats]
  ZoneTree.Sql.Benchmarks.Analytics.Run(
      dataRoot,
      args.Length > 1 ? int.Parse(args[1]) : 2_000_000,
      Engines(),
      args.Length > 3 ? int.Parse(args[3]) : 3);
  return;
}
if (args.Length > 0 && args[0] == "breakdown")
{
  var dir = Path.Combine(dataRoot, "breakdown");
  if (Directory.Exists(dir))
    Directory.Delete(dir, true);
  ZoneTree.Sql.Benchmarks.Breakdown.Run(dir, args.Length > 1 ? int.Parse(args[1]) : 1_000_000, args.Length > 2 ? int.Parse(args[2]) : 200, args.Length > 3 ? int.Parse(args[3]) : 0);
  return;
}
if (args.Length > 0 && args[0] == "bulk")
{
  // bulk [rows] [repeats]: the O7 bulk load and a CREATE INDEX, on a fresh database each repeat.
  ZoneTree.Sql.Benchmarks.BulkLoad.Run(
      Path.Combine(dataRoot, "bulk"),
      args.Length > 1 ? int.Parse(args[1]) : 1_000_000,
      args.Length > 2 ? int.Parse(args[2]) : 3);
  return;
}
if (args.Length > 0 && args[0] == "points")
{
  // points [rows] [ops] [loop seconds] [o1|o2|o3|raw|begin|storage]
  var dir = Path.Combine(dataRoot, "points");
  if (Directory.Exists(dir))
    Directory.Delete(dir, true);
  ZoneTree.Sql.Benchmarks.Points.Run(
      dir,
      args.Length > 1 ? int.Parse(args[1]) : 1_000_000,
      args.Length > 2 ? int.Parse(args[2]) : 100_000,
      args.Length > 3 ? int.Parse(args[3]) : 0,
      args.Length > 4 ? args[4] : "o1");
  return;
}
var rows = args.Length > 0 ? int.Parse(args[0]) : 200_000;
var ops = args.Length > 1 ? int.Parse(args[1]) : 100_000;
var engines = Engines();
var root = dataRoot;
var all = new Dictionary<string, Dictionary<string, (long Ops, TimeSpan Time, long Checksum)>>();
foreach (var name in engines)
{
  if (Directory.Exists(root))
    Directory.Delete(root, true);
  Directory.CreateDirectory(root);
  IOltpEngine engine = name switch
  {
    "zonetree-sql-native" => new ZoneTreeSqlEngine(Path.Combine(root, "zt")),
    "sqlite-raw" => new SqliteRawEngine(Path.Combine(root, "sqlite.db")),
    "zonetree-sql-ado" => new ZoneTreeSqlAdoEngine(Path.Combine(root, "zt")),
    "sqlite-ado" => new SqliteAdoEngine(Path.Combine(root, "sqlite.db")),
    "zonetree-sql-dapper" => new ZoneTreeSqlDapperEngine(Path.Combine(root, "zt")),
    "sqlite-dapper" => new SqliteDapperEngine(Path.Combine(root, "sqlite.db")),
    "zonetree-sql-mapper" => new ZoneTreeSqlMapperEngine(Path.Combine(root, "zt")),
    _ => throw new ArgumentException(name),
  };
  using (engine)
    all[name] = OltpBenchmark.Run(engine, rows, ops);
  if (name.StartsWith("sqlite-"))
    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
  else
    ZoneTree.Sql.ZoneTreeSqlConnection.ClearAllPools();
  GC.Collect();
}
Console.WriteLine($"rows={rows:N0} ops={ops:N0}");
var phases = all.First().Value.Keys.ToList();
Console.Write($"{"workload",-46}");
foreach (var e in engines)
  Console.Write($"{e,22}");
if (engines.Length == 2)
  Console.Write($"{"ratio",10}");
Console.WriteLine();
foreach (var phase in phases)
{
  Console.Write($"{phase,-46}");
  var rates = new List<double>();
  foreach (var e in engines)
  {
    var (n, t, _) = all[e][phase];
    var rate = n / t.TotalSeconds;
    rates.Add(rate);
    if (n == 1)
      Console.Write($"{t.TotalMilliseconds,19:N0} ms");
    else
      Console.Write($"{rate,16:N0} ops/s");
  }
  if (rates.Count == 2)
    Console.Write($"{rates[0] / rates[1],9:N2}x");
  Console.WriteLine();
}
foreach (var phase in phases)
{
  var sums = engines.Select(e => all[e][phase].Checksum).Distinct().Count();
  if (BenchStorage.Report)
    Console.WriteLine($"PROFILE|{phase}|{all[engines[0]][phase].Checksum}");
  if (sums > 1)
    Console.WriteLine($"CHECKSUM MISMATCH in {phase}: " + string.Join(", ", engines.Select(e => all[e][phase].Checksum)));
}
if (Directory.Exists(root))
  Directory.Delete(root, true);
