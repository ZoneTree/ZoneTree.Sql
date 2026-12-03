using System.Text;
using ZoneTree.Sql.Storage;
using ZoneTree.Sql.Transactions;

namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>
/// Large TEXT and BLOB values stored out of row, in 64 KiB chunks next to the table
/// (docs/design.md §3.1). Each test ends with PRAGMA integrity_check, which checks every
/// value's chunks and finds orphans.
/// </summary>
public sealed class OutOfRowTests : SqlTestBase
{
  const int Threshold = 4096;

  const int Chunk = Overflow.ChunkSize;

  /// <summary>The keys and values stored under a storage id.</summary>
  internal static List<(StoreKey Key, byte[] Value)> KeysOf(ZoneTreeSqlDatabase db, int storageId)
  {
    var b = new KeyBuilder();
    b.WriteInt64(storageId);
    var lower = b.ToKey();
    b.AppendPrefixEnd();
    var upper = b.ToKey();
    using var tx = new Transaction(db.Store, readOnly: true, snapshotIsolation: false, recordUndo: false);
    using var it = tx.CreateIterator(false, 0, false);
    it.Seek(in lower);
    var keys = new List<(StoreKey, byte[])>();
    while (it.Next() && StoreKey.Compare(it.CurrentKey, in upper) < 0)
      keys.Add((it.CurrentKey, it.CurrentValue));
    return keys;
  }

  int Chunks(string table = "t") => KeysOf(Database, Database.Catalog.Tables[table].OverflowStorageId).Count;

  static byte[] Bytes(int length, int seed = 1)
  {
    var b = new byte[length];
    new Random(seed).NextBytes(b);
    return b;
  }

  static int ChunkCount(int length) => length <= Threshold ? 0 : (length + Chunk - 1) / Chunk;

  [Test]
  public void ValuesAroundTheThresholdAndChunkBoundariesRoundTrip()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, b BLOB, s TEXT)");
    int[] sizes = [0, Threshold - 1, Threshold, Threshold + 1, Chunk - 1, Chunk, Chunk + 1, 2 * Chunk, 3 * 1024 * 1024 + 7];
    var expectedChunks = 0;
    for (var i = 0; i < sizes.Length; ++i)
    {
      var text = new string((char)('a' + i % 26), sizes[i]);
      Exec("INSERT INTO t VALUES (?, ?, ?)", i, Bytes(sizes[i], i), text);
      expectedChunks += 2 * ChunkCount(sizes[i]);
    }
    Assert.That(Chunks(), Is.EqualTo(expectedChunks));
    for (var i = 0; i < sizes.Length; ++i)
    {
      using var s = Session.Prepare("SELECT b, s, length(b), length(s) FROM t WHERE id = ?");
      s.Bind(1, i);
      Assert.That(s.Step(), Is.True);
      Assert.That(s.GetBlob(0), Is.EqualTo(Bytes(sizes[i], i)), $"size {sizes[i]}");
      Assert.That(s.GetString(1), Is.EqualTo(new string((char)('a' + i % 26), sizes[i])));
      Assert.That(s.GetInt64(2), Is.EqualTo(sizes[i]));
      Assert.That(s.GetInt64(3), Is.EqualTo(sizes[i]));
    }
    // A scan reads them too, and one that does not need them reads none.
    Assert.That(Query("SELECT sum(length(b)), sum(length(s)) FROM t"), Is.EqualTo($"{sizes.Sum()}|{sizes.Sum()}"));
    Assert.That(Query("SELECT count(*) FROM t WHERE id >= 0"), Is.EqualTo(sizes.Length.ToString()));
  }

  [Test]
  public void MultiByteTextSplitsAcrossChunkBoundaries()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, s TEXT)");
    // One byte, then 3-byte and 4-byte characters: chunk boundaries fall inside characters.
    var text = "x" + string.Concat(Enumerable.Repeat("€\U0001F600", 30_000));
    var bytes = Encoding.UTF8.GetByteCount(text);
    Assert.That(bytes, Is.GreaterThan(3 * Chunk));
    Exec("INSERT INTO t VALUES (1, ?)", text);
    Assert.That(Query("SELECT s FROM t"), Is.EqualTo(text));
    Assert.That(Query("SELECT length(s), length(CAST(s AS BLOB)) FROM t"), Is.EqualTo($"{1 + 2 * 30_000}|{bytes}"));
    // The characters around the first boundary, by code point.
    var at = 21_845;
    var expected = string.Concat(text.EnumerateRunes().Skip(at).Take(4).Select(r => r.ToString()));
    Assert.That(Query("SELECT substr(s, ?, 4) FROM t", at + 1), Is.EqualTo(expected));
  }

  [Test]
  public void UpdatingOtherColumnsLeavesTheChunksAlone()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, n INTEGER, b BLOB)");
    var value = Bytes(5 * Chunk + 3);
    Exec("INSERT INTO t VALUES (1, 0, ?)", value);
    var before = KeysOf(Database, Database.Catalog.Tables["t"].OverflowStorageId);
    Assert.That(before, Has.Count.EqualTo(6));
    Exec("UPDATE t SET n = n + 1 WHERE id = 1");
    Exec("UPDATE t SET n = n + 1");
    Exec("UPDATE t SET b = b WHERE id = 1");
    var after = KeysOf(Database, Database.Catalog.Tables["t"].OverflowStorageId);
    Assert.That(after.Select(k => k.Key.ToString()), Is.EqualTo(before.Select(k => k.Key.ToString())));
    // The stored arrays are the same objects: no chunk was written again.
    for (var i = 0; i < before.Count; ++i)
      Assert.That(after[i].Value, Is.SameAs(before[i].Value), $"chunk {i}");
    Assert.That(Query("SELECT n, length(b) FROM t"), Is.EqualTo($"2|{value.Length}"));
    Assert.That((byte[])Session.ExecuteScalar("SELECT b FROM t"), Is.EqualTo(value));
  }

  [Test]
  public void LargeToSmallToLargeUpdates()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, b BLOB)");
    Exec("INSERT INTO t VALUES (1, ?)", Bytes(3 * Chunk + 1));
    Assert.That(Chunks(), Is.EqualTo(4));
    // Shrinking deletes the chunks past the new end.
    Exec("UPDATE t SET b = ?", Bytes(Chunk + 1, 2));
    Assert.That(Chunks(), Is.EqualTo(2));
    Assert.That((byte[])Session.ExecuteScalar("SELECT b FROM t"), Is.EqualTo(Bytes(Chunk + 1, 2)));
    // Moving inline deletes them all.
    Exec("UPDATE t SET b = X'0102'");
    Assert.That(Chunks(), Is.EqualTo(0));
    Assert.That(Query("SELECT hex(b) FROM t"), Is.EqualTo("0102"));
    Exec("UPDATE t SET b = ?", Bytes(2 * Chunk, 3));
    Assert.That(Chunks(), Is.EqualTo(2));
    Assert.That((byte[])Session.ExecuteScalar("SELECT b FROM t"), Is.EqualTo(Bytes(2 * Chunk, 3)));
    Exec("UPDATE t SET b = NULL");
    Assert.That(Chunks(), Is.EqualTo(0));
    Assert.That(Query("SELECT b IS NULL FROM t"), Is.EqualTo("1"));
  }

  [Test]
  public void DeleteRollbackAndFailedStatementsLeaveNoOrphans()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, u INTEGER UNIQUE, b BLOB)");
    Exec("INSERT INTO t VALUES (1, 1, ?), (2, 2, ?)", Bytes(Chunk * 2), Bytes(Chunk * 2, 2));
    Assert.That(Chunks(), Is.EqualTo(4));
    Exec("DELETE FROM t WHERE id = 2");
    Assert.That(Chunks(), Is.EqualTo(2));
    // A rolled-back insert and update leave the chunks as they were.
    Exec("BEGIN");
    Exec("INSERT INTO t VALUES (3, 3, ?)", Bytes(Chunk * 3, 3));
    Exec("UPDATE t SET b = ? WHERE id = 1", Bytes(Threshold + 1, 4));
    Exec("ROLLBACK");
    Assert.That(Chunks(), Is.EqualTo(2));
    Assert.That((byte[])Session.ExecuteScalar("SELECT b FROM t WHERE id = 1"), Is.EqualTo(Bytes(Chunk * 2)));
    // ROLLBACK TO a savepoint, and a statement that fails halfway, undo their chunks.
    Exec("BEGIN");
    Exec("SAVEPOINT a");
    Exec("UPDATE t SET b = ? WHERE id = 1", Bytes(Chunk * 4, 5));
    Exec("INSERT INTO t VALUES (4, 4, ?)", Bytes(Chunk + 9, 6));
    Exec("ROLLBACK TO a");
    Assert.That(() => Exec("INSERT INTO t VALUES (5, 5, ?), (6, 1, ?)", Bytes(Chunk, 7), Bytes(Chunk, 8)),
        Throws.InstanceOf<ZoneTreeSqlException>());
    Assert.That(() => Exec("UPDATE t SET b = ?, u = u + 1", Bytes(Chunk * 2, 9)), Throws.Nothing);
    Exec("DELETE FROM t");
    Exec("ROLLBACK");
    Assert.That(Chunks(), Is.EqualTo(2));
    Assert.That((byte[])Session.ExecuteScalar("SELECT b FROM t WHERE id = 1"), Is.EqualTo(Bytes(Chunk * 2)));
    // An autocommit statement that fails rolls back its chunks with it.
    Assert.That(() => Exec("INSERT INTO t VALUES (7, 7, ?), (8, 1, ?)", Bytes(Chunk, 10), Bytes(Chunk, 11)),
        Throws.InstanceOf<ZoneTreeSqlException>());
    Assert.That(Chunks(), Is.EqualTo(2));
    Exec("DELETE FROM t");
    Assert.That(Chunks(), Is.EqualTo(0));
  }
}
