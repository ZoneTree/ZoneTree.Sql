namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>
/// Plans that disposed statements leave to their session, and hash joins that keep their
/// table while re-opened in one execution, against results from SQLite 3.53.
/// </summary>
public sealed class PlanReuseTests : SqlTestBase
{
  [Test]
  public void AutocommitReusesOnlyTheWrapperAcrossCommitsFailuresAndReplanning()
  {
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY, code TEXT UNIQUE)");
    using var other = Database.OpenSession();
    using var insert = Session.Prepare("INSERT INTO t VALUES(?, ?)");
    long Add(long id, string code)
    {
      insert.Bind(1, id);
      insert.Bind(2, code);
      return insert.Execute();
    }

    Assert.That(Add(1, "one"), Is.EqualTo(1));
    var idle = insert.SpareAutocommit;
    Assert.That(idle, Is.Not.Null);
    Assert.That(idle.Writer, Is.Null);
    other.Execute("INSERT INTO t VALUES(2, 'two')");
    Assert.That(Add(3, "three"), Is.EqualTo(1));
    Assert.That(insert.SpareAutocommit, Is.SameAs(idle));
    Assert.That(other.ExecuteScalar("SELECT count(*) FROM t"), Is.EqualTo(3L));
    Assert.Throws<ZoneTreeSqlException>(() => Add(4, "two"));
    Assert.That(insert.SpareAutocommit, Is.Null);
    insert.Reset();
    Assert.That(Add(4, "four"), Is.EqualTo(1));
    other.Execute("CREATE INDEX ix ON t(code DESC)");
    Exec("BEGIN");
    Assert.That(Add(5, "five"), Is.EqualTo(1));
    Assert.That(other.ExecuteScalar("SELECT count(*) FROM t"), Is.EqualTo(4L));
    Exec("ROLLBACK");
    Assert.That(Add(5, "five"), Is.EqualTo(1));
    Assert.That(other.ExecuteScalar("SELECT id FROM t INDEXED BY ix WHERE code='five'"), Is.EqualTo(5L));
    Assert.That(Query("PRAGMA integrity_check"), Is.EqualTo("ok"));
  }

  [Test]
  public void InsertBindingsStayIndependentAcrossUtf8RebindingAndSchemaChanges()
  {
    var seen = new List<Types.SqlValue>();
    Database.CreateFunction("capture", 1, Types.SqlType.Integer, args =>
    {
      seen.Add(args[0]);
      return Types.SqlValue.Integer(1);
    }, deterministic: false);
    Exec("CREATE TABLE t(v TEXT UNIQUE, other TEXT)");
    using var insert = Session.Prepare("INSERT INTO t VALUES(?, ?)");
    insert.Bind(1, "first");
    insert.Bind(2, "untouched");
    insert.Execute();
    insert.Bind(1, new string('ä', 300));
    insert.Execute();
    var utf8 = "caller"u8.ToArray();
    insert.BindUtf8(1, utf8);
    insert.Execute();
    insert.Bind(1, (object)"猫");
    Exec("CREATE TRIGGER capture_row AFTER INSERT ON t BEGIN SELECT capture(new.v); END");
    insert.Execute();
    insert.Bind(1, "next");
    insert.Execute();
    Exec("DROP TRIGGER capture_row");
    insert.Bind(1, "last");
    insert.Execute();
    insert.Bind(1, "more");
    insert.Execute();
    Assert.That(utf8, Is.EqualTo("caller"u8.ToArray()));
    Assert.That(seen.Select(v => v.ToString()), Is.EqualTo(new[] { "猫", "next" }));
    Assert.That(Query("SELECT count(*) FROM t WHERE other='untouched'"), Is.EqualTo("7"));
    Assert.That(Query("SELECT length(v) FROM t ORDER BY length(v) DESC LIMIT 1"), Is.EqualTo("300"));
    Assert.That(Query("PRAGMA integrity_check"), Is.EqualTo("ok"));
  }

  [TestCase(true)]
  [TestCase(false)]
  public void RepeatedInsertsKeepBindingsAndReportEachStatementsChanges(bool explicitTransaction)
  {
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY, code TEXT NOT NULL UNIQUE, v INTEGER)");
    if (explicitTransaction)
      Exec("BEGIN");
    using var insert = Session.Prepare("INSERT OR IGNORE INTO t VALUES (?1, ?2, ?3)");
    insert.BindNull(1);
    insert.Bind(2, "one");
    insert.Bind(3, 10);
    Assert.That(insert.Execute(), Is.EqualTo(1));
    Assert.That(insert.Execute(), Is.Zero);
    insert.Bind(2, "two");
    Assert.That(insert.Execute(), Is.EqualTo(1));
    insert.Bind(2, "three");
    insert.Bind(3, "42");
    Assert.That(insert.Execute(), Is.EqualTo(1));
    insert.Bind(2, "four");
    insert.BindNull(3);
    Assert.That(insert.Execute(), Is.EqualTo(1));
    if (explicitTransaction)
      Exec("COMMIT");
    Assert.That(Query("SELECT code, coalesce(v, -1) FROM t ORDER BY id"), Is.EqualTo("one|10\ntwo|10\nthree|42\nfour|-1"));
  }

  string Run(string sql, params object[] args)
  {
    using var s = Session.Prepare(sql);
    s.BindAll(args);
    var rows = new List<string>();
    while (s.Step())
      rows.Add(string.Join("|", Enumerable.Range(0, s.ColumnCount).Select(c => s.GetValue(c).IsNull ? "NULL" : s.GetValue(c).ToString())));
    return string.Join("\n", rows);
  }

  [Test]
  public void AStreamOfLiteralRowsDoesNotAllocateFullBatchesPerStatement()
  {
    Exec("CREATE TABLE d (a INTEGER, b INTEGER, price NUMERIC, qty INTEGER CHECK (qty > 0), discount REAL CHECK (discount BETWEEN 0 AND 1), PRIMARY KEY(a, b))");
    Exec("BEGIN");
    var inserts = Enumerable.Range(1, 200).Select(i => $"INSERT INTO d VALUES ({i}, 1, 9.8, 10, 0.1)").ToArray();
    Exec(inserts[0]);
    var before = GC.GetAllocatedBytesForCurrentThread();
    for (var i = 1; i < inserts.Length; ++i)
      Exec(inserts[i]);
    var perRow = (GC.GetAllocatedBytesForCurrentThread() - before) / (inserts.Length - 1);
    Exec("COMMIT");
    Assert.That(Query("SELECT count(*) FROM d"), Is.EqualTo("200"));
    // A single full INTEGER vector would take over 16 KiB, even before its NULL flags.
    Assert.That(perRow, Is.LessThan(16 * 1024));
  }

  [Test]
  public void LiteralInsertsBindEachRowAndRunItsChecksAndTriggers()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, amount DECIMAL CHECK (amount > 0), note TEXT, twice INTEGER GENERATED ALWAYS AS (id * 2) STORED)");
    Exec("CREATE TABLE seen (id INTEGER, note TEXT)");
    Exec("CREATE TRIGGER log_row AFTER INSERT ON t BEGIN INSERT INTO seen VALUES (new.id, new.note); END");
    Exec("BEGIN");
    Run("INSERT INTO t VALUES (1, 5, NULL)");
    Run("INSERT INTO t VALUES (2, 123456789.123456789, 'two')");
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Run("INSERT INTO t VALUES (3, 'bad', 'three')")).Constraint,
        Is.EqualTo(ZoneTreeSqlConstraint.DataType));
    Run("INSERT INTO t VALUES (3, '2.5', NULL)");
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Run("INSERT INTO t VALUES (4, 0, 'four')")).Constraint,
        Is.EqualTo(ZoneTreeSqlConstraint.Check));
    Assert.That(Query("SELECT id, amount, note, twice FROM t ORDER BY id"),
        Is.EqualTo("1|5|NULL|2\n2|123456789.123456789|two|4\n3|2.5|NULL|6"));
    Assert.That(Query("SELECT * FROM seen ORDER BY id"), Is.EqualTo("1|NULL\n2|two\n3|NULL"));
    Exec("ROLLBACK");
    Assert.That(Query("SELECT count(*) FROM seen"), Is.EqualTo("0"));
  }

  [Test]
  public void LiteralInsertsRespectTheTargetAndLeaveOtherStatementsAlone()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, a INTEGER DEFAULT 8, b INTEGER DEFAULT 9)");
    Exec("CREATE TABLE u (id INTEGER PRIMARY KEY, a INTEGER, b INTEGER)");
    Exec("INSERT INTO t(id, a) VALUES (1, 12)");
    Exec("INSERT INTO t(id, a) VALUES (2, 13)");
    Exec("INSERT INTO t(id, b) VALUES (3, 14)");
    Exec("INSERT INTO u(id, b) VALUES (3, 15)");
    using var held = Session.Prepare("INSERT INTO t VALUES (4, 16, 17)");
    Assert.That(held.ColumnCount, Is.Zero);
    Run("INSERT INTO t VALUES (5, 18, 19)");
    Assert.That(() => Run("INSERT INTO t VALUES (6, 20)"), Throws.InstanceOf<ZoneTreeSqlException>());
    Exec("INSERT OR IGNORE INTO t VALUES (5, 0, 0)");
    Assert.That(Run("INSERT INTO t VALUES (6, ?, 20+1) RETURNING b", 20), Is.EqualTo("21"));
    held.Execute();
    Assert.That(Query("SELECT * FROM t ORDER BY id"),
        Is.EqualTo("1|12|9\n2|13|9\n3|8|14\n4|16|17\n5|18|19\n6|20|21"));
    Assert.That(Query("SELECT * FROM u"), Is.EqualTo("3|NULL|15"));
    Exec("INSERT INTO t VALUES (7, 22, 23)");
    Exec("DROP TABLE t");
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, a TEXT, b INTEGER)");
    Exec("INSERT INTO t VALUES (8, 'new table', 24)");
    Assert.That(Query("SELECT * FROM t"), Is.EqualTo("8|new table|24"));
  }

  [Test]
  public void MetadataBeforeExecutionTracksTheCurrentParameterType()
  {
    using var query = Session.Prepare("SELECT ?1 AS v");
    query.Bind(1, 7L);
    Assert.That(query.GetColumnType(0), Is.EqualTo(Types.SqlType.Integer));
    query.Bind(1, "seven");
    Assert.That(query.GetColumnType(0), Is.EqualTo(Types.SqlType.Text));
    Assert.That(query.Step() && query.GetString(0) == "seven", Is.True);
    query.Reset();
    query.ClearBindings();
    Assert.That(query.GetColumnType(0), Is.EqualTo(Types.SqlType.Null));
  }

  [Test]
  public void MetadataBeforeExecutionTracksSchemaChangesAndRollback()
  {
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY)");
    using var query = Session.Prepare("SELECT * FROM t");
    Assert.That(query.ColumnCount, Is.EqualTo(1));
    Exec("BEGIN; ALTER TABLE t ADD COLUMN v TEXT");
    Assert.That(query.ColumnCount, Is.EqualTo(2));
    Assert.That(query.GetName(1), Is.EqualTo("v"));
    Assert.That(query.Step(), Is.False);
    Exec("ROLLBACK");
    Assert.That(query.ColumnCount, Is.EqualTo(2), "The completed result still describes its execution");
    query.Reset();
    Assert.That(query.ColumnCount, Is.EqualTo(1));
  }

  [Test]
  public void ReusesAPlanUntilTheSchemaChanges()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");
    Exec("INSERT INTO t VALUES (1, 'a'), (2, 'b')");
    const string sql = "SELECT v FROM t WHERE id >= ? ORDER BY id";
    Assert.That(Run(sql, 1), Is.EqualTo("a\nb"));
    Assert.That(Run(sql, 2), Is.EqualTo("b"));
    // A parameter of another type binds again.
    Assert.That(Run(sql, 1.5), Is.EqualTo("b"));
    Exec("ALTER TABLE t ADD COLUMN w INTEGER");
    Exec("INSERT INTO t VALUES (3, 'c', 7)");
    Assert.That(Run(sql, 2), Is.EqualTo("b\nc"));
    Assert.That(Run("SELECT * FROM t WHERE id = ?", 3), Is.EqualTo("3|c|7"));
    // Two statements of the same SQL at once each have a plan.
    using var a = Session.Prepare(sql);
    using var b = Session.Prepare(sql);
    a.BindAll([1]);
    b.BindAll([3]);
    Assert.That(a.Step() && b.Step(), Is.True);
    Assert.That(a.GetValue(0).ToString() + b.GetValue(0), Is.EqualTo("ac"));
  }

  /// <summary>
  /// An execution keeps its plan to its end, whatever schema changes come between its rows, in its session or
  /// another; its metadata, read meanwhile, describes that plan. The next execution plans again.
  /// </summary>
  [Test]
  public void AnExecutionKeepsItsPlanToItsEnd()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");
    Exec("INSERT INTO t SELECT value, 'v' || (value % 7) FROM generate_series(1, 5000)");
    using var other = Database.OpenSession();
    // Each reads more than one chunk of rows, through another operator.
    var queries = new (string Sql, int Rows)[]
    {
      ("SELECT * FROM t", 5000),
      ("WITH c AS MATERIALIZED (SELECT * FROM t) SELECT * FROM c", 5000),
      ("SELECT * FROM t ORDER BY v, id DESC", 5000),
      ("SELECT DISTINCT * FROM t", 5000),
      ("SELECT *, count(*) FROM t GROUP BY id", 5000),
    };
    var added = 0;
    foreach (var (sql, rows) in queries)
    {
      foreach (var changer in new[] { Session, other })
      {
        using var s = Session.Prepare(sql);
        Assert.That(s.Step(), Is.True);
        var columns = 2 + added;
        changer.Execute($"ALTER TABLE t ADD COLUMN c{++added} INTEGER");
        changer.Execute($"CREATE TABLE w{added} (id INTEGER PRIMARY KEY)");
        Assert.That(s.ColumnCount, Is.EqualTo(columns + (sql.Contains("count") ? 1 : 0)), sql);
        Assert.That(s.GetName(columns - 1), Is.EqualTo(added == 1 ? "v" : $"c{added - 1}"), sql);
        var count = 1;
        while (s.Step())
          ++count;
        Assert.That(count, Is.EqualTo(rows), sql);
        s.Reset();
        Assert.That(s.Step(), Is.True, sql);
        Assert.That(s.ColumnCount, Is.EqualTo(columns + 1 + (sql.Contains("count") ? 1 : 0)), sql);
      }
    }
  }

  /// <summary>Past one batch of rows, later rows still read the table as the statement began.</summary>
  [Test]
  public void UpdateSubqueriesReadTheTableAsTheStatementBegan()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, n INTEGER)");
    Exec("INSERT INTO t SELECT value, 1 FROM generate_series(1, 3000)");
    Exec("UPDATE t SET n = (SELECT sum(u.n) FROM t AS u WHERE u.id < t.id) WHERE id > 1");
    Assert.That(Query("SELECT count(*) FROM t WHERE n <> id - 1 AND id > 1"), Is.EqualTo("0"));
    Exec("UPDATE t SET n = 0 WHERE n > (SELECT avg(n) FROM t)");
    Assert.That(Query("SELECT count(*), max(n) FROM t WHERE n > 0"), Is.EqualTo("1500|1499"));
  }

  [Test]
  public void CorrelatedSubqueriesInOneStatement()
  {
    Exec("CREATE TABLE g (id INTEGER PRIMARY KEY, name TEXT)");
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, gid INTEGER, n INTEGER)");
    Exec("INSERT INTO g VALUES (1, 'a'), (2, 'b')");
    Exec("INSERT INTO t VALUES (1, 1, 0), (2, 1, 0), (3, 2, 0), (4, 2, 0), (5, 1, 0)");
    const string count = "SELECT t.id, (SELECT count(*) FROM t AS u JOIN g ON g.id = u.gid WHERE u.gid = t.gid AND g.name IN ('a', 'b')) FROM t ORDER BY t.id";
    Assert.That(Query(count), Is.EqualTo("1|3\n2|3\n3|2\n4|2\n5|3"));
    // docs/differences.md: every row reads the table as the statement began, as in
    // PostgreSQL; SQLite's rows see the rows updated before them (1, 3, 6, 6, 7).
    Exec("UPDATE t SET n = (SELECT count(*) + sum(u.n) FROM t AS u JOIN g ON g.id = u.gid WHERE g.name = 'a' AND u.id <= t.id)");
    Assert.That(Query("SELECT id, n FROM t ORDER BY id"), Is.EqualTo("1|1\n2|2\n3|2\n4|2\n5|3"));
    Assert.That(Run(count), Is.EqualTo("1|3\n2|3\n3|2\n4|2\n5|3"));
  }
}
