using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>
/// Table-valued functions a host registers on a database: columns declared up front, rows the function adds for the
/// session that runs the query, and queries that filter, order, join and limit them as they would a table's.
/// </summary>
public sealed class HostTableFunctionTests : SqlTestBase
{
  static readonly (string Name, SqlType Type)[] PeopleColumns = [("id", SqlType.Integer), ("name", SqlType.Text), ("admin", SqlType.Boolean)];

  // The people the function lists, and how often it ran, by the session it ran for.
  List<(long Id, string Name, bool Admin)> people;
  int runs;
  ZoneTreeSqlSession caller;

  [SetUp]
  public void Register()
  {
    people = [(3, "carol", false), (1, "ada", true), (2, "bob", false), (4, "dave", true)];
    runs = 0;
    Database.CreateTableFunction("people", 0, PeopleColumns, (session, _, rows) =>
    {
      ++runs;
      caller = session;
      foreach (var (id, name, admin) in people)
        rows.Add(SqlValue.Integer(id), SqlValue.Text(name), SqlValue.Boolean(admin));
    });
    Exec("CREATE TABLE notes (person INTEGER, note TEXT)");
    Exec("INSERT INTO notes VALUES (1, 'first'), (1, 'second'), (3, 'third'), (9, 'nobody''s')");
  }

  [Test]
  public void QueriesFilterOrderJoinAndLimitItsRows()
  {
    Assert.That(Query("SELECT * FROM people() ORDER BY id"), Is.EqualTo("1|ada|1\n2|bob|0\n3|carol|0\n4|dave|1"));
    Assert.That(caller, Is.SameAs(Session), "The function ran for the session that ran the query.");
    Assert.That(Query("SELECT name FROM people() WHERE admin ORDER BY name DESC"), Is.EqualTo("dave\nada"));
    Assert.That(Query("SELECT p.name, n.note FROM people() AS p JOIN notes n ON n.person = p.id ORDER BY n.note"),
        Is.EqualTo("ada|first\nada|second\ncarol|third"));
    Assert.That(Query("SELECT p.name, count(n.note) FROM people() p LEFT JOIN notes n ON n.person = p.id GROUP BY p.name ORDER BY p.name"),
        Is.EqualTo("ada|2\nbob|0\ncarol|1\ndave|0"));
    Assert.That(Query("SELECT n.note, p.name FROM notes n LEFT JOIN people() p ON p.id = n.person ORDER BY n.note"),
        Is.EqualTo("first|ada\nnobody's|NULL\nsecond|ada\nthird|carol"));
    Assert.That(Query("SELECT id FROM people() ORDER BY id LIMIT 2 OFFSET 1"), Is.EqualTo("2\n3"));
    Assert.That(Query("SELECT name FROM people() WHERE id IN (SELECT person FROM notes) ORDER BY 1"), Is.EqualTo("ada\ncarol"));
    Assert.That(Query("SELECT (SELECT name FROM people() WHERE id = n.person) FROM notes n WHERE n.note = 'third'"), Is.EqualTo("carol"));
    Assert.That(Query("WITH a AS (SELECT * FROM people() WHERE admin) SELECT count(*), max(name) FROM a"), Is.EqualTo("2|dave"));
    Assert.That(Query("SELECT typeof(id), typeof(name), typeof(admin) FROM people() LIMIT 1"), Is.EqualTo("integer|text|boolean"));
    // Names match without regard to case, and a schema is allowed, as for the built-in functions.
    Assert.That(Query("SELECT count(*) FROM main.PEOPLE()"), Is.EqualTo("4"));
    Exec("CREATE VIEW admins AS SELECT name FROM people() WHERE admin");
    Assert.That(Query("SELECT * FROM admins ORDER BY name"), Is.EqualTo("ada\ndave"));
    Assert.That(Query("EXPLAIN SELECT * FROM people()"), Does.Contain("SCAN people()"));
  }

  [Test]
  public void EachExecutionRunsTheFunctionOnceAndSeesItsRowsThen()
  {
    using var statement = Session.Prepare("SELECT a.name, b.name FROM people() a JOIN people() b ON b.id = a.id + 1 ORDER BY a.id");
    var first = new List<string>();
    while (statement.Step())
      first.Add(statement.GetString(0) + ">" + statement.GetString(1));
    statement.Reset();
    Assert.That(first, Is.EqualTo(new[] { "ada>bob", "bob>carol", "carol>dave" }));
    Assert.That(runs, Is.EqualTo(2), "Once for each of its two places in the query.");
    Database.CreateTableFunction("groups", 0, [("name", SqlType.Text)], (_, _, rows) =>
    {
      rows.Add(SqlValue.Text("admins"));
      rows.Add(SqlValue.Text("others"));
      rows.Add(SqlValue.Text("nobody"));
    });
    Assert.That(Query("SELECT g.name, count(p.id) FROM groups() g LEFT JOIN people() p ON (p.admin AND g.name = 'admins') OR (NOT p.admin AND g.name = 'others') GROUP BY g.name ORDER BY 1"),
        Is.EqualTo("admins|2\nnobody|0\nothers|2"));
    Assert.That(Query("SELECT g.name, count(p.id) FROM groups() g LEFT JOIN people() p ON p.name = g.name GROUP BY g.name ORDER BY 1"),
        Is.EqualTo("admins|0\nnobody|0\nothers|0"));
    runs = 0;

    // A correlated subquery opens it once per outer row: it ran once all the same.
    runs = 0;
    Assert.That(Query("SELECT n.note, (SELECT count(*) FROM people() p WHERE p.id <= n.person) FROM notes n ORDER BY n.note"),
        Is.EqualTo("first|1\nnobody's|4\nsecond|1\nthird|3"));
    Assert.That(runs, Is.EqualTo(1));

    // The next execution sees the rows as they are then.
    people.Add((5, "erin", false));
    Assert.That(statement.Step(), Is.True);
    Assert.That(runs, Is.EqualTo(3));
    statement.Reset();
    Assert.That(Query("SELECT count(*) FROM people()"), Is.EqualTo("5"));
  }

  [Test]
  public void NoRowsIsAnEmptyResult()
  {
    people.Clear();
    Assert.That(Query("SELECT * FROM people()"), Is.EqualTo(""));
    Assert.That(Query("SELECT count(*), max(name) FROM people()"), Is.EqualTo("0|NULL"));
    Assert.That(Query("SELECT n.person, p.name FROM notes n LEFT JOIN people() p ON p.id = n.person WHERE n.person = 1 ORDER BY n.note"),
        Is.EqualTo("1|NULL\n1|NULL"));
    Assert.That(Query("SELECT count(*) FROM notes WHERE person IN (SELECT id FROM people())"), Is.EqualTo("0"));
  }

  [Test]
  public void ManyRowsComeInChunks()
  {
    Database.CreateTableFunction("numbers", 1, [("value", SqlType.Integer), ("square", SqlType.Real)], (_, arguments, rows) =>
    {
      for (long i = 1; i <= arguments[0].Int64; ++i)
        rows.Add(SqlValue.Integer(i), SqlValue.Integer(i * i));
    });
    Assert.That(Query("SELECT count(*), sum(value), max(square), typeof(max(square)) FROM numbers(10000)"), Is.EqualTo("10000|50005000|100000000|real"));
    Assert.That(Query("SELECT value FROM numbers(5000) WHERE value % 2048 = 0"), Is.EqualTo("2048\n4096"));
  }

  [Test]
  public void ArgumentsAreEvaluatedAndMayReadEarlierTables()
  {
    var seen = new List<string>();
    Database.CreateTableFunction("repeat_text", -1, [("n", SqlType.Integer), ("text", SqlType.Text)], (_, arguments, rows) =>
    {
      seen.Add(string.Join(",", arguments.ToArray().Select(a => a.IsNull ? "NULL" : a.ToString())));
      if (arguments.Length == 0 || arguments[0].IsNull)
        return;
      for (var i = 1; i <= arguments[0].Int64; ++i)
        rows.Add(SqlValue.Integer(i), arguments.Length > 1 ? arguments[1] : SqlValue.Text("x"));
    });
    Assert.That(Query("SELECT * FROM repeat_text(1 + 1, 'ab' || 'c')"), Is.EqualTo("1|abc\n2|abc"));
    Assert.That(Query("SELECT text FROM repeat_text(?1, ?2)", 1, "param"), Is.EqualTo("param"));
    Assert.That(Query("SELECT count(*) FROM repeat_text()"), Is.EqualTo("0"));
    // Lateral: once for each row of the table before it, with that row's values.
    seen.Clear();
    Assert.That(Query("SELECT n.person, r.n FROM notes n, repeat_text(n.person % 3, n.note) r ORDER BY n.note, r.n"),
        Is.EqualTo("1|1\n1|1"));
    Assert.That(seen, Is.EquivalentTo(new[] { "1,first", "1,second", "0,third", "0,nobody's" }));
    Assert.That(Query("SELECT n.note, r.text FROM notes n LEFT JOIN repeat_text(n.person - 2, n.note) r ON 1 WHERE n.person = 3"),
        Is.EqualTo("third|third"));

    Database.CreateTableFunction("two", 2, [("a", SqlType.Text)], (_, a, rows) => rows.Add(SqlValue.Text(a[0] + "+" + a[1])));
    Assert.That(Query("SELECT * FROM two('x', 'y')"), Is.EqualTo("x+y"));
    Assert.That(() => Query("SELECT * FROM two('x')"), Throws.TypeOf<ZoneTreeSqlException>().With.Message.EqualTo("two() takes 2 arguments"));
    Assert.That(() => Query("SELECT * FROM people(1)"), Throws.TypeOf<ZoneTreeSqlException>().With.Message.EqualTo("people() takes 0 arguments"));
  }

  [Test]
  public void ValuesConvertToTheirColumnsTypesOrFailTheQuery()
  {
    Database.CreateTableFunction("typed", 1, [("r", SqlType.Real), ("d", SqlType.Decimal), ("t", SqlType.Text)], (_, a, rows) =>
    {
      switch (a[0].Int64)
      {
        case 1:
          rows.Add(SqlValue.Integer(2), SqlValue.Integer(3), SqlValue.Null);
          break;
        case 2:
          rows.Add(SqlValue.Text("no"), SqlValue.Integer(1), SqlValue.Text("x"));
          break;
        case 3:
          rows.Add(SqlValue.Integer(1), SqlValue.Integer(2));
          break;
        default:
          throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Auth, "not for you");
      }
    });
    Assert.That(Query("SELECT typeof(r), r, typeof(d), d, t IS NULL FROM typed(1)"), Is.EqualTo("real|2|decimal|3|1"));
    Assert.That(() => Query("SELECT * FROM typed(2)"), Throws.TypeOf<ZoneTreeSqlException>().With.Message.EqualTo("typed() gave a TEXT value for its REAL column r"));
    Assert.That(() => Query("SELECT * FROM typed(3)"), Throws.TypeOf<ZoneTreeSqlException>().With.Message.EqualTo("typed() has 3 columns: a row of 2 values does not fit"));
    var e = Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT * FROM typed(4)"));
    Assert.That((e.Code, e.Message), Is.EqualTo((ZoneTreeSqlErrorCode.Auth, "not for you")));
    // A failed run leaves nothing behind.
    Assert.That(Query("SELECT count(*) FROM typed(1)"), Is.EqualTo("1"));
  }

  [Test]
  public void RegisteringReplacesAndStatementsBindAgain()
  {
    using var statement = Session.Prepare("SELECT * FROM people() ORDER BY 1 LIMIT 1");
    Assert.That(statement.Step(), Is.True);
    Assert.That(statement.ColumnCount, Is.EqualTo(3));
    statement.Reset();
    Database.CreateTableFunction("PEOPLE", 0, [("only", SqlType.Text)], (_, _, rows) => rows.Add(SqlValue.Text("replaced")));
    Assert.That(statement.Step(), Is.True);
    Assert.That((statement.ColumnCount, statement.GetName(0), statement.GetString(0)), Is.EqualTo((1, "only", "replaced")));
    statement.Reset();

    Assert.That(() => Query("SELECT * FROM nothing_here()"), Throws.TypeOf<ZoneTreeSqlException>().With.Message.EqualTo("no such table-valued function: nothing_here"));
    // Other databases do not see it.
    using var other = ZoneTreeSqlDatabase.OpenInMemory();
    using var otherSession = other.OpenSession();
    Assert.That(() => otherSession.Execute("SELECT * FROM people()"), Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("no such table-valued function"));
    // The built-in functions keep their names.
    Assert.That(Query("SELECT count(*) FROM generate_series(1, 3)"), Is.EqualTo("3"));
  }

  [Test]
  public void RegistrationChecksItsArguments()
  {
    static void Rows(ZoneTreeSqlSession session, ReadOnlySpan<SqlValue> arguments, ZoneTreeSqlTableRows rows)
    {
    }
    Assert.Throws<ArgumentException>(() => Database.CreateTableFunction("json_each", 0, PeopleColumns, Rows));
    Assert.Throws<ArgumentException>(() => Database.CreateTableFunction("Generate_Series", 0, PeopleColumns, Rows));
    Assert.Throws<ArgumentException>(() => Database.CreateTableFunction("Pragma_Foreign_Key_Check", 1, PeopleColumns, Rows));
    Assert.Throws<ArgumentException>(() => Database.CreateTableFunction("", 0, PeopleColumns, Rows));
    Assert.Throws<ArgumentOutOfRangeException>(() => Database.CreateTableFunction("f", -2, PeopleColumns, Rows));
    Assert.Throws<ArgumentException>(() => Database.CreateTableFunction("f", 0, [], Rows));
    Assert.Throws<ArgumentException>(() => Database.CreateTableFunction("f", 0, [("a", SqlType.Integer), ("A", SqlType.Text)], Rows));
    Assert.Throws<ArgumentException>(() => Database.CreateTableFunction("f", 0, [("a", SqlType.Null)], Rows));
    Assert.Throws<ArgumentException>(() => Database.CreateTableFunction("f", 0, [("", SqlType.Integer)], Rows));
    Assert.Throws<ArgumentNullException>(() => Database.CreateTableFunction("f", 0, PeopleColumns, null));
    Assert.Throws<ArgumentNullException>(() => Database.CreateTableFunction("f", 0, null, Rows));
  }
}
