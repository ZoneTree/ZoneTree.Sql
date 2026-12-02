using System.Globalization;
using System.Text;

namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>
/// Runs SQL against a fresh database per test: in memory, or for fixtures constructed with
/// "single-file", in a single-file database in a temporary file.
/// </summary>
public abstract class SqlTestBase
{
  readonly string storage;

  string path;

  protected ZoneTreeSqlDatabase Database;

  protected ZoneTreeSqlSession Session;

  protected SqlTestBase()
      : this("memory")
  {
  }

  protected SqlTestBase(string storage)
  {
    this.storage = storage;
  }

  [SetUp]
  public void OpenDatabase()
  {
    if (storage == "single-file")
    {
      path = Path.Combine(Path.GetTempPath(), "ztsql-test-" + Guid.NewGuid().ToString("N") + ".ztdb");
      Database = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { DataDirectory = path, SingleFile = true });
    }
    else
    {
      Database = ZoneTreeSqlDatabase.OpenInMemory();
    }
    Session = Database.OpenSession();
  }

  [TearDown]
  public void CloseDatabase()
  {
    try
    {
      var problems = Query("PRAGMA integrity_check");
      Assert.That(problems, Is.EqualTo("ok"), "integrity check");
    }
    finally
    {
      Session.Dispose();
      Database.Dispose();
      if (path != null)
      {
        File.Delete(path);
        path = null;
      }
    }
  }

  protected long Exec(string sql, params object[] args) => Session.Execute(sql, args);

  /// <summary>Runs a query; rows separated by newlines, columns by '|', NULL as "NULL".</summary>
  protected string Query(string sql, params object[] args)
  {
    var sb = new StringBuilder();
    var statements = Session.Database.Parse(sql);
    foreach (var statement in statements)
    {
      using var s = new ZoneTreeSqlStatement(Session, sql, statement);
      s.BindAll(args);
      while (s.Step())
      {
        if (sb.Length > 0)
          sb.Append('\n');
        for (var c = 0; c < s.ColumnCount; ++c)
        {
          if (c > 0)
            sb.Append('|');
          var v = s.GetValue(c);
          sb.Append(v.IsNull ? "NULL" : Format(v));
        }
      }
    }
    return sb.ToString();
  }

  static string Format(Types.SqlValue v) => v.Type switch
  {
    Types.SqlType.Real => v.Double.ToString("R", CultureInfo.InvariantCulture),
    _ => v.ToString(),
  };
}
