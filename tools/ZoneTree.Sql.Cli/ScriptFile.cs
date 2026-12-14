namespace ZoneTree.Sql.Cli;

/// <summary>Reads a seekable script. A line stays valid until the next read.</summary>
sealed class ScriptFile(StreamReader reader, int bufferSize = 32 * 1024)
{
  readonly char[] buffer = new char[bufferSize];
  int position;
  int length;
  bool skipLf;

  public ReadOnlyMemory<char>? ReadLine()
  {
    while (true)
    {
      if (position == length)
      {
        position = 0;
        length = reader.ReadBlock(buffer);
        if (length == 0)
          return null;
      }
      if (skipLf)
      {
        skipLf = false;
        if (buffer[position] == '\n')
        {
          ++position;
          continue;
        }
      }
      var remaining = buffer.AsSpan(position, length - position);
      var end = remaining.IndexOfAny('\r', '\n');
      if (end >= 0)
      {
        var line = buffer.AsMemory(position, end);
        skipLf = remaining[end] == '\r';
        position += end + 1;
        return line;
      }
      if (length < buffer.Length)
      {
        var last = buffer.AsMemory(position, remaining.Length);
        position = length;
        return last;
      }
      if (position == 0)
      {
        // A single line can be arbitrarily long.
        position = length;
        return string.Concat(remaining, reader.ReadLine().AsSpan()).AsMemory();
      }
      remaining.CopyTo(buffer);
      position = 0;
      length = remaining.Length + reader.ReadBlock(buffer.AsSpan(remaining.Length));
    }
  }

  public string Reposition(long lineNumber)
  {
    position = length = 0;
    skipLf = false;
    reader.DiscardBufferedData();
    reader.BaseStream.Seek(0, SeekOrigin.Begin);
    for (long i = 1; i < lineNumber; ++i)
      if (ReadLine() == null)
        throw new EndOfStreamException();
    return ReadLine()?.ToString();
  }
}
