using ZoneTree.Sql.Cli;

namespace ZoneTree.Sql.Cli.Tests;

public class ShellTests
{
  sealed record Outcome(int Code, string Out, string Error);

  string directory;

  [SetUp]
  public void SetUp() => directory = Path.Combine(Path.GetTempPath(), $"ztsql-tests-{Guid.NewGuid():N}");

  [TearDown]
  public void TearDown()
  {
    if (Directory.Exists(directory))
      Directory.Delete(directory, true);
  }

  /// <summary>Runs ztsql as a pipe would: no terminal, so no colors, banner or status lines.</summary>
  static Outcome Run(string directory, string input, params string[] args)
  {
    var options = Arguments.Parse(directory != null ? [directory, .. args] : args, out _);
    var output = new StringWriter();
    var error = new StringWriter();
    var console = new ShellConsole { Out = output, Error = error, In = new StringReader(input ?? "") };
    int code;
    using (var shell = new Shell(options, console))
    {
      shell.Open();
      code = shell.Run();
    }
    return new Outcome(code, output.ToString().Replace("\r\n", "\n"), error.ToString());
  }

  [Test]
  public void RunsCommandsAndPrintsCsv()
  {
    var result = Run(directory, null, "--csv",
        "-c", "CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT); INSERT INTO t VALUES (1, 'a,b'), (2, NULL);",
        "-c", "SELECT * FROM t ORDER BY id");
    Assert.That(result.Error, Is.Empty);
    Assert.That(result.Code, Is.Zero);
    Assert.That(result.Out, Is.EqualTo("id,name\n1,\"a,b\"\n2,\n"));
  }

  [Test]
  public void KeepsDataBetweenRuns()
  {
    Run(directory, null, "-c", "CREATE TABLE t (x INTEGER); INSERT INTO t VALUES (42);");
    var result = Run(directory, null, "--csv", "--no-header", "SELECT x FROM t");
    Assert.That(result.Out, Is.EqualTo("42\n"));
  }

  [Test]
  public void ReadsScriptsFromStandardInputWithDotCommands()
  {
    var result = Run(null, ".mode json\nSELECT 1 AS a,\n  'x' AS b;\n.mode list\n.headers off\nSELECT 2, 3\n", "--memory");
    Assert.That(result.Out, Is.EqualTo("[\n  {\"a\": 1, \"b\": \"x\"}\n]\n2|3\n"));
    Assert.That(result.Code, Is.Zero);
  }

  [Test]
  public void MultilineCommentsAndStringsKeepCommandsAndInsertsInsideSql()
  {
    var result = Run(null, """
        .mode list
        .headers off
        CREATE TABLE t (x INTEGER);
        /* open
        .quit
        INSERT INTO t VALUES (1);
        */
        INSERT INTO t VALUES (2);
        SELECT 'a;
        .quit
        b'; SELECT
        sum(x) FROM t
        """, "--memory");
    Assert.That(result.Error, Is.Empty);
    Assert.That(result.Code, Is.Zero);
    Assert.That(result.Out, Is.EqualTo("a;\n.quit\nb\n2\n"));
  }

  [Test]
  public void ScriptKeepsStatementBoundariesAndReportsTheFailingRow()
  {
    var result = Run(null, """
        .mode list
        .headers off
        CREATE TABLE t (id INTEGER PRIMARY KEY, s TEXT);
        CREATE TABLE seen (id INTEGER);
        CREATE TRIGGER remember AFTER INSERT ON t BEGIN
          INSERT INTO seen VALUES (new.id);
        END;
        BEGIN;
        /* ; */ INSERT INTO t VALUES (1, 'a;''b'); INSERT INTO t VALUES (2, 'c'); -- ;
        INSERT INTO t VALUES (2, 'duplicate'); INSERT INTO t VALUES (4, 'skipped');
        INSERT INTO t VALUES (3,
          'still; here');
        COMMIT;
        SELECT id, s FROM t ORDER BY id; SELECT count(*) FROM seen;
        """, "--memory");
    Assert.That(result.Code, Is.EqualTo(1));
    Assert.That(result.Error, Does.Contain("duplicate"));
    Assert.That(result.Out, Is.EqualTo("1|a;'b\n2|c\n3|still; here\n3\n"));
  }

  [Test]
  public void ReportsErrorsWithACaretAndASuggestion()
  {
    var result = Run(directory, null, "-c", "CREATE TABLE customers (id INTEGER)", "-c", "SELECT * FORM customers", "-c", "SELECT * FROM customer");
    Assert.That(result.Code, Is.EqualTo(1));
    Assert.That(result.Error, Does.Contain("Syntax error: near \"FORM\": syntax error"));
    Assert.That(result.Error, Does.Contain("SELECT * FORM customers\n").And.Contain("         ^^^^\n"));
    Assert.That(result.Error, Does.Contain("no such table: customer").And.Contain("Did you mean customers?"));
  }

  [Test]
  public void BailStopsAtTheFirstError()
  {
    var script = "SELECT 1;\nSELECT * FROM nope;\nSELECT 2;\n";
    Assert.That(Run(null, script, "--memory", "--csv", "--no-header").Out, Is.EqualTo("1\n2\n"));
    Assert.That(Run(null, script, "--memory", "--csv", "--no-header", "--bail").Out, Is.EqualTo("1\n"));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void InsertBatchesMatchSequentialExecutionIncludingErrors(bool bail)
  {
    Directory.CreateDirectory(directory);
    var file = Path.Combine(directory, "dump.sql");
    var rows = Enumerable.Range(1, 300).Select(i => $"INSERT INTO t VALUES ({i}, '2020-02-29');");
    var script = """
        CREATE TABLE t (id INTEGER PRIMARY KEY, d DATE);
        CREATE TABLE seen (id INTEGER);
        CREATE TRIGGER remember AFTER INSERT ON t BEGIN INSERT INTO seen VALUES (new.id); END;
        BEGIN;
        """ + "\n" + string.Join("\n", rows) + "\n" + """
        INSERT INTO t VALUES (301, 'bad-date');
        INSERT INTO t VALUES (300, '2020-02-29');
        INSERT INTO t VALUES (302, '2020-03-01') RETURNING id;
        INSERT INTO t (d, id) VALUES ('2020-03-02', 303);
        INSERT INTO seen SELECT max(id) + 1 FROM t;
        COMMIT;
        SELECT count(*), max(d) FROM t;
        SELECT count(*), max(id) FROM seen;
        """;
    File.WriteAllText(file, script);
    string[] args = bail ? ["--memory", "--csv", "--no-header", "--bail"] : ["--memory", "--csv", "--no-header"];
    var result = Run(null, null, [.. args, "-f", file]);
    Assert.That(result, Is.EqualTo(Run(null, script, args)));
    Assert.That(result.Error, Does.Contain("bad-date"));
    Assert.That(result.Out, Is.EqualTo(bail ? "" : "302\n302,2020-03-02\n303,304\n"));
  }

  [TestCase(1)]
  [TestCase(4)]
  [TestCase(7)]
  [TestCase(32)]
  public void ScriptFilePreservesLineEndingsAndCanRewindAfterReadAhead(int bufferSize)
  {
    const string text = "abc\r\n\r\n短い\rxyz\n\nlong line 🎈 with no final newline";
    using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text));
    using var reader = new StreamReader(stream);
    var file = new ScriptFile(reader, bufferSize);
    using var expected = new StringReader(text);
    while (expected.ReadLine() is { } line)
      Assert.That(file.ReadLine()?.ToString(), Is.EqualTo(line));
    Assert.That(file.ReadLine(), Is.Null);
    Assert.That(file.Reposition(3), Is.EqualTo("短い"));
    Assert.That(file.ReadLine()?.ToString(), Is.EqualTo("xyz"));
  }

  [Test]
  public void InsertTemplateIsReleasedBeforeSchemaChanges()
  {
    Directory.CreateDirectory(directory);
    var file = Path.Combine(directory, "schema.sql");
    const string prefix = "INSERT INTO t VALUES (";
    File.WriteAllLines(file, new[] { "BEGIN;", "CREATE TABLE t(v INTEGER);" }
        .Concat(Enumerable.Repeat(prefix + "42);", 512))
        .Concat(["DROP TABLE t;", "CREATE TABLE t(v TEXT);"])
        .Concat(Enumerable.Repeat(prefix + "'new');", 256))
        .Concat(["COMMIT;", "SELECT count(*),min(v) FROM t;"]));
    var result = Run(null, null, "--memory", "--csv", "--no-header", "--bail", "-f", file);
    Assert.That(result.Error, Is.Empty);
    Assert.That(result.Out, Is.EqualTo("256,new\n"));
  }

  [Test]
  public void RepeatedInsertsPreserveTypesAndColumnOrderAcrossBatches()
  {
    Directory.CreateDirectory(directory);
    var file = Path.Combine(directory, "rows.sql");
    const string Prefix = "INSERT INTO \"my table\" (s,id,d,ts,n) VALUES (";
    var rows = Enumerable.Range(1, 520).Select(i => i % 2 == 0
        ? $"{Prefix}'it''s; café {i}',{i},' 2024-02-29 ','2024-02-29T12:34:56.123',1.25e2);"
        : $"{Prefix}NULL,{i},NULL,NULL,NULL);");
    var script = """
        CREATE TABLE "my table" (id INTEGER PRIMARY KEY, s TEXT, d DATE, ts TIMESTAMP, n REAL);
        BEGIN;
        """ + "\n" + string.Join("\n", rows) + "\n" + """
        COMMIT;
        SELECT id,s,d,ts,n FROM "my table" ORDER BY id;
        """;
    File.WriteAllText(file, script);
    string[] args = ["--memory", "--csv", "--no-header"];
    var result = Run(null, null, [.. args, "-f", file]);
    Assert.That(result, Is.EqualTo(Run(null, script, args)));
    Assert.That(result.Code, Is.Zero, result.Error);
    Assert.That(result.Out, Does.Contain("256,it's; café 256,2024-02-29").And.Contain("257,,,,\n"));
  }

  [Test]
  public void InsertBatchKeepsExactDecimalsAndLiteralSemantics()
  {
    Directory.CreateDirectory(directory);
    var file = Path.Combine(directory, "literals.sql");
    var rows = Enumerable.Range(1, 40).Select(i =>
        $"INSERT INTO t VALUES({i}, 123456789012345.6789, X'0AFF', '2024-06-01');");
    var script = """
        CREATE TABLE t (id INTEGER PRIMARY KEY, amount DECIMAL(20,4), b BLOB, d DATE);
        BEGIN;
        """ + "\n" + string.Join("\n", rows) + "\n" + """
        INSERT INTO t VALUES(0x29, 1.2345, X'00', NULL);
        INSERT INTO t (id,amount,b,d) VALUES(42, 0.1, NULL, '2024-06-02');
        COMMIT;
        SELECT id,amount,hex(b),d FROM t ORDER BY id;
        """;
    File.WriteAllText(file, script);
    string[] args = ["--memory", "--csv", "--no-header"];
    var result = Run(null, null, [.. args, "-f", file]);
    Assert.That(result, Is.EqualTo(Run(null, script, args)));
    Assert.That(result.Code, Is.Zero, result.Error);
    Assert.That(result.Out, Does.Contain("123456789012345.6789").And.Contain("41,1.2345,00,"));
  }

  [Test]
  public void SignedInsertBatchMatchesOrdinaryRoundingAndOverflowErrors()
  {
    Directory.CreateDirectory(directory);
    var file = Path.Combine(directory, "signed.sql");
    var rows = Enumerable.Range(1, 40).Select(i => $"INSERT INTO t VALUES(-{i}, -1.005, +.5e-2);");
    var script = """
        CREATE TABLE t(i INTEGER, d DECIMAL(5,2), r REAL);
        BEGIN;
        """ + "\n" + string.Join("\n", rows) + "\n" + """
        INSERT INTO t VALUES(-9223372036854775808, + 1.005, -1.25);
        INSERT INTO t VALUES(41, -999.995, 1);
        INSERT INTO t VALUES(+9223372036854775808, 1, 1);
        INSERT INTO t VALUES(-9223372036854775809, 1, 1);
        INSERT INTO t VALUES(+42, -1e90, 1);
        INSERT INTO t VALUES(43, -1.5 + 2, - -2);
        INSERT INTO t VALUES(44, -2.555, +3);
        COMMIT;
        SELECT i,d,r FROM t ORDER BY i;
        """;
    File.WriteAllText(file, script);
    string[] args = ["--memory", "--csv", "--no-header"];
    var result = Run(null, null, [.. args, "-f", file]);
    Assert.That(result, Is.EqualTo(Run(null, script, args)));
    Assert.That(result.Code, Is.EqualTo(1));
    Assert.That(result.Out, Does.Contain("-9223372036854775808,1.01,").And.Contain("-1,-1.01,").And.Contain("44,-2.56,"));
  }

  [Test]
  public void MixedInsertBatchFallsBackWithoutSkippingErrorsOrReplayingRows()
  {
    Directory.CreateDirectory(directory);
    var file = Path.Combine(directory, "mixed.sql");
    var rows = Enumerable.Range(1, 40).Select(i => $"INSERT INTO t VALUES({i},'2024-01-01');");
    var script = """
        CREATE TABLE t (id INTEGER PRIMARY KEY, d DATE);
        CREATE TABLE u (id INTEGER, d TEXT);
        BEGIN;
        """ + "\n" + string.Join("\n", rows) + "\n" + """
        INSERT INTO t VALUES(41,'2023-02-29');
        INSERT INTO t VALUES(42,'2024-01-02') RETURNING id;
        INSERT INTO t VALUES(43,'2024-01-03'),(44,'2024-01-04');
        INSERT INTO t VALUES(45+1,'2024-01-05');
        INSERT INTO t VALUES(47 '2024-01-06');
        INSERT INTO t VALUES(48,'2024-01-07');
        INSERT INTO t VALUES(48,'2024-01-08');
        INSERT INTO u VALUES(49,'not a date');
        INSERT INTO t VALUES(50,'2024-01-09');
        COMMIT;
        SELECT count(*), max(id), max(d) FROM t;
        SELECT * FROM u;
        """;
    File.WriteAllText(file, script);
    string[] args = ["--memory", "--csv", "--no-header"];
    var result = Run(null, null, [.. args, "-f", file]);
    Assert.That(result, Is.EqualTo(Run(null, script, args)));
    Assert.That(result.Error, Does.Contain("2023-02-29").And.Contain("Syntax error").And.Contain("UNIQUE constraint failed"));
    Assert.That(result.Out, Is.EqualTo("42\n46,50,2024-01-09\n49,not a date\n"));
  }

  [Test]
  public void ReadOnlyRefusesWrites()
  {
    Run(directory, null, "-c", "CREATE TABLE t (x INTEGER); INSERT INTO t VALUES (1);");
    var result = Run(directory, null, "-r", "--csv", "--no-header", "DELETE FROM t", "SELECT count(*) FROM t");
    Assert.That(result.Error, Does.Contain("attempt to write a readonly database"));
    Assert.That(result.Out, Is.EqualTo("1\n"));
  }

  [Test]
  public void DumpPreservesControlCharactersAsSingleLineInserts()
  {
    var dump = Run(null, null, "--memory", "--bail", "-c",
        "CREATE TABLE t(s NVARCHAR2); INSERT INTO t VALUES('A'||char(10)||char(9)||char(92)||char(39)||'🎈');",
        "-c", ".dump");
    Assert.That(dump.Error, Is.Empty);
    Assert.That(dump.Out, Does.Contain(@"unistr('A\u000a\u0009\\''🎈')"));
    var result = Run(null, dump.Out + "SELECT hex(s) FROM t;\n", "--memory", "--bail", "--csv", "--no-header");
    Assert.That(result.Error, Is.Empty);
    Assert.That(result.Out, Is.EqualTo("410A095C27F09F8E88\n"));
  }

  [Test]
  public void DumpMakesMixedNumberMappingsSelfContainedAfterReopening()
  {
    var create = Run(directory, null, "--bail", "-c", """
        PRAGMA number_type = INTEGER;
        CREATE TABLE t(id NUMBER, "number" NUMBER /* NUMBER */, PRIMARY KEY(id));
        PRAGMA number_type = REAL;
        ALTER TABLE t ADD COLUMN ratio NUMBER;
        PRAGMA number_type = DECIMAL;
        ALTER TABLE t ADD COLUMN amount NUMBER;
        INSERT INTO t VALUES (1, 123, 2.5, 1.25);
        """);
    Assert.That(create.Error, Is.Empty);
    var dump = Run(directory, null, "-r", "--bail", "-c", ".dump");
    Assert.That(dump.Error, Is.Empty);
    Assert.That(dump.Out, Does.Contain("id INT, \"number\" INTEGER").And.Contain("ratio REAL, amount DECIMAL")
        .And.Contain("/* NUMBER */").And.Not.Contain("number_type"));
    var reload = Run(null, dump.Out + """
        PRAGMA number_type;
        SELECT id, "number", typeof("number"), ratio, typeof(ratio), amount, typeof(amount) FROM t;
        """, "--memory", "--bail", "-m", "list", "--no-header");
    Assert.That(reload.Error, Is.Empty);
    Assert.That(reload.Out, Is.EqualTo("DEFAULT\n1|123|integer|2.5|real|1.25|decimal\n"));
  }

  [Test]
  public void DumpPreservesDeletedIdsForPopulatedAndEmptyTables()
  {
    var dump = Run(null, null, "--memory", "--bail", "-c", """
        CREATE TABLE t(id INTEGER PRIMARY KEY AUTOINCREMENT);
        INSERT INTO t VALUES(1),(900);
        DELETE FROM t WHERE id=900;
        CREATE TABLE "O'Brien"(id INTEGER PRIMARY KEY AUTOINCREMENT);
        INSERT INTO "O'Brien" VALUES(99);
        DELETE FROM "O'Brien";
        CREATE TABLE ordinary(id INTEGER PRIMARY KEY);
        """, "-c", ".dump");
    Assert.That(dump.Error, Is.Empty);
    Assert.That(dump.Out, Does.Contain("INSERT INTO sqlite_sequence VALUES('t',900);")
        .And.Contain("INSERT INTO sqlite_sequence VALUES('O''Brien',99);")
        .And.Not.Contain("VALUES('ordinary',"));
    var result = Run(null, dump.Out + """
        INSERT INTO t DEFAULT VALUES RETURNING id;
        INSERT INTO "O'Brien" DEFAULT VALUES RETURNING id;
        """, "--memory", "--bail", "--csv", "--no-header");
    Assert.That(result.Error, Is.Empty);
    Assert.That(result.Out, Is.EqualTo("901\n100\n"));
  }

  [Test]
  public void ReadOnlyDumpAfterReopeningUsesThePersistedSequence()
  {
    var create = Run(directory, null, "--bail", "-c", """
        CREATE TABLE t(id INTEGER PRIMARY KEY AUTOINCREMENT);
        INSERT INTO t DEFAULT VALUES;
        DELETE FROM t;
        """);
    Assert.That(create.Error, Is.Empty);
    var dump = Run(directory, null, "-r", "--bail", "-c", ".dump");
    Assert.That(dump.Error, Is.Empty);
    const string next = "INSERT INTO t DEFAULT VALUES RETURNING id;";
    var copy = Run(null, dump.Out + next, "--memory", "--bail", "--csv", "--no-header");
    var source = Run(directory, null, "--bail", "--csv", "--no-header", next);
    Assert.That(copy.Error, Is.Empty);
    Assert.That(source.Error, Is.Empty);
    Assert.That(long.Parse(source.Out), Is.GreaterThan(1));
    Assert.That(copy.Out, Is.EqualTo(source.Out));
  }

  [Test]
  public void PartialDumpLeavesOtherSequencesAlone()
  {
    var dump = Run(null, null, "--memory", "--bail", "-c", """
        CREATE TABLE t(id INTEGER PRIMARY KEY AUTOINCREMENT);
        CREATE TABLE other(id INTEGER PRIMARY KEY AUTOINCREMENT);
        INSERT INTO other VALUES(1000);
        BEGIN;
        DELETE FROM sqlite_sequence;
        INSERT INTO sqlite_sequence VALUES('t',77);
        COMMIT;
        """, "-c", ".dump T");
    Assert.That(dump.Error, Is.Empty);
    Assert.That(dump.Out, Does.Contain("DELETE FROM sqlite_sequence WHERE name = 't';")
        .And.Not.Contain("DELETE FROM sqlite_sequence;").And.Not.Contain("other"));
    var result = Run(null, "CREATE TABLE other(id INTEGER PRIMARY KEY AUTOINCREMENT); INSERT INTO other VALUES(41);\n" +
        dump.Out + "INSERT INTO t DEFAULT VALUES RETURNING id; INSERT INTO other DEFAULT VALUES RETURNING id;",
        "--memory", "--bail", "--csv", "--no-header");
    Assert.That(result.Error, Is.Empty);
    Assert.That(result.Out, Is.EqualTo("78\n42\n"));
  }

  [Test]
  public void DumpRebuildsTheDatabase()
  {
    var setup = Run(directory, null, "--bail", "-c", """
        CREATE TABLE p (id INTEGER PRIMARY KEY, name TEXT NOT NULL, g INTEGER GENERATED ALWAYS AS (id * 10) STORED);
        CREATE TABLE c (id INTEGER PRIMARY KEY, p_id INTEGER REFERENCES p(id), amount DECIMAL(10,2), at TIMESTAMP);
        INSERT INTO p (id, name) VALUES (2, 'it''s'), (3, 'line
        two');
        INSERT INTO c VALUES (1, 2, 9.99, '2024-01-01 10:00:00.0000001');
        CREATE INDEX c_p ON c(p_id);
        CREATE VIEW totals AS SELECT p_id, sum(amount) AS total FROM c GROUP BY p_id;
        """);
    Assert.That(setup.Error, Is.Empty);
    var dump = Run(directory, null, "-c", ".dump").Out;
    Assert.That(dump, Does.Contain("PRAGMA foreign_keys = OFF;").And.Contain("INSERT INTO p (id, name) VALUES (2, 'it''s');"));
    Assert.That(dump, Does.Contain("'2024-01-01 10:00:00.0000001'"));
    Assert.That(dump, Does.Not.Contain("sqlite_sequence"));

    var copy = directory + "-copy";
    try
    {
      var reload = Run(copy, dump);
      Assert.That(reload.Error, Is.Empty);
      Assert.That(Run(copy, null, "--csv", "--no-header", "SELECT at FROM c").Out,
          Is.EqualTo("2024-01-01 10:00:00.0000001\n"));
      const string Query = "SELECT p.id, p.name, p.g, c.amount, c.at, t.total FROM p LEFT JOIN c ON c.p_id = p.id LEFT JOIN totals t ON t.p_id = p.id ORDER BY p.id";
      Assert.That(Run(copy, null, "--json", Query).Out, Is.EqualTo(Run(directory, null, "--json", Query).Out));
      Assert.That(Run(copy, null, "-c", ".dump").Out.Split('\n').Skip(1), Is.EqualTo(dump.Split('\n').Skip(1)));
    }
    finally
    {
      if (Directory.Exists(copy))
        Directory.Delete(copy, true);
    }
  }

  [Test]
  public void PrintsTablesThatFitNoTerminal()
  {
    var result = Run(null, null, "--memory", "SELECT 1 AS id, 'Ada' AS name, NULL AS missing");
    Assert.That(result.Out, Is.EqualTo("""
        ╭─────────┬──────┬─────────╮
        │      id │ name │ missing │
        │ integer │ text │ null    │
        ├─────────┼──────┼─────────┤
        │       1 │ Ada  │ NULL    │
        ╰─────────┴──────┴─────────╯

        """));
  }

  [Test]
  public void PrintsQueryPlansAsTrees()
  {
    var result = Run(null, null, "--memory", "-c", "CREATE TABLE t (a INTEGER, b TEXT); CREATE INDEX t_a ON t(a);", "-c", "EXPLAIN QUERY PLAN SELECT b FROM t WHERE a = 1");
    Assert.That(result.Out, Does.StartWith("QUERY PLAN\n└── "));
    Assert.That(result.Out, Does.Contain("t_a"));
  }

  [Test]
  public void RefusesADirectoryThatHoldsOtherFiles()
  {
    Directory.CreateDirectory(directory);
    File.WriteAllText(Path.Combine(directory, "notes.txt"), "mine");
    var e = Assert.Throws<ShellException>(() => Run(directory, null, "SELECT 1"));
    Assert.That(e.Message, Does.Contain("not empty"));
    Assert.That(Directory.GetFileSystemEntries(directory), Has.Length.EqualTo(1));
  }

  [Test]
  public void MemoryStatsIsOptInAndKeepsTheDatabaseOnDisk()
  {
    Assert.That(Arguments.Parse(["./shop"], out _).MemoryStats, Is.False);
    var options = Arguments.Parse(["--memory-stats", "./shop", "-f", "dump.sql"], out _);
    Assert.That(options.MemoryStats, Is.True);
    Assert.That(options.Directory, Is.EqualTo("./shop"));
    Assert.That(options.Scripts, Is.EqualTo(new[] { (true, "dump.sql") }));
  }

  [Test]
  public void TakesSqlForADirectoryOnlyWhenItIsOne()
  {
    var e = Assert.Throws<ShellException>(() => Arguments.Parse(["SELECT 1 + 1"], out _));
    Assert.That(e.Message, Does.Contain("--memory"));
    var options = Arguments.Parse(["./shop", "SELECT 1", "-m", "json"], out _);
    Assert.That(options.Directory, Is.EqualTo("./shop"));
    Assert.That(options.Scripts, Is.EqualTo(new[] { (false, "SELECT 1") }));
    Assert.That(options.Mode, Is.EqualTo(OutputMode.Json));
    Assert.That(Arguments.Parse([":memory:", "SELECT 1"], out _).Directory, Is.Null);
  }

  [TestCase(new[] { "CREATE", "UNIQUE", "INDEX" }, 0, "Index created")]
  [TestCase(new[] { "DROP", "VIEW" }, 0, "View dropped")]
  [TestCase(new[] { "INSERT", "INTO" }, 1, "1 row inserted")]
  [TestCase(new[] { "DELETE", "FROM" }, 1234, "1,234 rows deleted")]
  [TestCase(new[] { "ROLLBACK", "TO" }, 0, "Rolled back to the savepoint")]
  [TestCase(new[] { "CREATE", "DATABASE", "IF", "NOT", "EXISTS" }, 0, "Database created")]
  [TestCase(new[] { "DROP", "USER", "IF" }, 0, "User dropped")]
  [TestCase(new[] { "ALTER", "USER", "ADA" }, 0, "User altered")]
  [TestCase(new[] { "GRANT", "READ" }, 0, "Role granted")]
  [TestCase(new[] { "REVOKE", "ON" }, 0, "Role revoked")]
  [TestCase(new[] { "KILL", "SESSION" }, 0, "Session ended")]
  public void DescribesStatementsThatReturnNoRows(string[] words, long changes, string message) =>
      Assert.That(Shell.Describe([.. words], changes), Is.EqualTo(message));

  [TestCase("users", "%ser%", true)]
  [TestCase("users", "u*", true)]
  [TestCase("users", "user_", true)]
  [TestCase("users", "ser", true)]
  [TestCase("users", "x%", false)]
  public void MatchesPatterns(string name, string pattern, bool matches) =>
      Assert.That(Shell.Matches(name, pattern), Is.EqualTo(matches));

  [Test]
  public void SplitsCommandArgumentsWithQuotes() =>
      Assert.That(Shell.SplitArguments(".import \"my file.csv\" 'my table'"), Is.EqualTo(new[] { ".import", "my file.csv", "my table" }));

  [Test]
  public void SuggestsCloseNames()
  {
    Assert.That(Shell.Closest("nmae", ["id", "name", "email"]), Is.EqualTo("name"));
    Assert.That(Shell.Closest("custmers", ["customers", "orders"]), Is.EqualTo("customers"));
    Assert.That(Shell.Closest("zzz", ["customers", "orders"]), Is.Null);
  }

  [Test]
  public void InfoShowsTheEngineAndTheDialect()
  {
    var result = Run(null, ".info\n", "--memory");
    Assert.That(result.Out, Does.Match(@"(?m)^Engine\s+ZoneTree\.Sql \S+ on ZoneTree$"));
    Assert.That(result.Out, Does.Match(@"(?m)^Dialect\s+SQLite SQL with strict types$"));
  }

  [Test]
  public void TheTimerStartsOnAndInfoShowsIt()
  {
    Assert.That(Run(null, ".info\n", "--memory").Out, Does.Match(@"Output\s+.* timer on\n"));
    // `.timer` alone reports the state and keeps it; `.timer on` and `.timer off` change it.
    var result = Run(null, ".timer\n.info\n.timer off\n.timer\n.info\n.timer on\n.info\n", "--memory");
    var states = System.Text.RegularExpressions.Regex.Matches(result.Out, @"Output\s+.* timer (on|off)\n")
        .Select(m => m.Groups[1].Value);
    Assert.That(states, Is.EqualTo(new[] { "on", "off", "on" }));
  }
}
