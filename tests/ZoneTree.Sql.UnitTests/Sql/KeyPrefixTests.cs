using ZoneTree.Sql.Storage;

namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>
/// Disk segments search store keys by their 16-byte prefixes, then compare the keys that
/// tie. The prefixes must keep the key order, and reads must find keys that share them.
/// </summary>
public sealed class KeyPrefixTests : SqlTestBase
{
  [Test]
  public void RangeProjectionRebindsWithNullsOverflowAndDifferentLayouts()
  {
    Exec("""
        CREATE TABLE t(id INTEGER PRIMARY KEY, category TEXT, flag INTEGER, note TEXT, amount DECIMAL(8,2));
        CREATE INDEX ix ON t(category,flag);
        INSERT INTO t VALUES(-1,'a',1,'old',2.50);
        ALTER TABLE t ADD COLUMN extra INTEGER DEFAULT 8;
        INSERT INTO t VALUES(2,'a',1,NULL,NULL,NULL),(3,'a',1,'new',4.50,9),
            (4,'b',2,repeat('z',8192),8,3),(5,'b',2,'last',1.25,4);
        """);
    const string sql = """
        SELECT id, note, rowid, extra, amount, id FROM t INDEXED BY ix
        WHERE category=? AND flag=? ORDER BY id LIMIT ?
        """;
    using var q = Session.Prepare(sql);
    for (var i = 0; i < 3; ++i)
    {
      q.Bind(1, i == 1 ? "b" : "a");
      q.Bind(2, i == 1 ? 2 : 1);
      q.Bind(3, i == 0 ? 1 : 10);
      var ids = new List<long>();
      while (q.Step())
      {
        var id = q.GetInt64(0);
        ids.Add(id);
        Assert.That(q.GetInt64(2), Is.EqualTo(id));
        Assert.That(q.GetInt64(5), Is.EqualTo(id));
        if (id == 2)
        {
          for (var c = 1; c < 5; ++c)
            if (c != 2)
              Assert.That(q.GetValue(c).IsNull, Is.True);
          continue;
        }
        Assert.That(q.GetInt64(3), Is.EqualTo(id switch { -1 => 8, 3 => 9, 4 => 3, _ => 4 }));
        Assert.That(q.GetString(1), Is.EqualTo(id switch { -1 => "old", 3 => "new", 4 => new string('z', 8192), _ => "last" }));
        Assert.That(q.GetValue(4).DecimalValue, Is.EqualTo(id switch { -1 => 2.50m, 3 => 4.50m, 4 => 8m, _ => 1.25m }));
      }
      Assert.That(ids, Is.EqualTo(i switch { 0 => new[] { -1L }, 1 => new[] { 4L, 5L }, _ => new[] { -1L, 2L, 3L } }));
      q.Reset();
    }
  }

  [Test]
  public void SkippingVariableIndexColumnsFindsTheSameSuffixAsReadingThem()
  {
    var builder = new KeyBuilder();
    byte[][] samples = [[], [0], [1, 0, 0, 255, 0], "abc"u8.ToArray()];
    foreach (var descending in new[] { false, true })
      foreach (var bytes in samples)
        foreach (var number in new[] { decimal.MinValue, -0.000123m, 0m, 12.30m, decimal.MaxValue })
        {
          builder.Clear();
          builder.WriteText("a\0b"u8, descending);
          builder.WriteBlob(bytes, descending);
          builder.WriteDecimal(number, descending);
          builder.WriteInt64(12345);
          var key = builder.ToArray();
          var skip = new KeyReader(key);
          var read = new KeyReader(key);
          skip.Skip();
          Assert.That(read.ReadBytes().ToUtf16(), Is.EqualTo("a\0b"));
          Assert.That(skip.Position, Is.EqualTo(read.Position));
          skip.Skip();
          Assert.That(read.ReadBytes().Span.ToArray(), Is.EqualTo(bytes));
          Assert.That(skip.Position, Is.EqualTo(read.Position));
          skip.Skip();
          Assert.That(read.ReadDecimal(), Is.EqualTo(number));
          Assert.That(skip.Position, Is.EqualTo(read.Position));
          Assert.That(skip.ReadInt64(), Is.EqualTo(12345L));
          Assert.That(skip.AtEnd, Is.True);
        }
  }

  [Test]
  public void InlineIntegerSeeksMatchTheStoredEncoding()
  {
    var builder = new KeyBuilder();
    foreach (var storage in new[] { int.MinValue, -1, 0, 1, 255, 256, 65536, int.MaxValue })
    {
      builder.Clear();
      builder.WriteInt64(storage);
      var prefix = builder.ToKey();
      foreach (var id in new long[] { long.MinValue, -1, 0, 1, 255, 256, 65535, 65536, 16777215, 16777216,
          4294967295, 4294967296, 1099511627775, 1099511627776, 281474976710655, 281474976710656, long.MaxValue })
      {
        var stored = TableCodec.RowidKey(builder, storage, id);
        var packed = prefix.TryAppendInteger(id, out var key);
        Assert.That(packed, Is.EqualTo(id >= 0 && stored.Length <= sizeof(ulong)));
        if (packed)
          Assert.That(StoreKey.Compare(in stored, in key), Is.Zero);
      }
    }
  }

  [Test]
  public void PreparedIntegerSeeksRebindAcrossWidthsMissesAndNulls()
  {
    Exec("CREATE TABLE k (id INTEGER PRIMARY KEY, label TEXT)");
    long[] ids = [long.MinValue, -256, -1, 0, 1, 256, 65536, 4294967296, long.MaxValue];
    foreach (var id in ids)
      Exec("INSERT INTO k VALUES (?, ?)", id, id.ToString());
    using var query = Session.Prepare("SELECT ?1, label FROM k WHERE id = ?2");
    query.Bind(1, 7L);
    foreach (var id in ids)
    {
      query.Bind(2, id);
      Assert.That(query.Step(), Is.True);
      Assert.That(query.GetString(1), Is.EqualTo(id.ToString()));
      Assert.That(query.Step(), Is.False);
      query.Reset();
      query.BindNull(2);
      Assert.That(query.Step(), Is.False);
      query.Reset();
      query.Bind(2, 255L);
      Assert.That(query.Step(), Is.False);
      query.Reset();
    }
  }

  [TestCase("ASC")]
  [TestCase("DESC")]
  public void LeadingIntegerProjectionPreservesSignWidthAndRangeBounds(string direction)
  {
    long[] ids = [long.MinValue, -65536, -256, -1, 0, 1, 255, 256, 65535, 65536, 16777215, 16777216,
        4294967295, 4294967296, 1099511627775, 1099511627776, long.MaxValue];
    Exec($"CREATE TABLE k (id INT, sub TEXT, payload TEXT, PRIMARY KEY (id {direction}, sub))");
    foreach (var id in ids)
      Exec("INSERT INTO k VALUES (?, ?, ?)", id, new string('x', 40), "payload");
    Check();
    Database.Checkpoint();
    Check();

    void Check()
    {
      Assert.That(Query("SELECT id FROM k ORDER BY id"), Is.EqualTo(string.Join("\n", ids)));
      Assert.That(Query("SELECT id FROM k ORDER BY id DESC LIMIT 10"), Is.EqualTo(string.Join("\n", ids.Reverse().Take(10))));
      Assert.That(Query("SELECT id FROM k WHERE id BETWEEN ? AND ? ORDER BY id", -256, 65536),
          Is.EqualTo(string.Join("\n", ids.Where(x => x >= -256 && x <= 65536))));
    }
  }

  [Test]
  public void NullableIntegerAndTemporalIndexKeysMatchStoredColumns()
  {
    Exec("CREATE TABLE k (id INT PRIMARY KEY, a INT, b DATE, c TIMESTAMP, d TIME)");
    Exec("CREATE INDEX k_abc ON k (a DESC, b, c, d)");
    for (var i = 1; i <= 180; ++i)
    {
      if (i % 3 == 0)
        Exec("INSERT INTO k VALUES (?, NULL, NULL, NULL, NULL)", i);
      else
        Exec("INSERT INTO k VALUES (?, ?, ?, ?, ?)", i, i, new DateOnly(2000, 1, 1), new DateTime(2001, 4, 3), new TimeOnly(2, 1));
    }
    const string sql = "SELECT a, b, c, d, id FROM k ORDER BY a DESC, b, c, d, id";
    var indexed = Query(sql);
    Exec("DROP INDEX k_abc");
    Assert.That(indexed, Is.EqualTo(Query(sql)));
  }

  [Test]
  public void PrefixesKeepTheKeyOrder()
  {
    var random = new Random(3);
    var keys = new List<StoreKey>();
    for (var i = 0; i < 2000; ++i)
    {
      // Short and long keys over few byte values, so many share their first 16 bytes.
      var bytes = new byte[random.Next(0, 24)];
      for (var j = 0; j < bytes.Length; ++j)
        bytes[j] = (byte)(j < 12 ? random.Next(2) : random.Next(256));
      keys.Add(StoreKey.From(bytes));
    }
    var provider = StoreKeyPrefixProvider.Instance;
    for (var i = 0; i < keys.Count; ++i)
    {
      for (var j = 0; j < 30; ++j)
      {
        var x = keys[i];
        var y = keys[random.Next(keys.Count)];
        var order = StoreKey.Compare(in x, in y);
        var prefixOrder = provider.GetPrefix(in x).CompareTo(provider.GetPrefix(in y));
        if (order == 0)
          Assert.That(prefixOrder, Is.Zero);
        else if (prefixOrder != 0)
          Assert.That(Math.Sign(prefixOrder), Is.EqualTo(Math.Sign(order)), $"{x} {y}");
      }
    }
  }

  [Test]
  public void PointReadsFindKeysThatSharePrefixes()
  {
    // Text keys that share their first 20 characters, so their store keys tie on the prefix.
    Exec("CREATE TABLE t (k TEXT PRIMARY KEY, v INTEGER) STRICT");
    Exec("CREATE UNIQUE INDEX t_v ON t (v)");
    Exec("BEGIN");
    for (var i = 0; i < 3000; ++i)
      Exec("INSERT INTO t VALUES (?, ?)", $"a-shared-prefix-of-20-{i:D5}", i);
    Exec("COMMIT");
    Database.Checkpoint();
    Exec("UPDATE t SET v = v + 100000 WHERE v % 3 = 0");
    Exec("DELETE FROM t WHERE v % 7 = 1");
    Database.Checkpoint();
    for (var i = 0; i < 3000; ++i)
    {
      var v = i % 3 == 0 ? i + 100000 : i;
      var expected = v % 7 == 1 ? "" : v.ToString();
      Assert.That(Query("SELECT v FROM t WHERE k = ?", $"a-shared-prefix-of-20-{i:D5}"), Is.EqualTo(expected));
      Assert.That(Query("SELECT k FROM t WHERE v = ?", v), Is.EqualTo(expected == "" ? "" : $"a-shared-prefix-of-20-{i:D5}"));
    }
    Assert.That(Query("SELECT count(*) FROM t WHERE k = 'a-shared-prefix-of-20-'"), Is.EqualTo("0"));
    Assert.That(Query("SELECT count(*) FROM t WHERE k = 'a-shared-prefix-of-20-00000x'"), Is.EqualTo("0"));
  }
}
