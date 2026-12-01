using ZoneTree.Sql.Cli;

namespace ZoneTree.Sql.Cli.Tests;

public class SqlScannerTests
{
  static List<string> Statements(string text) =>
      SqlScanner.Analyze(text).Statements.Select(s => text[s.Start..s.End].Trim()).ToList();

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

  [TestCase("SELECT * FROM t", false)]
  [TestCase("  explain delete from t", false)]
  [TestCase("PRAGMA table_info(t)", false)]
  [TestCase("PRAGMA user_version = 3", true)]
  [TestCase("WITH x AS (SELECT 1) SELECT * FROM x", false)]
  [TestCase("WITH x AS (SELECT 1) DELETE FROM t WHERE id IN x", true)]
  [TestCase("WITH x AS (DELETE FROM t RETURNING *) SELECT 1", false)]
  [TestCase("VACUUM INTO '/tmp/copy'", false)]
  [TestCase("VACUUM", true)]
  [TestCase("insert into t values (1)", true)]
  [TestCase("CREATE TABLE t (x INTEGER)", true)]
  [TestCase("ANALYZE", true)]
  public void RecognizesWrites(string sql, bool write) => Assert.That(SqlScanner.IsWrite(sql), Is.EqualTo(write));

  [Test]
  public void FindsGeneratedColumns()
  {
    var sql = "CREATE TABLE t (a INTEGER, \"b c\" INTEGER GENERATED ALWAYS AS (a * 2) STORED, d INTEGER AS (a + 1), " +
        "e TEXT DEFAULT (CAST(1 AS TEXT)), CONSTRAINT k CHECK (a > 0), PRIMARY KEY (a))";
    Assert.That(SqlScanner.GeneratedColumns(sql), Is.EquivalentTo(new[] { "b c", "d" }));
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
