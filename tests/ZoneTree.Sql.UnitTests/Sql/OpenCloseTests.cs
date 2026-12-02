namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>Opening and closing a database without writes leaves its files as they are.</summary>
public sealed class OpenCloseTests
{
  static Dictionary<string, (long Length, DateTime Written)> Files(string root) =>
      Directory.GetFiles(root, "*", SearchOption.AllDirectories)
          .ToDictionary(path => path, path => (new FileInfo(path).Length, File.GetLastWriteTimeUtc(path)));

  [Test]
  public void ReadsChangeNoFile()
  {
    var root = Path.Combine(Path.GetTempPath(), "ztsql-openclose-" + Guid.NewGuid().ToString("N"));
    try
    {
      using (var db = ZoneTreeSqlDatabase.Open(root))
      using (var s = db.OpenSession())
      {
        s.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");
        s.Execute("INSERT INTO t SELECT value, 'v' || value FROM generate_series(1, 1000)");
      }
      var before = Files(root);
      for (var round = 0; round < 2; ++round)
      {
        using (var db = ZoneTreeSqlDatabase.Open(root))
        using (var s = db.OpenSession())
          Assert.That(s.ExecuteScalar("SELECT v FROM t WHERE id = 7"), Is.EqualTo("v7"));
        Assert.That(Files(root), Is.EqualTo(before), $"round {round}");
      }
    }
    finally
    {
      if (Directory.Exists(root))
        Directory.Delete(root, true);
    }
  }
}
