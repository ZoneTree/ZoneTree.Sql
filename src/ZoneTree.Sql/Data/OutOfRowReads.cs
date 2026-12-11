using System.Text;
using ZoneTree.Sql.Storage;

namespace ZoneTree.Sql;

/// <summary>
/// A read-only stream over an out-of-row value (docs/design.md §3.1) that reads only the chunks
/// it is asked for, as Microsoft.Data.Sqlite's blob stream reads only the pages it needs.
/// </summary>
/// <remarks>
/// It reads in the transaction of the reader's statement, which holds the row's snapshot while
/// the reader stays on the row. When the reader moves on, a stream still open reads the rest of
/// the value into memory first, so it stays usable after the transaction ends.
/// </remarks>
internal sealed class OutOfRowStream(OutOfRowValue value) : Stream
{
  long position;

  byte[] detached;

  bool disposed;

  public override bool CanRead => !disposed;

  public override bool CanSeek => !disposed;

  public override bool CanWrite => false;

  public override long Length => value.Length;

  public override long Position
  {
    get => position;
    set
    {
      ArgumentOutOfRangeException.ThrowIfNegative(value);
      position = value;
    }
  }

  public bool IsDisposed => disposed;

  /// <summary>Reads what is left of the value into memory: the reader leaves the row, and its transaction may end.</summary>
  public void Detach() => detached ??= value.ReadAll();

  public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

  public override int Read(Span<byte> buffer)
  {
    ObjectDisposedException.ThrowIf(disposed, this);
    var n = (int)Math.Clamp(value.Length - position, 0, buffer.Length);
    if (n == 0)
      return 0;
    if (detached != null)
      detached.AsSpan((int)position, n).CopyTo(buffer);
    else
      value.Read(position, buffer[..n]);
    position += n;
    return n;
  }

  public override long Seek(long offset, SeekOrigin origin)
  {
    var target = origin switch
    {
      SeekOrigin.Begin => offset,
      SeekOrigin.Current => position + offset,
      _ => value.Length + offset,
    };
    Position = target;
    return position;
  }

  public override void Flush()
  {
  }

  public override void SetLength(long value) => throw new NotSupportedException("The stream is read-only.");

  public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException("The stream is read-only.");

  protected override void Dispose(bool disposing)
  {
    disposed = true;
    base.Dispose(disposing);
  }
}

/// <summary>
/// Reads the characters of out-of-row text by position for GetChars, decoding its UTF-8 in
/// blocks from the start: a read at a position decodes up to it once, and the next read at or
/// after the end of the last one goes on from there, so sequential reads decode the text once and
/// read only the chunks up to the last character asked for.
/// </summary>
internal sealed class OutOfRowText(OutOfRowValue value)
{
  const int BlockBytes = Overflow.ChunkSize;

  readonly Decoder decoder = new UTF8Encoding(false, false).GetDecoder();

  readonly byte[] bytes = new byte[BlockBytes];

  char[] block = new char[BlockBytes + 2];

  /// <summary>The position of block[0] in the text, in UTF-16 units.</summary>
  long blockStart;

  int blockLength;

  /// <summary>The next byte to decode.</summary>
  long nextByte;

  long totalChars = -1;

  public OutOfRowValue Value => value;

  /// <summary>Decodes the next block; false at the end of the text.</summary>
  bool NextBlock()
  {
    if (nextByte >= value.Length)
      return false;
    var n = (int)Math.Min(BlockBytes, value.Length - nextByte);
    value.Read(nextByte, bytes.AsSpan(0, n));
    nextByte += n;
    var flush = nextByte >= value.Length;
    var needed = decoder.GetCharCount(bytes, 0, n, flush: false) + 2;
    if (block.Length < needed)
      block = new char[needed];
    blockStart += blockLength;
    blockLength = decoder.GetChars(bytes, 0, n, block, 0, flush);
    return true;
  }

  void Restart()
  {
    decoder.Reset();
    blockStart = 0;
    blockLength = 0;
    nextByte = 0;
  }

  /// <summary>The length of the text in UTF-16 units: decodes all of it, once.</summary>
  public long CharCount()
  {
    if (totalChars >= 0)
      return totalChars;
    // Decoded, not counted with GetCharCount, which keeps no state: the decoder keeps the bytes of a
    // character that a block boundary splits for the next block, as NextBlock's does.
    var counter = new UTF8Encoding(false, false).GetDecoder();
    var buffer = new byte[BlockBytes];
    Span<char> chars = stackalloc char[1024];
    long count = 0;
    for (long at = 0; at < value.Length; at += BlockBytes)
    {
      var n = (int)Math.Min(BlockBytes, value.Length - at);
      value.Read(at, buffer.AsSpan(0, n));
      ReadOnlySpan<byte> rest = buffer.AsSpan(0, n);
      bool completed;
      do
      {
        counter.Convert(rest, chars, flush: at + n >= value.Length, out var used, out var decoded, out completed);
        rest = rest[used..];
        count += decoded;
      }
      while (!completed);
    }
    return totalChars = count;
  }

  /// <summary>Copies up to destination.Length characters from a position; returns how many.</summary>
  public int Read(long position, Span<char> destination)
  {
    if (position < blockStart)
      Restart();
    var copied = 0;
    while (copied < destination.Length)
    {
      var at = position + copied;
      if (at >= blockStart + blockLength)
      {
        if (!NextBlock())
          break;
        continue;
      }
      var within = (int)(at - blockStart);
      var n = Math.Min(destination.Length - copied, blockLength - within);
      block.AsSpan(within, n).CopyTo(destination[copied..]);
      copied += n;
    }
    return copied;
  }
}
