using System.Text;

namespace ZoneTree.Sql.Cli;

enum CandidateKind : byte
{
  Command,
  Table,
  View,
  Column,
  Function,
  Keyword,
  Type,
  File,
  Directory,
}

/// <summary>A completion: the text that replaces the word being typed.</summary>
readonly record struct Candidate(string Text, CandidateKind Kind);

/// <summary>The candidates for the word between Start and End of the input.</summary>
sealed class Completion
{
  public int Start { get; init; }

  public int End { get; init; }

  public List<Candidate> Candidates { get; } = [];
}

/// <summary>What the editor asks of the shell.</summary>
interface ILineEditorHost
{
  /// <summary>The prompt of the first line: its text with styles, and its width in columns.</summary>
  (string Text, int Width) Prompt();

  /// <summary>The prompt of the following lines, as wide as the first one.</summary>
  (string Text, int Width) ContinuationPrompt(int width);

  /// <summary>Whether Enter runs the input, or starts a new line of it.</summary>
  bool IsComplete(string input);

  /// <summary>The style of each character of the input.</summary>
  string[] Styles(string input);

  Completion Complete(string input, int cursor);
}

/// <summary>
/// Reads input from the terminal: a multi-line buffer with syntax highlighting, history
/// with prefix search and suggestions, incremental search and tab completion. Lines wrap at
/// the terminal width; every keystroke redraws the input in one write.
/// </summary>
sealed class LineEditor
{
  enum Outcome
  {
    Continue,
    Submit,
    Cancel,
    Exit,
  }

  readonly ILineEditorHost host;

  readonly History history;

  readonly TextWriter output;

  readonly Theme theme;

  readonly Glyphs glyphs;

  readonly Func<ConsoleKeyInfo> readKey;

  readonly Func<bool> keyAvailable;

  readonly Func<int> width;

  /// <summary>Whether the editor reads the real console, whose Ctrl+C it takes over while reading.</summary>
  readonly bool ownsConsole;

  readonly StringBuilder buffer = new();

  int cursor;

  /// <summary>The row of the input that the terminal's cursor is on, from its first row.</summary>
  int renderedRow;

  /// <summary>The column the last render left the cursor at.</summary>
  int renderedColumn;

  int historyIndex;

  string historyPrefix = "";

  string savedInput;

  bool exitArmed;

  bool lastWasCarriageReturn;

  bool searching;

  string searchQuery = "";

  int searchIndex;

  bool searchFailed;

  string searchSavedInput;

  int searchSavedCursor;

  (int Start, int Length) searchMatch;

  public LineEditor(ILineEditorHost host, History history, TextWriter output, Theme theme, Glyphs glyphs,
      Func<ConsoleKeyInfo> readKey = null, Func<bool> keyAvailable = null, Func<int> width = null)
  {
    this.host = host;
    this.history = history;
    this.output = output;
    this.theme = theme;
    this.glyphs = glyphs;
    ownsConsole = readKey == null && !Console.IsInputRedirected;
    this.readKey = readKey ?? (() => Console.ReadKey(intercept: true));
    this.keyAvailable = keyAvailable ?? (() => Console.KeyAvailable);
    this.width = width ?? (() => Terminal.Width);
  }

  /// <summary>Reads one input: a complete statement or command, "" when cancelled, or null at the end.</summary>
  public string ReadInput()
  {
    buffer.Clear();
    cursor = 0;
    renderedRow = 0;
    historyIndex = history.Count;
    savedInput = null;
    searching = false;
    var treatControlC = ownsConsole && Console.TreatControlCAsInput;
    if (ownsConsole)
      Console.TreatControlCAsInput = true;
    try
    {
      Render();
      while (true)
      {
        var key = readKey();
        var outcome = Handle(key);
        switch (outcome)
        {
          case Outcome.Submit:
            Finish();
            return buffer.ToString();
          case Outcome.Cancel:
            Finish("^C");
            return "";
          case Outcome.Exit:
            Finish();
            return null;
        }
        if (!keyAvailable())
          Render();
      }
    }
    finally
    {
      if (ownsConsole)
        Console.TreatControlCAsInput = treatControlC;
    }
  }

  static bool IsControl(ConsoleKeyInfo key, char letter) =>
      key.KeyChar == letter - 'A' + 1 ||
      ((key.Modifiers & ConsoleModifiers.Control) != 0 && key.Key == ConsoleKey.A + (letter - 'A'));

  static bool IsAlt(ConsoleKeyInfo key, ConsoleKey k) => (key.Modifiers & ConsoleModifiers.Alt) != 0 && key.Key == k;

  Outcome Handle(ConsoleKeyInfo key)
  {
    if (searching)
    {
      var handled = HandleSearch(key);
      if (handled.HasValue)
        return handled.Value;
    }
    var ch = key.KeyChar;
    var ctrl = (key.Modifiers & ConsoleModifiers.Control) != 0;
    var alt = (key.Modifiers & ConsoleModifiers.Alt) != 0;
    var carriageReturn = lastWasCarriageReturn;
    lastWasCarriageReturn = ch == '\r';
    var wasArmed = exitArmed;
    exitArmed = false;

    if (key.Key == ConsoleKey.Enter || ch is '\r' or '\n')
    {
      // A pasted CRLF arrives as two keys.
      if (ch == '\n' && carriageReturn)
        return Outcome.Continue;
      if (alt)
      {
        Insert("\n");
        return Outcome.Continue;
      }
      if (host.IsComplete(buffer.ToString()))
        return Outcome.Submit;
      Insert("\n");
      return Outcome.Continue;
    }
    if (key.Key == ConsoleKey.Tab || ch == '\t')
    {
      // Pasted text keeps its tabs; a typed tab completes.
      if (keyAvailable())
        Insert("\t");
      else
        Complete();
      return Outcome.Continue;
    }
    if (key.Key == ConsoleKey.Backspace || ch is '\b' or '\x7f')
    {
      if (alt || ctrl)
        DeleteWordBackward();
      else
        DeleteBackward();
      return Outcome.Continue;
    }
    if (IsControl(key, 'C'))
    {
      if (buffer.Length > 0)
        return Outcome.Cancel;
      if (wasArmed)
        return Outcome.Exit;
      exitArmed = true;
      Finish();
      output.Write(theme.Paint(theme.Muted, "(To exit, press Ctrl+C again or Ctrl+D, or type .exit)") + "\n");
      output.Flush();
      return Outcome.Continue;
    }
    if (IsControl(key, 'D'))
    {
      if (buffer.Length == 0)
        return Outcome.Exit;
      DeleteForward();
      return Outcome.Continue;
    }
    switch (key.Key)
    {
      case ConsoleKey.Delete:
        DeleteForward();
        return Outcome.Continue;
      case ConsoleKey.LeftArrow:
        if (ctrl || alt)
          cursor = WordStart(cursor);
        else
          MoveLeft();
        return Outcome.Continue;
      case ConsoleKey.RightArrow:
        if (!AcceptHint())
        {
          if (ctrl || alt)
            cursor = WordEnd(cursor);
          else
            MoveRight();
        }
        return Outcome.Continue;
      case ConsoleKey.Home:
        cursor = LineStart(cursor);
        return Outcome.Continue;
      case ConsoleKey.End:
        if (!AcceptHint())
          cursor = LineEnd(cursor);
        return Outcome.Continue;
      case ConsoleKey.UpArrow:
        Up();
        return Outcome.Continue;
      case ConsoleKey.DownArrow:
        Down();
        return Outcome.Continue;
      case ConsoleKey.Escape:
        return Outcome.Continue;
    }
    if (alt)
    {
      if (IsAlt(key, ConsoleKey.B))
        cursor = WordStart(cursor);
      else if (IsAlt(key, ConsoleKey.F))
        cursor = WordEnd(cursor);
      else if (IsAlt(key, ConsoleKey.D))
        DeleteRange(cursor, WordEnd(cursor));
      return Outcome.Continue;
    }
    if (IsControl(key, 'A'))
      cursor = LineStart(cursor);
    else if (IsControl(key, 'E'))
    {
      if (!AcceptHint())
        cursor = LineEnd(cursor);
    }
    else if (IsControl(key, 'B'))
      MoveLeft();
    else if (IsControl(key, 'F'))
    {
      if (!AcceptHint())
        MoveRight();
    }
    else if (IsControl(key, 'P'))
      Up();
    else if (IsControl(key, 'N'))
      Down();
    else if (IsControl(key, 'W'))
      DeleteWordBackward();
    else if (IsControl(key, 'U'))
      DeleteRange(LineStart(cursor), cursor);
    else if (IsControl(key, 'K'))
      DeleteRange(cursor, LineEnd(cursor));
    else if (IsControl(key, 'L'))
    {
      output.Write("\u001b[H\u001b[2J");
      renderedRow = 0;
    }
    else if (IsControl(key, 'R'))
      StartSearch();
    else if (ch != '\0' && !char.IsControl(ch))
      Insert(ch.ToString());
    return Outcome.Continue;
  }

  // ───────────────────────────── Editing ─────────────────────────────

  void Edited()
  {
    historyIndex = history.Count;
    savedInput = null;
  }

  void Insert(string text)
  {
    buffer.Insert(cursor, text);
    cursor += text.Length;
    Edited();
  }

  void SetInput(string text, int position)
  {
    buffer.Clear().Append(text);
    cursor = Math.Clamp(position, 0, buffer.Length);
  }

  void DeleteRange(int from, int to)
  {
    if (to <= from)
      return;
    buffer.Remove(from, to - from);
    cursor = from;
    Edited();
  }

  void DeleteBackward()
  {
    if (cursor == 0)
      return;
    var length = cursor >= 2 && char.IsLowSurrogate(buffer[cursor - 1]) && char.IsHighSurrogate(buffer[cursor - 2]) ? 2 : 1;
    DeleteRange(cursor - length, cursor);
  }

  void DeleteForward()
  {
    if (cursor >= buffer.Length)
      return;
    var length = cursor + 1 < buffer.Length && char.IsHighSurrogate(buffer[cursor]) && char.IsLowSurrogate(buffer[cursor + 1]) ? 2 : 1;
    buffer.Remove(cursor, length);
    Edited();
  }

  void DeleteWordBackward() => DeleteRange(WordStart(cursor), cursor);

  void MoveLeft()
  {
    if (cursor == 0)
      return;
    --cursor;
    if (cursor > 0 && char.IsLowSurrogate(buffer[cursor]) && char.IsHighSurrogate(buffer[cursor - 1]))
      --cursor;
  }

  void MoveRight()
  {
    if (cursor >= buffer.Length)
      return;
    ++cursor;
    if (cursor < buffer.Length && char.IsLowSurrogate(buffer[cursor]) && char.IsHighSurrogate(buffer[cursor - 1]))
      ++cursor;
  }

  static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';

  int WordStart(int position)
  {
    while (position > 0 && !IsWordChar(buffer[position - 1]))
      --position;
    while (position > 0 && IsWordChar(buffer[position - 1]))
      --position;
    return position;
  }

  int WordEnd(int position)
  {
    while (position < buffer.Length && !IsWordChar(buffer[position]))
      ++position;
    while (position < buffer.Length && IsWordChar(buffer[position]))
      ++position;
    return position;
  }

  int LineStart(int position)
  {
    while (position > 0 && buffer[position - 1] != '\n')
      --position;
    return position;
  }

  int LineEnd(int position)
  {
    while (position < buffer.Length && buffer[position] != '\n')
      ++position;
    return position;
  }

  void Up()
  {
    var start = LineStart(cursor);
    if (start == 0)
    {
      HistoryPrevious();
      return;
    }
    var column = cursor - start;
    var previousStart = LineStart(start - 1);
    cursor = Math.Min(previousStart + column, start - 1);
  }

  void Down()
  {
    var end = LineEnd(cursor);
    if (end == buffer.Length)
    {
      HistoryNext();
      return;
    }
    var column = cursor - LineStart(cursor);
    var nextStart = end + 1;
    cursor = Math.Min(nextStart + column, LineEnd(nextStart));
  }

  // ───────────────────────────── History ─────────────────────────────

  void HistoryPrevious()
  {
    var current = buffer.ToString();
    if (historyIndex == history.Count)
    {
      savedInput = current;
      historyPrefix = current.Contains('\n') ? "" : current;
    }
    for (var i = historyIndex - 1; i >= 0; --i)
    {
      var entry = history[i];
      if (entry != current && entry.StartsWith(historyPrefix, StringComparison.Ordinal))
      {
        historyIndex = i;
        // At the end of the first line, Up keeps walking the history.
        var newline = entry.IndexOf('\n');
        SetInput(entry, newline < 0 ? entry.Length : newline);
        return;
      }
    }
  }

  void HistoryNext()
  {
    if (historyIndex >= history.Count)
      return;
    var current = buffer.ToString();
    for (var i = historyIndex + 1; i < history.Count; ++i)
    {
      var entry = history[i];
      if (entry != current && entry.StartsWith(historyPrefix, StringComparison.Ordinal))
      {
        historyIndex = i;
        SetInput(entry, entry.Length);
        return;
      }
    }
    historyIndex = history.Count;
    SetInput(savedInput ?? "", (savedInput ?? "").Length);
    savedInput = null;
  }

  /// <summary>The rest of the newest history entry that starts with the input, shown after the cursor.</summary>
  string Hint()
  {
    if (searching || cursor != buffer.Length || buffer.Length == 0 || historyIndex != history.Count)
      return null;
    var text = buffer.ToString();
    for (var i = history.Count - 1; i >= 0; --i)
    {
      var entry = history[i];
      if (entry.Length > text.Length && entry.StartsWith(text, StringComparison.Ordinal))
        return entry[text.Length..];
    }
    return null;
  }

  bool AcceptHint()
  {
    var hint = Hint();
    if (hint == null)
      return false;
    Insert(hint);
    return true;
  }

  // ───────────────────────────── Search ─────────────────────────────

  void StartSearch()
  {
    searching = true;
    searchQuery = "";
    searchFailed = false;
    searchIndex = history.Count;
    searchSavedInput = buffer.ToString();
    searchSavedCursor = cursor;
    searchMatch = default;
  }

  void Search(int from)
  {
    if (searchQuery.Length == 0)
    {
      searchFailed = false;
      searchMatch = default;
      SetInput(searchSavedInput, searchSavedCursor);
      return;
    }
    for (var i = Math.Min(from, history.Count - 1); i >= 0; --i)
    {
      var at = history[i].IndexOf(searchQuery, StringComparison.OrdinalIgnoreCase);
      if (at >= 0)
      {
        searchIndex = i;
        searchFailed = false;
        searchMatch = (at, searchQuery.Length);
        SetInput(history[i], at);
        return;
      }
    }
    searchFailed = true;
  }

  /// <summary>Handles a key while searching, or returns null when the key ends the search and edits as usual.</summary>
  Outcome? HandleSearch(ConsoleKeyInfo key)
  {
    var ch = key.KeyChar;
    if (IsControl(key, 'R'))
    {
      Search(searchIndex - 1);
      return Outcome.Continue;
    }
    if (key.Key == ConsoleKey.Escape || IsControl(key, 'G') || IsControl(key, 'C'))
    {
      searching = false;
      SetInput(searchSavedInput, searchSavedCursor);
      return Outcome.Continue;
    }
    if (key.Key == ConsoleKey.Backspace || ch is '\b' or '\x7f')
    {
      if (searchQuery.Length > 0)
        searchQuery = searchQuery[..^1];
      Search(history.Count - 1);
      return Outcome.Continue;
    }
    if (key.Key == ConsoleKey.Enter || ch is '\r' or '\n')
    {
      // Enter takes the match for editing; running it is a second Enter.
      searching = false;
      cursor = buffer.Length;
      return Outcome.Continue;
    }
    if (ch != '\0' && !char.IsControl(ch) && (key.Modifiers & ConsoleModifiers.Alt) == 0)
    {
      searchQuery += ch;
      Search(searchFailed ? history.Count - 1 : searchIndex);
      return Outcome.Continue;
    }
    searching = false;
    return null;
  }

  (string Text, int Width) SearchPrompt()
  {
    var label = "history search";
    var query = "'" + searchQuery + "'";
    var failed = searchFailed ? " (no match)" : "";
    var arrow = " " + glyphs.Arrow + " ";
    var text = theme.Paint(theme.Muted, label + " ") + theme.Paint(theme.Accent, query) +
        theme.Paint(theme.Error, failed) + theme.Paint(theme.PromptArrow, arrow);
    return (text, Terminal.DisplayWidth(label + " " + query + failed + arrow));
  }

  // ───────────────────────────── Completion ─────────────────────────────

  void Complete()
  {
    var text = buffer.ToString();
    var completion = host.Complete(text, cursor);
    if (completion == null || completion.Candidates.Count == 0)
      return;
    var word = text[completion.Start..completion.End];
    var candidates = completion.Candidates;
    if (candidates.Count == 1)
    {
      var c = candidates[0];
      var suffix = c.Kind switch
      {
        CandidateKind.Function => "(",
        CandidateKind.Directory => "",
        CandidateKind.Command or CandidateKind.Keyword or CandidateKind.Table or CandidateKind.View or CandidateKind.File => " ",
        _ => "",
      };
      if (completion.End < text.Length && !char.IsWhiteSpace(text[completion.End]))
        suffix = "";
      Replace(completion.Start, completion.End, c.Text + suffix);
      return;
    }
    var common = CommonPrefix(candidates);
    if (common.Length > word.Length)
    {
      Replace(completion.Start, completion.End, common);
      return;
    }
    ShowCandidates(candidates);
  }

  void Replace(int start, int end, string text)
  {
    buffer.Remove(start, end - start).Insert(start, text);
    cursor = start + text.Length;
    Edited();
  }

  static string CommonPrefix(List<Candidate> candidates)
  {
    var first = candidates[0].Text;
    var length = first.Length;
    foreach (var c in candidates)
    {
      var i = 0;
      while (i < length && i < c.Text.Length && char.ToUpperInvariant(c.Text[i]) == char.ToUpperInvariant(first[i]))
        ++i;
      length = i;
    }
    return first[..length];
  }

  void ShowCandidates(List<Candidate> candidates)
  {
    const int Limit = 120;
    var saved = cursor;
    cursor = buffer.Length;
    Render(final: true);
    cursor = saved;
    var shown = candidates.Take(Limit).ToList();
    var cell = shown.Max(c => Terminal.DisplayWidth(c.Text)) + 2;
    var total = Math.Max(10, width());
    var columns = Math.Max(1, (total - 1) / cell);
    var rows = (shown.Count + columns - 1) / columns;
    var sb = new StringBuilder(renderedColumn == 0 ? "" : "\r\n");
    for (var r = 0; r < rows; ++r)
    {
      for (var c = 0; c < columns; ++c)
      {
        var index = c * rows + r;
        if (index >= shown.Count)
          break;
        var candidate = shown[index];
        var style = candidate.Kind switch
        {
          CandidateKind.Table => theme.Accent,
          CandidateKind.View => theme.Accent + theme.Italic,
          CandidateKind.Keyword => theme.Keyword,
          CandidateKind.Function => theme.Function,
          CandidateKind.Type => theme.Type,
          CandidateKind.Command => theme.Accent,
          CandidateKind.Directory => theme.Bold,
          _ => "",
        };
        var padded = c == columns - 1 ? candidate.Text : Terminal.Pad(candidate.Text, cell);
        sb.Append(theme.Paint(style, candidate.Text)).Append(padded[candidate.Text.Length..]);
      }
      sb.Append("\r\n");
    }
    if (candidates.Count > Limit)
      sb.Append(theme.Paint(theme.Muted, $"{glyphs.Ellipsis} and {candidates.Count - Limit} more")).Append("\r\n");
    output.Write(sb.ToString());
    renderedRow = 0;
  }

  // ───────────────────────────── Rendering ─────────────────────────────

  /// <summary>Draws the input over its previous drawing and leaves the terminal's cursor at the edit position.</summary>
  void Render(bool final = false, string suffix = null)
  {
    var columns = Math.Max(10, width());
    var text = buffer.ToString();
    var styles = host.Styles(text);
    if (searching && searchMatch.Length > 0 && !searchFailed && searchMatch.Start + searchMatch.Length <= text.Length)
      Array.Fill(styles, theme.Match, searchMatch.Start, searchMatch.Length);
    var hint = final ? null : Hint();
    if (hint != null)
    {
      var newline = hint.IndexOf('\n');
      if (newline >= 0)
        hint = hint[..newline] + " " + glyphs.Ellipsis;
    }
    var (prompt, promptWidth) = searching ? SearchPrompt() : host.Prompt();
    var (continuation, continuationWidth) = host.ContinuationPrompt(promptWidth);

    var sb = new StringBuilder(text.Length * 2 + 64);
    if (renderedRow > 0)
      sb.Append("\u001b[").Append(renderedRow).Append('A');
    sb.Append("\r\u001b[J").Append(prompt);
    var row = promptWidth / columns;
    var col = promptWidth % columns;
    int cursorRow = row, cursorColumn = col;
    var cursorPlaced = false;
    string current = null;

    void Wrap()
    {
      sb.Append("\r\n");
      ++row;
      col = 0;
    }

    for (var i = 0; ; )
    {
      if (i == cursor && !cursorPlaced)
      {
        cursorPlaced = true;
        // A full row leaves the cursor at the start of the next one.
        (cursorRow, cursorColumn) = col >= columns ? (row + 1, 0) : (row, col);
      }
      if (i >= text.Length)
        break;
      var c = text[i];
      if (c == '\n')
      {
        if (current != null)
        {
          sb.Append(theme.Reset);
          current = null;
        }
        sb.Append("\r\n").Append(continuation);
        ++row;
        col = continuationWidth;
        ++i;
        continue;
      }
      string piece;
      int length, w;
      if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
      {
        piece = text.Substring(i, 2);
        length = 2;
        w = Terminal.RuneWidth(new Rune(c, text[i + 1]));
      }
      else
      {
        length = 1;
        if (c == '\t' || char.IsControl(c) || char.IsSurrogate(c))
        {
          piece = " ";
          w = 1;
        }
        else
        {
          piece = c.ToString();
          w = Terminal.RuneWidth(new Rune(c));
        }
      }
      if (col + w > columns)
        Wrap();
      var style = styles[i];
      if (!ReferenceEquals(style, current))
      {
        if (current != null)
          sb.Append(theme.Reset);
        if (style != null)
          sb.Append(style);
        current = style;
      }
      sb.Append(piece);
      col += w;
      i += length;
    }
    if (current != null)
      sb.Append(theme.Reset);
    foreach (var (extra, style) in new[] { (hint, theme.Hint), (suffix, theme.Muted) })
    {
      if (string.IsNullOrEmpty(extra))
        continue;
      sb.Append(style);
      foreach (var rune in extra.EnumerateRunes())
      {
        var w = Terminal.RuneWidth(rune);
        if (col + w > columns)
          Wrap();
        sb.Append(rune.ToString());
        col += w;
      }
      if (style.Length > 0)
        sb.Append(theme.Reset);
    }
    if (cursorRow > row)
      Wrap();
    var up = row - cursorRow;
    if (up > 0)
      sb.Append("\u001b[").Append(up).Append('A');
    sb.Append('\r');
    if (cursorColumn > 0)
      sb.Append("\u001b[").Append(cursorColumn).Append('C');
    renderedRow = cursorRow;
    renderedColumn = cursorColumn;
    output.Write(sb.ToString());
    output.Flush();
  }

  /// <summary>Draws the input a last time, without suggestions, and moves below it.</summary>
  void Finish(string suffix = null)
  {
    searching = false;
    var saved = cursor;
    cursor = buffer.Length;
    Render(final: true, suffix: suffix);
    cursor = saved;
    if (renderedColumn != 0)
      output.Write("\r\n");
    output.Flush();
    renderedRow = 0;
  }
}
