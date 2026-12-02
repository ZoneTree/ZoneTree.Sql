namespace ZoneTree.Sql.UnitTests.Sql;

public sealed class VacuumIntoTests
{
  static string Query(ZoneTreeSqlSession s, string sql)
  {
    var rows = new List<string>();
    using var q = s.Prepare(sql);
    while (q.Step())
      rows.Add(string.Join("|", Enumerable.Range(0, q.ColumnCount).Select(c => q.GetValue(c).IsNull ? "NULL" : q.GetValue(c).ToString())));
    return string.Join("\n", rows);
  }

  [Test]
  public void CopiesAConsistentDatabase()
  {
    var root = Path.Combine(Path.GetTempPath(), "ztsql-vacuum-" + Guid.NewGuid().ToString("N"));
    var source = Path.Combine(root, "source");
    var copy = Path.Combine(root, "copy");
    try
    {
      using (var db = ZoneTreeSqlDatabase.Open(source))
      using (var s = db.OpenSession())
      {
        s.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY AUTOINCREMENT, v TEXT UNIQUE, n INTEGER)");
        s.Execute("CREATE INDEX t_n ON t (n)");
        s.Execute("CREATE VIEW big AS SELECT v FROM t WHERE n > 5");
        s.Execute("BEGIN");
        for (var i = 1; i <= 500; ++i)
          s.Execute("INSERT INTO t (v, n) VALUES (?, ?)", "v" + i, i % 10);
        s.Execute("COMMIT");
        s.Execute("DELETE FROM t WHERE id > 490");
        s.Execute("ANALYZE");
        s.Execute("CREATE TEMP TABLE scratch (x INTEGER)");
        s.Execute("INSERT INTO scratch VALUES (1)");
        s.Execute("BEGIN");
        Assert.That(() => s.Execute("VACUUM INTO ?", copy), Throws.TypeOf<ZoneTreeSqlException>());
        s.Execute("ROLLBACK");
        s.Execute("VACUUM INTO ?", copy);
        Assert.That(() => s.Execute("VACUUM INTO ?", copy), Throws.TypeOf<ZoneTreeSqlException>());
        // The source goes on.
        s.Execute("INSERT INTO t (v, n) VALUES ('after', 1)");
      }
      using (var db = ZoneTreeSqlDatabase.Open(copy))
      using (var s = db.OpenSession())
      {
        Assert.That(Query(s, "SELECT count(*), max(id), sum(n) FROM t"), Is.EqualTo("490|490|2205"));
        Assert.That(Query(s, "SELECT count(*) FROM big"), Is.EqualTo("196"));
        Assert.That(Query(s, "SELECT id FROM t WHERE v = 'v7'"), Is.EqualTo("7"));
        Assert.That(Query(s, "PRAGMA integrity_check"), Is.EqualTo("ok"));
        Assert.That(() => Query(s, "SELECT * FROM scratch"), Throws.TypeOf<ZoneTreeSqlException>());
        // AUTOINCREMENT never reuses the deleted rowids.
        s.Execute("INSERT INTO t (v, n) VALUES ('new', 1)");
        Assert.That(Query(s, "SELECT id > 500 FROM t WHERE v = 'new'"), Is.EqualTo("1"));
        Assert.That(db.Statistics(db.Catalog.Tables["t"])?.Rows, Is.EqualTo(490));
      }
    }
    finally
    {
      if (Directory.Exists(root))
        Directory.Delete(root, true);
    }
  }
}
