using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Execution;

/// <summary>
/// The memory budget of one statement execution, shared by its operators and parallel
/// workers, and the temporary files its operators spill to.
/// </summary>
/// <remarks>
/// A statement has a budget only when a limit is set (<see cref="ZoneTreeSqlSession.QueryMemoryLimit"/>),
/// so without one nothing is counted. Operators charge it per chunk or per growth step, never
/// per row. Sorts, hash aggregates, hash joins, DISTINCT and set operations reserve with
/// <see cref="TryReserve"/> and spill to disk when it refuses; everything else that holds rows
/// reserves with <see cref="Reserve"/>, which fails the statement with
/// <see cref="ZoneTreeSqlErrorCode.NoMem"/>. Sizes are estimates: fixed widths, the length of
/// text and blobs, and a share of the hash tables around them.
/// </remarks>
internal sealed class QueryMemory : IDisposable
{
  readonly long limit;

  readonly long spillLimit;

  readonly string directory;

  readonly ZoneTreeSqlDatabase database;

  readonly Lock gate = new();

  readonly HashSet<SpillFile> files = [];

  long used;

  bool disposed;

  /// <param name="limit">The statement's limit in bytes, or 0 for none.</param>
  /// <param name="forcedLimit">Tests only: the limit spilling operators see, so small inputs spill; 0 for none.</param>
  /// <param name="directory">Where spill files go.</param>
  /// <param name="database">Counts spills, for tests and diagnostics.</param>
  public QueryMemory(long limit, long forcedLimit, string directory, ZoneTreeSqlDatabase database)
  {
    this.limit = limit;
    spillLimit = forcedLimit > 0 ? (limit > 0 ? Math.Min(limit, forcedLimit) : forcedLimit) : limit;
    this.directory = directory;
    this.database = database;
  }

  /// <summary>The statement's limit in bytes, or 0 when only a test limit is set.</summary>
  public long Limit => limit;

  /// <summary>The bytes past which spilling operators spill.</summary>
  public long SpillLimit => spillLimit;

  public long Used => Volatile.Read(ref used);

  /// <summary>What spilling operators may still reserve; negative when floors went past the limit.</summary>
  public long Available => spillLimit - Volatile.Read(ref used);

  /// <summary>Reserves bytes for an operator that can spill; false when they do not fit, and nothing is reserved.</summary>
  public bool TryReserve(long bytes)
  {
    var total = Interlocked.Add(ref used, bytes);
    if (total <= spillLimit)
      return true;
    Interlocked.Add(ref used, -bytes);
    return false;
  }

  /// <summary>Reserves bytes for rows that cannot spill; past the limit the statement fails cleanly.</summary>
  public void Reserve(long bytes)
  {
    var total = Interlocked.Add(ref used, bytes);
    if (limit > 0 && total > limit)
    {
      Interlocked.Add(ref used, -bytes);
      throw Exceeded();
    }
  }

  /// <summary>
  /// Counts bytes an operator holds whatever the limit: the floor it needs to make progress,
  /// such as one chunk of rows or one buffer per partition.
  /// </summary>
  public void ForceReserve(long bytes) => Interlocked.Add(ref used, bytes);

  public void Release(long bytes) => Interlocked.Add(ref used, -bytes);

  // Only the writer buffers DML targets. Nested trigger steps and cascades
  // finish in stack order, while the enclosing write still needs its rows.
  public long BufferedWriteBytes { get; private set; }

  public void ReserveWriteRows(long bytes)
  {
    Reserve(bytes);
    BufferedWriteBytes += bytes;
  }

  public void ReleaseWriteRows(long mark)
  {
    if (BufferedWriteBytes == mark)
      return;
    Release(BufferedWriteBytes - mark);
    BufferedWriteBytes = mark;
  }

  public ZoneTreeSqlException Exceeded() =>
      new(ZoneTreeSqlErrorCode.NoMem, $"query memory limit exceeded: {limit.ToString(System.Globalization.CultureInfo.InvariantCulture)} bytes");

  /// <summary>Creates a spill file, deleted when it is disposed or the statement ends.</summary>
  public SpillFile CreateFile()
  {
    lock (gate)
    {
      ObjectDisposedException.ThrowIf(disposed, this);
      var file = SpillFile.Create(this, directory);
      files.Add(file);
      database?.CountSpillFile();
      return file;
    }
  }

  internal void Forget(SpillFile file)
  {
    lock (gate)
      files.Remove(file);
  }

  internal void CountWritten(long bytes) => database?.CountSpilledBytes(bytes);

  /// <summary>Deletes the statement's spill files: at its end, reset, failure or interrupt.</summary>
  public void Dispose()
  {
    SpillFile[] open;
    lock (gate)
    {
      if (disposed)
        return;
      disposed = true;
      open = [.. files];
      files.Clear();
    }
    foreach (var file in open)
      file.Close();
  }
}

/// <summary>
/// The bytes one holder of rows has reserved from a statement's budget. A holder that is
/// reused across executions starts again at zero with each new budget.
/// </summary>
internal struct MemoryHold
{
  QueryMemory memory;

  long held;

  public readonly long Held => held;

  /// <summary>Grows the reservation to total bytes; past the limit the statement fails cleanly.</summary>
  public void Grow(QueryMemory budget, long total)
  {
    if (!ReferenceEquals(budget, memory))
    {
      memory = budget;
      held = 0;
    }
    if (total <= held)
      return;
    budget.Reserve(total - held);
    held = total;
  }

  /// <summary>Adds bytes to the reservation; past the limit the statement fails cleanly.</summary>
  public void Add(QueryMemory budget, long bytes)
  {
    if (!ReferenceEquals(budget, memory))
    {
      memory = budget;
      held = 0;
    }
    budget.Reserve(bytes);
    held += bytes;
  }

  public void Release()
  {
    memory?.Release(held);
    held = 0;
  }
}

/// <summary>Estimates of the memory rows take, for the statement's budget.</summary>
internal static class MemoryEstimate
{
  /// <summary>
  /// The bytes of one value in a vector, its null flag included: text and blobs count their
  /// reference here, and their bytes through <see cref="VariableBytes"/>.
  /// </summary>
  public static int Width(SqlType type) => type.Physical() switch
  {
    PhysicalType.Decimal or PhysicalType.Guid or PhysicalType.Bytes => 17,
    _ => 9,
  };

  public static long RowBytes(SqlType[] types)
  {
    long n = 0;
    foreach (var t in types)
      n += Width(t);
    return n;
  }

  public static bool HasBytes(SqlType[] types)
  {
    foreach (var t in types)
    {
      if (t.Physical() == PhysicalType.Bytes)
        return true;
    }
    return false;
  }

  /// <summary>The text and blob bytes of rows [start, start + count) of the columns.</summary>
  public static long VariableBytes(ReadOnlySpan<Vector> columns, int start, int count)
  {
    long n = 0;
    foreach (var v in columns)
    {
      if (v.Type.Physical() != PhysicalType.Bytes)
        continue;
      if (v.IsConstant)
      {
        if (!v.IsNull(0))
          n += (long)v.Bytes[0].Length * count;
        continue;
      }
      var bytes = v.Bytes;
      if (v.HasNulls)
      {
        // A reused NULL slot can still contain the previous row's bytes.
        for (var i = start; i < start + count; ++i)
          if (v.Nulls[i] == 0)
            n += bytes[i].Length;
      }
      else
        for (var i = start; i < start + count; ++i)
          n += bytes[i].Length;
    }
    return n;
  }

  /// <summary>The bytes of rows [start, start + count) of the columns, at rowBytes fixed bytes each.</summary>
  public static long Rows(Vector[] columns, int start, int count, long rowBytes, bool hasBytes) =>
      count * rowBytes + (hasBytes ? VariableBytes(columns, start, count) : 0);
}

/// <summary>
/// A 64-bit hash of keys that picks spill partitions: each level of recursive partitioning
/// takes the next bits, so a partition that is still too large splits again.
/// </summary>
internal static class SpillHash
{
  /// <summary>Partitions per level: 4 bits of the hash.</summary>
  public const int Fanout = 16;

  /// <summary>The deepest level: past it the hash has no bits left, and a partition is processed as it is.</summary>
  public const int MaxLevel = 15;

  public const ulong Null = 0x51ED270B27D4E1A9UL;

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public static ulong Mix(ulong x)
  {
    x ^= x >> 33;
    x *= 0xFF51AFD7ED558CCDUL;
    x ^= x >> 33;
    x *= 0xC4CEB9FE1A85EC53UL;
    x ^= x >> 33;
    return x;
  }

  public static ulong Bytes(ReadOnlySpan<byte> data)
  {
    var h = 0x9E3779B97F4A7C15UL ^ (ulong)data.Length;
    while (data.Length >= 8)
    {
      h = Mix(h ^ BinaryPrimitives.ReadUInt64LittleEndian(data)) * 0x9E3779B97F4A7C15UL;
      data = data[8..];
    }
    ulong tail = 0;
    for (var i = 0; i < data.Length; ++i)
      tail |= (ulong)data[i] << (8 * i);
    return Mix(h ^ tail ^ 0xA0761D6478BD642FUL);
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public static int Partition(ulong hash, int level) => (int)((hash >> (60 - 4 * level)) & (Fanout - 1));
}
