using System.Diagnostics;

namespace ZoneTree.Sql.Benchmarks;

/// <summary>
/// The O7 bulk load alone, repeated on a fresh database: one transaction inserting the
/// profile rows with their three secondary indexes, split into the statements and the
/// commit, and then a CREATE INDEX over the loaded rows. For measuring and profiling the
/// write path.
/// </summary>
internal static class BulkLoad
{
  public static void Run(string directory, int rows, int repeats)
  {
    var profiles = OltpBenchmark.Generate(rows, 42);
    var rates = new List<double>();
    for (var r = 0; r < repeats; ++r)
    {
      if (Directory.Exists(directory))
        Directory.Delete(directory, true);
      using (var db = ZoneTreeSqlDatabase.Open(BenchStorage.Apply(new ZoneTreeSqlOptions { DataDirectory = directory })))
      using (var session = db.OpenSession())
      {
        session.Execute(Schema.Create);
        foreach (var index in Schema.Indexes)
          session.Execute(index);
        var insert = session.Prepare(Schema.Insert);
        var sw = Stopwatch.StartNew();
        session.Execute("BEGIN");
        foreach (var p in profiles)
        {
          insert.Bind(1, p.Id);
          insert.Bind(2, p.Email);
          insert.Bind(3, p.Country);
          insert.Bind(4, p.Status);
          insert.Bind(5, p.Created);
          insert.Bind(6, p.Reputation);
          insert.Bind(7, p.Name);
          insert.Bind(8, p.Bio);
          insert.Execute();
        }
        var statements = sw.Elapsed;
        session.Execute("COMMIT");
        var total = sw.Elapsed;
        rates.Add(rows / total.TotalSeconds);
        sw.Restart();
        session.Execute("CREATE INDEX profiles_created ON profiles (created)");
        var indexBuild = sw.Elapsed;
        Console.WriteLine(
            $"bulk load {rows / total.TotalSeconds,12:N0} rows/s: statements {statements.TotalNanoseconds / rows,6:N0} ns/row, " +
            $"commit {(total - statements).TotalNanoseconds / rows,5:N0} ns/row; create index {indexBuild.TotalMilliseconds:N0} ms");
      }
      GC.Collect();
    }
    rates.Sort();
    Console.WriteLine($"bulk load median {rates[rates.Count / 2]:N0} rows/s of {rates.Count}");
    if (Directory.Exists(directory))
      Directory.Delete(directory, true);
  }
}
