using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace ZoneTree.Sql.Cli;

/// <summary>
/// What the shell knows of the terminal, and text measured in terminal columns.
/// </summary>
static class Terminal
{
  /// <summary>The terminal's width in columns, or 80 when there is none.</summary>
  public static int Width
  {
    get
    {
      try
      {
        var width = Console.WindowWidth;
        return width > 0 ? width : 80;
      }
      catch (IOException)
      {
        return 80;
      }
    }
  }

  /// <summary>Whether colors are wanted on a stream: a terminal, no NO_COLOR, and not TERM=dumb.</summary>
  public static bool WantsColors(bool redirected) =>
      !redirected &&
      string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR")) &&
      Environment.GetEnvironmentVariable("TERM") != "dumb";

  /// <summary>Whether the console writes UTF-8, so Unicode symbols draw.</summary>
  public static bool SupportsUnicode()
  {
    try
    {
      return Console.OutputEncoding.CodePage == 65001;
    }
    catch (IOException)
    {
      return false;
    }
  }

  /// <summary>
  /// Prepares the console: UTF-8 output, and on Windows the escape sequences that the
  /// shell's colors and cursor movement use.
  /// </summary>
  public static void Initialize()
  {
    if (!OperatingSystem.IsWindows())
      return;
    try
    {
      Console.OutputEncoding = new UTF8Encoding(false);
      Console.InputEncoding = new UTF8Encoding(false);
    }
    catch (IOException)
    {
    }
    const int StdOutput = -11;
    const uint VirtualTerminalProcessing = 0x0004;
    var handle = GetStdHandle(StdOutput);
    if (GetConsoleMode(handle, out var mode))
      SetConsoleMode(handle, mode | VirtualTerminalProcessing);
  }

  [DllImport("kernel32.dll")]
  static extern IntPtr GetStdHandle(int handle);

  [DllImport("kernel32.dll")]
  static extern bool GetConsoleMode(IntPtr handle, out uint mode);

  [DllImport("kernel32.dll")]
  static extern bool SetConsoleMode(IntPtr handle, uint mode);

  /// <summary>The columns a character takes: 0 for marks and controls, 2 for wide East Asian characters and emoji.</summary>
  public static int RuneWidth(Rune rune)
  {
    var v = rune.Value;
    if (v < 32 || (v >= 0x7f && v < 0xa0))
      return 0;
    if (v < 0x300)
      return 1;
    var category = Rune.GetUnicodeCategory(rune);
    if (category is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or UnicodeCategory.Format)
      return 0;
    return IsWide(v) ? 2 : 1;
  }

  static bool IsWide(int v) =>
      (v >= 0x1100 && v <= 0x115F) || v == 0x2329 || v == 0x232A ||
      (v >= 0x2E80 && v <= 0x303E) || (v >= 0x3041 && v <= 0x33FF) ||
      (v >= 0x3400 && v <= 0x4DBF) || (v >= 0x4E00 && v <= 0x9FFF) ||
      (v >= 0xA000 && v <= 0xA4CF) || (v >= 0xAC00 && v <= 0xD7A3) ||
      (v >= 0xF900 && v <= 0xFAFF) || (v >= 0xFE30 && v <= 0xFE4F) ||
      (v >= 0xFF00 && v <= 0xFF60) || (v >= 0xFFE0 && v <= 0xFFE6) ||
      (v >= 0x1F300 && v <= 0x1F64F) || (v >= 0x1F680 && v <= 0x1F6FF) ||
      (v >= 0x1F900 && v <= 0x1F9FF) || (v >= 0x20000 && v <= 0x3FFFD);

  /// <summary>The columns a string takes.</summary>
  public static int DisplayWidth(string text)
  {
    var width = 0;
    foreach (var rune in text.EnumerateRunes())
      width += RuneWidth(rune);
    return width;
  }

  /// <summary>
  /// Makes text fit one table cell: line breaks and tabs become visible symbols and other
  /// control characters a dot, so that no value can break the frame.
  /// </summary>
  public static string SingleLine(string text, bool unicode)
  {
    var clean = true;
    foreach (var c in text)
    {
      if (c < ' ' || c == '\x7f')
      {
        clean = false;
        break;
      }
    }
    if (clean)
      return text;
    var sb = new StringBuilder(text.Length);
    foreach (var c in text)
    {
      sb.Append(c switch
      {
        '\n' => unicode ? "↵" : "\\n",
        '\r' => "",
        '\t' => unicode ? "→" : "\\t",
        < ' ' or '\x7f' => unicode ? "·" : ".",
        _ => c.ToString(),
      });
    }
    return sb.ToString();
  }

  /// <summary>Cuts text to a width, ending it with an ellipsis when it was longer.</summary>
  public static string Truncate(string text, int width, string ellipsis)
  {
    if (width <= 0)
      return "";
    var total = DisplayWidth(text);
    if (total <= width)
      return text;
    var ellipsisWidth = DisplayWidth(ellipsis);
    var budget = width - ellipsisWidth;
    if (budget <= 0)
      return ellipsis.Length <= width ? ellipsis : "";
    var sb = new StringBuilder();
    var used = 0;
    foreach (var rune in text.EnumerateRunes())
    {
      var w = RuneWidth(rune);
      if (used + w > budget)
        break;
      sb.Append(rune.ToString());
      used += w;
    }
    // A wide character that did not fit leaves a column, which a space fills.
    sb.Append(ellipsis);
    used += ellipsisWidth;
    if (used < width)
      sb.Append(' ', width - used);
    return sb.ToString();
  }

  /// <summary>Pads text with spaces to a width, on the right or on the left.</summary>
  public static string Pad(string text, int width, bool alignRight = false)
  {
    var padding = width - DisplayWidth(text);
    if (padding <= 0)
      return text;
    return alignRight ? new string(' ', padding) + text : text + new string(' ', padding);
  }

  /// <summary>
  /// Reads a line from the terminal without showing it, as a password: the prompt goes to <paramref name="output"/>.
  /// Returns null when Ctrl+C or Ctrl+D cancels it.
  /// </summary>
  public static string ReadSecret(string prompt, TextWriter output)
  {
    output.Write(prompt);
    output.Flush();
    var treatControlC = Console.TreatControlCAsInput;
    Console.TreatControlCAsInput = true;
    var text = new StringBuilder();
    try
    {
      while (true)
      {
        var key = Console.ReadKey(intercept: true);
        switch (key.Key)
        {
          case ConsoleKey.Enter:
            output.Write("\n");
            output.Flush();
            return text.ToString();
          case ConsoleKey.Backspace:
            if (text.Length > 0)
              text.Length -= 1;
            continue;
        }
        var control = (key.Modifiers & ConsoleModifiers.Control) != 0;
        if (key.KeyChar == '\u0003' || (control && key.Key == ConsoleKey.C) || ((key.KeyChar == '\u0004' || (control && key.Key == ConsoleKey.D)) && text.Length == 0))
        {
          output.Write("^C\n");
          output.Flush();
          return null;
        }
        if (key.KeyChar == '\u0015' || (control && key.Key == ConsoleKey.U))
          text.Clear();
        else if (!char.IsControl(key.KeyChar))
          text.Append(key.KeyChar);
      }
    }
    finally
    {
      Console.TreatControlCAsInput = treatControlC;
    }
  }

  /// <summary>A duration as people read it: 0.42 ms, 12.3 ms, 1.24 s, 2m 05s.</summary>
  public static string FormatElapsed(TimeSpan elapsed)
  {
    var ms = elapsed.TotalMilliseconds;
    if (ms < 1)
      return ms.ToString("0.00", CultureInfo.InvariantCulture) + " ms";
    if (ms < 100)
      return ms.ToString("0.0", CultureInfo.InvariantCulture) + " ms";
    if (ms < 1000)
      return ms.ToString("0", CultureInfo.InvariantCulture) + " ms";
    if (elapsed.TotalSeconds < 60)
      return elapsed.TotalSeconds.ToString("0.00", CultureInfo.InvariantCulture) + " s";
    return $"{(int)elapsed.TotalMinutes}m {elapsed.Seconds:00}s";
  }

  /// <summary>A count with thousands separators and the noun in singular or plural.</summary>
  public static string Count(long count, string noun, string plural = null) =>
      count.ToString("N0", CultureInfo.InvariantCulture) + " " + (count == 1 ? noun : plural ?? noun + "s");

  /// <summary>A size in bytes as people read it.</summary>
  public static string FormatBytes(long bytes)
  {
    string[] units = ["B", "KB", "MB", "GB", "TB"];
    double value = bytes;
    var unit = 0;
    while (value >= 1024 && unit < units.Length - 1)
    {
      value /= 1024;
      ++unit;
    }
    return unit == 0
        ? bytes.ToString(CultureInfo.InvariantCulture) + " B"
        : value.ToString(value < 10 ? "0.0" : "0", CultureInfo.InvariantCulture) + " " + units[unit];
  }
}
