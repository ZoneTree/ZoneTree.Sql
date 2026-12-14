using ZoneTree.Sql.Cli;

namespace ZoneTree.Sql.Cli.Tests;

public class SqlScannerTests
{
  static List<string> Statements(string text) =>
      SqlScanner.Analyze(text).Statements.Select(s => text[s.Start..s.End].Trim()).ToList();

  [TestCase("INSERT INTO t VALUES (1, 'a;''b');", true)]
  [TestCase("INSERT INTO [t;1] VALUES (-1, 3/2, -1.0e-5);", true)]
  [TestCase("insert into \"t;1\" values (2, '/*;*/');", true)]
  [TestCase("INSERT INTO t VALUES (1); SELECT 2;", false)]
  [TestCase("INSERT INTO t VALUES ('still open;", false)]
  [TestCase("INSERT INTO t VALUES (3) /* open;", false)]
  [TestCase("INSERT INTO t VALUES (4) -- ;", false)]
  [TestCase("INSERT INTO t VALUES (5)", false)]
  public void RecognizesOnlyCompleteInsertLines(string sql, bool expected) =>
      Assert.That(SqlScanner.IsInsertLine(sql, out _), Is.EqualTo(expected));

  [TestCase("INSERT INTO t VALUES (1)ReTuRnInG id;", true)]
  [TestCase("INSERT INTO t VALUES (';''RETURNING'),('a') RETURNING*;", true)]
  [TestCase("INSERT INTO t VALUES (';''RETURNING', 'returning');", false)]
  [TestCase("INSERT INTO [returning] (\"returning\", `RETURNING`) VALUES (1, 2);", false)]
  [TestCase("INSERT INTO returning_ids (xreturning, returning2) VALUES (1, 2);", false)]
  [TestCase("INSERT INTO t SELECT ?1RETURNING id;", true)]
  [TestCase("INSERT INTO t VALUES (:returning, @returning, $returning);", false)]
  public void FindsReturningOnlyAsASeparateToken(string sql, bool expected)
  {
    Assert.That(SqlScanner.IsInsertLine(sql, out var returning), Is.True);
    Assert.That(returning, Is.EqualTo(expected));
  }

  [Test]
  public void SplitsOnSemicolonsOutsideStringsAndComments()
  {
    // Comments between statements belong to neither.
    var text = "SELECT 'a;b'; -- c;d\nSELECT \"x;y\" FROM t; /* ; */ SELECT [z;] ;";
    Assert.That(Statements(text), Is.EqualTo(new[] { "SELECT 'a;b'", "SELECT \"x;y\" FROM t", "SELECT [z;]" }));
    Assert.That(SqlScanner.Analyze(text).IsComplete, Is.True);
  }

  [Test]
  public void KeepsTriggerBodiesWhole()
  {
    var trigger = "CREATE TEMP TRIGGER t AFTER INSERT ON a BEGIN UPDATE b SET x = CASE WHEN 1 THEN 2 END; DELETE FROM c; END";
    var text = trigger + "; SELECT 1;";
    Assert.That(Statements(text), Is.EqualTo(new[] { trigger, "SELECT 1" }));
  }

  [Test]
  public void TriggerIsIncompleteUntilItsEnd()
  {
    Assert.That(SqlScanner.Analyze("CREATE TRIGGER t AFTER INSERT ON a BEGIN DELETE FROM c;").IsComplete, Is.False);
    Assert.That(SqlScanner.Analyze("CREATE TRIGGER t AFTER INSERT ON a BEGIN DELETE FROM c; END;").IsComplete, Is.True);
  }

  [TestCase("CREATE TEMP\nTRIGGER t AFTER INSERT ON a BEGIN\nUPDATE b SET x = CASE\nWHEN 1 THEN 2 END;\nDELETE FROM c;\nEND; SELECT 1;")]
  [TestCase("SELECT 'a;\n''b;\n\nc'; /* ;\n.foo\n*/ SELECT 2")]
  [TestCase("SELECT [a;\nb], `c;\n``d`, \"e;\n\"\"f\", X'AB\nCD';")]
  [TestCase("SELECT 1; -- ;\n SELECT 2; /* open\n;")]
  [TestCase("SELECT 1; SELECT 'open;\n'';")]
  [TestCase("/* a;\n*/\nSELECT 1; SELECT\n 2; SELECT 3")]
  public void LineScanningMatchesTheWholeScript(string text)
  {
    var script = new SqlScript();
    var tokens = new List<SqlToken>();
    var offset = 0;
    foreach (var line in text.Split('\n'))
    {
      script.Append(line, offset, tokens);
      offset += line.Length;
      var prefix = SqlScanner.Analyze(text[..offset]);
      Assert.That(script.HasIncompleteTail, Is.EqualTo(prefix.HasIncompleteTail));
      Assert.That(script.HasUnterminatedToken, Is.EqualTo(prefix.HasUnterminatedToken));
      ++offset;
    }
    script.Finish(text.Length);
    Assert.That(script.Statements, Is.EqualTo(SqlScanner.Analyze(text).Statements));
  }

  [TestCase("SELECT 1", false)]
  [TestCase("SELECT 1;", true)]
  [TestCase("SELECT 1; SELECT", false)]
  [TestCase("SELECT 'it''s;", false)]
  [TestCase("SELECT 1; /* open", false)]
  [TestCase("SELECT 1; -- trailing", true)]
  [TestCase("", true)]
  [TestCase("  -- only a comment\n", true)]
  [TestCase("BEGIN;", true)]
  public void TellsWhetherInputIsComplete(string text, bool complete) =>
      Assert.That(SqlScanner.Analyze(text).IsComplete, Is.EqualTo(complete));

  [Test]
  public void LeadingWordsStopAtPunctuation() =>
      Assert.That(SqlScanner.LeadingWords("  create unique index i on t(x)", 6), Is.EqualTo(new[] { "CREATE", "UNIQUE", "INDEX", "I", "ON", "T" }));

  [Test]
  public void DumpsPreviouslyStoredNumberColumnsAsDecimals()
  {
    const string sql = "CREATE TABLE t(number nUmBeR, x NUMBER(6), y TEXT DEFAULT 'NUMBER', CHECK(number > 0))";
    Assert.That(SqlScanner.DumpTableSql(sql),
        Is.EqualTo("CREATE TABLE t(number DECIMAL, x NUMBER(6), y TEXT DEFAULT 'NUMBER', CHECK(number > 0))"));
  }

  [Test]
  public void FindsGeneratedColumns()
  {
    var sql = "CREATE TABLE t (a INTEGER, \"b c\" INTEGER GENERATED ALWAYS AS (a * 2) STORED, d INTEGER AS (a + 1), " +
        "e TEXT DEFAULT (CAST(1 AS TEXT)), CONSTRAINT k CHECK (a > 0), PRIMARY KEY (a))";
    Assert.That(SqlScanner.GeneratedColumns(sql), Is.EquivalentTo(new[] { "b c", "d" }));
  }

  [Test]
  public void RecognizesCompatibilityNamesWithoutChangingJoinKeywords()
  {
    const string sql = "SELECT IF(x, LEFT(v, 1), unistr(z)) FROM t LEFT JOIN u ON t.x = u.x";
    var theme = Theme.Colored;
    var styles = SqlScanner.Styles(sql, theme);
    Assert.That(styles[sql.IndexOf("IF", StringComparison.Ordinal)], Is.SameAs(theme.Function));
    Assert.That(styles[sql.IndexOf("LEFT(", StringComparison.Ordinal)], Is.SameAs(theme.Function));
    Assert.That(styles[sql.IndexOf("LEFT JOIN", StringComparison.Ordinal)], Is.SameAs(theme.Keyword));
    Assert.That(SqlScanner.Functions, Does.Contain("unistr_quote"));
  }

  [Test]
  public void HighlightsKeywordsFunctionsAndLiterals()
  {
    var theme = Theme.Colored;
    var text = "SELECT count(x), 'hi', 42, NULL FROM t -- note";
    var styles = SqlScanner.Styles(text, theme);
    Assert.Multiple(() =>
    {
      Assert.That(styles[0], Is.SameAs(theme.Keyword));
      Assert.That(styles[text.IndexOf("count", StringComparison.Ordinal)], Is.SameAs(theme.Function));
      Assert.That(styles[text.IndexOf("x", StringComparison.Ordinal)], Is.Null);
      Assert.That(styles[text.IndexOf("'hi'", StringComparison.Ordinal)], Is.SameAs(theme.String));
      Assert.That(styles[text.IndexOf("42", StringComparison.Ordinal)], Is.SameAs(theme.Number));
      Assert.That(styles[text.IndexOf("NULL", StringComparison.Ordinal)], Is.SameAs(theme.Constant));
      Assert.That(styles[text.IndexOf("--", StringComparison.Ordinal)], Is.SameAs(theme.Comment));
    });
    Assert.That(SqlScanner.Highlight(text, Theme.Plain), Is.EqualTo(text));
  }

  [TestCase("users", "users")]
  [TestCase("order", "\"order\"")]
  [TestCase("my table", "\"my table\"")]
  [TestCase("a\"b", "\"a\"\"b\"")]
  public void QuotesNamesOnlyWhenNeeded(string name, string quoted)
  {
    Assert.That(SqlScanner.QuoteName(name), Is.EqualTo(quoted));
    Assert.That(SqlScanner.Unquote(quoted), Is.EqualTo(name));
  }
}
