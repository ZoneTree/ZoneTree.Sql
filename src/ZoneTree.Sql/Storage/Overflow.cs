using System.Runtime.CompilerServices;
using ZoneTree.Sql.Transactions;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Storage;

/// <summary>
/// Out-of-row storage of large TEXT and BLOB values (docs/design.md §3.1).
/// </summary>
/// <remarks>
/// A value longer than the table's threshold is cut into chunks of 64 KiB, each a key of the
/// transactional tree: (the table's overflow storage id, the row key after the table's storage id,
/// the column id, the chunk number). The row's slot holds a descriptor instead of the value: its
/// length in four bytes. Chunks are written, read and deleted in the statement's transaction, so
/// MVCC, undo, snapshot reads and crash recovery cover them as they cover rows. A chunk stays below
/// the 85,000 bytes from which .NET puts an array on the large-object heap, and all chunks of a row
/// sort together, in the row's order.
/// <para>
/// Inside the engine, an out-of-row value that was not read is a reference: a <see cref="BytesRef"/>
/// whose array is the key prefix of its chunks, whose offset is -1 and whose length is the value's.
/// Reading its bytes through a span throws, so a consumer that should never meet one fails loudly
/// instead of taking the prefix for the value.
/// </para>
/// </remarks>
internal static class Overflow
{
  /// <summary>The payload of every chunk but a value's last.</summary>
  public const int ChunkSize = 64 * 1024;

  /// <summary>SQLite's default SQLITE_MAX_LENGTH: .NET arrays end near 2 GB, and a value is one array.</summary>
  public const int MaxLength = 1_000_000_000;

  /// <summary>The bytes of a descriptor in a row's variable-width slot: the value's length.</summary>
  public const int DescriptorLength = 4;

  /// <summary>Bit 6 of a row's header byte: an out-of-row bitmap follows the null bitmap.</summary>
  public const byte RowFlag = 0x40;

  /// <summary>SQLite's SQLITE_TOOBIG.</summary>
  public static ZoneTreeSqlException TooBig() => new(ZoneTreeSqlErrorCode.TooBig, "string or blob too big");

  public static int ChunkCount(int length) => (int)(((long)length + ChunkSize - 1) / ChunkSize);

  static int ChunkLength(int length, int chunk) => Math.Min(ChunkSize, length - chunk * ChunkSize);

  /// <summary>Writes the key prefix of a value's chunks into the builder; returns its length.</summary>
  public static int BeginPrefix(KeyBuilder b, int overflowId, ReadOnlySpan<byte> rowKeySuffix, int columnId)
  {
    b.Clear();
    b.WriteInt64(overflowId);
    b.AppendRaw(rowKeySuffix);
    b.WriteInt64(columnId);
    return b.Length;
  }

  /// <summary>Writes a reference's key prefix into the builder; returns its length.</summary>
  public static int BeginPrefix(KeyBuilder b, in BytesRef reference)
  {
    b.Clear();
    b.AppendRaw(reference.Array);
    return b.Length;
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  static StoreKey ChunkKey(KeyBuilder b, int prefixLength, int chunk)
  {
    b.Truncate(prefixLength);
    b.WriteInt64(chunk);
    return b.ToKey();
  }

  /// <summary>A reference to an out-of-row value whose chunks' key prefix the builder holds.</summary>
  public static BytesRef Reference(KeyBuilder b, int prefixLength, int length) =>
      new(b.Span[..prefixLength].ToArray(), -1, length);

  /// <summary>True for a reference to an out-of-row value that was not read.</summary>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public static bool IsReference(in BytesRef value) => value.Offset < 0;

  /// <summary>True for a TEXT or BLOB value that is a reference to an out-of-row value.</summary>
  public static bool IsReference(in SqlValue value) =>
      !value.IsNull && value.Type is SqlType.Text or SqlType.Blob && value.Bytes.Offset < 0;

  /// <summary>Reads a value's chunks into one array: the value a vector's BytesRef then references.</summary>
  public static byte[] Read(Transaction tx, KeyBuilder b, int prefixLength, int length)
  {
    var result = GC.AllocateUninitializedArray<byte>(length);
    var count = ChunkCount(length);
    for (var i = 0; i < count; ++i)
      ReadChunk(tx, b, prefixLength, i, length).CopyTo(result, i * ChunkSize);
    return result;
  }

  /// <summary>Reads the value a reference stands for.</summary>
  public static BytesRef Read(Transaction tx, KeyBuilder b, in BytesRef reference) =>
      new(Read(tx, b, BeginPrefix(b, in reference), reference.Length));

  /// <summary>
  /// Reads bytes [offset, offset + destination.Length) of a value of the given length, from the
  /// chunks that hold them only. The range must lie within the value.
  /// </summary>
  public static void ReadRange(Transaction tx, KeyBuilder b, int prefixLength, int length, long offset, Span<byte> destination)
  {
    while (destination.Length > 0)
    {
      var chunk = (int)(offset / ChunkSize);
      var within = (int)(offset - (long)chunk * ChunkSize);
      var data = ReadChunk(tx, b, prefixLength, chunk, length);
      var n = Math.Min(destination.Length, data.Length - within);
      data.AsSpan(within, n).CopyTo(destination);
      destination = destination[n..];
      offset += n;
    }
  }

  static byte[] ReadChunk(Transaction tx, KeyBuilder b, int prefixLength, int chunk, int length)
  {
    var key = ChunkKey(b, prefixLength, chunk);
    if (!tx.TryGetUncached(in key, out var value) || value.Length != ChunkLength(length, chunk))
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Corrupt,
          $"database disk image is malformed: chunk {chunk} of an out-of-row value is {(value == null ? "missing" : "the wrong size")}");
    return value;
  }

  /// <summary>
  /// Checks that a value's chunks exist with the sizes its length implies; returns the problem, or
  /// null (PRAGMA integrity_check).
  /// </summary>
  public static string Check(Transaction tx, KeyBuilder b, int prefixLength, int length)
  {
    var count = ChunkCount(length);
    for (var i = 0; i < count; ++i)
    {
      var key = ChunkKey(b, prefixLength, i);
      if (!tx.TryGetUncached(in key, out var value))
        return $"chunk {i} of {count} is missing";
      if (value.Length != ChunkLength(length, i))
        return $"chunk {i} of {count} has {value.Length} bytes, not {ChunkLength(length, i)}";
    }
    return null;
  }

  /// <summary>
  /// Writes a value's chunks under the builder's prefix. previousLength is the length of the
  /// out-of-row value this one replaces under the same prefix, or -1 when there is none: its chunks
  /// are the before-images of the writes, and those past the new value's last chunk are deleted.
  /// </summary>
  public static void Write(Transaction tx, KeyBuilder b, int prefixLength, ReadOnlySpan<byte> value, int previousLength)
  {
    var count = ChunkCount(value.Length);
    var previous = previousLength < 0 ? 0 : ChunkCount(previousLength);
    for (var i = 0; i < count; ++i)
    {
      var key = ChunkKey(b, prefixLength, i);
      // An explicit transaction undoes a statement by writing back what each write replaced.
      byte[] before = null;
      if (i < previous && tx.RecordUndo)
        tx.TryGetUncached(in key, out before);
      var start = i * ChunkSize;
      tx.Put(in key, value.Slice(start, Math.Min(ChunkSize, value.Length - start)).ToArray(), before, trackCache: false);
    }
    Delete(tx, b, prefixLength, count, previous);
  }

  /// <summary>Deletes chunks [from, to) under the builder's prefix.</summary>
  public static void Delete(Transaction tx, KeyBuilder b, int prefixLength, int from, int to)
  {
    for (var i = from; i < to; ++i)
    {
      var key = ChunkKey(b, prefixLength, i);
      byte[] before = null;
      if (tx.RecordUndo)
        tx.TryGetUncached(in key, out before);
      tx.Delete(in key, before, trackCache: false);
    }
  }
}

/// <summary>
/// An out-of-row value a query's scan left unread: reads parts of it, in the transaction that
/// read its row, for ADO.NET's GetBytes, GetChars and GetStream.
/// </summary>
internal sealed class OutOfRowValue(Transaction tx, BytesRef reference)
{
  readonly KeyBuilder keys = new();

  public int Length => reference.Length;

  /// <summary>Reads bytes [offset, offset + destination.Length), which lie within the value, from the chunks that hold them.</summary>
  public void Read(long offset, Span<byte> destination)
  {
    if (destination.Length == 0)
      return;
    var prefix = Overflow.BeginPrefix(keys, in reference);
    Overflow.ReadRange(tx, keys, prefix, reference.Length, offset, destination);
  }

  /// <summary>Reads the whole value.</summary>
  public byte[] ReadAll() => Overflow.Read(tx, keys, Overflow.BeginPrefix(keys, in reference), reference.Length);
}
