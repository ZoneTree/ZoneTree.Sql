using ZoneTree.Sql.Storage;

namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>
/// Disk segments search store keys by their 16-byte prefixes, then compare the keys that
/// tie. The prefixes must keep the key order, and reads must find keys that share them.
/// </summary>
public sealed class KeyPrefixTests : SqlTestBase
{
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
