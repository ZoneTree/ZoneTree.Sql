using System.Text;
using ZoneTree.Sql.Storage;
using ZoneTree.Sql.Transactions;
using ZoneTree.Sql.UnitTests.Sql;

namespace ZoneTree.Sql.UnitTests.Data;

/// <summary>
/// ADO.NET reads parts of out-of-row values: GetBytes, GetChars and GetStream read only the
/// chunks they need, as Microsoft.Data.Sqlite's blob streaming reads only the pages it needs.
/// </summary>
public sealed class OutOfRowReadTests
{
  const int Chunk = Overflow.ChunkSize;

  static byte[] Bytes(int length, int seed = 1)
  {
    var b = new byte[length];
    new Random(seed).NextBytes(b);
    return b;
  }

  static ZoneTreeSqlConnection Open(out ZoneTreeSqlDatabase database)
  {
    var c = new ZoneTreeSqlConnection("Data Source=:memory:");
    c.Open();
    database = c.Session.Database;
    return c;
  }

  static void Exec(ZoneTreeSqlConnection c, string sql, params object[] args)
  {
    using var cmd = c.CreateCommand();
    cmd.CommandText = sql;
    for (var i = 0; i < args.Length; ++i)
      cmd.Parameters.Add(new ZoneTreeSqlParameter { Value = args[i] });
    cmd.ExecuteNonQuery();
  }

  /// <summary>Deletes a chunk of the table's values: reading it fails, so a read that succeeds did not read it.</summary>
  static void RemoveChunk(ZoneTreeSqlDatabase db, int index)
  {
    var chunk = OutOfRowTests.KeysOf(db, db.Catalog.Tables["t"].OverflowStorageId)[index];
    using var tx = new Transaction(db.Store, readOnly: false, snapshotIsolation: false, recordUndo: false);
    tx.Delete(chunk.Key, chunk.Value);
    Assert.That(tx.TryCommit(false), Is.True);
  }

  [Test]
  public void GetBytesReadsOnlyTheChunksItNeeds()
  {
    using var c = Open(out var db);
    var value = Bytes(5 * Chunk + 100);
    Exec(c, "CREATE TABLE t (id INTEGER PRIMARY KEY, b BLOB)");
    Exec(c, "INSERT INTO t VALUES (1, ?)", value);
    RemoveChunk(db, 4);
    using var cmd = new ZoneTreeSqlCommand("SELECT id, b FROM t", c);
    using var r = cmd.ExecuteReader();
    Assert.That(r.Read(), Is.True);
    Assert.That(r.GetBytes(1, 0, null, 0, 0), Is.EqualTo(value.Length));
    var buffer = new byte[3000];
    // Within chunk 0, across the boundary of chunks 1 and 2, and up to the start of chunk 4.
    foreach (var offset in new long[] { 0, 2 * Chunk - 1000, 4 * Chunk - 3000 })
    {
      Assert.That(r.GetBytes(1, offset, buffer, 0, buffer.Length), Is.EqualTo(buffer.Length));
      Assert.That(buffer, Is.EqualTo(value.AsSpan((int)offset, buffer.Length).ToArray()), $"offset {offset}");
    }
    // The last chunk, and past the end.
    Assert.That(r.GetBytes(1, 5 * Chunk, buffer, 10, 500), Is.EqualTo(100));
    Assert.That(buffer.AsSpan(10, 100).ToArray(), Is.EqualTo(value.AsSpan(5 * Chunk, 100).ToArray()));
    Assert.That(r.GetBytes(1, value.Length + 10, buffer, 0, 10), Is.EqualTo(0));
    // The missing chunk: a read of it fails, as a read of the whole value does.
    Assert.That(() => r.GetBytes(1, 4 * Chunk + 5, buffer, 0, 10), Throws.InstanceOf<ZoneTreeSqlException>().With.Property("Code").EqualTo(ZoneTreeSqlErrorCode.Corrupt));
    Assert.That(() => r.GetValue(1), Throws.InstanceOf<ZoneTreeSqlException>());
    Assert.That(r.GetInt64(0), Is.EqualTo(1));
  }

  [Test]
  public void GetStreamSeeksAndReadsParts()
  {
    using var c = Open(out var db);
    var value = Bytes(3 * Chunk + 7);
    Exec(c, "CREATE TABLE t (id INTEGER PRIMARY KEY, b BLOB)");
    Exec(c, "INSERT INTO t VALUES (1, ?), (2, ?)", value, Bytes(3 * Chunk, 2));
    using var cmd = new ZoneTreeSqlCommand("SELECT b FROM t ORDER BY id", c);
    using var r = cmd.ExecuteReader();
    Assert.That(r.Read(), Is.True);
    using (var stream = r.GetStream(0))
    {
      Assert.That(stream.Length, Is.EqualTo(value.Length));
      Assert.That(stream.CanSeek && stream.CanRead && !stream.CanWrite, Is.True);
      stream.Seek(-10, SeekOrigin.End);
      var tail = new byte[20];
      Assert.That(stream.Read(tail), Is.EqualTo(10));
      Assert.That(tail.AsSpan(0, 10).ToArray(), Is.EqualTo(value.AsSpan(value.Length - 10).ToArray()));
      stream.Position = Chunk - 3;
      var across = new byte[6];
      stream.ReadExactly(across);
      Assert.That(across, Is.EqualTo(value.AsSpan(Chunk - 3, 6).ToArray()));
      stream.Position = 0;
      var copy = new MemoryStream();
      stream.CopyTo(copy);
      Assert.That(copy.ToArray(), Is.EqualTo(value));
    }
    // A stream left open when the reader moves on reads the rest first, and stays readable.
    var open = r.GetStream(0);
    open.Position = 2 * Chunk;
    Assert.That(r.Read(), Is.True);
    var rest = new byte[Chunk + 7];
    open.ReadExactly(rest);
    Assert.That(rest, Is.EqualTo(value.AsSpan(2 * Chunk).ToArray()));
    open.Dispose();
    Assert.That(r.GetStream(0).Length, Is.EqualTo(3 * Chunk));
    using var text = new ZoneTreeSqlCommand("SELECT CAST(b AS TEXT) FROM t WHERE id = 1", c);
    Assert.That(text.ExecuteScalar(), Is.Not.Null);
  }

  [Test]
  public void GetCharsDecodesTextByPosition()
  {
    using var c = Open(out var db);
    // One byte, then 3-byte and 4-byte characters: UTF-16 positions differ from byte positions,
    // and chunk boundaries fall inside characters.
    var text = "x" + string.Concat(Enumerable.Repeat("€\U0001F600ab", 40_000));
    Exec(c, "CREATE TABLE t (id INTEGER PRIMARY KEY, s TEXT)");
    Exec(c, "INSERT INTO t VALUES (1, ?)", text);
    using var cmd = new ZoneTreeSqlCommand("SELECT s FROM t", c);
    using var r = cmd.ExecuteReader();
    Assert.That(r.Read(), Is.True);
    Assert.That(r.GetChars(0, 0, null, 0, 0), Is.EqualTo(text.Length));
    var buffer = new char[777];
    // Sequential reads, a read back, and one far ahead.
    var sequential = new StringBuilder();
    long at = 0;
    long n;
    while ((n = r.GetChars(0, at, buffer, 0, buffer.Length)) > 0)
    {
      sequential.Append(buffer, 0, (int)n);
      at += n;
    }
    Assert.That(sequential.ToString(), Is.EqualTo(text));
    foreach (var offset in new[] { 5, 100_001, 3 })
    {
      Assert.That(r.GetChars(0, offset, buffer, 7, 100), Is.EqualTo(100));
      Assert.That(new string(buffer, 7, 100), Is.EqualTo(text.Substring(offset, 100)));
    }
    Assert.That(r.GetChars(0, text.Length - 4, buffer, 0, 100), Is.EqualTo(4));
    using var reader = r.GetTextReader(0);
    Assert.That(reader.ReadToEnd(), Is.EqualTo(text));
    Assert.That(r.GetString(0), Is.EqualTo(text));
  }

  [Test]
  public void GetCharsCountsAndCopiesCharactersThatStraddleChunks()
  {
    using var c = Open(out _);
    Exec(c, "CREATE TABLE t (id INTEGER PRIMARY KEY, s TEXT)");
    // Characters of 2, 3 and 4 bytes that the boundary of chunks 0 and 1 splits after each of their bytes: a
    // padding of 1-byte characters puts each at a byte offset just before the boundary.
    var texts = new List<string>();
    foreach (var character in new[] { "\u00E9", "\u20AC", "\U0001F600" })
    {
      for (var before = 1; before < Encoding.UTF8.GetByteCount(character); ++before)
        texts.Add(new string('a', Chunk - before) + character + new string('b', Chunk) + character);
    }
    // A text of mixed 1- to 4-byte characters, 1,048,576 UTF-16 units: chunk boundaries fall all over them.
    var random = new Random(7);
    var mixed = new StringBuilder();
    string[] characters = ["a", "\u00E9", "\u20AC", "\U0001F600"];
    while (mixed.Length < 1 << 20)
      mixed.Append(characters[random.Next(mixed.Length < (1 << 20) - 1 ? 4 : 3)]);
    texts.Add(mixed.ToString());
    for (var i = 0; i < texts.Count; ++i)
      Exec(c, "INSERT INTO t VALUES (?, ?)", i, texts[i]);

    // In rowid order, which is the order of id: the scan leaves the values out of row.
    using var cmd = new ZoneTreeSqlCommand("SELECT s FROM t", c);
    using var r = cmd.ExecuteReader();
    var buffer = new char[4099];
    foreach (var text in texts)
    {
      Assert.That(r.Read(), Is.True);
      Assert.That(r.GetChars(0, 0, null, 0, 0), Is.EqualTo(text.Length));
      var read = new StringBuilder();
      long n;
      while ((n = r.GetChars(0, read.Length, buffer, 0, buffer.Length)) > 0)
        read.Append(buffer, 0, (int)n);
      Assert.That(read.ToString(), Is.EqualTo(text));
      // A read that starts at the straddling character.
      var at = text.Length - Chunk - 3;
      Assert.That(r.GetChars(0, at, buffer, 0, 10), Is.EqualTo(10));
      Assert.That(new string(buffer, 0, 10), Is.EqualTo(text.Substring(at, 10)));
    }
    Assert.That(texts[^1].Length, Is.EqualTo(1 << 20));
  }

  [Test]
  public void ReadsInAReadWriteTransactionTakeTheWholeValue()
  {
    using var c = Open(out var db);
    var value = Bytes(2 * Chunk + 1);
    Exec(c, "CREATE TABLE t (id INTEGER PRIMARY KEY, b BLOB)");
    Exec(c, "INSERT INTO t VALUES (1, ?)", value);
    using var tx = c.BeginTransaction();
    // The transaction may write the row while the reader is on it: the scan reads the value.
    using var cmd = new ZoneTreeSqlCommand("SELECT b FROM t", c) { Transaction = tx };
    using var r = cmd.ExecuteReader();
    Assert.That(r.Read(), Is.True);
    Exec(c, "UPDATE t SET b = X'01'");
    using var stream = r.GetStream(0);
    var copy = new MemoryStream();
    stream.CopyTo(copy);
    Assert.That(copy.ToArray(), Is.EqualTo(value));
    var part = new byte[10];
    Assert.That(r.GetBytes(0, Chunk, part, 0, 10), Is.EqualTo(10));
    Assert.That(part, Is.EqualTo(value.AsSpan(Chunk, 10).ToArray()));
  }
}
