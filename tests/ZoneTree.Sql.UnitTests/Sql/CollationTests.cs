using System.Globalization;
using System.Text;

namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>Collations an application registers: in COLLATE, column collations, indexes and joins.</summary>
public sealed class CollationTests : SqlTestBase
{
  static readonly CompareInfo German = CultureInfo.GetCultureInfo("de-DE").CompareInfo;

  [OneTimeSetUp]
  public void Register()
  {
    ZoneTreeSqlDatabase.RegisterCollation("de_ci", German, CompareOptions.IgnoreCase);
    // Orders by length, then bytes: a function of the application's own.
    ZoneTreeSqlDatabase.RegisterCollation("by_length", utf8 =>
    {
      var key = new byte[4 + utf8.Length];
      System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(key, utf8.Length);
      utf8.CopyTo(key.AsSpan(4));
      return key;
    });
  }

  [Test]
  public void OrdersAndCompares()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, s TEXT)");
    Exec("INSERT INTO t VALUES (1, 'Birne'), (2, 'äpfel'), (3, 'Apfel'), (4, 'zebra'), (5, 'Äpfel')");
    var expected = new[] { "Apfel", "äpfel", "Äpfel", "Birne", "zebra" }
        .OrderBy(x => x, StringComparer.Create(CultureInfo.GetCultureInfo("de-DE"), CompareOptions.IgnoreCase)).ThenBy(x => x, StringComparer.Ordinal);
    Assert.That(Query("SELECT s FROM t ORDER BY s COLLATE de_ci, s"), Is.EqualTo(string.Join("\n", expected)));
    Assert.That(Query("SELECT count(*) FROM t WHERE s = 'ÄPFEL' COLLATE de_ci"), Is.EqualTo("2"));
    Assert.That(Query("SELECT count(DISTINCT s COLLATE de_ci) FROM t"), Is.EqualTo("4"));
    Assert.That(Query("SELECT s FROM t ORDER BY s COLLATE by_length, s LIMIT 2"), Is.EqualTo("Apfel\nBirne"));
    Assert.That(() => Query("SELECT s FROM t ORDER BY s COLLATE nope"), Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("no such collation sequence"));
  }

  [Test]
  public void ColumnsIndexesAndJoins()
  {
    Exec("CREATE TABLE p (name TEXT COLLATE de_ci PRIMARY KEY, n INTEGER)");
    Exec("INSERT INTO p VALUES ('Straße', 1), ('apfel', 2)");
    Assert.That(() => Exec("INSERT INTO p VALUES ('APFEL', 3)"), Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("UNIQUE"));
    Assert.That(Query("SELECT n FROM p WHERE name = 'STRASSE'"), Is.EqualTo(German.Compare("Straße", "STRASSE", CompareOptions.IgnoreCase) == 0 ? "1" : ""));
    Exec("CREATE TABLE c (id INTEGER PRIMARY KEY, pname TEXT)");
    Exec("CREATE INDEX c_name ON c (pname COLLATE de_ci)");
    Exec("INSERT INTO c VALUES (1, 'Apfel'), (2, 'APFEL'), (3, 'birne')");
    Assert.That(Query("SELECT id FROM c WHERE pname = 'apfel' COLLATE de_ci ORDER BY id"), Is.EqualTo("1\n2"));
    Assert.That(Query("SELECT c.id, p.n FROM c JOIN p ON p.name = c.pname ORDER BY c.id"), Is.EqualTo("1|2\n2|2"));
    Assert.That(Query("SELECT pname COLLATE de_ci AS k, count(*) FROM c GROUP BY 1 ORDER BY 1"), Is.EqualTo("Apfel|2\nbirne|1"));
  }

  [Test]
  public void SurvivesReopen()
  {
    var root = Path.Combine(Path.GetTempPath(), "ztsql-collation-" + Guid.NewGuid().ToString("N"));
    try
    {
      using (var db = ZoneTreeSqlDatabase.Open(root))
      using (var s = db.OpenSession())
      {
        s.Execute("CREATE TABLE w (word TEXT COLLATE by_length PRIMARY KEY)");
        s.Execute("INSERT INTO w VALUES ('ccc'), ('a'), ('bb')");
      }
      using (var db = ZoneTreeSqlDatabase.Open(root))
      using (var s = db.OpenSession())
      {
        using var q = s.Prepare("SELECT word FROM w ORDER BY word");
        var rows = new List<string>();
        while (q.Step())
          rows.Add(q.GetString(0));
        Assert.That(rows, Is.EqualTo(new[] { "a", "bb", "ccc" }));
        using var t = s.Prepare("SELECT sql FROM sqlite_schema WHERE name = 'w'");
        Assert.That(t.Step(), Is.True);
        Assert.That(t.GetString(0), Does.Contain("COLLATE by_length"));
      }
    }
    finally
    {
      if (Directory.Exists(root))
        Directory.Delete(root, true);
    }
  }

  [Test]
  public void ANameKeepsItsOrder()
  {
    ZoneTreeSqlCollation key = utf8 => utf8.ToArray();
    ZoneTreeSqlDatabase.RegisterCollation("same_twice", key);
    ZoneTreeSqlDatabase.RegisterCollation("same_twice", key);
    Assert.That(() => ZoneTreeSqlDatabase.RegisterCollation("same_twice", utf8 => Encoding.UTF8.GetBytes("x")), Throws.InvalidOperationException);
    Assert.That(() => ZoneTreeSqlDatabase.RegisterCollation("NOCASE", key), Throws.ArgumentException);
  }
}
