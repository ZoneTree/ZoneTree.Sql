namespace ZoneTree.Sql.Benchmarks;

/// <summary>
/// The database layout of a benchmark run: a directory, or with ZTSQL_SINGLE_FILE=1 one single-file database. A
/// single-file database is the file db.ztdb inside the directory a benchmark names, so cleaning up the directory
/// removes it as before.
/// </summary>
static class BenchStorage
{
  // The published suite records full precision and includes the host's full client count.
  public static readonly bool Report = Environment.GetEnvironmentVariable("ZTSQL_REPORT") == "1";

  public static readonly bool SingleFile = Environment.GetEnvironmentVariable("ZTSQL_SINGLE_FILE") == "1";

  /// <summary>Points the options at the single-file database in the directory, when the run uses one.</summary>
  public static ZoneTreeSqlOptions Apply(ZoneTreeSqlOptions options)
  {
    if (Report)
      options.MaxDegreeOfParallelism = Environment.ProcessorCount;
    if (!SingleFile)
      return options;
    Directory.CreateDirectory(options.DataDirectory);
    options.DataDirectory = Path.Combine(options.DataDirectory, "db.ztdb");
    options.SingleFile = true;
    return options;
  }

  /// <summary>The connection string of the database in the directory.</summary>
  public static string ConnectionString(string directory)
  {
    if (!SingleFile)
      return $"Data Source={directory}";
    Directory.CreateDirectory(directory);
    return $"Data Source={Path.Combine(directory, "db.ztdb")};Single File=True";
  }
}
