using System.Globalization;
using System.Text;

namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>
/// Runs SQL against a fresh in-memory database per test.
/// </summary>
public abstract class SqlTestBase
{
  protected ZoneSqlDatabase Database;

  protected ZoneSqlSession Session;

  [SetUp]
  public void OpenDatabase()
  {
    Database = ZoneSqlDatabase.OpenInMemory();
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
      using var s = new ZoneSqlStatement(Session, sql, statement);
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
