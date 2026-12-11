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
