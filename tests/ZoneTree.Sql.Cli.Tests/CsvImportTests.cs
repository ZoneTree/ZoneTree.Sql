using ZoneTree.Sql.Cli;

namespace ZoneTree.Sql.Cli.Tests;

public class CsvImportTests
{
  static List<List<CsvField>> Read(string text, char separator = ',')
  {
    var reader = new CsvReader(new StringReader(text), separator);
    var records = new List<List<CsvField>>();
    var fields = new List<CsvField>();
    while (reader.Read(fields))
      records.Add([.. fields]);
    return records;
  }

  [Test]
  public void ReadsQuotedFieldsWithSeparatorsQuotesAndLineBreaks()
  {
    var records = Read("a,b,c\r\n\"x, y\",\"say \"\"hi\"\"\",\"one\ntwo\"\n\n1,,\"\"\n");
    Assert.That(records, Has.Count.EqualTo(3));
    Assert.That(records[1].Select(f => f.Text), Is.EqualTo(new[] { "x, y", "say \"hi\"", "one\ntwo" }));
    // An empty bare field is NULL, an empty quoted one an empty string.
    Assert.That(records[2].Select(f => f.IsNull), Is.EqualTo(new[] { false, true, false }));
  }

  [Test]
  public void TrailingSeparatorEndsWithAnEmptyField() =>
      Assert.That(Read("a,b,\n").Single().Select(f => f.Text), Is.EqualTo(new[] { "a", "b", "" }));

  [Test]
  public void UnterminatedQuoteIsAnError() =>
      Assert.Throws<FormatException>(() => Read("a,\"b\n"));

  [TestCase("data.csv", "a,b,c", ',')]
  [TestCase("data.csv", "a;b;c", ';')]
  [TestCase("data.txt", "a\tb\tc", '\t')]
  [TestCase("data.tsv", "a,b", '\t')]
  [TestCase("data.csv", "\"a;b\",c", ',')]
  public void SniffsTheSeparator(string path, string firstLine, char separator) =>
      Assert.That(CsvReader.Sniff(path, firstLine), Is.EqualTo(separator));

  [TestCase(new[] { "1", "-20", " 3 " }, "INTEGER")]
  [TestCase(new[] { "1", "2.5", "1e3" }, "REAL")]
  [TestCase(new[] { "02134", "10001" }, "TEXT")]
  [TestCase(new[] { "true", "FALSE" }, "BOOLEAN")]
  [TestCase(new[] { "2024-01-31", "1999-12-01" }, "DATE")]
  [TestCase(new[] { "2024-01-31 10:00:00", "2024-01-31T10:00:00.5" }, "TIMESTAMP")]
  [TestCase(new[] { "6f1c2c1e-3b8e-4a54-9d8a-0b6c3c1a2e11" }, "UUID")]
  [TestCase(new[] { "1", "x" }, "TEXT")]
  [TestCase(new[] { "NaN" }, "TEXT")]
  [TestCase(new string[0], "TEXT")]
  public void InfersTheNarrowestType(string[] values, string type)
  {
    var guess = new TypeGuess();
    foreach (var v in values)
      guess.Observe(v);
    Assert.That(guess.SqlType, Is.EqualTo(type));
  }

  [Test]
  public void NamesTablesAndColumns()
  {
    Assert.That(CsvImport.TableName("/data/trips-2024.csv"), Is.EqualTo("trips_2024"));
    Assert.That(CsvImport.TableName("2024.csv"), Is.EqualTo("t_2024"));
    Assert.That(CsvImport.ColumnNames(["id", "", "Name", "name"]), Is.EqualTo(new[] { "id", "column2", "Name", "name_2" }));
  }

  [Test]
  public void ImportsIntoANewTableWithInferredTypesAndIntoAnExistingOne()
  {
    var path = Path.Combine(Path.GetTempPath(), $"ztsql-import-{Guid.NewGuid():N}.csv");
    try
    {
      File.WriteAllText(path, "id,zip,score,born\n1,02134,1.5,2024-01-31\n2,,2,\n");
      using var database = ZoneTreeSqlDatabase.OpenInMemory();
      using var session = database.OpenSession();
      var shell = new EmbeddedSession(session);
      var schema = new SchemaCache(() => shell);
      var result = CsvImport.Run(shell, schema, path, "people", new ImportProgress());
      Assert.That(result.Rows, Is.EqualTo(2));
      Assert.That(result.CreatedSql, Is.EqualTo("CREATE TABLE people (id INTEGER, zip TEXT, score REAL, born DATE)"));
      Assert.That(session.ExecuteScalar("SELECT typeof(born) || ':' || zip FROM people WHERE id = 1"), Is.EqualTo("date:02134"));
      Assert.That(session.ExecuteScalar("SELECT count(*) FROM people WHERE zip IS NULL AND born IS NULL"), Is.EqualTo(1L));

      // Again into the table that now exists: the header is recognized and skipped.
      schema.Invalidate();
      result = CsvImport.Run(shell, schema, path, "people", new ImportProgress());
      Assert.That(result.CreatedSql, Is.Null);
      Assert.That(session.ExecuteScalar("SELECT count(*) FROM people"), Is.EqualTo(4L));
    }
    finally
    {
      File.Delete(path);
    }
  }

  [Test]
  public void FailedImportLeavesNothingBehind()
  {
    var path = Path.Combine(Path.GetTempPath(), $"ztsql-import-{Guid.NewGuid():N}.csv");
    try
    {
      File.WriteAllText(path, "a,b\n1,2\n3\n");
      using var database = ZoneTreeSqlDatabase.OpenInMemory();
      using var session = database.OpenSession();
      var shell = new EmbeddedSession(session);
      var e = Assert.Throws<ShellException>(() => CsvImport.Run(shell, new SchemaCache(() => shell), path, "t", new ImportProgress()));
      Assert.That(e.Message, Does.Contain("line 3"));
      Assert.That(session.InTransaction, Is.False);
      Assert.That(session.ExecuteScalar("SELECT count(*) FROM sqlite_schema WHERE name = 't'"), Is.EqualTo(0L));
    }
    finally
    {
      File.Delete(path);
    }
  }
}
