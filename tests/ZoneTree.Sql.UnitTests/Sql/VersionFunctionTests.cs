namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>
/// sqlite_version() reports the SQLite feature level ZoneTree.Sql speaks, for tools that check it; the engine's own
/// version comes from zonetree_sql_version() (docs/differences.md).
/// </summary>
public sealed class VersionFunctionTests
{
  [Test]
  public void SqliteVersionIsTheFeatureLevelAndZoneTreeSqlVersionIsTheEngine()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var s = db.OpenSession();
    Assert.That(s.ExecuteScalar("SELECT sqlite_version()"), Is.EqualTo("3.46.0"));
    var engine = typeof(ZoneTreeSqlDatabase).Assembly.GetName().Version?.ToString();
    Assert.That(s.ExecuteScalar("SELECT zonetree_sql_version()"), Is.EqualTo(engine));
  }
}
