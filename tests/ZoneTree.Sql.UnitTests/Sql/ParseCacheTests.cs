using ZoneTree.Sql.Parsing;

namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>The database's parse cache, which keeps the statements of the texts its sessions parsed.</summary>
public sealed class ParseCacheTests
{
  /// <summary>
  /// The cache is bounded by the bytes its texts hold as well as by their number, and past either it goes on
  /// caching: it drops the texts no session took again, so the texts in use stay and later texts are kept too.
  /// </summary>
  [Test]
  public void IsBoundedByBytesAndTextsAndKeepsCaching()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    var hot = new Dictionary<string, List<Statement>>();
    for (var i = 0; i < 8; ++i)
      hot[$"SELECT {i} AS hot"] = db.Parse($"SELECT {i} AS hot");
    var script = string.Concat(Enumerable.Repeat("SELECT ?1, :a;", 1500));

    // Scripts whose statements hold about 0.9 MB each: 400 of them hold far more than the cache may.
    GC.Collect(2, GCCollectionMode.Forced, true, true);
    var before = GC.GetTotalMemory(true);
    for (var i = 0; i < 400; ++i)
    {
      db.Parse(script + $"SELECT {i};");
      foreach (var text in hot.Keys)
        db.Parse(text);
    }
    GC.Collect(2, GCCollectionMode.Forced, true, true);
    var held = GC.GetTotalMemory(true) - before;
    Assert.That(held, Is.LessThan(ZoneTreeSqlDatabase.ParseCacheBytes + (16 << 20)), "bytes the cache holds");
    foreach (var (text, statements) in hot)
      Assert.That(db.Parse(text), Is.SameAs(statements), text);

    // Past the number of texts, a later text is kept too.
    for (var i = 0; i < 3 * ZoneTreeSqlDatabase.ParseCacheTexts; ++i)
    {
      db.Parse($"SELECT {i} AS cold");
      if (i % 1000 == 0)
      {
        foreach (var text in hot.Keys)
          db.Parse(text);
      }
    }
    var late = db.Parse("SELECT 'late'");
    Assert.That(db.Parse("SELECT 'late'"), Is.SameAs(late));
    foreach (var (text, statements) in hot)
      Assert.That(db.Parse(text), Is.SameAs(statements), text);

    // A text whose statements would take more than an eighth of a generation's bytes is parsed and not kept.
    var huge = string.Concat(Enumerable.Repeat("SELECT ?1, :a;", 15_000));
    var parsed = db.Parse(huge);
    Assert.That(db.Parse(huge), Is.Not.SameAs(parsed));
  }
}
