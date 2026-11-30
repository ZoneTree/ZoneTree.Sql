using SQLitePCL;
using ZoneTree.Sql.Benchmarks;

// OLTP benchmarks O1-O7 against SQLite. Run with DOTNET_TieredCompilation=0.
//   dotnet run -c Release -- [rows] [ops] [engines: zonetree-sql-native,sqlite-raw]
var rows = args.Length > 0 ? int.Parse(args[0]) : 200_000;
var ops = args.Length > 1 ? int.Parse(args[1]) : 100_000;
var engines = (args.Length > 2 ? args[2] : "zonetree-sql-native,sqlite-raw").Split(',');
Batteries_V2.Init();
var root = Path.Combine(AppContext.BaseDirectory, "bench-data");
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
    _ => throw new ArgumentException(name),
  };
  using (engine)
    all[name] = OltpBenchmark.Run(engine, rows, ops);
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
    Console.Write($"{rate,16:N0} ops/s");
  }
  if (rates.Count == 2)
    Console.Write($"{rates[0] / rates[1],9:N2}x");
  Console.WriteLine();
}
foreach (var phase in phases)
{
  var sums = engines.Select(e => all[e][phase].Checksum).Distinct().Count();
  if (sums > 1)
    Console.WriteLine($"CHECKSUM MISMATCH in {phase}: " + string.Join(", ", engines.Select(e => all[e][phase].Checksum)));
}
if (Directory.Exists(root))
  Directory.Delete(root, true);
