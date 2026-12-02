namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>DECIMAL(p, s) rounds to its scale, checks its precision and reads back with s places, as in PostgreSQL.</summary>
public sealed class DecimalScaleTests
{
  static List<string> Texts(ZoneTreeSqlSession s, string sql)
  {
    using var st = s.Prepare(sql);
    var result = new List<string>();
    while (st.Step())
      result.Add(st.GetString(0));
    return result;
  }

  [Test]
  public void RoundsToTheScaleAndReadsItBack()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var s = db.OpenSession();
    s.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, d DECIMAL(10, 2))");
    s.Execute("INSERT INTO t VALUES (1, 2.5), (2, 3), (3, 1.005), (4, -1.005), (5, 0)");
    Assert.That(Texts(s, "SELECT CAST(d AS TEXT) FROM t ORDER BY id"), Is.EqualTo(new[] { "2.50", "3.00", "1.01", "-1.01", "0.00" }));
    Assert.That(s.ExecuteScalar("SELECT d FROM t WHERE id = 1")?.ToString(), Is.EqualTo("2.50"));
    using (var st = s.Prepare("SELECT d FROM t WHERE id = 2"))
    {
      Assert.That(st.Step(), Is.True);
      Assert.That(st.GetDecimal(0).ToString(System.Globalization.CultureInfo.InvariantCulture), Is.EqualTo("3.00"));
    }
    // UPDATE rounds as INSERT does.
    s.Execute("UPDATE t SET d = d / 3 WHERE id = 2");
    Assert.That(Texts(s, "SELECT CAST(d AS TEXT) FROM t WHERE id = 2"), Is.EqualTo(new[] { "1.00" }));
  }

  [Test]
  public void ChecksThePrecision()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var s = db.OpenSession();
    s.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, d DECIMAL(5, 2), n DECIMAL(4))");
    s.Execute("INSERT INTO t VALUES (1, 999.99, 9999)");
    Assert.That(() => s.Execute("INSERT INTO t VALUES (2, 999.995, 0)"), Throws.InstanceOf<ZoneTreeSqlException>().With.Message.Contains("numeric field overflow"));
    Assert.That(() => s.Execute("INSERT INTO t VALUES (3, 1000, 0)"), Throws.InstanceOf<ZoneTreeSqlException>().With.Message.Contains("numeric field overflow"));
    Assert.That(() => s.Execute("INSERT INTO t VALUES (4, 0, 10000)"), Throws.InstanceOf<ZoneTreeSqlException>().With.Message.Contains("numeric field overflow"));
    // DECIMAL(p) is DECIMAL(p, 0): halves round away from zero.
    s.Execute("INSERT INTO t VALUES (5, 0, 2.5), (6, 0, -2.5), (7, 0, 12.4)");
    Assert.That(Texts(s, "SELECT CAST(n AS TEXT) FROM t WHERE id >= 5 ORDER BY id"), Is.EqualTo(new[] { "3", "-3", "12" }));
    Assert.That(s.ExecuteScalar("SELECT count(*) FROM t"), Is.EqualTo(4L));
  }

  [Test]
  public void KeysAndIndexesReadTheScaleBack()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var s = db.OpenSession();
    s.Execute("CREATE TABLE k (d DECIMAL(8, 3) PRIMARY KEY, v TEXT) WITHOUT ROWID");
    s.Execute("INSERT INTO k VALUES (1.5, 'a'), (2, 'b')");
    Assert.That(Texts(s, "SELECT CAST(d AS TEXT) FROM k ORDER BY d"), Is.EqualTo(new[] { "1.500", "2.000" }));
    // 1.5 and 1.500 are one key.
    Assert.That(() => s.Execute("INSERT INTO k VALUES (1.500, 'c')"), Throws.InstanceOf<ZoneTreeSqlException>());
    s.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, d DECIMAL(10, 2))");
    s.Execute("CREATE INDEX t_d ON t (d)");
    s.Execute("INSERT INTO t VALUES (1, 2.5), (2, 7)");
    // The index holds d and the rowid: the scan reads both from its entries.
    Assert.That(Texts(s, "SELECT CAST(d AS TEXT) FROM t WHERE d > 0 ORDER BY d"), Is.EqualTo(new[] { "2.50", "7.00" }));
    Assert.That(s.ExecuteScalar("SELECT count(*) FROM t WHERE d = 2.5"), Is.EqualTo(1L));
  }

  [Test]
  public void AnUnconstrainedDecimalKeepsItsValue()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var s = db.OpenSession();
    s.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, d DECIMAL)");
    // A numeric literal is exact, as in PostgreSQL, not the nearest double.
    s.Execute("INSERT INTO t VALUES (1, 123456789.123456789), (2, -98765432.987654321), (3, 12345678901234567890123)");
    Assert.That(Texts(s, "SELECT CAST(d AS TEXT) FROM t ORDER BY id"),
        Is.EqualTo(new[] { "123456789.123456789", "-98765432.987654321", "12345678901234567890123" }));
  }
}
