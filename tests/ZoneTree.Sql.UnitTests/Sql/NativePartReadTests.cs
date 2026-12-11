using System.Text;
using ZoneTree.Sql.Storage;
using ZoneTree.Sql.Transactions;

namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>
/// The native API reads parts of values: GetLength gives a value's byte length without reading an
/// out-of-row value, and ReadBytes copies bytes from an offset, reading only the chunks it needs.
/// </summary>
public sealed class NativePartReadTests : SqlTestBase
{
  const int Chunk = Overflow.ChunkSize;

  static byte[] Bytes(int length, int seed = 1)
  {
    var b = new byte[length];
    new Random(seed).NextBytes(b);
    return b;
  }

  /// <summary>Deletes a chunk of the table's values: reading it fails, so a read that succeeds did not read it.</summary>
  void RemoveChunk(int index)
  {
    var chunk = OutOfRowTests.KeysOf(Database, Database.Catalog.Tables["t"].OverflowStorageId)[index];
    using var tx = new Transaction(Database.Store, readOnly: false, snapshotIsolation: false, recordUndo: false);
    tx.Delete(chunk.Key, chunk.Value);
    Assert.That(tx.TryCommit(false), Is.True);
  }

  /// <summary>Reads a whole value through ReadBytes in pieces of a size.</summary>
  static byte[] ReadAll(ZoneTreeSqlStatement s, int column, int piece)
  {
    var result = new MemoryStream();
    var buffer = new byte[piece];
    long offset = 0;
    int n;
    while ((n = s.ReadBytes(column, offset, buffer)) > 0)
    {
      result.Write(buffer, 0, n);
      offset += n;
    }
    return result.ToArray();
  }

  [Test]
  public void ReadsALargeOutOfRowValueByParts()
  {
    var value = Bytes(5 * Chunk + 123);
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, b BLOB)");
    Exec("INSERT INTO t VALUES (1, ?1)", value);
    using var s = Session.Prepare("SELECT id, b FROM t");
    Assert.That(s.Step(), Is.True);
    Assert.That(s.GetLength(1), Is.EqualTo(value.Length));
    Assert.That(s.TryGetOutOfRow(1, out _), Is.True, "GetLength reads nothing");
    // Pieces that do and do not divide the chunks, and one larger than a chunk.
    foreach (var piece in new[] { 1000, Chunk, Chunk + 7, 3 * Chunk })
      Assert.That(ReadAll(s, 1, piece), Is.EqualTo(value), $"pieces of {piece}");
    // Offsets at the chunks' edges.
    var buffer = new byte[16];
    foreach (var offset in new long[] { 0, Chunk - 8, Chunk - 1, Chunk, Chunk + 1, 2 * Chunk - 3, 5 * Chunk - 1, 5 * Chunk, value.Length - 16 })
    {
      Assert.That(s.ReadBytes(1, offset, buffer), Is.EqualTo(16), $"offset {offset}");
      Assert.That(buffer, Is.EqualTo(value.AsSpan((int)offset, 16).ToArray()), $"offset {offset}");
    }
    // The end: fewer bytes, then none.
    Assert.That(s.ReadBytes(1, value.Length - 5, buffer), Is.EqualTo(5));
    Assert.That(buffer.AsSpan(0, 5).ToArray(), Is.EqualTo(value.AsSpan(value.Length - 5).ToArray()));
    Assert.That(s.ReadBytes(1, value.Length, buffer), Is.Zero);
    Assert.That(s.ReadBytes(1, value.Length + 100, buffer), Is.Zero);
    Assert.That(s.ReadBytes(1, 10, Span<byte>.Empty), Is.Zero);
    Assert.That(() => s.ReadBytes(1, -1, buffer), Throws.TypeOf<ArgumentOutOfRangeException>());
    Assert.That(s.TryGetOutOfRow(1, out _), Is.True, "the value was never read whole");
    // The value read whole afterward is the same.
    Assert.That(s.GetBlob(1), Is.EqualTo(value));
    Assert.That(ReadAll(s, 1, 5000), Is.EqualTo(value));
    Assert.That(s.Step(), Is.False);
  }

  [Test]
  public void ReadsOnlyTheChunksItNeeds()
  {
    var value = Bytes(4 * Chunk + 10);
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, b BLOB)");
    Exec("INSERT INTO t VALUES (1, ?1)", value);
    RemoveChunk(2);
    using var s = Session.Prepare("SELECT b FROM t");
    Assert.That(s.Step(), Is.True);
    Assert.That(s.GetLength(0), Is.EqualTo(value.Length));
    var buffer = new byte[Chunk];
    Assert.That(s.ReadBytes(0, 0, buffer), Is.EqualTo(Chunk));
    Assert.That(s.ReadBytes(0, Chunk + 100, buffer.AsSpan(0, Chunk - 100)), Is.EqualTo(Chunk - 100));
    Assert.That(buffer.AsSpan(0, Chunk - 100).ToArray(), Is.EqualTo(value.AsSpan(Chunk + 100, Chunk - 100).ToArray()));
    Assert.That(s.ReadBytes(0, 3 * Chunk, buffer), Is.EqualTo(Chunk));
    Assert.That(s.ReadBytes(0, 4 * Chunk, buffer), Is.EqualTo(10));
    // The missing chunk fails only when a read needs it.
    Assert.That(() => s.ReadBytes(0, 2 * Chunk - 1, buffer.AsSpan(0, 2)),
        Throws.TypeOf<ZoneTreeSqlException>().With.Property("Code").EqualTo(ZoneTreeSqlErrorCode.Corrupt));
    s.Reset();
    // The row goes with its other chunks, so the integrity check after the test finds none orphaned.
    Exec("DELETE FROM t WHERE id = 1");
  }

  [Test]
  public void ReadsOutOfRowTextAsUtf8()
  {
    var text = string.Concat(Enumerable.Repeat("añ€😀z", 40_000));
    var utf8 = Encoding.UTF8.GetBytes(text);
    Assert.That(utf8.Length, Is.GreaterThan(3 * Chunk));
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, s TEXT)");
    Exec("INSERT INTO t VALUES (1, ?1)", text);
    using var s = Session.Prepare("SELECT s FROM t");
    Assert.That(s.Step(), Is.True);
    Assert.That(s.GetLength(0), Is.EqualTo(utf8.Length));
    Assert.That(ReadAll(s, 0, 7777), Is.EqualTo(utf8));
    Assert.That(s.TryGetOutOfRow(0, out _), Is.True);
    s.Reset();
  }

  [Test]
  public void ReadsInlineValuesNullAndOtherTypes()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, b BLOB, s TEXT, n INTEGER, r REAL)");
    Exec("INSERT INTO t VALUES (1, ?1, 'héllo', 42, 2.5), (2, NULL, NULL, NULL, NULL), (3, ?2, '', 0, 0)", new byte[] { 1, 2, 3, 4, 5 }, Array.Empty<byte>());
    using var s = Session.Prepare("SELECT b, s, n, r FROM t ORDER BY id");
    var buffer = new byte[4];

    Assert.That(s.Step(), Is.True);
    Assert.That(s.GetLength(0), Is.EqualTo(5));
    Assert.That(s.ReadBytes(0, 0, buffer), Is.EqualTo(4));
    Assert.That(buffer, Is.EqualTo(new byte[] { 1, 2, 3, 4 }));
    Assert.That(s.ReadBytes(0, 4, buffer), Is.EqualTo(1));
    Assert.That(buffer[0], Is.EqualTo(5));
    Assert.That(s.ReadBytes(0, 5, buffer), Is.Zero);
    Assert.That(s.GetLength(1), Is.EqualTo(6), "UTF-8 bytes, not characters");
    Assert.That(ReadAll(s, 1, 3), Is.EqualTo(Encoding.UTF8.GetBytes("héllo")));
    // Other types read as their text.
    Assert.That(s.GetLength(2), Is.EqualTo(2));
    Assert.That(ReadAll(s, 2, 1), Is.EqualTo("42"u8.ToArray()));
    Assert.That(ReadAll(s, 3, 2), Is.EqualTo(Encoding.UTF8.GetBytes(s.GetString(3))));

    // NULL: -1, and nothing to read.
    Assert.That(s.Step(), Is.True);
    for (var c = 0; c < 4; ++c)
    {
      Assert.That(s.GetLength(c), Is.EqualTo(-1), $"column {c}");
      Assert.That(s.ReadBytes(c, 0, buffer), Is.Zero, $"column {c}");
    }

    // Empty values: 0, which tells them from NULL.
    Assert.That(s.Step(), Is.True);
    Assert.That((s.GetLength(0), s.GetLength(1)), Is.EqualTo((0L, 0L)));
    Assert.That(s.ReadBytes(0, 0, buffer), Is.Zero);

    // With no current row, the reads fail as the getters do.
    Assert.That(s.Step(), Is.False);
    Assert.That(() => s.GetLength(0), Throws.TypeOf<ZoneTreeSqlException>().With.Property("Code").EqualTo(ZoneTreeSqlErrorCode.Misuse));
    Assert.That(() => s.ReadBytes(0, 0, buffer), Throws.TypeOf<ZoneTreeSqlException>().With.Property("Code").EqualTo(ZoneTreeSqlErrorCode.Misuse));
  }

  [Test]
  public void ReadsEachRowsOwnValue()
  {
    var first = Bytes(2 * Chunk + 1, seed: 1);
    var second = Bytes(3 * Chunk + 2, seed: 2);
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, a BLOB, b BLOB)");
    Exec("INSERT INTO t VALUES (1, ?1, ?2), (2, ?2, ?1)", first, second);
    using var s = Session.Prepare("SELECT a, b FROM t ORDER BY id");
    var buffer = new byte[100];
    Assert.That(s.Step(), Is.True);
    // Interleaved reads of two columns.
    Assert.That(s.ReadBytes(0, Chunk, buffer), Is.EqualTo(100));
    Assert.That(buffer, Is.EqualTo(first.AsSpan(Chunk, 100).ToArray()));
    Assert.That(s.ReadBytes(1, Chunk, buffer), Is.EqualTo(100));
    Assert.That(buffer, Is.EqualTo(second.AsSpan(Chunk, 100).ToArray()));
    Assert.That(s.Step(), Is.True);
    Assert.That((s.GetLength(0), s.GetLength(1)), Is.EqualTo(((long)second.Length, (long)first.Length)));
    Assert.That(ReadAll(s, 0, 9000), Is.EqualTo(second));
    Assert.That(ReadAll(s, 1, 9000), Is.EqualTo(first));
    Assert.That(s.Step(), Is.False);
  }

  [Test]
  public void ReadsInAReadWriteTransaction()
  {
    // A read-write transaction's scan reads every value: the parts come from memory.
    var value = Bytes(3 * Chunk + 5);
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, b BLOB)");
    Exec("BEGIN");
    Exec("INSERT INTO t VALUES (1, ?1)", value);
    using var s = Session.Prepare("SELECT b FROM t");
    Assert.That(s.Step(), Is.True);
    Assert.That(s.GetLength(0), Is.EqualTo(value.Length));
    Assert.That(ReadAll(s, 0, Chunk - 1), Is.EqualTo(value));
    s.Reset();
    Exec("COMMIT");
  }
}
