using ZoneTree.Sql.Types;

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
  public void AggregateOverflowReportsARangeError()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var s = db.OpenSession();
    s.Execute("CREATE TABLE t (g INTEGER, d DECIMAL)");
    s.Execute("INSERT INTO t VALUES (1, ?1), (1, 1), (2, ?1), (2, ?1)", decimal.MaxValue);
    // The small addend joins the total at finalization. Two large values overflow during accumulation.
    foreach (var sql in new[] { "SELECT sum(d) FROM t WHERE g = 1", "SELECT avg(d) FROM t WHERE g = 2 GROUP BY g" })
    {
      var error = Assert.Throws<ZoneTreeSqlException>(() => s.ExecuteScalar(sql));
      Assert.That(error.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Range));
      Assert.That(error.Message, Does.Contain("decimal overflow"));
    }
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
  [Test]
  public void CastRoundsToTheScaleAndChecksThePrecision()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var s = db.OpenSession();
    string One(string sql) => Texts(s, sql)[0];
    // A numeric literal is exact, as in PostgreSQL: 2.345 rounds up although its double is 2.34499...
    Assert.That(One("SELECT CAST(CAST(2.345 AS DECIMAL(10, 2)) AS TEXT)"), Is.EqualTo("2.35"));
    Assert.That(One("SELECT CAST(CAST(-2.345 AS DECIMAL(10, 2)) AS TEXT)"), Is.EqualTo("-2.35"));
    Assert.That(One("SELECT CAST(CAST(1234.5678 AS DECIMAL(10, 2)) AS TEXT)"), Is.EqualTo("1234.57"));
    Assert.That(One("SELECT CAST(CAST(2.5 AS DECIMAL(10, 2)) AS TEXT)"), Is.EqualTo("2.50"));
    Assert.That(One("SELECT CAST(CAST(5 AS DECIMAL(10, 2)) AS TEXT)"), Is.EqualTo("5.00"));
    Assert.That(One("SELECT CAST(CAST('1.005' AS DECIMAL(10, 2)) AS TEXT)"), Is.EqualTo("1.01"));
    Assert.That(One("SELECT CAST(CAST(123.456 AS DECIMAL(5)) AS TEXT)"), Is.EqualTo("123"));
    Assert.That(One("SELECT CAST(CAST(2.555 AS DECIMAL) AS TEXT)"), Is.EqualTo("2.555"));
    Assert.That(s.ExecuteScalar("SELECT CAST(NULL AS DECIMAL(10, 2))"), Is.Null);
    // A DECIMAL(p, s) value casts to another scale.
    s.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, d DECIMAL(10, 4), r REAL)");
    s.Execute("INSERT INTO t VALUES (1, 3.14159, 1.005), (2, -0.0049, 0.1 + 0.2)");
    Assert.That(Texts(s, "SELECT CAST(CAST(d AS DECIMAL(4, 1)) AS TEXT) FROM t ORDER BY id"), Is.EqualTo(new[] { "3.1", "0.0" }));
    Assert.That(Texts(s, "SELECT CAST(CAST(d AS DECIMAL(10, 6)) AS TEXT) FROM t ORDER BY id"), Is.EqualTo(new[] { "3.141600", "-0.004900" }));
    // A REAL converts through the 15 digits it shows, as PostgreSQL converts float8 to numeric.
    Assert.That(Texts(s, "SELECT CAST(CAST(r AS DECIMAL(10, 2)) AS TEXT) FROM t ORDER BY id"), Is.EqualTo(new[] { "1.01", "0.30" }));
    Assert.That(Texts(s, "SELECT CAST(CAST(r AS DECIMAL) AS TEXT) FROM t ORDER BY id"), Is.EqualTo(new[] { "1.005", "0.3" }));
    // A parameter binds, then rounds.
    using (var st = s.Prepare("SELECT CAST(CAST(?1 AS DECIMAL(10, 2)) AS TEXT)"))
    {
      st.Bind(1, 7.125m);
      Assert.That(st.Step(), Is.True);
      Assert.That(st.GetString(0), Is.EqualTo("7.13"));
    }
    // Too many integer digits, after rounding too, is a numeric field overflow.
    var e = Assert.Throws<ZoneTreeSqlException>(() => One("SELECT CAST(1234567.891 AS DECIMAL(5, 2))"));
    Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Range));
    Assert.That(e.Message, Does.Contain("numeric field overflow"));
    Assert.That(() => One("SELECT CAST(999.995 AS DECIMAL(5, 2))"), Throws.InstanceOf<ZoneTreeSqlException>().With.Message.Contains("numeric field overflow"));
  }

  [Test]
  public void RealValuesNearDecimalLimitsAreNeitherRejectedNorClamped()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var s = db.OpenSession();
    const decimal expected = 79_100_000_000_000_000_000_000_000_000m;
    Assert.That(s.ExecuteScalar("SELECT CAST(?1 AS DECIMAL)", 7.91e28), Is.EqualTo(expected));
    s.Execute("CREATE TABLE t(v DECIMAL)");
    s.Execute("INSERT INTO t VALUES(?1)", -7.91e28);
    Assert.That(s.ExecuteScalar("SELECT v FROM t"), Is.EqualTo(-expected));
    var error = Assert.Throws<ZoneTreeSqlException>(() => s.Execute("INSERT INTO t VALUES(?1)", 7.93e28));
    Assert.That(error.Constraint, Is.EqualTo(ZoneTreeSqlConstraint.DataType));
  }

  [Test]
  public void ARealStoresThroughTheDigitsItShows()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var s = db.OpenSession();
    s.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, d DECIMAL(10, 2))");
    s.Execute("INSERT INTO t VALUES (1, ?1), (2, ?2)", 1.005, 2.675);
    Assert.That(Texts(s, "SELECT CAST(d AS TEXT) FROM t ORDER BY id"), Is.EqualTo(new[] { "1.01", "2.68" }));
  }

  [Test]
  public void SumsAndAveragesAreExactAndKeepTheScale()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var s = db.OpenSession();
    s.Execute("CREATE TABLE p (id INTEGER PRIMARY KEY, g INTEGER, a DECIMAL(28, 2), b DECIMAL)");
    var random = new Random(5);
    using (var insert = s.Prepare("INSERT INTO p VALUES (?1, ?2, ?3, ?4)"))
    {
      for (var i = 1; i <= 3_000; ++i)
      {
        var g = i % 6;
        decimal? a = g switch
        {
          // Cancels to zero, which keeps two places.
          0 => i % 4 == 0 ? 1.25m : -1.25m,
          // Mantissas above 2^62 add as decimals.
          1 => i % 3 == 0 ? 12_345_678_901_234_567_890.12m : random.Next(-100_000, 100_000) / 100m,
          // Mantissas near 2^61, whose total crosses 2^62 and again.
          2 => i % 2 == 0 ? 23_058_430_092_136_939.52m : -23_058_430_092_136_939.51m,
          3 => i % 5 == 0 ? null : random.Next(0, 1_000_000) / 100m,
          _ => random.Next(-1_000_000, 1_000_000) / 100m,
        };
        // Values of several scales in one column.
        var b = (i % 3) switch { 0 => 1.5m, 1 => 2.25m, _ => (decimal)random.Next(-50, 50) };
        insert.Reset();
        insert.Bind(1, (long)i);
        insert.Bind(2, (long)g);
        insert.Bind(3, a is { } value ? SqlValue.Decimal(value) : SqlValue.Null);
        insert.Bind(4, b);
        insert.Execute();
      }
    }
    var rows = new List<(long G, decimal? A, decimal B)>();
    using (var read = s.Prepare("SELECT g, a, b FROM p"))
    {
      while (read.Step())
        rows.Add((read.GetInt64(0), read.IsNull(1) ? null : read.GetDecimal(1), read.GetDecimal(2)));
    }
    static string Text(decimal value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);
    static (string Sum, string Average, string Other) Expected(IEnumerable<(long G, decimal? A, decimal B)> group)
    {
      decimal sum = 0, other = 0;
      var count = 0;
      foreach (var (_, a, b) in group)
      {
        other += b;
        if (a is not { } value)
          continue;
        sum += value;
        ++count;
      }
      return (Text(sum), Text(sum / count), Text(other));
    }
    using (var grouped = s.Prepare("SELECT g, sum(a), avg(a), sum(b) FROM p GROUP BY g ORDER BY g"))
    {
      var groups = 0;
      while (grouped.Step())
      {
        var g = grouped.GetInt64(0);
        var expected = Expected(rows.Where(r => r.G == g));
        Assert.That((Text(grouped.GetDecimal(1)), Text(grouped.GetDecimal(2)), Text(grouped.GetDecimal(3))), Is.EqualTo(expected),
            $"group {g}");
        ++groups;
      }
      Assert.That(groups, Is.EqualTo(6));
    }
    using var total = s.Prepare("SELECT sum(a), avg(a), sum(b) FROM p");
    Assert.That(total.Step(), Is.True);
    Assert.That((Text(total.GetDecimal(0)), Text(total.GetDecimal(1)), Text(total.GetDecimal(2))), Is.EqualTo(Expected(rows)));
  }
}
