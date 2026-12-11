using ZoneTree.Sql.Cli;

namespace ZoneTree.Sql.Cli.Tests;

public class LineEditorTests
{
  sealed class Host : ILineEditorHost
  {
    public Completion Completion { get; set; }

    public (string Text, int Width) Prompt() => ("> ", 2);

    public (string Text, int Width) ContinuationPrompt(int width) => ("| ", 2);

    public bool IsComplete(string input) => input.Trim().Length == 0 || input.TrimStart().StartsWith('.') || SqlScanner.Analyze(input).IsComplete;

    public string[] Styles(string input) => new string[input.Length];

    public Completion Complete(string input, int cursor) => Completion;
  }

  static readonly ConsoleKeyInfo Up = new('\0', ConsoleKey.UpArrow, false, false, false);

  static readonly ConsoleKeyInfo Down = new('\0', ConsoleKey.DownArrow, false, false, false);

  static readonly ConsoleKeyInfo Left = new('\0', ConsoleKey.LeftArrow, false, false, false);

  static readonly ConsoleKeyInfo Right = new('\0', ConsoleKey.RightArrow, false, false, false);

  static readonly ConsoleKeyInfo Enter = new('\r', ConsoleKey.Enter, false, false, false);

  static readonly ConsoleKeyInfo Tab = new('\t', ConsoleKey.Tab, false, false, false);

  static readonly ConsoleKeyInfo Backspace = new('\x7f', ConsoleKey.Backspace, false, false, false);

  static readonly ConsoleKeyInfo End = new('\0', ConsoleKey.End, false, false, false);

  static ConsoleKeyInfo Control(char letter) => new((char)(letter - 'A' + 1), ConsoleKey.A + (letter - 'A'), false, false, true);

  static IEnumerable<ConsoleKeyInfo> Type(string text) =>
      text.Select(c => new ConsoleKeyInfo(c, char.IsAsciiLetter(c) ? ConsoleKey.A + (char.ToUpperInvariant(c) - 'A') : 0, char.IsUpper(c), false, false));

  /// <summary>Reads inputs from keys until they run out; the editor sees the end as Ctrl+D.</summary>
  static List<string> Read(History history, Host host, params IEnumerable<ConsoleKeyInfo>[] keys)
  {
    var queue = new Queue<ConsoleKeyInfo>(keys.SelectMany(k => k));
    var output = new StringWriter();
    var editor = new LineEditor(host, history, output, Theme.Plain, Glyphs.Unicode,
        () => queue.Count > 0 ? queue.Dequeue() : Control('D'), () => false, () => 80);
    var inputs = new List<string>();
    while (true)
    {
      var input = editor.ReadInput();
      if (input == null)
        return inputs;
      inputs.Add(input);
      history.Add(input);
    }
  }

  [Test]
  public void EnterRunsCompleteStatementsAndContinuesOthers()
  {
    var inputs = Read(History.InMemory(), new Host(), Type("SELECT 1"), [Enter], Type("FROM t;"), [Enter], Type(".tables"), [Enter]);
    Assert.That(inputs, Is.EqualTo(new[] { "SELECT 1\nFROM t;", ".tables" }));
  }

  [Test]
  public void EditsInTheMiddleOfTheLine()
  {
    var inputs = Read(History.InMemory(), new Host(), Type("SELECT 2;"), [Left, Backspace], Type("1"), [Control('A')], Type("  "), [Enter]);
    Assert.That(inputs, Is.EqualTo(new[] { "  SELECT 1;" }));
  }

  [Test]
  public void ControlCCancelsAndControlWDeletesAWord()
  {
    var inputs = Read(History.InMemory(), new Host(), Type("SELECT oops"), [Control('C')], Type("SELECT bad word"), [Control('W'), Control('W')], Type("1;"), [Enter]);
    Assert.That(inputs, Is.EqualTo(new[] { "", "SELECT 1;" }));
  }

  [Test]
  public void UpAndDownWalkTheHistoryByPrefix()
  {
    var history = History.InMemory();
    history.Add("SELECT 1;");
    history.Add("PRAGMA foreign_keys;");
    history.Add("SELECT 2;");
    Assert.That(Read(history, new Host(), [Up, Up], [Enter]), Is.EqualTo(new[] { "PRAGMA foreign_keys;" }));
    Assert.That(Read(history, new Host(), Type("SEL"), [Up, Up], [Enter]), Is.EqualTo(new[] { "SELECT 1;" }));
    Assert.That(Read(history, new Host(), Type("SEL"), [Up, Down], Type("ECT 3;"), [Enter]), Is.EqualTo(new[] { "SELECT 3;" }));
  }

  [Test]
  public void UpMovesBetweenLinesBeforeTheHistory()
  {
    var inputs = Read(History.InMemory(), new Host(), Type("SELECT"), [Enter], Type("1;"), [Up, End], Type(" x,"), [Enter]);
    Assert.That(inputs, Is.EqualTo(new[] { "SELECT x,\n1;" }));
  }

  [Test]
  public void RightTakesTheSuggestion()
  {
    var history = History.InMemory();
    history.Add("SELECT * FROM customers;");
    Assert.That(Read(history, new Host(), Type("SELECT *"), [Right, Enter]), Is.EqualTo(new[] { "SELECT * FROM customers;" }));
  }

  [Test]
  public void ControlRSearchesTheHistory()
  {
    var history = History.InMemory();
    history.Add("SELECT name FROM users;");
    history.Add("DELETE FROM logs;");
    history.Add("SELECT count(*) FROM users;");
    // Enter takes the match into the editor; the second Enter runs it.
    var inputs = Read(history, new Host(), [Control('R')], Type("name"), [Enter, Enter]);
    Assert.That(inputs, Is.EqualTo(new[] { "SELECT name FROM users;" }));
    // Ctrl+R again finds the next older match.
    inputs = Read(history, new Host(), [Control('R')], Type("users"), [Control('R'), Enter, Enter]);
    Assert.That(inputs, Is.EqualTo(new[] { "SELECT count(*) FROM users;" }));
  }

  [Test]
  public void TabCompletesASingleCandidateAndCommonPrefixes()
  {
    var host = new Host();
    host.Completion = new Completion { Start = 14, End = 18 };
    host.Completion.Candidates.Add(new Candidate("customers", CandidateKind.Table));
    var inputs = Read(History.InMemory(), host, Type("SELECT * FROM cust"), [Tab], Type(";"), [Enter]);
    Assert.That(inputs, Is.EqualTo(new[] { "SELECT * FROM customers ;" }));

    host.Completion = new Completion { Start = 0, End = 2 };
    host.Completion.Candidates.Add(new Candidate(".tables", CandidateKind.Command));
    host.Completion.Candidates.Add(new Candidate(".tablespace", CandidateKind.Command));
    inputs = Read(History.InMemory(), host, Type(".t"), [Tab, Enter]);
    Assert.That(inputs, Is.EqualTo(new[] { ".tables" }));
  }

  [Test]
  public void CompleterKnowsTablesColumnsAndAliases()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = database.OpenSession();
    session.Execute("CREATE TABLE customers (id INTEGER PRIMARY KEY, name TEXT, nickname TEXT); CREATE VIEW vips AS SELECT name FROM customers;");
    var shell = new EmbeddedSession(session);
    var completer = new Completer(new SchemaCache(() => shell));
    List<string> Complete(string input) => completer.Complete(input, input.Length)?.Candidates.Select(c => c.Text).ToList() ?? [];
    Assert.Multiple(() =>
    {
      Assert.That(Complete("SELECT * FROM c"), Is.EqualTo(new[] { "customers" }));
      Assert.That(Complete("SELECT * FROM "), Is.EquivalentTo(new[] { "customers", "vips" }));
      Assert.That(Complete("SELECT c.n FROM customers c"[..10]), Is.Empty);
      Assert.That(completer.Complete("SELECT c.n FROM customers c", 10).Candidates.Select(c => c.Text), Is.EqualTo(new[] { "name", "nickname" }));
      Assert.That(Complete("SELECT nam"), Is.EqualTo(new[] { "name" }));
      Assert.That(Complete("sel"), Is.EqualTo(new[] { "select" }));
      Assert.That(Complete("SELECT 'cust"), Is.Empty);
      Assert.That(Complete(".desc"), Is.EqualTo(new[] { ".describe" }));
      Assert.That(Complete(".describe v"), Is.EqualTo(new[] { "vips" }));
      Assert.That(Complete(".mode js"), Is.EqualTo(new[] { "json", "jsonl" }));
    });
  }

  [Test]
  public void HistoryKeepsMultiLineEntriesAcrossSessions()
  {
    var path = Path.Combine(Path.GetTempPath(), $"ztsql-history-{Guid.NewGuid():N}");
    try
    {
      var history = History.Load(path);
      history.Add("SELECT 1\nFROM t;");
      history.Add("SELECT '\\n';");
      history.Add("SELECT 1\nFROM t;");
      var again = History.Load(path);
      Assert.That(again.Entries, Is.EqualTo(new[] { "SELECT '\\n';", "SELECT 1\nFROM t;" }));
    }
    finally
    {
      File.Delete(path);
    }
  }
}
