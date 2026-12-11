using Dapper;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>
/// A parameter that no context types, as a result column, takes the type of the value bound to it, as in
/// SQLite; an unbound one is NULL. A statement planned with one value's type and run with another's plans again.
/// </summary>
public sealed class ParameterTypingTests : SqlTestBase
{
  /// <summary>Steps to the first row and describes each column: its type, the value's type and the value.</summary>
  static string Describe(ZoneTreeSqlStatement s)
  {
    Assert.That(s.Step(), Is.True);
    var columns = new List<string>();
    for (var c = 0; c < s.ColumnCount; ++c)
    {
      var v = s.GetValue(c);
      columns.Add($"{s.GetColumnType(c)} {v.Type} {(v.IsNull ? "NULL" : s.GetString(c))}");
    }
    s.Reset();
    return string.Join(", ", columns);
  }

  [Test]
  public void AResultColumnParameterTakesTheTypeOfItsValue()
  {
    using var s = Session.Prepare("SELECT ?1");
    s.Bind(1, SqlValue.Integer(7));
    Assert.That(s.Step(), Is.True);
    Assert.That(s.GetColumnType(0), Is.EqualTo(SqlType.Integer));
    Assert.That(s.GetValue(0).Type, Is.EqualTo(SqlType.Integer));
    Assert.That(s.GetValue(0).IsNull, Is.False);
    Assert.That(s.GetValue(0).ToObject(), Is.EqualTo(7L));
    Assert.That(s.GetString(0), Is.EqualTo("7"));
    Assert.That(s.GetInt64(0), Is.EqualTo(7));
    s.Reset();

    // Planned with an INTEGER, run with other types: each plans again.
    s.Bind(1, "seven");
    Assert.That(Describe(s), Is.EqualTo("Text Text seven"));
    s.Bind(1, 2.5);
    Assert.That(Describe(s), Is.EqualTo("Real Real 2.5"));
    s.Bind(1, new DateOnly(2024, 2, 29));
    Assert.That(Describe(s), Is.EqualTo("Date Date 2024-02-29"));
    s.Bind(1, 12.50m);
    Assert.That(Describe(s), Is.EqualTo("Decimal Decimal 12.50"));
    s.Bind(1, true);
    Assert.That(Describe(s), Is.EqualTo("Boolean Boolean 1"));
    // NULL runs the plan it has.
    s.BindNull(1);
    Assert.That(Describe(s), Is.EqualTo("Boolean Boolean NULL"));
  }

  [Test]
  public void AnUnboundParameterIsNullAndAValueBoundLaterPlansAgain()
  {
    using var s = Session.Prepare("SELECT ?1 IS NULL, ?2");
    Assert.That(Describe(s), Is.EqualTo("Boolean Boolean 1, Null Null NULL"));
    s.Bind(1, 1L);
    s.Bind(2, 7L);
    Assert.That(Describe(s), Is.EqualTo("Boolean Boolean 0, Integer Integer 7"));
    s.Bind(2, "x");
    Assert.That(Describe(s), Is.EqualTo("Boolean Boolean 0, Text Text x"));

    // The plan a disposed statement leaves is checked the same way.
    using (var first = Session.Prepare("SELECT ?1"))
      Assert.That(Describe(first), Is.EqualTo("Null Null NULL"));
    using var second = Session.Prepare("SELECT ?1");
    second.Bind(1, 5L);
    Assert.That(Describe(second), Is.EqualTo("Integer Integer 5"));
  }

  [Test]
  public void ParametersKeepTheirTypesThroughQueries()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, n INTEGER, name TEXT)");
    Exec("INSERT INTO t VALUES (1, 10, 'a')");
    Assert.That(Query("SELECT ?1 + 0", 7L), Is.EqualTo("7"));
    Assert.That(Query("SELECT x, typeof(x) FROM (SELECT ?1 AS x)", 7L), Is.EqualTo("7|integer"));
    Assert.That(Query("SELECT (SELECT ?1)", "s"), Is.EqualTo("s"));
    Assert.That(Query("SELECT ?1 UNION ALL SELECT n FROM t", 7L), Is.EqualTo("7\n10"));
    Assert.That(Query("VALUES (?1, ?2)", 7L, "v"), Is.EqualTo("7|v"));
    Assert.That(Query("SELECT * FROM (VALUES (?1), (2))", 1L), Is.EqualTo("1\n2"));
    Assert.That(Query("SELECT ?1, name FROM t", 2.5), Is.EqualTo("2.5|a"));
    // INSERT ... SELECT stores the value, converted to the column's type.
    Exec("INSERT INTO t (id, n, name) SELECT ?1, ?2, ?3", 2L, 20L, "b");
    Exec("INSERT INTO t (id, n, name) SELECT ?1, ?2, ?3", 3L, "30", 3L);
    Assert.That(Query("SELECT id, n, name FROM t WHERE id > 1 ORDER BY id"), Is.EqualTo("2|20|b\n3|30|3"));
    Assert.That(Query("SELECT typeof(n), typeof(name) FROM t WHERE id = 3"), Is.EqualTo("integer|text"));
    // A parameter with a context takes the context's type.
    Assert.That(Query("SELECT name FROM t WHERE id = ?1", "2"), Is.EqualTo("b"));
  }

  /// <summary>
  /// Runs a query and describes its rows: each column's type and the value's text. A value has its column's type.
  /// </summary>
  string Typed(string sql, params object[] args)
  {
    using var s = Session.Prepare(sql);
    s.BindAll(args);
    return Rows(s);
  }

  static string Rows(ZoneTreeSqlStatement s)
  {
    var rows = new List<string>();
    while (s.Step())
    {
      var columns = new List<string>();
      for (var c = 0; c < s.ColumnCount; ++c)
      {
        var v = s.GetValue(c);
        if (!v.IsNull)
          Assert.That(v.Type, Is.EqualTo(s.GetColumnType(c)), $"the type of column {c}'s value");
        columns.Add($"{s.GetColumnType(c)} {(v.IsNull ? "NULL" : s.GetString(c))}");
      }
      rows.Add(string.Join(", ", columns));
    }
    s.Reset();
    return string.Join("\n", rows);
  }

  void CreateOrders()
  {
    Exec("CREATE TABLE orders (id INTEGER PRIMARY KEY, customer TEXT, total REAL, amount DECIMAL(10, 2))");
    Exec("INSERT INTO orders (customer, total, amount) VALUES ('a', 60, 60), ('a', 50, 50), ('b', 10, 10)");
  }

  [Test]
  public void AResultColumnParameterTakesTheTypeItsContextElsewhereGivesIt()
  {
    CreateOrders();
    // HAVING compares the parameter as sum(total)'s REAL: the result column takes REAL, whatever the value's type.
    const string real = "SELECT ?1, customer FROM orders GROUP BY customer HAVING sum(total) >= ?1 ORDER BY customer";
    Assert.That(Typed(real, 100L), Is.EqualTo("Real 100.0, Text a"));
    Assert.That(Typed(real, "2"), Is.EqualTo("Real 2.0, Text a\nReal 2.0, Text b"));
    const string exact = "SELECT ?1, customer FROM orders GROUP BY customer HAVING sum(amount) >= ?1 ORDER BY customer";
    Assert.That(Typed(exact, 100L), Is.EqualTo("Decimal 100, Text a"));
    Assert.That(Typed(exact, "2"), Is.EqualTo("Decimal 2, Text a\nDecimal 2, Text b"));

    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, n INTEGER, name TEXT, r REAL)");
    Exec("INSERT INTO t VALUES (1, 5, 'five', 5.5), (2, 7, '7', 7)");
    // WHERE gives it INTEGER; the select list twice; and a context in a subquery.
    Assert.That(Typed("SELECT ?1, name FROM t WHERE n = ?1", "5"), Is.EqualTo("Integer 5, Text five"));
    Assert.That(Typed("SELECT ?1, ?1 FROM t WHERE r > ?1", 6L), Is.EqualTo("Real 6.0, Real 6.0"));
    Assert.That(Typed("SELECT ?1, (SELECT name FROM t WHERE n = ?1)", "7"), Is.EqualTo("Integer 7, Text 7"));
    // No context: the select list twice takes the value's type.
    Assert.That(Typed("SELECT ?1, ?1", "x"), Is.EqualTo("Text x, Text x"));
    // A VALUES column of parameters, and a typed column.
    Assert.That(Typed("SELECT v.column1, t.name FROM (VALUES (?1)) AS v, t WHERE t.n = ?1", "5"), Is.EqualTo("Integer 5, Text five"));
    // UNION: the context in either branch.
    Assert.That(Typed("SELECT ?1 UNION ALL SELECT n FROM t WHERE n = ?1", "5"), Is.EqualTo("Integer 5\nInteger 5"));
    Assert.That(Typed("SELECT n FROM t WHERE n = ?1 UNION ALL SELECT ?1", "7"), Is.EqualTo("Integer 7\nInteger 7"));
  }

  [Test]
  public void AParameterInContextsOfDifferentTypesHasOneType()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, n INTEGER, name TEXT)");
    Exec("INSERT INTO t VALUES (1, 5, 'five'), (2, 7, '7')");
    // Each comparison converts the value as it would convert alone.
    Assert.That(Query("SELECT id FROM t WHERE n = ?1 AND name = ?1", "7"), Is.EqualTo("2"));
    Assert.That(Query("SELECT id FROM t WHERE n = ?1 AND name = ?1", 7L), Is.EqualTo("2"));
    Assert.That(Query("SELECT id FROM t WHERE name = ?1 AND n = ?1", 7L), Is.EqualTo("2"));
    // A value that does not convert to a context's type fails as it fails in that context alone.
    var alone = Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT id FROM t WHERE n = ?1", "five"));
    var both = Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT id FROM t WHERE name = ?1 OR n = ?1", "five"));
    Assert.That(both.Message, Is.EqualTo(alone.Message));
  }

  [Test]
  public void InsertConvertsAParameterToEachColumn()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, n INTEGER, name TEXT, r REAL)");
    Exec("INSERT INTO t VALUES (1, 5, 'five', 5.5)");
    // VALUES: one parameter for columns of two types.
    Exec("INSERT INTO t (id, name, n) VALUES (2, ?1, ?1)", "7");
    Exec("INSERT INTO t (id, name, n) VALUES (3, ?1, ?1)", 8L);
    // INSERT ... SELECT: the result columns convert to the table's; WHERE gives ?2 INTEGER.
    Exec("INSERT INTO t (id, n, name, r) SELECT ?1, ?2, ?2, ?2", 4L, "9");
    Exec("INSERT INTO t (id, n, name, r) SELECT ?1 + 10, ?2, ?2, ?2 FROM t WHERE n = ?2", 1L, "5");
    Assert.That(Query("SELECT id, n, name, r, typeof(n), typeof(name), typeof(r) FROM t WHERE id > 1 ORDER BY id"), Is.EqualTo(
        "2|7|7|NULL|integer|text|null\n" +
        "3|8|8|NULL|integer|text|null\n" +
        "4|9|9|9|integer|text|real\n" +
        "11|5|5|5|integer|text|real"));
  }

  [Test]
  public void AStatementPlansAgainForEachTypeOfValue()
  {
    CreateOrders();
    using var s = Session.Prepare("SELECT ?1, customer FROM orders GROUP BY customer HAVING sum(total) >= ?1 ORDER BY customer");
    s.Bind(1, 100L);
    Assert.That(Rows(s), Is.EqualTo("Real 100.0, Text a"));
    s.Bind(1, "2");
    Assert.That(Rows(s), Is.EqualTo("Real 2.0, Text a\nReal 2.0, Text b"));
    s.Bind(1, 105.5);
    Assert.That(Rows(s), Is.EqualTo("Real 105.5, Text a"));
    s.Bind(1, 100L);
    Assert.That(Rows(s), Is.EqualTo("Real 100.0, Text a"));

    // A parameter typed by its value alone, then by a context too.
    using var t = Session.Prepare("SELECT ?1, ?2 FROM orders WHERE total = ?2");
    t.Bind(1, 7L);
    t.Bind(2, 10L);
    Assert.That(Rows(t), Is.EqualTo("Integer 7, Real 10.0"));
    t.Bind(1, "x");
    t.Bind(2, "10");
    Assert.That(Rows(t), Is.EqualTo("Text x, Real 10.0"));

    // The plan a disposed statement leaves is checked against the new value's type.
    using (var first = Session.Prepare("SELECT ?1 FROM orders WHERE id = ?1"))
    {
      first.Bind(1, "1");
      Assert.That(Rows(first), Is.EqualTo("Integer 1"));
    }
    using var second = Session.Prepare("SELECT ?1 FROM orders WHERE id = ?1");
    second.Bind(1, 2L);
    Assert.That(Rows(second), Is.EqualTo("Integer 2"));
  }

  [Test]
  public void ThroughAdoNet()
  {
    using var c = new ZoneTreeSqlConnection("Data Source=:memory:");
    c.Open();
    using var command = c.CreateCommand();
    command.CommandText = "SELECT @p";
    var p = command.Parameters.AddWithValue("@p", 7);
    Assert.That(command.ExecuteScalar(), Is.EqualTo(7L));
    using (var reader = command.ExecuteReader())
    {
      Assert.That(reader.Read(), Is.True);
      Assert.That(reader.GetFieldType(0), Is.EqualTo(typeof(long)));
      Assert.That(reader.GetValue(0), Is.EqualTo(7L));
    }
    p.Value = "seven";
    Assert.That(command.ExecuteScalar(), Is.EqualTo("seven"));
    p.Value = DBNull.Value;
    Assert.That(command.ExecuteScalar(), Is.EqualTo(DBNull.Value));
    Assert.That(c.QuerySingle<long>("SELECT @n", new { n = 42L }), Is.EqualTo(42));
    Assert.That(c.QuerySingle<string>("SELECT @s", new { s = "x" }), Is.EqualTo("x"));
  }
}
