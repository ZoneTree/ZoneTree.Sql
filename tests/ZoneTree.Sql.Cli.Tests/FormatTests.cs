using ZoneTree.Sql.Cli;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Cli.Tests;

public class FormatTests
{
  [Test]
  public void LiteralsReadBackAsTheSameValues()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = database.OpenSession();
    session.Execute("CREATE TABLE t (i INTEGER, r REAL, b BOOLEAN, d DECIMAL(20,6), dt DATE, tm TIME, ts TIMESTAMP, u UUID, bl BLOB, tx TEXT)");
    session.Execute("INSERT INTO t VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?)",
        long.MinValue, 0.1, true, 123456789.123456m, new DateOnly(2024, 2, 29), new TimeOnly(23, 59, 59).Add(TimeSpan.FromTicks(1234567)),
        new DateTime(2024, 2, 29, 23, 59, 59).AddTicks(1), Guid.NewGuid(), new byte[] { 0, 255, 16 }, "it's \"quoted\"\nline 2 日本 🎉");
    session.Execute("INSERT INTO t VALUES (0, 1e300, FALSE, -0.000001, '0001-01-01', '00:00:00', '9999-12-31 23:59:59', NULL, X'', '')");
    session.Execute("INSERT INTO t (r) VALUES (?)", 3.0);
    session.Execute("CREATE TABLE copy AS SELECT * FROM t WHERE 0");

    using (var select = session.Prepare("SELECT * FROM t"))
    {
      var inserts = new List<string>();
      while (select.Step())
        inserts.Add("INSERT INTO copy VALUES (" + string.Join(", ", Enumerable.Range(0, select.ColumnCount).Select(c => ValueFormat.Literal(select.GetValue(c)))) + ")");
      foreach (var insert in inserts)
        session.Execute(insert);
    }
    var differences = session.ExecuteScalar(
        "SELECT count(*) FROM (SELECT * FROM t EXCEPT SELECT * FROM copy)");
    Assert.That(differences, Is.EqualTo(0L));
    Assert.That(session.ExecuteScalar("SELECT count(*) FROM copy"), Is.EqualTo(3L));
  }

  [Test]
  public void DisplaysValuesByType()
  {
    Assert.Multiple(() =>
    {
      Assert.That(ValueFormat.Display(SqlValue.Boolean(true), "NULL"), Is.EqualTo(new Cell("true", CellKind.Boolean)));
      Assert.That(ValueFormat.Display(SqlValue.Null, "∅"), Is.EqualTo(new Cell("∅", CellKind.Null)));
      Assert.That(ValueFormat.Display(SqlValue.Integer(-5), "NULL").Kind, Is.EqualTo(CellKind.Number));
      Assert.That(ValueFormat.Display(SqlValue.Blob(new byte[40]), "NULL").Text, Does.EndWith("(40 B)"));
    });
  }

  [TestCase("plain", ',', "plain")]
  [TestCase("a,b", ',', "\"a,b\"")]
  [TestCase("say \"hi\"", ',', "\"say \"\"hi\"\"\"")]
  [TestCase(" padded", ',', "\" padded\"")]
  [TestCase("two\nlines", ',', "\"two\nlines\"")]
  public void QuotesCsvFieldsOnlyWhenNeeded(string text, char separator, string expected) =>
      Assert.That(ValueFormat.Csv(text, separator), Is.EqualTo(expected));

  [Test]
  public void EscapesJsonStrings() =>
      Assert.That(ValueFormat.JsonString("a\"b\\c\nd\u0001"), Is.EqualTo("\"a\\\"b\\\\c\\nd\\u0001\""));

  [Test]
  public void MeasuresWideAndCombiningCharacters()
  {
    Assert.That(Terminal.DisplayWidth("abc"), Is.EqualTo(3));
    Assert.That(Terminal.DisplayWidth("日本"), Is.EqualTo(4));
    Assert.That(Terminal.DisplayWidth("🎉"), Is.EqualTo(2));
    Assert.That(Terminal.DisplayWidth("é"), Is.EqualTo(1));
  }

  [Test]
  public void TruncatesToAWidthWithAnEllipsis()
  {
    Assert.That(Terminal.Truncate("hello world", 8, "…"), Is.EqualTo("hello w…"));
    Assert.That(Terminal.Truncate("short", 8, "…"), Is.EqualTo("short"));
    // A wide character that does not fit leaves a column, which a space fills.
    Assert.That(Terminal.Truncate("日本語です", 6, "…"), Is.EqualTo("日本… "));
    Assert.That(Terminal.DisplayWidth(Terminal.Truncate("日本語です", 6, "…")), Is.EqualTo(6));
  }

  [Test]
  public void SingleLineMakesControlCharactersVisible() =>
      Assert.That(Terminal.SingleLine("a\nb\tc\r\u0001", unicode: true), Is.EqualTo("a↵b→c·"));

  static ResultColumn Column(string name) => new(name, "text", SqlType.Text);

  [Test]
  public void FitNarrowsTheWidestColumnsFirst()
  {
    var columns = new[] { Column("id"), Column("name"), Column("description") };
    var (visible, widths) = ResultPrinter.Fit(columns, [6, 10, 80], 50);
    Assert.That(visible, Is.EqualTo(new[] { 0, 1, 2 }));
    Assert.That(widths[0] + widths[1] + widths[2] + 3 * 3 + 1, Is.LessThanOrEqualTo(50));
    Assert.That(widths[0], Is.EqualTo(6));
    Assert.That(widths[1], Is.EqualTo(10));
  }

  [Test]
  public void FitHidesMiddleColumnsWhenEvenNarrowOnesDoNotFit()
  {
    var columns = Enumerable.Range(0, 12).Select(i => Column("column" + i)).ToArray();
    var natural = columns.Select(_ => 12).ToArray();
    var (visible, widths) = ResultPrinter.Fit(columns, natural, 60);
    Assert.That(visible, Does.Contain(0).And.Contain(11));
    Assert.That(visible.Count, Is.LessThan(12));
    // The hidden columns are one run, so one gap marks them.
    var gaps = visible.Zip(visible.Skip(1)).Count(p => p.Second != p.First + 1);
    Assert.That(gaps, Is.EqualTo(1));
    Assert.That(visible.Sum(c => widths[c]) + 3 * visible.Count + 1 + 4, Is.LessThanOrEqualTo(60));
  }

  [Test]
  public void FormatsDurationsAndCounts()
  {
    Assert.That(Terminal.FormatElapsed(TimeSpan.FromMilliseconds(0.42)), Is.EqualTo("0.42 ms"));
    Assert.That(Terminal.FormatElapsed(TimeSpan.FromMilliseconds(12.34)), Is.EqualTo("12.3 ms"));
    Assert.That(Terminal.FormatElapsed(TimeSpan.FromSeconds(1.5)), Is.EqualTo("1.50 s"));
    Assert.That(Terminal.FormatElapsed(TimeSpan.FromSeconds(125)), Is.EqualTo("2m 05s"));
    Assert.That(Terminal.Count(1, "row"), Is.EqualTo("1 row"));
    Assert.That(Terminal.Count(12345, "row"), Is.EqualTo("12,345 rows"));
    Assert.That(Terminal.Count(2, "index", "indexes"), Is.EqualTo("2 indexes"));
  }
}
