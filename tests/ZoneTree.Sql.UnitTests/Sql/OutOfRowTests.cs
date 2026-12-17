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

  /// <summary>The first column of a query's rows, one per line.</summary>
  internal static string FirstColumn(ZoneTreeSqlSession session, string sql)
  {
    using var statement = session.Prepare(sql);
    var rows = new List<string>();
    while (statement.Step())
      rows.Add(statement.GetString(0));
    return string.Join("\n", rows);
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

  [TestCase("BEGIN")]
  [TestCase("BEGIN READ ONLY")]
  [TestCase("BEGIN ISOLATION LEVEL SNAPSHOT")]
  public void AnOlderSnapshotReadsTheOldValue(string begin)
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, b BLOB, s TEXT)");
    var old = Bytes(3 * Chunk + 5);
    var oldText = new string('o', 2 * Chunk + 1);
    Exec("INSERT INTO t VALUES (1, ?, ?)", old, oldText);
    using var other = Database.OpenSession();
    Exec(begin);
    // The first read takes the snapshot.
    Assert.That(Query("SELECT count(*) FROM t"), Is.EqualTo("1"));
    other.Execute("UPDATE t SET b = ?, s = 'new' WHERE id = 1", Bytes(Chunk + 1, 2));
    other.Execute("INSERT INTO t VALUES (2, ?, ?)", Bytes(2 * Chunk, 3), oldText);
    Assert.That((byte[])Session.ExecuteScalar("SELECT b FROM t WHERE id = 1"), Is.EqualTo(old));
    Assert.That(Query("SELECT s = ?, length(b) FROM t", oldText), Is.EqualTo($"1|{old.Length}"));
    Exec("COMMIT");
    Assert.That((byte[])Session.ExecuteScalar("SELECT b FROM t WHERE id = 1"), Is.EqualTo(Bytes(Chunk + 1, 2)));
    Assert.That(Query("SELECT id, s = ? FROM t", oldText), Is.EqualTo("1|0\n2|1"));
  }

  [Test]
  public void TruncateAndDropPurgeTheChunks()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, b BLOB)");
    Exec("INSERT INTO t SELECT value, zeroblob(5000) FROM generate_series(1, 1500)");
    var old = Database.Catalog.Tables["t"];
    Assert.That(KeysOf(Database, old.OverflowStorageId), Has.Count.EqualTo(1500));
    Assert.That(Exec("DELETE FROM t"), Is.EqualTo(1500));
    var swapped = Database.Catalog.Tables["t"];
    Assert.That(swapped.OverflowStorageId, Is.Not.EqualTo(old.OverflowStorageId));
    Database.Purger.Wait();
    Assert.That(KeysOf(Database, old.OverflowStorageId), Is.Empty);
    Exec("INSERT INTO t VALUES (1, zeroblob(70000))");
    Assert.That(Chunks(), Is.EqualTo(2));
    var overflow = Database.Catalog.Tables["t"].OverflowStorageId;
    Exec("DROP TABLE t");
    Database.Purger.Wait();
    Assert.That(KeysOf(Database, overflow), Is.Empty);
  }

  [TestCase(false)]
  [TestCase(true)]
  public void ValuesPersistAcrossReopen(bool singleFile)
  {
    var path = Path.Combine(Path.GetTempPath(), "ztsql-outofrow-" + Guid.NewGuid().ToString("N"));
    var options = new ZoneTreeSqlOptions { DataDirectory = path, SingleFile = singleFile };
    try
    {
      var value = Bytes(4 * Chunk + 11);
      var text = string.Concat(Enumerable.Repeat("\u00e9t\u00e9 ", 30_000));
      using (var db = ZoneTreeSqlDatabase.Open(options))
      using (var s = db.OpenSession())
      {
        s.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, b BLOB, s TEXT)");
        s.Execute("INSERT INTO t VALUES (1, ?, ?), (2, ?, 'short')", value, text, Bytes(Threshold + 1, 2));
        s.Execute("UPDATE t SET b = ? WHERE id = 2", Bytes(Chunk + 2, 3));
      }
      using (var db = ZoneTreeSqlDatabase.Open(options))
      using (var s = db.OpenSession())
      {
        Assert.That((byte[])s.ExecuteScalar("SELECT b FROM t WHERE id = 1"), Is.EqualTo(value));
        Assert.That(s.ExecuteScalar("SELECT s FROM t WHERE id = 1"), Is.EqualTo(text));
        Assert.That((byte[])s.ExecuteScalar("SELECT b FROM t WHERE id = 2"), Is.EqualTo(Bytes(Chunk + 2, 3)));
        db.Store.Checkpoint();
        Assert.That(s.ExecuteScalar("PRAGMA integrity_check"), Is.EqualTo("ok"));
        s.Execute("DELETE FROM t WHERE id = 1");
      }
      using (var db = ZoneTreeSqlDatabase.Open(options))
      using (var s = db.OpenSession())
      {
        Assert.That(s.ExecuteScalar("SELECT count(*) FROM t"), Is.EqualTo(1L));
        Assert.That(KeysOf(db, db.Catalog.Tables["t"].OverflowStorageId), Has.Count.EqualTo(2));
        Assert.That(s.ExecuteScalar("PRAGMA integrity_check"), Is.EqualTo("ok"));
      }
    }
    finally
    {
      if (File.Exists(path))
        File.Delete(path);
      else if (Directory.Exists(path))
        Directory.Delete(path, true);
    }
  }

  [Test]
  public void WithoutRowidTablesAndCompositeKeys()
  {
    Exec("CREATE TABLE t (a TEXT, b INTEGER, n INTEGER, big BLOB, PRIMARY KEY (a, b)) WITHOUT ROWID");
    Exec("INSERT INTO t VALUES ('x', 1, 0, ?), ('x', 2, 0, ?), ('y', 1, 0, ?)", Bytes(Chunk + 1, 1), Bytes(2 * Chunk + 1, 2), Bytes(Threshold + 7, 3));
    Assert.That(Chunks(), Is.EqualTo(2 + 3 + 1));
    Exec("UPDATE t SET n = 5 WHERE a = 'x'");
    Assert.That(Chunks(), Is.EqualTo(6));
    // A new key moves the chunks with the row.
    Exec("UPDATE t SET b = b + 10 WHERE a = 'x'");
    Assert.That(Chunks(), Is.EqualTo(6));
    Assert.That((byte[])Session.ExecuteScalar("SELECT big FROM t WHERE a = 'x' AND b = 12"), Is.EqualTo(Bytes(2 * Chunk + 1, 2)));
    Assert.That((byte[])Session.ExecuteScalar("SELECT big FROM t WHERE a = 'x' AND b = 11"), Is.EqualTo(Bytes(Chunk + 1, 1)));
    Exec("UPDATE t SET a = 'z' WHERE a = 'y'");
    Assert.That((byte[])Session.ExecuteScalar("SELECT big FROM t WHERE a = 'z'"), Is.EqualTo(Bytes(Threshold + 7, 3)));
    Exec("DELETE FROM t WHERE b = 11");
    Assert.That(Chunks(), Is.EqualTo(4));
    // A REPLACE removes the row it displaces, chunks and all.
    Exec("REPLACE INTO t VALUES ('x', 12, 1, ?)", Bytes(Threshold + 1, 4));
    Assert.That(Chunks(), Is.EqualTo(2));
    Assert.That((byte[])Session.ExecuteScalar("SELECT big FROM t WHERE a = 'x'"), Is.EqualTo(Bytes(Threshold + 1, 4)));
    // A collated key column keeps its value in the row too, out of row when long: the key's
    // maintenance reads it.
    Exec("CREATE TABLE k (name TEXT COLLATE NOCASE PRIMARY KEY, n INTEGER, big TEXT) WITHOUT ROWID");
    var name = new string('N', Threshold + 10);
    Exec("INSERT INTO k VALUES (?, 0, ?)", name, new string('b', Chunk));
    Exec("UPDATE k SET n = n + 1");
    Exec("REPLACE INTO k VALUES (?, 5, 'small')", name.ToLowerInvariant());
    Assert.That(Query("SELECT n, length(name), big, name = ? FROM k", name.ToLowerInvariant()), Is.EqualTo($"5|{name.Length}|small|1"));
    Assert.That(Chunks("k"), Is.EqualTo(1));
    Exec("DELETE FROM k");
    Assert.That(Chunks("k"), Is.EqualTo(0));
  }

  [Test]
  public void QueriesOverLargeColumns()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, g INTEGER, s TEXT, j JSON)");
    string Text(int i) => new string((char)('a' + i % 3), 5000 + i % 3) + "|" + i;
    for (var i = 0; i < 9; ++i)
    {
      var json = "{\"k\":" + i + ",\"pad\":\"" + new string('p', 6000) + "\"}";
      Exec("INSERT INTO t VALUES (?, ?, ?, ?)", i, i % 3, Text(i), json);
    }
    Assert.That(Query("SELECT id FROM t WHERE s = ?", Text(4)), Is.EqualTo("4"));
    Assert.That(Query("SELECT count(*) FROM t WHERE s LIKE 'b%|7'"), Is.EqualTo("1"));
    Assert.That(Query("SELECT count(*) FROM t WHERE s LIKE 'B%'"), Is.EqualTo("3"));
    Assert.That(Query("SELECT length(s) FROM t WHERE id = 5"), Is.EqualTo("5004"));
    Assert.That(Query("SELECT substr(s, 4999, 6) FROM t WHERE id = 5"), Is.EqualTo("cccc|5"));
    Assert.That(Query("SELECT sum(CAST(json_extract(j, '$.k') AS INTEGER)) FROM t"), Is.EqualTo("36"));
    Assert.That(Query("SELECT j ->> '$.k' FROM t WHERE CAST(json_extract(j, '$.k') AS INTEGER) = 3 AND json_valid(j)"), Is.EqualTo("3"));
    Assert.That(Query("SELECT id FROM t ORDER BY s DESC, id LIMIT 3"), Is.EqualTo("8\n5\n2"));
    Assert.That(Query("SELECT substr(s, 1, 1), count(*) FROM t GROUP BY s ORDER BY 1, 2 LIMIT 2"), Is.EqualTo("a|1\na|1"));
    Assert.That(Query("SELECT count(DISTINCT substr(s, 1, 5000)) FROM t"), Is.EqualTo("3"));
    Assert.That(Query("SELECT g, max(length(s)) FROM t GROUP BY g ORDER BY g"), Is.EqualTo("0|5002\n1|5003\n2|5004"));
    Assert.That(Query("SELECT a.id FROM t a JOIN t b ON a.s = b.s WHERE b.id = 6"), Is.EqualTo("6"));
    // An index over a large column keeps its values inline in the index.
    Exec("CREATE INDEX t_s ON t (s)");
    Assert.That(Query("SELECT id FROM t WHERE s = ?", Text(8)), Is.EqualTo("8"));
    Exec("UPDATE t SET s = ? WHERE id = 8", Text(80));
    Assert.That(Query("SELECT id FROM t WHERE s = ?", Text(80)), Is.EqualTo("8"));
    Assert.That(Query("SELECT count(*) FROM t WHERE s = ?", Text(8)), Is.EqualTo("0"));
  }

  [Test]
  public void IntegrityCheckFindsAMissingChunkAndAnOrphan()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var s = db.OpenSession();
    s.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, b BLOB)");
    s.Execute("INSERT INTO t VALUES (1, ?)", Bytes(3 * Chunk));
    Assert.That(s.ExecuteScalar("PRAGMA integrity_check"), Is.EqualTo("ok"));
    var chunks = KeysOf(db, db.Catalog.Tables["t"].OverflowStorageId);
    using (var tx = new Transaction(db.Store, readOnly: false, snapshotIsolation: false, recordUndo: false))
    {
      tx.Delete(chunks[1].Key, chunks[1].Value);
      Assert.That(tx.TryCommit(false), Is.True);
    }
    var problems = FirstColumn(s, "PRAGMA integrity_check");
    Assert.That(problems, Does.Contain("chunk 1 of 3 is missing"));
    Assert.That(() => s.ExecuteScalar("SELECT b FROM t"), Throws.InstanceOf<ZoneTreeSqlException>().With.Property("Code").EqualTo(ZoneTreeSqlErrorCode.Corrupt));
    // A chunk that belongs to no value.
    using (var tx = new Transaction(db.Store, readOnly: false, snapshotIsolation: false, recordUndo: false))
    {
      tx.Put(chunks[1].Key, chunks[1].Value, null);
      var b = new KeyBuilder();
      b.WriteInt64(db.Catalog.Tables["t"].OverflowStorageId);
      b.WriteInt64(99);
      b.WriteInt64(1);
      b.WriteInt64(0);
      tx.Put(b.ToKey(), [1, 2, 3], null);
      Assert.That(tx.TryCommit(false), Is.True);
    }
    // A temporary table with the same name must not hide a damaged main table.
    s.Execute("CREATE TEMP TABLE t(k INTEGER)");
    Assert.That(s.ExecuteScalar("PRAGMA temp.integrity_check"), Is.EqualTo("ok"));
    problems = FirstColumn(s, "PRAGMA integrity_check");
    Assert.That(problems, Does.Contain("1 out-of-row chunks of t belong to no value"));
  }

  /// <summary>Deletes one chunk of the table's only out-of-row value: a read of it then fails.</summary>
  static (StoreKey Key, byte[] Value) RemoveChunk(ZoneTreeSqlDatabase db, string table, int index)
  {
    var chunk = KeysOf(db, db.Catalog.Tables[table].OverflowStorageId)[index];
    using var tx = new Transaction(db.Store, readOnly: false, snapshotIsolation: false, recordUndo: false);
    tx.Delete(chunk.Key, chunk.Value);
    Assert.That(tx.TryCommit(false), Is.True);
    return chunk;
  }

  static void Restore(ZoneTreeSqlDatabase db, (StoreKey Key, byte[] Value) chunk)
  {
    using var tx = new Transaction(db.Store, readOnly: false, snapshotIsolation: false, recordUndo: false);
    tx.Put(chunk.Key, chunk.Value, null);
    Assert.That(tx.TryCommit(false), Is.True);
  }

  [Test]
  public void UpdatesAndDeletesDoNotReadTheValuesTheyLeave()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var s = db.OpenSession();
    s.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, n INTEGER, b BLOB, c TEXT)");
    s.Execute("INSERT INTO t VALUES (1, 0, ?, 'c'), (2, 0, zeroblob(10), ?)", Bytes(3 * Chunk), new string('x', 2 * Chunk));
    // With a chunk gone, statements that leave the value alone still run: they never read it.
    var removed = RemoveChunk(db, "t", 1);
    Assert.That(() => s.ExecuteScalar("SELECT length(b) FROM t WHERE id = 1"), Throws.InstanceOf<ZoneTreeSqlException>());
    s.Execute("UPDATE t SET n = n + 1, c = 'd' WHERE id = 1");
    s.Execute("UPDATE t SET n = n + 1 WHERE n > 0");
    Assert.That(s.ExecuteScalar("SELECT n FROM t WHERE id = 1"), Is.EqualTo(2L));
    Restore(db, removed);
    Assert.That((byte[])s.ExecuteScalar("SELECT b FROM t WHERE id = 1"), Is.EqualTo(Bytes(3 * Chunk)));
    RemoveChunk(db, "t", 1);
    Assert.That(s.Execute("DELETE FROM t WHERE id = 1"), Is.EqualTo(1));
    Assert.That(KeysOf(db, db.Catalog.Tables["t"].OverflowStorageId), Has.Count.EqualTo(2));
    Assert.That(s.ExecuteScalar("PRAGMA integrity_check"), Is.EqualTo("ok"));
    // A statement that reads the column reads the value: RETURNING, a SET over it, a trigger.
    Assert.That(s.ExecuteScalar("UPDATE t SET n = 9 RETURNING length(c)"), Is.EqualTo((long)2 * Chunk));
    s.Execute("CREATE TABLE audit (old TEXT, new TEXT)");
    s.Execute("CREATE TRIGGER t_u AFTER UPDATE ON t BEGIN INSERT INTO audit VALUES (substr(OLD.c, 1, 3), substr(NEW.c, -3)); END");
    s.Execute("UPDATE t SET n = 10");
    Assert.That(s.ExecuteScalar("SELECT old || new FROM audit"), Is.EqualTo("xxxxxx"));
    s.Execute("DROP TRIGGER t_u");
    s.Execute("CREATE TRIGGER t_d BEFORE DELETE ON t BEGIN INSERT INTO audit VALUES (length(OLD.c), NULL); END");
    s.Execute("DELETE FROM t");
    Assert.That(s.ExecuteScalar("SELECT old FROM audit WHERE new IS NULL"), Is.EqualTo((2 * Chunk).ToString(System.Globalization.CultureInfo.InvariantCulture)));
    Assert.That(KeysOf(db, db.Catalog.Tables["t"].OverflowStorageId), Is.Empty);
    Assert.That(s.ExecuteScalar("PRAGMA integrity_check"), Is.EqualTo("ok"));
  }

  [Test]
  public void AlterTableKeepsTheValues()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, a TEXT, b BLOB)");
    Exec("INSERT INTO t VALUES (1, ?, ?), (2, ?, ?)", new string('a', Chunk + 1), Bytes(Chunk + 2), new string('A', Threshold + 1), Bytes(2 * Chunk, 2));
    Assert.That(Chunks(), Is.EqualTo(2 + 2 + 1 + 2));
    Exec("ALTER TABLE t RENAME COLUMN a TO s");
    Exec("ALTER TABLE t ADD COLUMN extra TEXT DEFAULT 'e'");
    Exec("ALTER TABLE t RENAME TO u");
    Assert.That(Query("SELECT id, length(s), length(b), extra FROM u ORDER BY id"), Is.EqualTo($"1|{Chunk + 1}|{Chunk + 2}|e\n2|{Threshold + 1}|{2 * Chunk}|e"));
    // A dropped column's chunks stay with the old rows until they are written again or deleted.
    Exec("ALTER TABLE u DROP COLUMN b");
    Assert.That(Chunks("u"), Is.EqualTo(7));
    Assert.That(Query("PRAGMA integrity_check"), Is.EqualTo("ok"));
    Exec("UPDATE u SET extra = 'f' WHERE id = 1");
    Assert.That(Chunks("u"), Is.EqualTo(5));
    Exec("DELETE FROM u WHERE id = 2");
    Assert.That(Chunks("u"), Is.EqualTo(2));
    Assert.That(Query("SELECT length(s), extra FROM u"), Is.EqualTo($"{Chunk + 1}|f"));
  }

  [Test]
  public void CopiesWriteTheirOwnChunks()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, b BLOB, s TEXT)");
    Exec("INSERT INTO t VALUES (1, ?, ?), (2, X'00', ?)", Bytes(Chunk + 3), new string('s', Threshold + 9), new string('z', 3 * Chunk));
    Exec("CREATE TABLE copy AS SELECT * FROM t");
    Exec("CREATE TABLE other (id INTEGER PRIMARY KEY, b BLOB, s TEXT)");
    Exec("INSERT INTO other SELECT id + 10, b, s FROM t");
    Exec("INSERT INTO other (id, b, s) SELECT id + 20, b, s FROM other WHERE id = 11");
    Assert.That(Chunks("copy"), Is.EqualTo(Chunks("t")));
    Assert.That(Chunks("other"), Is.EqualTo(Chunks("t") + 3));
    Exec("DELETE FROM t");
    Assert.That((byte[])Session.ExecuteScalar("SELECT b FROM copy WHERE id = 1"), Is.EqualTo(Bytes(Chunk + 3)));
    Assert.That((byte[])Session.ExecuteScalar("SELECT b FROM other WHERE id = 31"), Is.EqualTo(Bytes(Chunk + 3)));
    Assert.That(Query("SELECT length(s) FROM other ORDER BY id"), Is.EqualTo($"{Threshold + 9}\n{3 * Chunk}\n{Threshold + 9}"));
  }

  [Test]
  public void GeneratedColumnsReturningUpsertAndForeignKeys()
  {
    Exec("CREATE TABLE p (id INTEGER PRIMARY KEY, body TEXT, n INTEGER GENERATED ALWAYS AS (length(body)) STORED, tag TEXT GENERATED ALWAYS AS (substr(body, 1, 2) || body) VIRTUAL)");
    Exec("CREATE TABLE c (id INTEGER PRIMARY KEY, p INTEGER REFERENCES p (id) ON DELETE CASCADE, data BLOB)");
    var body = new string('b', Chunk + 5);
    Assert.That(Session.ExecuteScalar("INSERT INTO p (id, body) VALUES (1, ?) RETURNING n", body), Is.EqualTo((long)body.Length));
    Assert.That(Query("SELECT n, length(tag) FROM p"), Is.EqualTo($"{body.Length}|{body.Length + 2}"));
    Exec("INSERT INTO c VALUES (1, 1, ?), (2, 1, ?)", Bytes(2 * Chunk), Bytes(Chunk + 1, 2));
    Assert.That(Session.ExecuteScalar("UPDATE c SET data = data WHERE id = 1 RETURNING length(data)"), Is.EqualTo((long)2 * Chunk));
    // An upsert reads the row it updates, and writes the new value's chunks.
    Exec("INSERT INTO c VALUES (1, 1, ?) ON CONFLICT (id) DO UPDATE SET data = excluded.data || c.data", Bytes(Threshold, 3));
    Assert.That(Query("SELECT length(data) FROM c WHERE id = 1"), Is.EqualTo((2 * Chunk + Threshold).ToString()));
    Exec("INSERT INTO c VALUES (2, 1, ?) ON CONFLICT DO NOTHING", Bytes(3 * Chunk));
    Exec("REPLACE INTO c VALUES (2, 1, ?)", Bytes(Threshold + 2, 4));
    Assert.That((byte[])Session.ExecuteScalar("SELECT data FROM c WHERE id = 2"), Is.EqualTo(Bytes(Threshold + 2, 4)));
    Exec("UPDATE p SET body = ? WHERE id = 1", body + "!");
    Assert.That(Query("SELECT n FROM p"), Is.EqualTo((body.Length + 1).ToString()));
    // A large generated column computed again to the same value keeps its chunks.
    Exec("CREATE TABLE g (id INTEGER PRIMARY KEY, n INTEGER, body TEXT, copy TEXT GENERATED ALWAYS AS (body || '') STORED)");
    Exec("INSERT INTO g (id, n, body) VALUES (1, 0, ?)", body);
    var chunks = KeysOf(Database, Database.Catalog.Tables["g"].OverflowStorageId);
    Assert.That(chunks, Has.Count.EqualTo(4));
    Exec("UPDATE g SET n = 1");
    var after = KeysOf(Database, Database.Catalog.Tables["g"].OverflowStorageId);
    for (var i = 0; i < chunks.Count; ++i)
      Assert.That(after[i].Value, Is.SameAs(chunks[i].Value));
    Assert.That(Query("SELECT copy = body FROM g"), Is.EqualTo("1"));
    // The cascade deletes the children's chunks with them.
    Exec("DELETE FROM p WHERE id = 1");
    Assert.That(Query("SELECT count(*) FROM c"), Is.EqualTo("0"));
    Assert.That(Chunks("c"), Is.EqualTo(0));
    Assert.That(Chunks("p"), Is.EqualTo(0));
  }

  [Test]
  public void TheRowCacheHoldsRowsWithoutTheirValues()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, n INTEGER, b BLOB)");
    Exec("INSERT INTO t VALUES (1, 1, ?)", Bytes(2 * Chunk));
    using var read = Session.Prepare("SELECT n, length(b) FROM t WHERE id = 1");
    using var value = Session.Prepare("SELECT b FROM t WHERE id = 1");
    for (var i = 0; i < 4; ++i)
    {
      Assert.That(read.Step() && read.GetInt64(0) == i + 1 && read.GetInt64(1) == (i < 2 ? 2 * Chunk : Chunk + 1), Is.True);
      read.Reset();
      Assert.That(value.Step(), Is.True);
      Assert.That(value.GetBlob(0), Is.EqualTo(i < 2 ? Bytes(2 * Chunk) : Bytes(Chunk + 1, 2)));
      value.Reset();
      Exec("UPDATE t SET n = n + 1");
      if (i == 1)
        Exec("UPDATE t SET b = ?", Bytes(Chunk + 1, 2));
    }
  }

  [Test]
  public void VacuumIntoCopiesTheChunks()
  {
    var target = Path.Combine(Path.GetTempPath(), "ztsql-outofrow-copy-" + Guid.NewGuid().ToString("N"));
    try
    {
      Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, b BLOB)");
      Exec("INSERT INTO t VALUES (1, ?)", Bytes(3 * Chunk + 1));
      Exec("CREATE TABLE gone (id INTEGER PRIMARY KEY, b BLOB)");
      Exec("INSERT INTO gone VALUES (1, ?)", Bytes(2 * Chunk));
      Exec("DROP TABLE gone");
      Exec("VACUUM INTO ?", target);
      Exec("VACUUM");
      using var copy = ZoneTreeSqlDatabase.Open(target);
      using var s = copy.OpenSession();
      Assert.That((byte[])s.ExecuteScalar("SELECT b FROM t"), Is.EqualTo(Bytes(3 * Chunk + 1)));
      Assert.That(s.ExecuteScalar("PRAGMA integrity_check"), Is.EqualTo("ok"));
    }
    finally
    {
      if (Directory.Exists(target))
        Directory.Delete(target, true);
    }
  }

  [Test]
  public void TheThresholdIsAnOptionAndValuesRecordWhereTheyAre()
  {
    var path = Path.Combine(Path.GetTempPath(), "ztsql-threshold-" + Guid.NewGuid().ToString("N"));
    try
    {
      using (var db = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { DataDirectory = path, OutOfRowThreshold = 0 }))
      using (var s = db.OpenSession())
      {
        // Every value longer than 0 bytes goes out of row; the empty one stays.
        s.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, n INTEGER, s TEXT)");
        s.Execute("INSERT INTO t VALUES (1, 0, 'a'), (2, 0, ''), (3, 0, ?)", new string('x', 5000));
        Assert.That(KeysOf(db, db.Catalog.Tables["t"].OverflowStorageId), Has.Count.EqualTo(2));
        Assert.That(s.ExecuteScalar("SELECT group_concat(s, ',') FROM t WHERE id < 3"), Is.EqualTo("a,"));
      }
      // Off: new values stay in their rows; the values out of row stay there, and read as before.
      using (var db = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { DataDirectory = path, OutOfRowThreshold = int.MaxValue }))
      using (var s = db.OpenSession())
      {
        s.Execute("INSERT INTO t VALUES (4, 0, ?)", new string('y', 3 * Chunk));
        s.Execute("UPDATE t SET n = 1");
        Assert.That(KeysOf(db, db.Catalog.Tables["t"].OverflowStorageId), Has.Count.EqualTo(2));
        Assert.That(s.ExecuteScalar("SELECT sum(length(s)) FROM t"), Is.EqualTo(1L + 5000 + 3 * Chunk));
        // A value written again moves inline.
        s.Execute("UPDATE t SET s = s || '!' WHERE id = 3");
        Assert.That(KeysOf(db, db.Catalog.Tables["t"].OverflowStorageId), Has.Count.EqualTo(1));
        Assert.That(s.ExecuteScalar("PRAGMA integrity_check"), Is.EqualTo("ok"));
      }
      Assert.That(() => ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { InMemory = true, OutOfRowThreshold = -1 }), Throws.InstanceOf<ArgumentOutOfRangeException>());
      var builder = new ZoneTreeSqlConnectionStringBuilder("Data Source=:memory:;Out Of Row Threshold=100");
      Assert.That(builder.OutOfRowThreshold, Is.EqualTo(100));
      Assert.That(new ZoneTreeSqlConnectionStringBuilder("Data Source=x").OutOfRowThreshold, Is.EqualTo(4096));
    }
    finally
    {
      if (Directory.Exists(path))
        Directory.Delete(path, true);
    }
  }

  [Test]
  public void ValuesOverTheMaximumLengthAreTooBig()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, b BLOB)");
    Assert.That(() => Exec("SELECT zeroblob(1000000001)"), Throws.InstanceOf<ZoneTreeSqlException>().With.Property("Code").EqualTo(ZoneTreeSqlErrorCode.TooBig));
    Assert.That(() => Exec("SELECT randomblob(1000000001)"), Throws.InstanceOf<ZoneTreeSqlException>().With.Property("Code").EqualTo(ZoneTreeSqlErrorCode.TooBig));
    // A value's length is checked before its bytes are read: this one claims more bytes than it has.
    using var insert = Session.Prepare("INSERT INTO t VALUES (1, ?)");
    insert.Bind(1, Types.SqlValue.Blob(new Types.BytesRef(new byte[16], 0, Overflow.MaxLength + 1)));
    Assert.That(() => insert.Execute(), Throws.InstanceOf<ZoneTreeSqlException>().With.Property("Code").EqualTo(ZoneTreeSqlErrorCode.TooBig).And.Message.EqualTo("string or blob too big"));
    Assert.That(Query("SELECT count(*) FROM t"), Is.EqualTo("0"));
  }

  [Test]
  public void LargeTransactionsTempTablesAndParallelScans()
  {
    // Every non-empty value out of row: many chunk writes, which a large transaction hands to
    // background workers or ingests into the disk segment.
    using var db = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { InMemory = true, OutOfRowThreshold = 0, MaxDegreeOfParallelism = 4, ForceParallelPartitions = 5 });
    using var s = db.OpenSession();
    s.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, s TEXT)");
    s.Execute("BEGIN");
    for (var i = 0; i < 6000; ++i)
      s.Execute("INSERT INTO t VALUES (?, ?)", i, "value " + i);
    // Its own writes, some still with the workers, read back inside the transaction.
    Assert.That(s.ExecuteScalar("SELECT s FROM t WHERE id = 5999"), Is.EqualTo("value 5999"));
    Assert.That(s.ExecuteScalar("SELECT count(*) FROM t WHERE s LIKE 'value 1%'"), Is.EqualTo(1111L));
    s.Execute("COMMIT");
    s.Execute("INSERT INTO t SELECT value, 'bulk ' || value FROM generate_series(10000, 59999)");
    Assert.That(KeysOf(db, db.Catalog.Tables["t"].OverflowStorageId), Has.Count.EqualTo(56000));
    // Parallel workers read the chunks at the statement's snapshot.
    Assert.That(s.ExecuteScalar("SELECT sum(length(s)) FROM t"), Is.EqualTo(Enumerable.Range(0, 6000).Sum(i => ("value " + i).Length) + Enumerable.Range(10000, 50000).Sum(i => ("bulk " + i).Length)));
    Assert.That(s.ExecuteScalar("SELECT max(s) FROM t"), Is.EqualTo("value 999"));
    // A TEMP table's chunks live under a TEMP storage id and go with it.
    s.Execute("CREATE TEMP TABLE tt (id INTEGER PRIMARY KEY, b BLOB)");
    s.Execute("INSERT INTO tt VALUES (1, zeroblob(70000)), (2, X'0102')");
    var temp = s.Catalog.Tables["tt"].OverflowStorageId;
    Assert.That(temp, Is.GreaterThanOrEqualTo(ZoneTreeSqlDatabase.TemporaryIdStart));
    Assert.That(KeysOf(db, temp), Has.Count.EqualTo(3));
    // Shrinks to one chunk: with threshold 0 even one byte is out of row.
    s.Execute("UPDATE tt SET b = X'03' WHERE id = 1");
    Assert.That(KeysOf(db, temp), Has.Count.EqualTo(2));
    Assert.That(s.ExecuteScalar("PRAGMA integrity_check"), Is.EqualTo("ok"));
    s.Execute("DROP TABLE tt");
    Assert.That(KeysOf(db, temp), Is.Empty);
    s.Execute("DELETE FROM t WHERE id % 2 = 0");
    Assert.That(KeysOf(db, db.Catalog.Tables["t"].OverflowStorageId), Has.Count.EqualTo(28000));
    Assert.That(s.ExecuteScalar("PRAGMA integrity_check"), Is.EqualTo("ok"));
  }

  [Test]
  public void BinaryConcatenationPreservesBytesAndType()
  {
    Exec("CREATE TABLE b(v BLOB); INSERT INTO b VALUES(X'FF00'), (NULL)");
    Assert.That(Query("SELECT typeof(v || X'41'), length(v || X'41'), hex(v || X'41') FROM b ORDER BY rowid"),
        Is.EqualTo("blob|3|FF0041\nnull|NULL|NULL"));
    Assert.That(Query("SELECT typeof(X'FF' || X'00'), typeof(X'41' || 'z')"), Is.EqualTo("blob|text"));
    using var read = Session.Prepare("SELECT ?1 || ?2");
    read.Bind(1, new byte[] { 255, 0 });
    read.Bind(2, new byte[] { 65 });
    Assert.That(read.Step(), Is.True);
    Assert.That(read.GetValue(0).ToObject(), Is.EqualTo(new byte[] { 255, 0, 65 }));
    read.Reset();
    read.Bind(1, "A");
    Assert.That(read.Step(), Is.True);
    Assert.That(read.GetValue(0).ToObject(), Is.EqualTo("AA"));
  }
}
