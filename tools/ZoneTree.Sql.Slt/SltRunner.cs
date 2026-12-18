using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Slt;

/// <summary>
/// Runs sqllogictest files (https://www.sqlite.org/sqllogictest/) against ZoneTree.Sql.
/// </summary>
/// <remarks>
/// Values print as sqllogictest's SQLite driver prints them: by the column's type
/// letter, I as a 64-bit integer, R with three decimals, T as text; NULL as "NULL",
/// an empty string as "(empty)", and characters outside printable ASCII as '@'.
/// </remarks>
public sealed class SltRunner
{
  public sealed class Result
  {
    public int Statements;
    public int Queries;
    public int Passed;
    public int Failed;
    public int Skipped;
    /// <summary>Spill files the file's statements created: under ZTSQL_QUERY_MEMORY_LIMIT, that spilling ran.</summary>
    public long SpillFiles;
    public readonly List<string> Failures = [];
  }

  public const string EngineName = "zonetree";

  /// <summary>
  /// Records whose expectation is SQLite's alone, by file and record line, with the reason: ZoneTree.Sql follows the
  /// behavior strict SQLite, PostgreSQL and SQL Server share instead. They count as skipped.
  /// </summary>
  static readonly Dictionary<string, string> Deviations = new(StringComparer.Ordinal)
  {
    // Values longer than VARCHAR(16): strict SQLite rejects the type, PostgreSQL and SQL Server the values.
    ["slt_lang_replace.test:37"] = "declared length",
    ["slt_lang_replace.test:41"] = "declared length",
    ["slt_lang_replace.test:57"] = "declared length",
    ["slt_lang_replace.test:61"] = "declared length",
  };

  readonly int maxFailures;

  /// <summary>Records slower than this many milliseconds are reported, or never when 0.</summary>
  public int SlowMilliseconds { get; set; }

  public SltRunner(int maxFailures = 50)
  {
    this.maxFailures = maxFailures;
  }

  public Result RunFile(string path) => Run(File.ReadAllLines(path), Path.GetFileName(path));

  sealed class DirectoryCleanup(string directory) : IDisposable
  {
    public void Dispose()
    {
      if (directory != null && Directory.Exists(directory))
        Directory.Delete(directory, true);
    }
  }

  public Result Run(string[] lines, string name)
  {
    var result = new Result();
    // ZTSQL_FORCE_PARALLEL=n splits every eligible scan into n partitions, so the corpus
    // checks parallel plans against the same expected results.
    var forced = int.TryParse(Environment.GetEnvironmentVariable("ZTSQL_FORCE_PARALLEL"), out var n) ? n : 0;
    // ZTSQL_QUERY_MEMORY_LIMIT=bytes gives every statement's spilling operators that tiny a
    // limit, so sorts, hash aggregates, joins, DISTINCT and set operations spill to disk and
    // the corpus checks them against the same expected results.
    var memoryLimit = long.TryParse(Environment.GetEnvironmentVariable("ZTSQL_QUERY_MEMORY_LIMIT"), out var bytes) ? bytes : 0;
    // ZTSQL_SLT_DISK=1 runs on a database in a temporary directory, checkpointed before
    // the first query after statements: tables then have stored-record estimates, which
    // the planner uses to choose hash-join sides.
    // ZTSQL_OUT_OF_ROW_THRESHOLD=n stores TEXT and BLOB values longer than n bytes out of row,
    // so a small n runs the corpus over out-of-row values.
    var threshold = int.TryParse(Environment.GetEnvironmentVariable("ZTSQL_OUT_OF_ROW_THRESHOLD"), out var t) ? t : 4096;
    var disk = Environment.GetEnvironmentVariable("ZTSQL_SLT_DISK") == "1";
    var directory = disk ? Path.Combine(Path.GetTempPath(), "ztsql-slt-" + Guid.NewGuid().ToString("N")) : null;
    using var cleanup = new DirectoryCleanup(directory);
    using var database = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions
    {
      InMemory = !disk,
      DataDirectory = directory,
      ForceParallelPartitions = forced,
      MaxDegreeOfParallelism = forced > 1 ? 4 : 1,
      OutOfRowThreshold = threshold,
      ForceQueryMemoryLimit = memoryLimit,
    });
    using var session = database.OpenSession();
    var dirty = false;
    var hashThreshold = 0;
    var i = 0;
    while (i < lines.Length)
    {
      // Skip blank lines and comments between records.
      if (lines[i].Trim().Length == 0 || lines[i].StartsWith('#'))
      {
        ++i;
        continue;
      }
      var recordLine = i + 1;
      var skip = Deviations.ContainsKey($"{name}:{recordLine}");
      var header = lines[i].Trim();
      while (header.StartsWith("skipif ", StringComparison.Ordinal) || header.StartsWith("onlyif ", StringComparison.Ordinal))
      {
        var engine = header[7..].Trim();
        if (header.StartsWith("skipif", StringComparison.Ordinal) ? engine == EngineName : engine != EngineName && engine != "sqlite")
          skip = true;
        ++i;
        header = lines[i].Trim();
      }
      if (header == "halt")
      {
        if (!skip)
          break;
        ++i;
        continue;
      }
      if (header.StartsWith("hash-threshold", StringComparison.Ordinal))
      {
        hashThreshold = int.Parse(header[14..].Trim(), CultureInfo.InvariantCulture);
        ++i;
        continue;
      }
      ++i;
      var sql = new StringBuilder();
      var expected = new List<string>();
      var isQuery = header.StartsWith("query", StringComparison.Ordinal);
      while (i < lines.Length && lines[i].Trim().Length > 0 && lines[i] != "----")
      {
        sql.AppendLine(lines[i]);
        ++i;
      }
      if (i < lines.Length && lines[i] == "----")
      {
        ++i;
        while (i < lines.Length && lines[i].Trim().Length > 0)
        {
          expected.Add(lines[i]);
          ++i;
        }
      }
      if (skip)
      {
        ++result.Skipped;
        continue;
      }
      var text = sql.ToString().Trim();
      if (header.StartsWith("statement", StringComparison.Ordinal))
      {
        ++result.Statements;
        var expectError = header.Contains("error", StringComparison.Ordinal);
        string error = null;
        dirty = true;
        try
        {
          session.Execute(text);
        }
        catch (ZoneTreeSqlException e)
        {
          error = e.Message;
        }
        catch (Exception e)
        {
          error = "CRASH " + e.GetType().Name + ": " + e.Message;
        }
        if (expectError == (error != null) && !(error?.StartsWith("CRASH", StringComparison.Ordinal) ?? false))
          ++result.Passed;
        else
          Fail(result, name, recordLine, text, expectError ? "expected an error" : error);
        continue;
      }
      if (!isQuery)
      {
        Fail(result, name, recordLine, header, "unknown record");
        continue;
      }
      ++result.Queries;
      if (disk && dirty)
      {
        database.Checkpoint();
        dirty = false;
      }
      var parts = header.Split(' ', StringSplitOptions.RemoveEmptyEntries);
      var types = parts.Length > 1 ? parts[1] : "";
      var sort = parts.Length > 2 ? parts[2] : "nosort";
      List<string[]> rows;
      var started = System.Diagnostics.Stopwatch.GetTimestamp();
      try
      {
        rows = Query(session, text, types);
        var ms = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        if (SlowMilliseconds > 0 && ms > SlowMilliseconds)
          Console.WriteLine($"SLOW {ms:N0} ms {name}:{recordLine}: {text.Replace('\n', ' ')}");
      }
      catch (Exception e)
      {
        Fail(result, name, recordLine, text, e.GetType().Name + ": " + e.Message);
        continue;
      }
      var actual = Flatten(rows, sort);
      if (Matches(actual, expected, hashThreshold))
        ++result.Passed;
      else
        Fail(result, name, recordLine, text, $"expected {Describe(expected)} but got {Describe(Render(actual, hashThreshold))}");
    }
    result.SpillFiles = database.SpillFiles;
    return result;
  }

  void Fail(Result result, string file, int line, string sql, string message)
  {
    ++result.Failed;
    if (result.Failures.Count < maxFailures)
      result.Failures.Add($"{file}:{line}: {message}\n    {sql.Replace("\n", "\n    ", StringComparison.Ordinal)}");
  }

  static string Describe(List<string> values) =>
      values.Count <= 12 ? "[" + string.Join(", ", values) + "]" : $"[{values.Count} values: {string.Join(", ", values.Take(12))}, ...]";

  static List<string[]> Query(ZoneTreeSqlSession session, string sql, string types)
  {
    var rows = new List<string[]>();
    foreach (var s in session.PrepareScript(sql))
    {
      using var _ = s;
      while (s.Step())
      {
        var n = s.ColumnCount;
        var row = new string[n];
        for (var c = 0; c < n; ++c)
          row[c] = Format(s.GetValue(c), c < types.Length ? types[c] : 'T');
        rows.Add(row);
      }
    }
    return rows;
  }

  static string Format(in SqlValue v, char type)
  {
    if (v.IsNull)
      return "NULL";
    switch (type)
    {
      case 'I':
        return v.Type switch
        {
          SqlType.Integer or SqlType.Boolean => v.Int64.ToString(CultureInfo.InvariantCulture),
          SqlType.Real => Expressions.Conversions.RealToInteger(v.Double).ToString(CultureInfo.InvariantCulture),
          SqlType.Decimal => ((long)decimal.Truncate(v.DecimalValue)).ToString(CultureInfo.InvariantCulture),
          _ => Expressions.Conversions.TextToInteger(v.ToString()).ToString(CultureInfo.InvariantCulture),
        };
      case 'R':
        {
          var d = v.Type switch
          {
            SqlType.Real => v.Double,
            SqlType.Integer or SqlType.Boolean => v.Int64,
            SqlType.Decimal => (double)v.DecimalValue,
            _ => Expressions.Conversions.TextToReal(v.ToString()),
          };
          return d.ToString("F3", CultureInfo.InvariantCulture);
        }
      default:
        {
          var s = v.ToString();
          if (s.Length == 0)
            return "(empty)";
          var sb = new StringBuilder(s.Length);
          foreach (var ch in s)
            sb.Append(ch < ' ' || ch > '~' ? '@' : ch);
          return sb.ToString();
        }
    }
  }

  static List<string> Flatten(List<string[]> rows, string sort)
  {
    if (sort == "rowsort")
      rows.Sort((a, b) =>
      {
        for (var i = 0; i < a.Length && i < b.Length; ++i)
        {
          var c = string.CompareOrdinal(a[i], b[i]);
          if (c != 0)
            return c;
        }
        return a.Length.CompareTo(b.Length);
      });
    var values = rows.SelectMany(r => r).ToList();
    if (sort == "valuesort")
      values.Sort(string.CompareOrdinal);
    return values;
  }

  static List<string> Render(List<string> values, int hashThreshold)
  {
    if (hashThreshold > 0 && values.Count > hashThreshold)
      return [$"{values.Count} values hashing to {Hash(values)}"];
    return values;
  }

  static bool Matches(List<string> actual, List<string> expected, int hashThreshold)
  {
    if (expected.Count == 1 && expected[0].Contains(" values hashing to ", StringComparison.Ordinal))
    {
      var parts = expected[0].Split(' ');
      var count = int.Parse(parts[0], CultureInfo.InvariantCulture);
      return actual.Count == count && Hash(actual) == parts[^1];
    }
    // Expected results may list one row per line with values separated by spaces.
    if (expected.Count != actual.Count)
    {
      var split = expected.SelectMany(e => e.Split(' ')).ToList();
      if (split.Count == actual.Count)
        expected = split;
    }
    return actual.SequenceEqual(expected);
  }

  static string Hash(List<string> values)
  {
    var sb = new StringBuilder();
    foreach (var v in values)
      sb.Append(v).Append('\n');
    return Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
  }
}
