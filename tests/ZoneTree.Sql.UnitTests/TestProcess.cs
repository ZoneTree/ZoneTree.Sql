using System.Diagnostics;

namespace ZoneTree.Sql.UnitTests;

/// <summary>
/// The entry point of the test assembly. Tests run it as a child process to see a database from another process:
/// one that holds the database open, or one that dies in the middle of writing.
/// </summary>
public static class TestProcess
{
  /// <summary>
  /// <c>hold PATH [readonly]</c> opens the single-file database, read-only if asked, prints "ready", and closes it
  /// when a line arrives on its input.
  /// <c>write PATH SYNCHRONOUS MILLISECONDS</c> inserts rows one autocommit at a time, printing each id after its
  /// commit returns, and ends the process abruptly after the given time, without closing anything.
  /// <c>deep KIB SHAPE:DEPTH...</c> runs deeply nested statements on a thread with that much stack, printing how
  /// each ended (<see cref="Sql.DepthLimitTests"/>): a stack overflow would end the process.
  /// </summary>
  public static int Main(string[] args)
  {
    if (args.Length < 2)
      return 0;
    var path = args[1];
    switch (args[0])
    {
      case "deep":
        Sql.DepthLimitTests.Run(int.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture), args[2..]);
        return 0;
      case "hold":
        using (var database = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions
        {
          DataDirectory = path,
          SingleFile = true,
          ReadOnly = args.Length > 2 && args[2] == "readonly",
        }))
        {
          Console.WriteLine("ready");
          Console.In.ReadLine();
        }
        return 0;
      case "write":
        {
          var synchronous = Enum.Parse<SynchronousMode>(args[2]);
          var database = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { DataDirectory = path, SingleFile = true });
          var session = database.OpenSession();
          session.Synchronous = synchronous;
          session.Execute("CREATE TABLE IF NOT EXISTS t (id INTEGER PRIMARY KEY, v TEXT)");
          // The process ends from another thread, at whatever point the writer has reached: mid-commit, mid-merge.
          var end = new Thread(() =>
          {
            Thread.Sleep(int.Parse(args[3], System.Globalization.CultureInfo.InvariantCulture));
            Environment.Exit(3);
          });
          end.Start();
          for (long id = 1; ; ++id)
          {
            session.Execute("INSERT INTO t VALUES (?, ?)", id, "row " + id);
            Console.WriteLine(id);
          }
        }
      default:
        return 1;
    }
  }

  /// <summary>Starts this assembly as a child process with the arguments.</summary>
  public static Process Start(params string[] args)
  {
    var host = Environment.ProcessPath;
    if (host == null || !Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
      host = "dotnet";
    var info = new ProcessStartInfo(host)
    {
      RedirectStandardInput = true,
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      UseShellExecute = false,
    };
    info.ArgumentList.Add(typeof(TestProcess).Assembly.Location);
    foreach (var arg in args)
      info.ArgumentList.Add(arg);
    return Process.Start(info);
  }
}
