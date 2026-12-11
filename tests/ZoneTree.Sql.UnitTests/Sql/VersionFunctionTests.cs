using System.Reflection;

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
    // The package's version, as ztsql --version shows it: 1.0.0, not the assembly's 1.0.0.0, and
    // without the source revision of the informational version.
    var assembly = typeof(ZoneTreeSqlDatabase).Assembly;
    var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>().InformationalVersion;
    var engine = (string)s.ExecuteScalar("SELECT zonetree_sql_version()");
    Assert.That(engine, Is.EqualTo(informational.Split('+')[0]));
    Assert.That(engine, Does.StartWith(assembly.GetName().Version.ToString(3)));
  }
}
