using System.Text;

namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>
/// No SQL text overflows the stack of the thread that runs it. A statement nested more than 400 levels deep fails
/// with SQLite's error, a query or a join counting two levels; on a thread with less stack than a thread pool's, the
/// stack check fails it as well, earlier. The statements run in a child process (<see cref="TestProcess"/>), which
/// an overflow of the stack would end.
/// </summary>
public sealed class DepthLimitTests
{
  const string TooDeep = "Expression tree is too large (maximum depth 400)";

  static string Repeat(string s, int n) => new StringBuilder(s.Length * n).Insert(0, s, n).ToString();

  /// <summary>
  /// Each shape of nesting, by name: its statements at a depth, and the deepest it may nest, 400 levels less those
  /// of the statement around it.
  /// </summary>
  static readonly Dictionary<string, (Func<int, string[]> Sql, int Deepest)> Shapes = new()
  {
    ["parentheses"] = (n => ["SELECT " + Repeat("(", n) + "1" + Repeat(")", n)], 398),
    ["calls"] = (n => ["SELECT " + Repeat("abs(", n) + "1" + Repeat(")", n)], 397),
    ["calls over a column"] = (n => ["CREATE TABLE t (x INTEGER)", "INSERT INTO t VALUES (-1)", "SELECT " + Repeat("abs(", n) + "x" + Repeat(")", n) + " FROM t"], 397),
    ["case"] = (n => ["SELECT " + Repeat("CASE WHEN 1 THEN ", n) + "1" + Repeat(" END", n)], 397),
    ["unary minus"] = (n => ["SELECT " + Repeat("- ", n) + "1"], 397),
    ["not"] = (n => ["SELECT " + Repeat("NOT ", n) + "1"], 397),
    ["operators"] = (n => ["SELECT 1" + Repeat(" + 1", n)], 397),
    ["and"] = (n => ["CREATE TABLE t (x INTEGER)", "INSERT INTO t VALUES (1)", "SELECT x FROM t WHERE x = 1" + Repeat(" AND x = 1", n)], 396),
    ["subqueries"] = (n => ["SELECT " + Repeat("(SELECT ", n) + "1" + Repeat(")", n)], 132),
    ["exists"] = (n => ["SELECT " + Repeat("EXISTS (SELECT ", n) + "1" + Repeat(")", n)], 132),
    ["in"] = (n => ["SELECT 1 WHERE 1 IN " + Repeat("(SELECT 1 WHERE 1 IN ", n) + "(1)" + Repeat(")", n)], 132),
    ["derived tables"] = (n => ["SELECT * FROM " + Repeat("(SELECT * FROM ", n) + "(SELECT 1 AS x)" + Repeat(")", n)], 197),
    ["joins"] = (n => ["CREATE TABLE t (x INTEGER)", "SELECT count(*) FROM t AS t0" + string.Concat(Enumerable.Range(1, n).Select(i => $", t AS t{i}"))], 199),
    ["union all"] = (n => ["SELECT 1" + Repeat(" UNION ALL SELECT 1", n)], 397),
    ["views over views"] = (n => ["CREATE VIEW v0 AS SELECT 1 AS x", .. Enumerable.Range(1, n).Select(i => $"CREATE VIEW v{i} AS SELECT x FROM v{i - 1}"), $"SELECT * FROM v{n}"], 197),
    ["ctes"] = (n => ["WITH c0 AS (SELECT 1 AS x)" + string.Concat(Enumerable.Range(1, n).Select(i => $", c{i} AS (SELECT x FROM c{i - 1})")) + $" SELECT * FROM c{n}"], 197),
    ["nested with"] = (n => [Repeat("WITH c AS (", n) + "SELECT 1 AS x" + Repeat(") SELECT x FROM c", n)], 198),
    ["check"] = (n => ["CREATE TABLE t (x INTEGER CHECK (" + Repeat("abs(", n) + "x" + Repeat(")", n) + " >= 0))", "INSERT INTO t VALUES (1)"], 398),
    ["trigger when"] = (n => ["CREATE TABLE t (x INTEGER)", "CREATE TRIGGER g AFTER INSERT ON t WHEN " + Repeat("NOT ", n) + "1 BEGIN SELECT 1; END", "INSERT INTO t VALUES (1)"], 399),
  };

  /// <summary>
  /// The child's side: runs each SHAPE:DEPTH on a thread with a stack of that many KiB, and prints how it ended: ok,
  /// an error and its message, or another exception.
  /// </summary>
  public static void Run(int stackKiB, string[] cases)
  {
    foreach (var item in cases)
    {
      var colon = item.LastIndexOf(':');
      var name = item[..colon];
      var depth = int.Parse(item[(colon + 1)..], System.Globalization.CultureInfo.InvariantCulture);
      string result = null;
      var thread = new Thread(() =>
      {
        try
        {
          using var db = ZoneTreeSqlDatabase.OpenInMemory();
          using var session = db.OpenSession();
          foreach (var sql in name switch
          {
            "like" => ["SELECT '" + Repeat("a", depth) + "' LIKE '" + Repeat("%a", depth) + "', '" + Repeat("a", depth) + "' LIKE '" + Repeat("%a", depth) + "_'"],
            "trigger chain" =>
            [
              .. Enumerable.Range(0, depth + 1).Select(i => $"CREATE TABLE t{i} (x INTEGER)"),
              .. Enumerable.Range(0, depth).Select(i => $"CREATE TRIGGER g{i} AFTER INSERT ON t{i} BEGIN INSERT INTO t{i + 1} VALUES (new.x); END"),
              "INSERT INTO t0 VALUES (1)",
            ],
            _ => Shapes[name].Sql(depth),
          })
          {
            foreach (var statement in session.PrepareScript(sql))
            {
              using (statement)
              {
                while (statement.Step())
                {
                  for (var c = 0; c < statement.ColumnCount; ++c)
                    _ = statement.GetValue(c);
                }
              }
            }
          }
          result = "ok";
        }
        catch (ZoneTreeSqlException e)
        {
          result = "error\t" + e.Message;
        }
        catch (Exception e)
        {
          result = "exception\t" + e.GetType().Name + ": " + e.Message;
        }
      }, stackKiB * 1024);
      thread.Start();
      thread.Join();
      Console.WriteLine(item + "\t" + result);
    }
  }

  /// <summary>Runs the cases in a child process; returns each one's result. The child must not end abruptly.</summary>
  static Dictionary<string, string> RunChild(int stackKiB, IEnumerable<string> cases)
  {
    var list = cases.ToList();
    using var child = TestProcess.Start(["deep", stackKiB.ToString(System.Globalization.CultureInfo.InvariantCulture), .. list]);
    var error = child.StandardError.ReadToEndAsync();
    var lines = new List<string>();
    while (child.StandardOutput.ReadLine() is { } line)
      lines.Add(line);
    child.WaitForExit();
    Assert.That(child.ExitCode, Is.EqualTo(0), $"the child process ended abruptly after {lines.Count} of {list.Count} cases: {error.Result}");
    var results = lines.Select(l => l.Split('\t', 2)).ToDictionary(p => p[0], p => p[1]);
    Assert.That(results.Keys, Is.EquivalentTo(list));
    return results;
  }

  /// <summary>
  /// Each shape runs as deeply as the limit allows, on a thread with a thread pool's 1.5 MiB of stack: the limit
  /// leaves stack to spare there. One level more fails with SQLite's error.
  /// </summary>
  [Test]
  public void AStatementNestsToTheLimitOnAThreadPoolsStack()
  {
    var results = RunChild(1536, Shapes.SelectMany(s => new[] { $"{s.Key}:{s.Value.Deepest}", $"{s.Key}:{s.Value.Deepest + 1}" }));
    // The stack a level takes was measured on x64 Linux. Elsewhere a frame may take more, and the stack check may
    // stop a statement just short of the limit, with the same error.
    var measured = OperatingSystem.IsLinux() && System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.X64;
    foreach (var (name, (_, deepest)) in Shapes)
    {
      if (measured)
        Assert.That(results[$"{name}:{deepest}"], Is.EqualTo("ok"), name);
      else
        Assert.That(results[$"{name}:{deepest}"], Is.EqualTo("ok").Or.StartWith("error\t" + TooDeep), name);
      Assert.That(results[$"{name}:{deepest + 1}"], Does.StartWith("error\t" + TooDeep), name);
    }
  }

  /// <summary>
  /// Far past the limit, each shape fails with SQLite's error, on a thread pool's stack and on a thread with a
  /// quarter of a MiB. LIKE matches without nesting, whatever its pattern; a chain of triggers fails as SQLite's
  /// does past its depth.
  /// </summary>
  [TestCase(1536)]
  [TestCase(256)]
  public void FarPastTheLimitAStatementFailsWithSQLitesError(int stackKiB)
  {
    // Statements of DDL, for each level a view, are past the limit at a thousand levels.
    var cases = Shapes.Keys.Select(name => $"{name}:{(name == "views over views" ? 1_000 : 100_000)}").ToList();
    cases.Add("like:100000");
    cases.Add("trigger chain:2000");
    var results = RunChild(stackKiB, cases);
    foreach (var c in cases.Take(Shapes.Count))
      Assert.That(results[c], Does.StartWith("error\t" + TooDeep), c);
    Assert.That(results["like:100000"], Is.EqualTo("ok"));
    // Past 400 triggers one inside another; on a small stack, a statement of theirs may find the stack low first.
    if (stackKiB >= 1536)
      Assert.That(results["trigger chain:2000"], Is.EqualTo("error\ttoo many levels of trigger recursion"));
    else
      Assert.That(results["trigger chain:2000"], Is.EqualTo("error\ttoo many levels of trigger recursion").Or.StartWith("error\t" + TooDeep));
  }

  /// <summary>
  /// On a thread with a quarter of a MiB of stack, each shape around the limit either runs or fails with SQLite's
  /// error, which the stack check gives when the stack runs low before the limit.
  /// </summary>
  [Test]
  public void OnASmallStackAStatementRunsOrFailsWithSQLitesError()
  {
    if (EngineBuild.Unoptimized)
      Assert.Ignore("Debug builds have larger stack frames, so the small stack runs out before the depth limit.");
    var cases = Shapes.SelectMany(s => new[] { $"{s.Key}:20", $"{s.Key}:{s.Value.Deepest / 2}", $"{s.Key}:{s.Value.Deepest}" }).Distinct().ToList();
    var results = RunChild(256, cases);
    foreach (var c in cases)
      Assert.That(results[c], Is.EqualTo("ok").Or.StartWith("error\t" + TooDeep), c);
    foreach (var name in Shapes.Keys)
      Assert.That(results[$"{name}:20"], Is.EqualTo("ok"), name);
  }
}
