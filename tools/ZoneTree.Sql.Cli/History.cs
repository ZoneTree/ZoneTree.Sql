using System.Text;

namespace ZoneTree.Sql.Cli;

/// <summary>
/// The inputs of earlier sessions, oldest first, kept in a file. A repeated input moves to
/// the end instead of appearing twice. Multi-line inputs keep their lines.
/// </summary>
sealed class History
{
  public const int Capacity = 2000;

  readonly string path;

  readonly List<string> entries = [];

  public IReadOnlyList<string> Entries => entries;

  public int Count => entries.Count;

  public string this[int index] => entries[index];

  History(string path)
  {
    this.path = path;
  }

  /// <summary>A history kept in memory only.</summary>
  public static History InMemory() => new(null);

  /// <summary>
  /// The history at ZTSQL_HISTORY, or ~/.ztsql_history. An unreadable file gives an empty
  /// history: history is a convenience, never a reason to fail.
  /// </summary>
  public static History Load(string path = null)
  {
    path ??= Environment.GetEnvironmentVariable("ZTSQL_HISTORY");
    if (string.IsNullOrEmpty(path))
    {
      var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
      if (string.IsNullOrEmpty(home))
        return InMemory();
      path = Path.Combine(home, ".ztsql_history");
    }
    var history = new History(path);
    try
    {
      if (File.Exists(path))
      {
        foreach (var line in File.ReadLines(path))
        {
          if (line.Length > 0)
            history.entries.Add(Decode(line));
        }
        if (history.entries.Count > Capacity)
          history.entries.RemoveRange(0, history.entries.Count - Capacity);
      }
    }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
    {
    }
    return history;
  }

  public void Add(string entry)
  {
    entry = entry.Trim();
    if (entry.Length == 0)
      return;
    entries.Remove(entry);
    entries.Add(entry);
    if (entries.Count > Capacity)
      entries.RemoveRange(0, entries.Count - Capacity);
    Save();
  }

  void Save()
  {
    if (path == null)
      return;
    try
    {
      var temporary = path + ".tmp";
      File.WriteAllLines(temporary, entries.Select(Encode), new UTF8Encoding(false));
      File.Move(temporary, path, overwrite: true);
    }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
    {
    }
  }

  static string Encode(string entry) => entry.Replace("\\", "\\\\").Replace("\r", "").Replace("\n", "\\n");

  static string Decode(string line)
  {
    if (!line.Contains('\\'))
      return line;
    var sb = new StringBuilder(line.Length);
    for (var i = 0; i < line.Length; ++i)
    {
      if (line[i] == '\\' && i + 1 < line.Length)
      {
        ++i;
        sb.Append(line[i] == 'n' ? '\n' : line[i]);
      }
      else
      {
        sb.Append(line[i]);
      }
    }
    return sb.ToString();
  }
}
