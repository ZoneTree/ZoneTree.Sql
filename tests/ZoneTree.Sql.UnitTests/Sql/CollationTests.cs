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
  public void InSubqueriesDeduplicateByTheComparisonCollation()
  {
    Session.QueryMemoryLimit = 1024;
    Assert.That(Query("""
        SELECT 'A' COLLATE NOCASE IN (SELECT CASE WHEN value%2=1 THEN 'a' ELSE 'A' END FROM generate_series(1,5000)),
               'x' COLLATE RTRIM IN (SELECT 'x' || printf('%*s',value,'') FROM generate_series(1,80)),
               'ä' COLLATE de_ci IN (SELECT CASE WHEN value%2=1 THEN 'Ä' ELSE 'ä' END FROM generate_series(1,5000))
        """), Is.EqualTo("1|1|1"));
  }

  [Test]
  public void CollatedInSeeksUseOriginalTextForTheIndexKey()
  {
    Exec("""
        CREATE TABLE t(k TEXT COLLATE by_length);
        CREATE INDEX ix ON t(k);
        INSERT INTO t SELECT CAST(value AS TEXT) FROM generate_series(1,1000);
        CREATE TABLE keys(k TEXT);
        INSERT INTO keys VALUES('1'),('123'),('123'),(NULL);
        ANALYZE;
        """);
    const string sql = "SELECT k FROM t WHERE k IN (SELECT k FROM keys) ORDER BY k";
    Assert.That(Query("EXPLAIN QUERY PLAN " + sql), Does.Contain("SEARCH t"));
    Assert.That(Query(sql), Is.EqualTo("1\n123"));
  }

  [Test]
  public void FunctionResultUsesOnlyWrittenCollations()
  {
    Exec("CREATE TABLE c(id INTEGER PRIMARY KEY, s TEXT COLLATE NOCASE); INSERT INTO c VALUES (1,'a'),(2,'A')");
    Assert.That(Query("""
        SELECT upper(s)='a', upper(s COLLATE NOCASE)='a', substr(s,1)='A',
               min(s)='A', min(s COLLATE NOCASE)='A' COLLATE BINARY,
               min(s COLLATE NOCASE) OVER ()='A' COLLATE BINARY
        FROM c WHERE id=1 GROUP BY id
        """), Is.EqualTo("0|1|0|0|1|1"));
    Exec("DELETE FROM c WHERE upper(s)='a'");
    Assert.That(Query("SELECT id FROM c ORDER BY id"), Is.EqualTo("1\n2"));
  }

  [TestCase(null)]
  [TestCase("s")]
  [TestCase("s COLLATE BINARY")]
  public void InListCollationDoesNotDependOnListLengthOrIndex(string index)
  {
    Exec("CREATE TABLE c(id INTEGER PRIMARY KEY, s TEXT COLLATE NOCASE); INSERT INTO c VALUES (1,'a'),(2,'A')");
    if (index != null)
      Exec($"CREATE INDEX ix ON c({index})");
    Assert.That(Query("SELECT id FROM c WHERE s IN (?1 COLLATE BINARY)", "A"), Is.EqualTo("2"));
    Assert.That(Query("SELECT id FROM c WHERE s NOT IN ('Z', ?1 COLLATE BINARY)", "A"), Is.EqualTo("1"));
    Assert.That(Query("SELECT id FROM c WHERE s IN ('A' COLLATE BINARY,'Z')"), Is.EqualTo("2"));
    Assert.That(Query("SELECT s IN ('A' COLLATE BINARY,NULL) FROM c ORDER BY id"), Is.EqualTo("NULL\n1"));
    Exec("DELETE FROM c WHERE s IN ('A' COLLATE BINARY,'Z' COLLATE BINARY)");
    Assert.That(Query("SELECT id FROM c"), Is.EqualTo("1"));
  }

  [Test]
  public void ConflictingInListCollationsRequireAnExplicitLeftOperand()
  {
    const string list = "('A' COLLATE BINARY, 'Z' COLLATE NOCASE)";
    Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT 'a' IN " + list));
    Assert.That(Query("SELECT 'a' COLLATE NOCASE IN " + list), Is.EqualTo("1"));
  }

  [Test]
  public void DistinctRecognizesTheCollatedSortExpression()
  {
    Exec("CREATE TABLE c(s TEXT); INSERT INTO c VALUES ('B'),('a'),('A')");
    Assert.That(Query("SELECT DISTINCT s COLLATE NOCASE FROM c ORDER BY s COLLATE NOCASE"), Is.EqualTo("a\nB"));
    Assert.That(Query("SELECT DISTINCT min(s) COLLATE NOCASE FROM c GROUP BY s ORDER BY min(s) COLLATE NOCASE"),
        Is.EqualTo(Query("SELECT DISTINCT min(s) COLLATE NOCASE FROM c GROUP BY s ORDER BY 1")));
    Assert.That(Query("SELECT DISTINCT s FROM c ORDER BY s COLLATE NOCASE, s"), Is.EqualTo("A\na\nB"));
    Assert.That(() => Query("SELECT DISTINCT s FROM c ORDER BY length(s) COLLATE NOCASE"),
        Throws.TypeOf<ZoneTreeSqlException>());
  }

  [Test]
  public void BinaryGroupKeysCanBeComparedWithAnotherCollationAfterGrouping()
  {
    Exec("CREATE TABLE c(name TEXT); INSERT INTO c VALUES ('Alice'),('alice'),('alice'),('Bob')");
    Assert.That(Query("""
        SELECT name, count(*) FROM c GROUP BY name
        HAVING name COLLATE NOCASE = 'ALICE' ORDER BY name
        """), Is.EqualTo("Alice|1\nalice|2"));
    Assert.That(Query("""
        SELECT lower(name) COLLATE NOCASE AS label, count(*) FROM c
        GROUP BY lower(name) HAVING label = 'ALICE'
        """), Is.EqualTo("alice|3"));
    // A case-insensitive group cannot supply a unique binary spelling.
    Assert.That(() => Query("SELECT name, count(*) FROM c GROUP BY name COLLATE NOCASE"),
        Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("must appear in the GROUP BY"));
  }

  [Test]
  public void SortTermsRecognizeTheSameCollatedGroupingKey()
  {
    Exec("CREATE TABLE c(name TEXT); INSERT INTO c VALUES ('Bob'),('alice'),('Alice')");
    Assert.That(Query("""
        SELECT count(*) FROM c GROUP BY name COLLATE NOCASE ORDER BY name COLLATE NOCASE
        """), Is.EqualTo("2\n1"));
    Assert.That(Query("""
        SELECT trim(name) COLLATE NOCASE, count(*) FROM c
        GROUP BY trim(name) COLLATE NOCASE ORDER BY trim(name) COLLATE NOCASE DESC LIMIT 1
        """), Is.EqualTo("Bob|1"));
    Assert.That(() => Query("SELECT count(*) FROM c GROUP BY name COLLATE NOCASE ORDER BY name COLLATE BINARY"),
        Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("must appear in the GROUP BY"));
  }

  [Test]
  public void ChangingTheComparisonOfAnExtremumStillSelectsOneWinningRow()
  {
    Exec("CREATE TABLE c(id INTEGER, name TEXT); INSERT INTO c VALUES (1,'a'),(2,'B')");
    Assert.That(Query("""
        SELECT id, min(name) FROM c HAVING min(name) COLLATE NOCASE = 'b'
        """), Is.EqualTo("2|B"));
    Assert.That(() => Query("SELECT id, min(name), min(name COLLATE NOCASE) FROM c"),
        Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("must appear in the GROUP BY"));
  }

  [Test]
  public void ResultCollationDoesNotChangeMinOrMaxInputs()
  {
    Exec("CREATE TABLE c(k TEXT); INSERT INTO c VALUES ('a'),('B')");
    Assert.That(Query("""
        SELECT min(k), min(k) COLLATE NOCASE, min(k COLLATE NOCASE) COLLATE BINARY,
               max(k), max(k) COLLATE NOCASE, max(k COLLATE NOCASE) COLLATE BINARY
        FROM c
        """), Is.EqualTo("B|B|a|a|a|B"));
    Assert.That(Query("""
        SELECT min(k) OVER w COLLATE NOCASE, max(k COLLATE NOCASE) OVER w COLLATE BINARY
        FROM c WINDOW w AS (ORDER BY rowid) ORDER BY rowid
        """), Is.EqualTo("a|a\nB|B"));
    Assert.That(Query("SELECT min(k) COLLATE NOCASE = 'b', min(DISTINCT k) COLLATE NOCASE FROM c"), Is.EqualTo("1|B"));
  }

  [Test]
  public void CaseTestCollationsStayLocalToTheComparison()
  {
    Exec("CREATE TABLE c(k TEXT); INSERT INTO c VALUES ('B')");
    Assert.That(Query("""
        SELECT CASE WHEN k COLLATE NOCASE='b' THEN 'Y' ELSE 'N' END,
               (CASE WHEN k='b' COLLATE NOCASE AND 1 THEN 'Y' ELSE 'N' END)='y',
               (CASE WHEN 1 THEN 'Y' WHEN k COLLATE NOCASE='b' THEN 'N' END)='y',
               (CASE k COLLATE NOCASE WHEN 'b' THEN 'Y' END)='y',
               (CASE k WHEN 'b' COLLATE NOCASE THEN 'Y' END)='y'
        FROM c
        """), Is.EqualTo("Y|0|0|0|0"));
    Assert.That(Query("""
        SELECT (CASE WHEN 'A' COLLATE NOCASE='a' THEN 'Y' END)='y',
               (CASE WHEN 0 THEN 'N' ELSE 'Y' COLLATE NOCASE END)='y',
               (CASE WHEN 1 THEN 'Y' COLLATE NOCASE END) COLLATE BINARY='y'
        """), Is.EqualTo("0|1|0"));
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
  public void SimpleCaseComparesEachWhenSeparatelyFromItsResult()
  {
    Exec("CREATE TABLE c(k TEXT); INSERT INTO c VALUES ('a'),('A')");
    Assert.That(Query("""
        SELECT CASE k WHEN 'A' THEN 'yes' ELSE 'no' END COLLATE NOCASE,
               CASE k WHEN 'A' COLLATE NOCASE THEN 'yes' ELSE 'no' END,
               CASE k WHEN 'A' THEN 1 WHEN 'A' COLLATE NOCASE THEN 2 END
        FROM c ORDER BY rowid
        """), Is.EqualTo("no|yes|2\nyes|yes|1"));
    Assert.That(Query("""
        SELECT sum(CASE k WHEN 'A' THEN 1 ELSE 0 END),
               sum(CASE k WHEN 'A' COLLATE NOCASE THEN 1 ELSE 0 END)
        FROM c
        """), Is.EqualTo("1|2"));
    Assert.That(Query("SELECT count(*) FROM c WHERE (k='A') COLLATE NOCASE"), Is.EqualTo("1"));
    Assert.That(Query("SELECT count(*) FROM c WHERE k IN (SELECT 'A' COLLATE NOCASE)"), Is.EqualTo("2"));
    Assert.That(Query("SELECT count(*) FROM c WHERE k COLLATE BINARY IN (SELECT 'A' COLLATE NOCASE)"), Is.EqualTo("1"));
  }

  [Test]
  public void ExplicitBinaryOverridesDeclaredAndProjectedCollations()
  {
    Exec("CREATE TABLE names(name TEXT COLLATE NOCASE); INSERT INTO names VALUES ('Alice'); CREATE INDEX ix ON names(name)");
    Assert.That(Query("SELECT count(*) FROM names WHERE 'alice' COLLATE BINARY = name"), Is.EqualTo("0"));
    Assert.That(Query("SELECT count(*) FROM names WHERE ?1 COLLATE BINARY = name", "alice"), Is.EqualTo("0"));
    Assert.That(Query("""
        SELECT count(*), 'alice' IN (SELECT name FROM names),
               'alice' IN (SELECT name COLLATE BINARY FROM names) FROM names
        """), Is.EqualTo("1|1|0"));
    Assert.That(Query("""
        SELECT (CASE name WHEN 'alice' THEN 'A' END)='a',
               (CASE name WHEN 'alice' THEN 'A' COLLATE NOCASE END)='a',
               CASE name WHEN 'alice' COLLATE BINARY THEN 1 ELSE 0 END,
               ('al' COLLATE BINARY || 'ice') = name, lower('ALICE' COLLATE BINARY) = name
        FROM names
        """), Is.EqualTo("0|1|0|0|0"));
    Assert.That(Query("""
        SELECT name IN (SELECT lower(name) COLLATE BINARY FROM names GROUP BY name),
               name IN (SELECT lower(name) COLLATE NOCASE FROM names GROUP BY name)
        FROM names
        """), Is.EqualTo("0|1"));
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

  [Test]
  public void CompoundTextInheritsTheLeftDeclarationWithoutChangingNumericKeys()
  {
    Exec("CREATE TABLE a(k INTEGER COLLATE NOCASE PRIMARY KEY, b INTEGER COLLATE NOCASE UNIQUE); CREATE TABLE c(k INTEGER REFERENCES a(k),b INTEGER REFERENCES a(b))");
    Exec("INSERT INTO a VALUES(1,10),(2,2); INSERT INTO c VALUES(1,2)");
    Assert.That(Query("SELECT b FROM (SELECT CAST(b AS TEXT) AS b FROM a UNION ALL SELECT 'bbb') WHERE b='BbB'"), Is.EqualTo("bbb"));
    Assert.That(Query("SELECT b FROM a ORDER BY b"), Is.EqualTo("2\n10"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO c VALUES(3,10)"));
  }

  [Test]
  public void ScalarComparisonsChooseTheFirstCollatingArgument()
  {
    Exec("CREATE TABLE c(n TEXT COLLATE NOCASE, s TEXT); INSERT INTO c VALUES ('a','a')");
    Assert.That(Query("""
        SELECT nullif(n,'A'), nullif(s,'A' COLLATE NOCASE), min(n,'B'), max('B',n),
               min('A' COLLATE NOCASE,'a'), max('A' COLLATE NOCASE,'a'),
               min('aa' COLLATE by_length,'z'), nullif('a ' COLLATE RTRIM,'a')
        FROM c
        """), Is.EqualTo("NULL|a|a|B|a|A|z|NULL"));
    Assert.That(Query("""
        SELECT count(nullif('A' COLLATE BINARY,n)), count(nullif('A',n)),
               count(nullif(n,'A') COLLATE BINARY), count(nullif(n COLLATE BINARY,'A')) FROM c
        """), Is.EqualTo("1|0|0|1"));
  }

  [Test]
  public void CompoundComparisonsTakeTheFirstAvailableCollationAcrossAllTerms()
  {
    Exec("CREATE TABLE c(n TEXT COLLATE NOCASE, s TEXT); INSERT INTO c VALUES('a','A')");
    Assert.That(Query("SELECT count(*) FROM (SELECT 'A' UNION SELECT n FROM c)"), Is.EqualTo("1"));
    Assert.That(Query("SELECT 'A' INTERSECT SELECT n FROM c"), Is.EqualTo("A"));
    Assert.That(Query("SELECT 'A' EXCEPT SELECT 'a' COLLATE NOCASE"), Is.Empty);
    Assert.That(Query("SELECT 'A' INTERSECT SELECT 'a' INTERSECT SELECT 'a' COLLATE NOCASE"), Is.EqualTo("A"));
    Assert.That(Query("SELECT 'A' INTERSECT SELECT 'a' UNION ALL SELECT 'X' COLLATE NOCASE"), Is.EqualTo("X"));
    Assert.That(Query("SELECT 'Z' AS x UNION ALL SELECT 'a' COLLATE NOCASE ORDER BY x"), Is.EqualTo("a\nZ"));
    Assert.That(Query("SELECT 'Z' AS x UNION ALL SELECT 'a' COLLATE NOCASE ORDER BY x COLLATE BINARY"), Is.EqualTo("Z\na"));
    Assert.That(Query("SELECT x='a' FROM (SELECT 'A' AS x UNION ALL SELECT 'a' COLLATE NOCASE) ORDER BY 1"),
        Is.EqualTo("0\n1"));
    Assert.That(Query("SELECT count(*) FROM (SELECT s FROM c UNION SELECT 'a' COLLATE NOCASE)"), Is.EqualTo("2"));
    Assert.That(Query("SELECT count(*) FROM (SELECT x FROM (SELECT 'A' x) UNION SELECT 'a' COLLATE NOCASE)"), Is.EqualTo("2"));
    Assert.That(Query("SELECT count(*) FROM (SELECT 'A' COLLATE BINARY UNION SELECT n FROM c)"), Is.EqualTo("2"));
  }

  [Test]
  public void RecursiveUnionUsesTheCompoundKeyToStopAtEquivalentRows()
  {
    Assert.That(Query("WITH RECURSIVE c(x) AS (SELECT 'A' COLLATE NOCASE UNION SELECT 'a' FROM c) SELECT x FROM c"),
        Is.EqualTo("A"));
    Assert.That(Query("WITH RECURSIVE c(x) AS (SELECT 'A' UNION SELECT 'a' COLLATE NOCASE FROM c) SELECT x FROM c"),
        Is.EqualTo("A"));
    Assert.That(Query("WITH RECURSIVE c(x) AS (SELECT 'A' COLLATE BINARY UNION SELECT 'a' COLLATE NOCASE FROM c) SELECT x FROM c ORDER BY x"),
        Is.EqualTo("A\na"));
    Assert.That(Query("WITH RECURSIVE c(x) AS (SELECT 'A' COLLATE NOCASE UNION ALL SELECT 'a' FROM c LIMIT 3) SELECT count(*) FROM c"),
        Is.EqualTo("3"));
  }

  [Test]
  public void CompoundMembershipUsesTheExposedColumnAfterSortingLimitingAndWidening()
  {
    Exec("CREATE TABLE c(n TEXT COLLATE NOCASE, s TEXT); INSERT INTO c VALUES('a','A')");
    Assert.That(Query("""
        SELECT 'a' IN (SELECT 'A' UNION ALL SELECT 'X' COLLATE NOCASE),
               'a' IN (SELECT 'A' COLLATE NOCASE UNION ALL SELECT 'X'),
               'a' IN (SELECT 'A' EXCEPT SELECT 'X' COLLATE NOCASE),
               'a' IN (SELECT NULL UNION ALL SELECT 'A' COLLATE NOCASE ORDER BY 1 DESC LIMIT 1),
               s IN (SELECT 'a' UNION ALL SELECT 'X' COLLATE NOCASE),
               n IN (SELECT 'A' UNION ALL SELECT 'X' COLLATE BINARY) FROM c
        """), Is.EqualTo("0|1|0|0|0|1"));
    Exec("CREATE VIEW v(x) AS SELECT 'A' COLLATE NOCASE UNION ALL SELECT 'X' COLLATE BINARY");
    Assert.That(Query("""
        SELECT 'a' IN (SELECT x FROM v),
               'a' COLLATE BINARY IN (SELECT x FROM v),
               'a' IN (SELECT 'A' COLLATE NOCASE UNION ALL SELECT 'X' COLLATE BINARY WHERE 0),
               'a' COLLATE BINARY IN (SELECT 'A' COLLATE NOCASE UNION ALL SELECT 'X')
        """), Is.EqualTo("1|0|1|0"));
  }
}
