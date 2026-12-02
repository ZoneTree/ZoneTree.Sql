using System.Globalization;
using System.Text;

namespace ZoneTree.Sql.Cli;

/// <summary>A CSV field, and whether it was quoted: an empty quoted field is '', an empty bare one NULL.</summary>
readonly record struct CsvField(string Text, bool Quoted)
{
  public bool IsNull => Text.Length == 0 && !Quoted;
}

/// <summary>Reads RFC 4180 records: quoted fields may hold separators, quotes ("") and line breaks.</summary>
sealed class CsvReader
{
  readonly TextReader reader;

  readonly char separator;

  readonly StringBuilder field = new();

  int line = 1;

  /// <summary>The line the last record started on.</summary>
  public int RecordLine { get; private set; }

  public CsvReader(TextReader reader, char separator)
  {
    this.reader = reader;
    this.separator = separator;
  }

  /// <summary>Reads the next record into <paramref name="fields"/>; false at the end. Blank lines are skipped.</summary>
  public bool Read(List<CsvField> fields)
  {
    while (true)
    {
      fields.Clear();
      RecordLine = line;
      var c = reader.Read();
      if (c < 0)
        return false;
      if (c == '\n' || c == '\r')
      {
        if (c == '\r' && reader.Peek() == '\n')
          reader.Read();
        ++line;
        continue;
      }
      while (true)
      {
        field.Clear();
        var quoted = false;
        if (c == '"')
        {
          quoted = true;
          while (true)
          {
            c = reader.Read();
            if (c < 0)
              throw new FormatException($"line {RecordLine}: a quoted field does not end");
            if (c == '"')
            {
              if (reader.Peek() == '"')
              {
                reader.Read();
                field.Append('"');
                continue;
              }
              c = reader.Read();
              break;
            }
            if (c == '\n')
              ++line;
            field.Append((char)c);
          }
          // Text after the closing quote belongs to the field, as most readers keep it.
          while (c >= 0 && c != separator && c != '\n' && c != '\r')
          {
            field.Append((char)c);
            c = reader.Read();
          }
        }
        else
        {
          while (c >= 0 && c != separator && c != '\n' && c != '\r')
          {
            field.Append((char)c);
            c = reader.Read();
          }
        }
        fields.Add(new CsvField(field.ToString(), quoted));
        if (c == separator)
        {
          c = reader.Read();
          if (c < 0 || c == '\n' || c == '\r')
          {
            // A trailing separator ends with an empty field.
            fields.Add(new CsvField("", false));
          }
          else
          {
            continue;
          }
        }
        if (c == '\r' && reader.Peek() == '\n')
          reader.Read();
        if (c >= 0)
          ++line;
        return true;
      }
    }
  }

  /// <summary>
  /// The separator of a file: a tab for .tsv and .tab, otherwise whichever of , ; | and tab
  /// appears most in the first line outside quotes.
  /// </summary>
  public static char Sniff(string path, string firstLine)
  {
    var extension = Path.GetExtension(path).ToLowerInvariant();
    if (extension is ".tsv" or ".tab")
      return '\t';
    var counts = new Dictionary<char, int> { [','] = 0, ['\t'] = 0, [';'] = 0, ['|'] = 0 };
    var quoted = false;
    foreach (var c in firstLine ?? "")
    {
      if (c == '"')
        quoted = !quoted;
      else if (!quoted && counts.ContainsKey(c))
        ++counts[c];
    }
    var best = counts.MaxBy(p => p.Value);
    return best.Value == 0 ? ',' : best.Key;
  }
}

/// <summary>The narrowest type that holds every value seen in a column.</summary>
sealed class TypeGuess
{
  static readonly string[] TimestampFormats =
  [
    "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm:ss.FFFFFFF", "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-ddTHH:mm:ss.FFFFFFF",
    "yyyy-MM-dd HH:mm", "yyyy-MM-ddTHH:mm", "yyyy-MM-ddTHH:mm:ssZ", "yyyy-MM-ddTHH:mm:ss.FFFFFFFZ",
  ];

  bool integer = true, real = true, boolean = true, date = true, timestamp = true, uuid = true, any;

  public void Observe(string text)
  {
    any = true;
    if (integer && !IsInteger(text))
      integer = false;
    if (real && !IsReal(text))
      real = false;
    if (boolean && !(text.Equals("true", StringComparison.OrdinalIgnoreCase) || text.Equals("false", StringComparison.OrdinalIgnoreCase)))
      boolean = false;
    if (date && !DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
      date = false;
    if (timestamp && !TryTimestamp(text, out _))
      timestamp = false;
    if (uuid && !Guid.TryParseExact(text, "D", out _))
      uuid = false;
  }

  public string SqlType => !any ? "TEXT" : integer ? "INTEGER" : real ? "REAL" : boolean ? "BOOLEAN" : date ? "DATE" : timestamp ? "TIMESTAMP" : uuid ? "UUID" : "TEXT";

  /// <summary>A number with a leading zero, such as a zip code, stays text: as a number it would lose the zero.</summary>
  static bool HasLeadingZero(string text)
  {
    var t = text.Trim().TrimStart('-', '+');
    return t.Length > 1 && t[0] == '0' && char.IsAsciiDigit(t[1]);
  }

  static bool IsInteger(string text) =>
      long.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite, CultureInfo.InvariantCulture, out _) &&
      !HasLeadingZero(text);

  static bool IsReal(string text)
  {
    foreach (var c in text)
    {
      if (char.IsLetter(c) && c is not ('e' or 'E'))
        return false;
    }
    return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out _) && !HasLeadingZero(text);
  }

  public static bool TryTimestamp(string text, out DateTime value) =>
      DateTime.TryParseExact(text, TimestampFormats, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out value);

  /// <summary>A field as a parameter of a column of the given inferred type.</summary>
  public static object Parse(string text, string type) => type switch
  {
    "INTEGER" => long.Parse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite, CultureInfo.InvariantCulture),
    "REAL" => double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture),
    "BOOLEAN" => text.Equals("true", StringComparison.OrdinalIgnoreCase),
    "DATE" => DateOnly.ParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture),
    "TIMESTAMP" => TryTimestamp(text, out var t) ? t : text,
    "UUID" => Guid.ParseExact(text, "D"),
    _ => text,
  };
}

/// <summary>Where an import is, for its progress bar.</summary>
sealed class ImportProgress
{
  public volatile string Phase = "Reading";

  public long Rows;

  public long Bytes;

  public long TotalBytes;
}

sealed class ImportResult
{
  public long Rows { get; set; }

  public string Table { get; set; }

  /// <summary>The CREATE TABLE statement when the import made the table.</summary>
  public string CreatedSql { get; set; }

  public char Separator { get; set; }
}

/// <summary>
/// Loads a CSV or TSV file into a table in one transaction. A new table takes its column
/// names from the header and the narrowest type that holds each column's values; an
/// existing table takes the fields in column order, after a header if the file has one.
/// </summary>
static class CsvImport
{
  public static ImportResult Run(ZoneTreeSqlSession session, SchemaCache schema, string path, string table, ImportProgress progress,
      CancellationToken cancellation = default)
  {
    // Each row is its own short statement, which a session interrupt would miss: the import checks.
    void CheckCancellation(long records)
    {
      if ((records & 0x3FF) == 0 && cancellation.IsCancellationRequested)
        throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Interrupt, "interrupted");
    }
    if (!File.Exists(path))
      throw new ShellException($"no such file: {path}");
    string firstLine;
    using (var peek = new StreamReader(path, detectEncodingFromByteOrderMarks: true))
      firstLine = peek.ReadLine();
    if (firstLine == null)
      throw new ShellException($"{path} is empty");
    var separator = CsvReader.Sniff(path, firstLine);
    table ??= TableName(path);
    var existing = schema.Find(table);
    if (existing is { IsView: true })
      throw new ShellException($"{existing.Name} is a view; import into a table");
    progress.TotalBytes = new FileInfo(path).Length;
    var fields = new List<CsvField>();

    string[] types;
    string createSql = null;
    bool skipHeader;
    int columnCount;
    if (existing == null)
    {
      // First pass: the header names the columns and every value votes on their types.
      progress.Phase = "Scanning";
      using var stream = OpenTracked(path, progress);
      var csv = new CsvReader(stream, separator);
      csv.Read(fields);
      var names = ColumnNames(fields.Select(f => f.Text.Trim()).ToList());
      var guesses = names.Select(_ => new TypeGuess()).ToArray();
      long scanned = 0;
      while (csv.Read(fields))
      {
        CheckCancellation(++scanned);
        CheckWidth(fields, names.Count, csv.RecordLine);
        for (var c = 0; c < fields.Count; ++c)
        {
          if (!fields[c].IsNull)
            guesses[c].Observe(fields[c].Text);
        }
      }
      types = guesses.Select(g => g.SqlType).ToArray();
      columnCount = names.Count;
      createSql = $"CREATE TABLE {SqlScanner.QuoteName(table)} (" +
          string.Join(", ", names.Select((n, c) => SqlScanner.QuoteName(n) + " " + types[c])) + ")";
      skipHeader = true;
    }
    else
    {
      types = null;
      columnCount = existing.Columns.Count;
      // A first line that names the table's columns is a header.
      var header = new CsvReader(new StringReader(firstLine), separator);
      header.Read(fields);
      skipHeader = fields.Count == columnCount &&
          fields.Select(f => f.Text.Trim()).SequenceEqual(existing.Columns.Select(c => c.Name), StringComparer.OrdinalIgnoreCase);
    }

    progress.Phase = "Importing";
    var ownTransaction = !session.InTransaction;
    if (ownTransaction)
      session.BeginTransaction();
    long rows = 0;
    try
    {
      var name = SqlScanner.QuoteName(existing?.Name ?? table);
      if (createSql != null)
        session.Execute(createSql);
      using var insert = session.Prepare($"INSERT INTO {name} VALUES ({string.Join(", ", Enumerable.Repeat("?", columnCount))})");
      using var stream = OpenTracked(path, progress);
      var csv = new CsvReader(stream, separator);
      if (skipHeader)
        csv.Read(fields);
      while (csv.Read(fields))
      {
        CheckCancellation(rows + 1);
        CheckWidth(fields, columnCount, csv.RecordLine);
        for (var c = 0; c < columnCount; ++c)
        {
          var f = fields[c];
          if (f.IsNull)
            insert.BindNull(c + 1);
          else if (types != null)
            insert.Bind(c + 1, TypeGuess.Parse(f.Text, types[c]));
          else
            insert.Bind(c + 1, f.Text);
        }
        try
        {
          insert.Execute();
        }
        catch (ZoneTreeSqlException e)
        {
          throw new ShellException($"line {csv.RecordLine}: {e.Message}");
        }
        progress.Rows = ++rows;
      }
      if (ownTransaction)
        session.Commit();
    }
    catch
    {
      if (ownTransaction && session.InTransaction)
        session.Rollback();
      throw;
    }
    return new ImportResult { Rows = rows, Table = existing?.Name ?? table, CreatedSql = createSql, Separator = separator };
  }

  static void CheckWidth(List<CsvField> fields, int expected, int line)
  {
    if (fields.Count != expected)
      throw new ShellException($"line {line}: expected {Terminal.Count(expected, "field")}, found {fields.Count}");
  }

  static StreamReader OpenTracked(string path, ImportProgress progress) =>
      new(new TrackedStream(File.OpenRead(path), progress), detectEncodingFromByteOrderMarks: true);

  /// <summary>A table name from a file name: trips-2024.csv is trips_2024.</summary>
  public static string TableName(string path)
  {
    var stem = Path.GetFileNameWithoutExtension(path);
    var sb = new StringBuilder();
    foreach (var c in stem)
      sb.Append(char.IsLetterOrDigit(c) || c == '_' ? c : '_');
    var name = sb.ToString().Trim('_');
    if (name.Length == 0)
      return "imported";
    return char.IsAsciiDigit(name[0]) ? "t_" + name : name;
  }

  /// <summary>Column names from a header: blanks get a name, repeats a suffix.</summary>
  public static List<string> ColumnNames(List<string> header)
  {
    var names = new List<string>();
    var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    for (var c = 0; c < header.Count; ++c)
    {
      var name = header[c].Length == 0 ? $"column{c + 1}" : header[c];
      var unique = name;
      for (var n = 2; !used.Add(unique); ++n)
        unique = $"{name}_{n}";
      names.Add(unique);
    }
    return names;
  }

  sealed class TrackedStream(Stream inner, ImportProgress progress) : Stream
  {
    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => inner.Length;

    public override long Position
    {
      get => inner.Position;
      set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
      var n = inner.Read(buffer, offset, count);
      progress.Bytes = inner.Position;
      return n;
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
      if (disposing)
        inner.Dispose();
      base.Dispose(disposing);
    }
  }
}

/// <summary>An error of the shell itself, reported with its message only.</summary>
sealed class ShellException(string message) : Exception(message);
