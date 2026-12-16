namespace ZoneTree.Sql.UnitTests.Sql;

[TestFixture("memory")]
[TestFixture("single-file")]
public sealed class ScalarBoundaryTests(string storage) : SqlTestBase(storage)
{
  [Test]
  public void ReplacePreservesEmptyAndUnmatchedText()
  {
    Assert.That(Query("""
        SELECT replace('', 'a', 'b'), replace(NULL, 'a', 'b'), replace('abc', '', 'x'),
               replace(substr('abcde',2,3),'x','y'), replace('ababa','ab','é'), replace('abc','abc','')
        """), Is.EqualTo("|NULL|abc|bcd|ééa|"));
  }

  [Test]
  public void ShiftClampsBeforeNegatingTheMinimumInteger()
  {
    Exec("CREATE TABLE t(n INTEGER); INSERT INTO t VALUES(-9223372036854775808),(-64),(-1),(0),(1),(64)");
    Assert.That(Query("SELECT 32>>n,-32<<n FROM t ORDER BY n"),
        Is.EqualTo("0|-1\n0|-1\n64|-16\n32|-32\n16|-64\n0|0"));
    Assert.That(Query("SELECT 32 << -9223372036854775808, -32 >> -9223372036854775808, -32 >> 9223372036854775807"),
        Is.EqualTo("0|0|-1"));
  }

  [Test]
  public void ParenthesesKeepInSubqueriesSetValuedUnlessPartOfAScalarExpression()
  {
    Exec("CREATE TABLE t(x INTEGER); INSERT INTO t VALUES(2),(4),(6)");
    Assert.That(Query("SELECT 6 IN (((SELECT x FROM t))), 4 NOT IN ((SELECT x FROM t))"), Is.EqualTo("1|0"));
    Assert.That(Query("SELECT 6 IN ((SELECT x FROM t ORDER BY x),4),6 IN ((SELECT x FROM t ORDER BY x)+1)"),
        Is.EqualTo("0|0"));
    Assert.That(Query("SELECT 6 IN ((SELECT x FROM t WHERE 0))"), Is.EqualTo("0"));
  }

  [Test]
  public void IsBooleanLiteralTestsTruthAndKeepsNullDistinctFromFalse()
  {
    Exec("CREATE TABLE t(x REAL); INSERT INTO t VALUES(0.5),(-3.0),(0.0),(NULL)");
    Assert.That(Query("SELECT x IS TRUE,x IS NOT TRUE,x IS FALSE,x IS NOT FALSE FROM t ORDER BY rowid"),
        Is.EqualTo("1|0|0|1\n1|0|0|1\n0|1|1|0\n0|1|0|1"));
    Assert.That(Query("SELECT 0.5 IS TRUE COLLATE NOCASE,2 IS (1=1),?1 IS TRUE", -0.5), Is.EqualTo("1|0|1"));
  }

  [Test]
  public void MixedNumericComparisonsKeepEveryIntegerBit()
  {
    Exec("CREATE TABLE t(i INTEGER PRIMARY KEY,r REAL); INSERT INTO t VALUES(9007199254740993,9007199254740992.0),(9223372036854775807,9223372036854775808.0),(-9007199254740993,-9007199254740992.0),(0,0.5),(1,NULL)");
    Assert.That(Query("SELECT i=r,i<r,r<i,r IS i FROM t ORDER BY i"),
        Is.EqualTo("0|1|0|0\n0|1|0|0\nNULL|NULL|NULL|0\n0|0|1|0\n0|1|0|0"));
    Assert.That(Query("SELECT count(*) FROM t WHERE i<9223372036854775807.0"), Is.EqualTo("5"));
    Assert.That(Query("SELECT count(*) FROM t WHERE i=?1", 9007199254740992.0), Is.EqualTo("0"));
    Assert.That(Query("SELECT 9007199254740993=9007199254740992.0,?1<?2,?2>?1", long.MaxValue, (double)long.MaxValue),
        Is.EqualTo("0|1|1"));
    Assert.That(Query("SELECT count(*) FROM t WHERE r=9007199254740993"), Is.EqualTo("0"));
  }

  [Test]
  public void NumericParameterEqualityDoesNotDependOnPredicateSyntax()
  {
    const long integer = 9007199254740993;
    const double real = 9007199254740992.0;
    Assert.That(Query("SELECT ?1=?2, ?1 IN (?2), ?2 IN (?1), CASE ?1 WHEN ?2 THEN 1 ELSE 0 END", integer, real),
        Is.EqualTo("0|0|0|0"));
  }

  [TestCase("k=?1")]
  [TestCase("k IN (?1,0)")]
  [TestCase("?1 IN (SELECT k FROM t)")]
  [TestCase("CASE k WHEN ?1 THEN 1 ELSE 0 END")]
  public void IntegerParameterCannotDeleteTheAdjacentRealKey(string predicate)
  {
    Exec("CREATE TABLE t(k REAL PRIMARY KEY); INSERT INTO t VALUES(9007199254740992.0)");
    Assert.That(Exec($"DELETE FROM t WHERE {predicate}", 9007199254740993L), Is.Zero);
    Assert.That(Exec($"DELETE FROM t WHERE {predicate}", 9007199254740992L), Is.EqualTo(1));
  }

  [Test]
  public void RealKeySeeksRecheckWhetherAnIntegerParameterIsExact()
  {
    Exec("CREATE TABLE t(k REAL PRIMARY KEY); INSERT INTO t VALUES(9007199254740992.0),(9223372036854775808.0)");
    const string sql = "SELECT k FROM t WHERE k=?1";
    const long exact = 9007199254740992;
    Assert.That(Query("EXPLAIN QUERY PLAN " + sql, exact), Does.Contain("USING PRIMARY KEY (point)"));
    using var s = Session.Prepare(sql);
    foreach (var key in new[] { exact, exact + 1, long.MaxValue, exact })
    {
      s.Bind(1, key);
      Assert.That(s.Step(), Is.EqualTo(key == exact));
      s.Reset();
    }
    Assert.That(Query("SELECT k<?1, ?1>k, k IS ?1, k BETWEEN ?1 AND ?1 FROM t ORDER BY k", exact + 1),
        Is.EqualTo("1|1|0|0\n0|0|0|0"));
    Assert.That(Query("SELECT CASE 1 WHEN ?1 THEN 1 ELSE 0 END", 1.5), Is.EqualTo("0"));
  }

  [Test]
  public void RealJoinKeysMatchOnlyExactlyRepresentableIntegers()
  {
    Exec("CREATE TABLE a(i INTEGER); CREATE TABLE b(r REAL); INSERT INTO a VALUES(9007199254740993),(9007199254740992),(NULL); INSERT INTO b VALUES(9007199254740992.0),(NULL)");
    Assert.That(Query("SELECT i FROM a JOIN b ON i=r"), Is.EqualTo("9007199254740992"));
    Assert.That(Query("SELECT count(*) FROM b JOIN a ON r=i"), Is.EqualTo("1"));
    Assert.That(Query("SELECT COUNT(*),COUNT(r) FROM a LEFT JOIN b ON i=r"), Is.EqualTo("3|1"));
  }

  [Test]
  public void SimpleCaseComparesTypedIntegersWithoutRounding()
  {
    Exec("CREATE TABLE c(i INTEGER,r REAL); INSERT INTO c VALUES(9007199254740993,9007199254740992.0),(1,1.0),(NULL,NULL)");
    Assert.That(Query("SELECT CASE i WHEN r THEN 1 WHEN 9007199254740993 THEN 2 ELSE 3 END," +
        "CASE r WHEN i THEN 1 ELSE 0 END FROM c ORDER BY rowid"), Is.EqualTo("2|0\n1|1\n3|0"));
    Assert.That(Query("SELECT CASE 9223372036854775807 WHEN 9223372036854775808.0 THEN 1 ELSE 0 END"), Is.EqualTo("0"));
  }

  [Test]
  public void MixedNumericInListsKeepExactKeysInFiltersAndProjections()
  {
    Exec("CREATE TABLE c(i INTEGER PRIMARY KEY,r REAL); INSERT INTO c VALUES(9007199254740993,9007199254740992.0),(1,1.0),(2,NULL)");
    Assert.That(Query("SELECT i IN (r,0.0),r IN (i),i IN (9007199254740992.0,NULL),r NOT IN (9007199254740993,1) FROM c ORDER BY i"),
        Is.EqualTo("1|1|NULL|0\nNULL|NULL|NULL|NULL\n0|0|NULL|1"));
    Assert.That(Query("SELECT i FROM c WHERE i IN (9007199254740992.0,1.0)"), Is.EqualTo("1"));
    Assert.That(Query("SELECT i FROM c WHERE i IN (1.5,2)"), Is.EqualTo("2"));
    Assert.That(Query("SELECT i IN (0.25), i IN (9223372036854775808.0) FROM c ORDER BY i"),
        Is.EqualTo("0|0\n0|0\n0|0"));
    Assert.That(Query("SELECT r FROM c WHERE r IN (9007199254740993,0)"), Is.Empty);
  }

  [Test]
  public void ARealAlternativeCannotRoundAnExactDecimalComparison()
  {
    Exec("""
        CREATE TABLE t(i INTEGER PRIMARY KEY,d DECIMAL,r REAL);
        INSERT INTO t VALUES(9007199254740992,9007199254740993,0.0),
                            (9007199254740993,9007199254740993,0.0),
                            (9223372036854775807,9223372036854775807,NULL);
        """);
    Assert.That(Query("""
        SELECT i=d,i IN (d,r),d IN (r,i),CASE i WHEN d THEN 1 WHEN r THEN 2 ELSE 0 END,
               CASE d WHEN r THEN 2 WHEN i THEN 1 ELSE 0 END FROM t ORDER BY i
        """), Is.EqualTo("0|0|0|0|0\n1|1|1|1|1\n1|1|1|1|1"));
    Assert.That(Query("SELECT i FROM t WHERE i IN (CAST('9007199254740993' AS DECIMAL),0.0)"),
        Is.EqualTo("9007199254740993"));
    // A real comparison still widens the decimal. Converting the REAL to a
    // single decimal key would lose valid matches at this magnitude.
    Assert.That(Query("SELECT count(*) FROM t WHERE d IN (1,9007199254740992.0)"), Is.EqualTo("2"));
  }

  [Test]
  public void ARealAlternativeKeepsDecimalParameterPairsExact()
  {
    Exec("""
        CREATE TABLE t(i INTEGER PRIMARY KEY,d DECIMAL);
        INSERT INTO t VALUES(9007199254740992,9007199254740992),
                            (9007199254740993,9007199254740993);
        """);
    const string sql = """
        SELECT d IN (?1,0.0), ?1 IN (d,0.0), i IN (?2,0.0), ?2 IN (i,0.0),
               CASE d WHEN ?1 THEN 1 WHEN 0.0 THEN 2 ELSE 0 END,
               CASE ?2 WHEN i THEN 1 WHEN 0.0 THEN 2 ELSE 0 END
        FROM t ORDER BY i
        """;
    Assert.That(Query(sql, 9007199254740992L, 9007199254740992m),
        Is.EqualTo("1|1|1|1|1|1\n0|0|0|0|0|0"));
    Assert.That(Query(sql, 9007199254740993L, 9007199254740993m),
        Is.EqualTo("0|0|0|0|0|0\n1|1|1|1|1|1"));
  }

  [Test]
  public void MixedNumericInSubqueriesKeepNullAndEmptySetSemantics()
  {
    Exec("CREATE TABLE c(i INTEGER PRIMARY KEY,r REAL); INSERT INTO c VALUES(9007199254740993,9007199254740992.0),(1,1.0),(2,NULL)");
    Assert.That(Query("SELECT i IN (SELECT r FROM c WHERE r IS NOT NULL),r IN (SELECT i FROM c),i NOT IN (SELECT r FROM c) FROM c ORDER BY i"),
        Is.EqualTo("1|1|0\n0|NULL|NULL\n0|0|NULL"));
    Assert.That(Query("SELECT i FROM c WHERE i IN (SELECT r FROM c)"), Is.EqualTo("1"));
    Assert.That(Query("SELECT i IN (SELECT r FROM c b WHERE b.i=a.i), r NOT IN (SELECT i FROM c WHERE 0) FROM c a ORDER BY i"),
        Is.EqualTo("1|1\nNULL|1\n0|1"));
    Assert.That(Query("SELECT 1.5 IN (SELECT i FROM c), 1.5 NOT IN (SELECT i FROM c UNION ALL SELECT NULL)"), Is.EqualTo("0|NULL"));
  }

  [Test]
  public void NullIfComparesMixedNumbersExactlyAndPreservesTheFirstValue()
  {
    Exec("CREATE TABLE t(i INTEGER, r REAL); INSERT INTO t VALUES (9007199254740993,9007199254740992.0),(2,2.0)");
    Assert.That(Query("SELECT nullif(i,r), nullif(r,i) IS NULL, nullif(i,0.5) FROM t ORDER BY rowid"),
        Is.EqualTo("9007199254740993|0|9007199254740993\nNULL|1|2"));
    Assert.That(Query("SELECT nullif(9007199254740993,9007199254740992.0), nullif(?1,?2)", 9007199254740993L, 0.5),
        Is.EqualTo("9007199254740993|9007199254740993"));
    Assert.That(Query("SELECT nullif(CAST('9007199254740993' AS DECIMAL),r), nullif(?1,r) FROM t WHERE i=2",
        1.234567890123456789m), Is.EqualTo("9007199254740993|1.234567890123456789"));
  }
}

public sealed class ScalarExpressionTests : SqlTestBase
{
  [TestCase("trim", "😃", "😃")]
  [TestCase("ltrim", "😃😀", "😀😃")]
  [TestCase("rtrim", "😀😃", "😃😀")]
  public void TrimUsesOnlyWholeCharactersFromTheExplicitSet(string function, string first, string second)
  {
    Assert.That(Query($"SELECT {function}(' hi ',''),{function}('😀😃😀','😀'),{function}('😃😀😃','😃')"),
        Is.EqualTo($" hi |{first}|{(function == "trim" ? "😀" : second)}"));
  }

  [Test]
  public void InvalidLogarithmInputsGiveNull()
  {
    Assert.That(Query("SELECT log(0),ln(0),log2(0),log10(0),log(2,0),log(0,100),log(1,100),log(0.5,2)"),
        Is.EqualTo("NULL|NULL|NULL|NULL|NULL|NULL|NULL|NULL"));
    Assert.That(Query("SELECT log(2,65536),log(100),ln(1)"), Is.EqualTo("16|2|0"));
  }

  [Test]
  public void LikeEscapeConsumesOneUnicodeCharacterAndRequiresAFollowingLiteral()
  {
    Assert.That(Query("SELECT 'AB' LIKE 'A%b' ESCAPE 'b','ab' NOT LIKE 'ab' ESCAPE 'b','' LIKE '%' ESCAPE '%'"),
        Is.EqualTo("0|1|0"));
    Assert.That(Query("SELECT 'a%' LIKE 'a😀%' ESCAPE '😀','😀' LIKE '!😀' ESCAPE '!','a😀b😀c' LIKE '%😀_'"),
        Is.EqualTo("1|1|1"));
    Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT 'a' LIKE 'a' ESCAPE '😀b'"));
  }
}
