using System.Diagnostics;
using ZoneTree.Sql.Slt;

// Runs sqllogictest files or directories:
//   dotnet run -c Release -- <file-or-directory>... [--failures N] [--quiet]
// ZTSQL_SIMD=0 runs every kernel's scalar loop, so the corpus checks the fallbacks too.
if (Environment.GetEnvironmentVariable("ZTSQL_SIMD") == "0")
  ZoneTree.Sql.Expressions.Kernels.ForceScalar = true;
var paths = new List<string>();
var maxFailures = 20;
var quiet = false;
var slow = 0;
for (var i = 0; i < args.Length; ++i)
{
  if (args[i] == "--failures")
    maxFailures = int.Parse(args[++i]);
  else if (args[i] == "--quiet")
    quiet = true;
  else if (args[i] == "--slow")
    slow = int.Parse(args[++i]);
  else
    paths.Add(args[i]);
}
var files = paths.SelectMany(p => Directory.Exists(p)
    ? Directory.EnumerateFiles(p, "*.test", SearchOption.AllDirectories).Order()
    : (IEnumerable<string>)[p]).ToList();
var runner = new SltRunner(maxFailures) { SlowMilliseconds = slow };
int passed = 0, failed = 0, skipped = 0, queries = 0, statements = 0, cleanFiles = 0;
long spillFiles = 0;
var sw = Stopwatch.StartNew();
foreach (var file in files)
{
  SltRunner.Result r;
  try
  {
    r = runner.RunFile(file);
  }
  catch (Exception e)
  {
    Console.WriteLine($"{file}: CRASH {e.GetType().Name}: {e.Message}");
    ++failed;
    continue;
  }
  passed += r.Passed;
  failed += r.Failed;
  skipped += r.Skipped;
  queries += r.Queries;
  statements += r.Statements;
  spillFiles += r.SpillFiles;
  if (r.Failed == 0)
    ++cleanFiles;
  if (!quiet || r.Failed > 0)
    Console.WriteLine($"{file}: {r.Passed} passed, {r.Failed} failed, {r.Skipped} skipped");
  foreach (var f in r.Failures)
    Console.WriteLine("  " + f);
}
var total = passed + failed;
Console.WriteLine($"SIMD kernels {(ZoneTree.Sql.Expressions.Kernels.UseVectors ? "on" : "off")}");
Console.WriteLine($"files {files.Count} ({cleanFiles} clean), records {total:N0}: {passed:N0} passed ({100.0 * passed / Math.Max(1, total):F2}%), {failed:N0} failed, {skipped:N0} skipped; {queries:N0} queries, {statements:N0} statements; {sw.Elapsed.TotalSeconds:F1} s" +
    (spillFiles > 0 ? $"; {spillFiles:N0} spill files" : ""));
return failed == 0 ? 0 : 1;
