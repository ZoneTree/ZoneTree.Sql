using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>Scalar and aggregate functions an application registers on a database.</summary>
public sealed class UserFunctionTests : SqlTestBase
{
  [SetUp]
  public void Fill()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, g TEXT, x INTEGER, s TEXT)");
    Exec("INSERT INTO t VALUES (1, 'a', 3, 'Ab'), (2, 'a', NULL, 'cd'), (3, 'b', 5, NULL), (4, 'b', 7, 'xY')");
  }

  [Test]
  public void ScalarFunctions()
  {
    Database.CreateFunction("twice", 1, SqlType.Integer, args => args[0].IsNull ? SqlValue.Null : SqlValue.Integer(args[0].Int64 * 2));
    Database.CreateFunction("join_all", -1, SqlType.Text, args => SqlValue.Text(string.Join("-", args.ToArray().Select(a => a.IsNull ? "null" : a.ToString()))));
    Assert.That(Query("SELECT id, twice(x), join_all(g, x, s) FROM t ORDER BY id"),
        Is.EqualTo("1|6|a-3-Ab\n2|NULL|a-null-cd\n3|10|b-5-null\n4|14|b-7-xY"));
    Assert.That(Query("SELECT twice(21), join_all()"), Is.EqualTo("42|"));
    Assert.That(Query("SELECT id FROM t WHERE twice(x) > 8 ORDER BY id"), Is.EqualTo("3\n4"));
    Assert.That(() => Query("SELECT twice(1, 2)"), Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("wrong number of arguments"));
    // A result converts to the declared type, losslessly.
    Database.CreateFunction("half", 1, SqlType.Real, args => SqlValue.Integer(args[0].Int64 / 2));
    Assert.That(Query("SELECT typeof(half(9)), half(9)"), Is.EqualTo("real|4"));
    Database.CreateFunction("bad", 0, SqlType.Integer, _ => SqlValue.Text("x"));
    Assert.That(() => Query("SELECT bad()"), Throws.TypeOf<ZoneTreeSqlException>());
  }

  [Test]
  public void OverridesABuiltInAndRebindsStatements()
  {
    using var s = Session.Prepare("SELECT upper(s) FROM t WHERE id = 1");
    Assert.That(s.Step(), Is.True);
    Assert.That(s.GetValue(0).ToString(), Is.EqualTo("AB"));
    s.Reset();
    Database.CreateFunction("upper", 1, SqlType.Text, args => SqlValue.Text("<" + args[0] + ">"));
    Assert.That(s.Step(), Is.True);
    Assert.That(s.GetValue(0).ToString(), Is.EqualTo("<Ab>"));
  }

  [Test]
  public void AddedTempColumnsUseTheSameFunctionsForExistingAndNewRows()
  {
    Database.CreateFunction("abs", 1, SqlType.Integer, _ => SqlValue.Integer(7));
    Exec("CREATE TEMP TABLE t(x INTEGER); INSERT INTO t VALUES(-3)");
    Exec("ALTER TABLE t ADD COLUMN g INTEGER AS(abs(x)); INSERT INTO t(x) VALUES(-3)");
    Assert.That(Query("SELECT g,abs(x) FROM t ORDER BY rowid"), Is.EqualTo("7|7\n7|7"));
  }

  [Test]
  public void AddedTempChecksUseRegisteredFunctionsWhenValidatingExistingRows()
  {
    Database.CreateFunction("abs", 1, SqlType.Integer, _ => SqlValue.Integer(7));
    Exec("CREATE TEMP TABLE t(x INTEGER); INSERT INTO t VALUES(-3)");
    var error = Assert.Throws<ZoneTreeSqlException>(() => Exec("ALTER TABLE t ADD COLUMN y INTEGER CHECK(abs(x)<>7)"));
    Assert.That(error.Constraint, Is.EqualTo(ZoneTreeSqlConstraint.Check));
    Assert.That(Query("SELECT * FROM t"), Is.EqualTo("-3"));
  }

  [Test]
  public void TempCascadesUseRegisteredFunctionsWithoutTouchingMainTables()
  {
    Database.CreateFunction("abs", 1, SqlType.Integer, _ => SqlValue.Integer(7));
    Exec("""
        CREATE TABLE child(x INTEGER); INSERT INTO child VALUES(-2);
        CREATE TEMP TABLE parent(id INTEGER PRIMARY KEY);
        CREATE TEMP TABLE child(x INTEGER REFERENCES parent ON UPDATE CASCADE, g INTEGER AS(abs(x)));
        INSERT INTO parent VALUES(-2); INSERT INTO temp.child(x) VALUES(-2);
        UPDATE parent SET id=-3;
        """);
    Assert.That(Query("SELECT x,g FROM temp.child"), Is.EqualTo("-3|7"));
    Assert.That(Query("SELECT x FROM main.child"), Is.EqualTo("-2"));
  }

  [Test]
  public void GeneratedColumnsRejectANondeterministicReplacementBeforeWriting()
  {
    Database.CreateFunction("f", 1, SqlType.Integer, args => args[0]);
    Exec("CREATE TABLE items(x INTEGER, g INTEGER AS(f(x)) STORED); INSERT INTO items(x) VALUES(1)");
    using var update = Session.Prepare("UPDATE items SET x=x+1");
    update.Step();
    update.Reset();
    var calls = 0;
    Database.CreateFunction("f", 1, SqlType.Integer, _ => SqlValue.Integer(++calls), deterministic: false);
    Assert.Throws<ZoneTreeSqlException>(() => update.Step());
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO items(x) VALUES(3)"));
    Assert.That(calls, Is.Zero);
    Assert.That(Query("SELECT * FROM items"), Is.EqualTo("2|2"));
  }

  [Test]
  public void ReplacingAFunctionRebindsPreparedTriggerPrograms()
  {
    Database.CreateFunction("f", 1, SqlType.Integer, _ => SqlValue.Integer(1));
    Exec("CREATE TABLE log(n INTEGER); " +
         "CREATE TRIGGER record AFTER UPDATE ON t WHEN f(NEW.x)>0 BEGIN INSERT INTO log VALUES(f(NEW.x)); END");
    using var update = Session.Prepare("UPDATE t SET x=x+1 WHERE id=1");
    Assert.That(update.Step(), Is.False);
    update.Reset();
    Database.CreateFunction("f", 1, SqlType.Integer, _ => SqlValue.Integer(2));
    Assert.That(update.Step(), Is.False);
    update.Reset();
    Database.CreateFunction("f", 1, SqlType.Integer, _ => SqlValue.Integer(0));
    Assert.That(update.Step(), Is.False);
    Assert.That(Query("SELECT n FROM log ORDER BY rowid"), Is.EqualTo("1\n2"));
  }

  [Test]
  public void Aggregates()
  {
    Database.CreateAggregate<long>("product", 1, SqlType.Integer, () => 1, (p, args) => args[0].IsNull ? p : p * args[0].Int64,
        p => SqlValue.Integer(p), (a, b) => a * b);
    Database.CreateAggregate<List<string>>("collect", -1, SqlType.Text, () => [],
        (l, args) => { l.Add(string.Join("/", args.ToArray().Select(a => a.IsNull ? "~" : a.ToString()))); return l; },
        l => l.Count == 0 ? SqlValue.Null : SqlValue.Text(string.Join(",", l)));
    Assert.That(Query("SELECT g, product(x), collect(s, x) FROM t GROUP BY g ORDER BY g"), Is.EqualTo("a|3|Ab/3,cd/~\nb|35|~/5,xY/7"));
    Assert.That(Query("SELECT product(x), collect(s) FROM t WHERE id > 10"), Is.EqualTo("1|NULL"));
    Assert.That(Query("SELECT product(DISTINCT x % 2 + 1) FROM t"), Is.EqualTo("2"));
    Assert.That(Query("SELECT product(x) FILTER (WHERE id < 4) FROM t"), Is.EqualTo("15"));
    // As a window function.
    Assert.That(Query("SELECT id, product(x) OVER (ORDER BY id) FROM t ORDER BY id"), Is.EqualTo("1|3\n2|3\n3|15\n4|105"));
    Assert.That(() => Query("SELECT product(x) FROM t WHERE product(x) > 1"), Throws.TypeOf<ZoneTreeSqlException>());
  }

  [Test]
  public void ParallelAggregatesMerge()
  {
    using var db = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { InMemory = true, ParallelScanThreshold = 0 });
    using var s = db.OpenSession();
    db.CreateAggregate<long>("total2", 1, SqlType.Integer, () => 0, (t, args) => t + args[0].Int64, t => SqlValue.Integer(t), (a, b) => a + b);
    s.Execute("CREATE TABLE n (id INTEGER PRIMARY KEY, g INTEGER)");
    s.Execute("INSERT INTO n SELECT value, value % 3 FROM generate_series(1, 20000)");
    using var q = s.Prepare("SELECT g, total2(id), sum(id) FROM n GROUP BY g ORDER BY g");
    var rows = new List<string>();
    while (q.Step())
      rows.Add($"{q.GetValue(0)}|{q.GetValue(1)}|{q.GetValue(2)}");
    Assert.That(rows, Is.EqualTo(new[] { "0|66663333|66663333", "1|66670000|66670000", "2|66676667|66676667" }));
  }

  [Test]
  public void NotInIndexExpressions()
  {
    Database.CreateFunction("twice", 1, SqlType.Integer, args => SqlValue.Integer(args[0].Int64 * 2));
    Assert.That(() => Exec("CREATE INDEX t_twice ON t (twice(x))"),
        Throws.TypeOf<ZoneTreeSqlException>().With.Message.EqualTo("application-defined functions prohibited in index expressions"));
    Exec("CREATE TABLE c (v INTEGER CHECK (twice(v) < 10))");
    Assert.That(() => Exec("INSERT INTO c VALUES (6)"), Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("CHECK constraint failed"));
  }

  [Test]
  public void ConstantFoldingCannotHideAnApplicationFunctionInAnIndex()
  {
    var calls = 0;
    Database.CreateFunction("offset_by", 1, SqlType.Integer, args =>
    {
      ++calls;
      return args[0];
    });
    Exec("CREATE TABLE empty_table(v INTEGER)");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("CREATE INDEX bad ON empty_table(v+offset_by(1))"));
    Assert.That(calls, Is.Zero);
    Exec("INSERT INTO empty_table VALUES(1)");
    Assert.That(Query("SELECT v FROM empty_table"), Is.EqualTo("1"));
  }

  [Test]
  public void BetweenReadsVolatileValuesOncePerRow()
  {
    var calls = 0;
    Database.CreateFunction("tick", 1, SqlType.Integer, args =>
    {
      ++calls;
      return args[0];
    }, deterministic: false);
    Assert.That(Query("SELECT tick(x) BETWEEN 3 AND 5.5 FROM t ORDER BY id"), Is.EqualTo("1\nNULL\n1\n0"));
    Assert.That(calls, Is.EqualTo(4));

    calls = 0;
    Assert.That(Query("SELECT id FROM t WHERE (tick(id) + 1) NOT BETWEEN 3 AND 4 ORDER BY id"), Is.EqualTo("1\n4"));
    Assert.That(calls, Is.EqualTo(4));

    calls = 0;
    Assert.That(Query("SELECT (SELECT tick(t.id)) BETWEEN 1 AND 4 FROM t ORDER BY id"), Is.EqualTo("1\n1\n1\n1"));
    Assert.That(calls, Is.EqualTo(4));
  }

  [Test]
  public void NestedBetweenValuesStaySeparateAfterGrouping()
  {
    var calls = 0;
    Database.CreateFunction("tick", 1, SqlType.Integer, args =>
    {
      ++calls;
      return args[0];
    }, deterministic: false);
    Assert.That(Query("""
        SELECT g, tick(max(x)) BETWEEN
            CASE WHEN tick(min(id)) BETWEEN 1 AND 2 THEN 1 ELSE 4 END AND 5
        FROM t GROUP BY g ORDER BY g
        """), Is.EqualTo("a|1\nb|0"));
    Assert.That(calls, Is.EqualTo(4));
  }

  [Test]
  public void StarUsesTheZeroArgumentOverloadForScalarsAggregatesAndWindows()
  {
    Database.CreateFunction("answer", 0, SqlType.Integer, _ => SqlValue.Integer(42));
    Database.CreateAggregate<long>("pairs", 0, SqlType.Integer, () => 0, (n, _) => n + 2, n => SqlValue.Integer(n));
    Assert.That(Query("SELECT answer(*), changes(*)=changes(), count(*), count(), pairs(*) FROM t"), Is.EqualTo("42|1|4|4|8"));
    Assert.That(Query("SELECT pairs(*) OVER () FROM t LIMIT 1"), Is.EqualTo("8"));
    Assert.That(() => Query("SELECT upper(*) FROM t"), Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("wrong number"));
  }
}
