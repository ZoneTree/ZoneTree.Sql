using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Execution;

/// <summary>
/// A temporary file an operator spills rows to: written by appending, read at known offsets.
/// It is created with <see cref="FileOptions.DeleteOnClose"/>, and the statement's budget
/// closes it when the statement ends, so no file outlives its statement.
/// </summary>
internal sealed class SpillFile
{
  readonly QueryMemory owner;

  readonly SafeFileHandle handle;

  long length;

  SpillFile(QueryMemory owner, SafeFileHandle handle)
  {
    this.owner = owner;
    this.handle = handle;
  }

  public static SpillFile Create(QueryMemory owner, string directory)
  {
    try
    {
      Directory.CreateDirectory(directory);
      var path = Path.Combine(directory, $"ztsql-{Environment.ProcessId}-{Guid.NewGuid():N}.spill");
      var handle = File.OpenHandle(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, FileOptions.DeleteOnClose);
      return new SpillFile(owner, handle);
    }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
    {
      throw Failure(e);
    }
  }

  /// <summary>Maps an I/O failure to the statement's error: Full for a full disk, IoErr otherwise.</summary>
  public static ZoneTreeSqlException Failure(Exception e)
  {
    var code = e.HResult & 0xFFFF;
    // ENOSPC and EDQUOT on Unix; ERROR_HANDLE_DISK_FULL and ERROR_DISK_FULL on Windows.
    var full = e is IOException && (OperatingSystem.IsWindows() ? code is 39 or 112 : code is 28 or 122 or 69);
    return full
        ? new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Full, "database or disk is full: no space left to spill a query to disk", e)
        : new ZoneTreeSqlException(ZoneTreeSqlErrorCode.IoErr, $"disk I/O error while spilling a query to disk: {e.Message}", e);
  }

  /// <summary>Appends bytes; returns their offset.</summary>
  public long Append(ReadOnlySpan<byte> data)
  {
    var offset = length;
    try
    {
      RandomAccess.Write(handle, data, offset);
    }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
    {
      throw Failure(e);
    }
    length += data.Length;
    owner.CountWritten(data.Length);
    return offset;
  }

  public void Read(long offset, Span<byte> buffer)
  {
    try
    {
      while (buffer.Length > 0)
      {
        var n = RandomAccess.Read(handle, buffer, offset);
        if (n <= 0)
          throw new IOException("unexpected end of a spill file");
        buffer = buffer[n..];
        offset += n;
      }
    }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
    {
      throw Failure(e);
    }
  }

  /// <summary>Closes and so deletes the file, and tells the budget.</summary>
  public void Dispose()
  {
    Close();
    owner.Forget(this);
  }

  internal void Close() => handle.Dispose();
}

/// <summary>A sequence of blocks in a spill file: one sorted run, or one partition's rows, in the order written.</summary>
internal sealed class SpillStream
{
  public readonly List<(long Offset, int Length, int Rows)> Blocks = [];

  public long Rows;
}

/// <summary>
/// Writes rows to a spill file in blocks, and reads them back as chunks.
/// </summary>
/// <remarks>
/// A block is a compact binary encoding of rows column by column: the row count, then per
/// column a null flag byte and, when set, a byte per row, then the values: 8 or 16 bytes
/// each for fixed widths, and for text and blobs a 4-byte length per row followed by the
/// bytes. There is no compression. A block read back decodes into a new chunk whose text
/// and blobs point into a new array: they stay valid however long an operator keeps them.
/// </remarks>
internal sealed class SpillWriter : IDisposable
{
  public readonly SqlType[] Types;

  readonly QueryMemory memory;

  readonly bool hasBytes;

  readonly long rowBytes;

  SpillFile file;

  byte[] buffer = new byte[4096];

  /// <summary>Rows per block.</summary>
  public readonly int BlockRows;

  public SpillWriter(QueryMemory memory, SqlType[] types, int buffers = 1)
  {
    this.memory = memory;
    Types = types;
    hasBytes = MemoryEstimate.HasBytes(types);
    rowBytes = MemoryEstimate.RowBytes(types) + (hasBytes ? 32 : 0);
    // Blocks small enough that a buffer per partition, or per merged run, fits the budget a few times over.
    var rows = memory.SpillLimit / (4L * Math.Max(1, buffers) * Math.Max(1, rowBytes));
    BlockRows = (int)Math.Clamp(rows, 16, DataChunk.DefaultCapacity);
  }

  /// <summary>The bytes of one block, about: what a reader of a stream holds.</summary>
  public long BlockBytes => BlockRows * rowBytes;

  public SpillStream NewStream() => new();

  /// <summary>
  /// Appends rows of the columns to a stream, in blocks: rows[start, start + count) when rows
  /// is given, else rows start to start + count.
  /// </summary>
  public void Write(SpillStream stream, Vector[] columns, int[] rows, int start, int count)
  {
    file ??= memory.CreateFile();
    while (count > 0)
    {
      var n = Math.Min(count, BlockRows);
      var length = Encode(columns, rows, start, n);
      var offset = file.Append(buffer.AsSpan(0, length));
      stream.Blocks.Add((offset, length, n));
      stream.Rows += n;
      start += n;
      count -= n;
    }
  }

  void Ensure(int size)
  {
    if (buffer.Length < size)
      Array.Resize(ref buffer, Math.Max(size, buffer.Length * 2));
  }

  int Encode(Vector[] columns, int[] rows, int start, int n)
  {
    var position = 0;
    Ensure(8);
    BinaryPrimitives.WriteInt32LittleEndian(buffer, n);
    BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(4), Types.Length);
    position = 8;
    for (var c = 0; c < Types.Length; ++c)
    {
      var v = columns[c];
      var physical = Types[c].Physical();
      // A vector of the NULL type holds no values: every row is NULL.
      var allNull = v.Type == SqlType.Null && physical != PhysicalType.Int64;
      var nulls = allNull || v.HasNulls;
      Ensure(position + 1 + n);
      buffer[position++] = (byte)(nulls ? 1 : 0);
      if (nulls)
      {
        for (var i = 0; i < n; ++i)
          buffer[position + i] = allNull || v.IsNull(Row(rows, start, i)) ? (byte)1 : (byte)0;
        position += n;
      }
      switch (physical)
      {
        case PhysicalType.Int64:
          Ensure(position + 8 * n);
          for (var i = 0; i < n; ++i)
            BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(position + 8 * i), allNull ? 0 : v.I64[Index(v, rows, start, i)]);
          position += 8 * n;
          break;
        case PhysicalType.Double:
          Ensure(position + 8 * n);
          for (var i = 0; i < n; ++i)
            BinaryPrimitives.WriteDoubleLittleEndian(buffer.AsSpan(position + 8 * i), allNull ? 0 : v.F64[Index(v, rows, start, i)]);
          position += 8 * n;
          break;
        case PhysicalType.Decimal:
          Ensure(position + 16 * n);
          for (var i = 0; i < n; ++i)
          {
            var d = allNull ? 0m : v.Dec[Index(v, rows, start, i)];
            MemoryMarshal.Write(buffer.AsSpan(position + 16 * i), in d);
          }
          position += 16 * n;
          break;
        case PhysicalType.Guid:
          Ensure(position + 16 * n);
          for (var i = 0; i < n; ++i)
          {
            var g = allNull ? Guid.Empty : v.Guids[Index(v, rows, start, i)];
            MemoryMarshal.Write(buffer.AsSpan(position + 16 * i), in g);
          }
          position += 16 * n;
          break;
        default:
          {
            Ensure(position + 4 * n);
            var lengths = position;
            position += 4 * n;
            for (var i = 0; i < n; ++i)
            {
              var row = Row(rows, start, i);
              var b = allNull || v.IsNull(row) ? default : v.Bytes[v.IsConstant ? 0 : row];
              var span = b.Array == null ? default : b.Span;
              BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(lengths + 4 * i), span.Length);
              Ensure(position + span.Length);
              span.CopyTo(buffer.AsSpan(position));
              position += span.Length;
            }
            break;
          }
      }
    }
    return position;
  }

  static int Row(int[] rows, int start, int i) => rows == null ? start + i : rows[start + i];

  static int Index(Vector v, int[] rows, int start, int i) => v.IsConstant ? 0 : Row(rows, start, i);

  /// <summary>Reads block b of a stream into a new chunk.</summary>
  public DataChunk Read(SpillStream stream, int b)
  {
    var (offset, length, rows) = stream.Blocks[b];
    var data = new byte[length];
    file.Read(offset, data);
    var chunk = new DataChunk(Types, Math.Max(rows, 1));
    var position = 8;
    for (var c = 0; c < Types.Length; ++c)
    {
      var v = chunk.Columns[c];
      var nulls = data[position++] != 0;
      if (nulls)
      {
        var any = false;
        for (var i = 0; i < rows; ++i)
        {
          var f = data[position + i];
          v.Nulls[i] = f;
          any |= f != 0;
        }
        v.HasNulls = any;
        position += rows;
      }
      switch (Types[c].Physical())
      {
        case PhysicalType.Int64:
          MemoryMarshal.Cast<byte, long>(data.AsSpan(position, 8 * rows)).CopyTo(v.I64);
          position += 8 * rows;
          break;
        case PhysicalType.Double:
          MemoryMarshal.Cast<byte, double>(data.AsSpan(position, 8 * rows)).CopyTo(v.F64);
          position += 8 * rows;
          break;
        case PhysicalType.Decimal:
          for (var i = 0; i < rows; ++i)
            v.Dec[i] = MemoryMarshal.Read<decimal>(data.AsSpan(position + 16 * i));
          position += 16 * rows;
          break;
        case PhysicalType.Guid:
          for (var i = 0; i < rows; ++i)
            v.Guids[i] = MemoryMarshal.Read<Guid>(data.AsSpan(position + 16 * i));
          position += 16 * rows;
          break;
        default:
          {
            var lengths = position;
            position += 4 * rows;
            for (var i = 0; i < rows; ++i)
            {
              var len = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(lengths + 4 * i));
              v.Bytes[i] = new BytesRef(data, position, len);
              position += len;
            }
            break;
          }
      }
    }
    chunk.Count = rows;
    return chunk;
  }

  public void Dispose()
  {
    file?.Dispose();
    file = null;
  }
}

/// <summary>
/// Rows scattered over partitions of a spill file: each partition buffers a block of rows
/// in memory and writes it when full.
/// </summary>
internal sealed class SpillPartitions : IDisposable
{
  public readonly SpillWriter Writer;

  public readonly SpillStream[] Streams;

  readonly ColumnStore[] buffers;

  readonly DataChunk source;

  readonly QueryMemory memory;

  long buffered;

  public SpillPartitions(QueryMemory memory, SqlType[] types, int partitions)
  {
    this.memory = memory;
    Writer = new SpillWriter(memory, types, partitions);
    Streams = new SpillStream[partitions];
    buffers = new ColumnStore[partitions];
    for (var p = 0; p < partitions; ++p)
      Streams[p] = Writer.NewStream();
    source = new DataChunk(new Vector[types.Length], 0);
    // The buffers are the floor a partitioned operator needs.
    buffered = partitions * Writer.BlockBytes;
    memory.ForceReserve(buffered);
  }

  public int Count => Streams.Length;

  public SqlType[] Types => Writer.Types;

  /// <summary>Adds row of the columns to a partition.</summary>
  public void Add(int partition, Vector[] columns, int row)
  {
    var buffer = buffers[partition] ??= new ColumnStore(Writer.Types, Writer.BlockRows);
    Array.Copy(columns, source.Columns, source.Columns.Length);
    buffer.AppendRow(source, row);
    if (buffer.Count >= Writer.BlockRows)
      Flush(partition);
  }

  void Flush(int partition)
  {
    var buffer = buffers[partition];
    if (buffer == null || buffer.Count == 0)
      return;
    Writer.Write(Streams[partition], buffer.Columns, null, 0, buffer.Count);
    buffer.Clear();
    // Text references into input rows must not keep them alive.
    foreach (var v in buffer.Columns)
    {
      if (v.Bytes != null)
        Array.Clear(v.Bytes);
    }
  }

  /// <summary>Writes every partition's buffered rows; the buffers and their reservation are freed.</summary>
  public void Finish()
  {
    for (var p = 0; p < buffers.Length; ++p)
    {
      Flush(p);
      buffers[p] = null;
    }
    memory.Release(buffered);
    buffered = 0;
  }

  public IEnumerable<DataChunk> Read(int partition)
  {
    var stream = Streams[partition];
    for (var b = 0; b < stream.Blocks.Count; ++b)
      yield return Writer.Read(stream, b);
  }

  public void Dispose()
  {
    Writer.Dispose();
    memory.Release(buffered);
    buffered = 0;
    Array.Clear(buffers);
  }
}
