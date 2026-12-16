using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.UnitTests.Sql;

public sealed class CompatibilityTests : SqlTestBase
{
  [TestCase("user_version")]
  [TestCase("application_id")]
  [TestCase("schema_version")]
  public void UnsupportedMetadataWritesFailExplicitly(string name)
  {
    Assert.That(() => Exec($"PRAGMA {name}=9"), Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains(name));
    Assert.Throws<ZoneTreeSqlException>(() => Exec($"PRAGMA main.{name}(9)"));
    Assert.That(Query($"PRAGMA {name}"), Is.EqualTo("0"));
  }

  [Test]
  public void AliasesWorkInDeclarationsAndCasts()
  {
    Check("text", "'café'", "NTEXT", "VARCHAR2(42)", "NVARCHAR2", "NCLOB", "CHARACTER VARYING(3)",
        "NATIONAL CHARACTER", "national char(5)", "NATIONAL VARCHAR", "NATIONAL CHARACTER VARYING",
        "NATIONAL CHAR VARYING", "TINYTEXT", "MEDIUMTEXT", "LONGTEXT", "BLOB SUB_TYPE TEXT");
    Check("blob", "X'01F0'", "TINYBLOB", "MEDIUMBLOB", "LONGBLOB", "BYTEA", "RAW(3)", "LONG RAW", "IMAGE");
    Check("real", "1.25", "FLOAT4", "float8", "double precision");
    Check("decimal", "42", "number(12)", "NUMBER(18, 3)");
    Check("timestamp", "'2024-02-29 12:00:00.1234567'", "DATETIME2(7)", "SMALLDATETIME", "DateTime64(6)");

    void Check(string type, string literal, params string[] aliases)
    {
      foreach (var alias in aliases)
      {
        Exec($"CREATE TABLE t(v {alias}); INSERT INTO t VALUES ({literal})");
        Assert.That(Query($"SELECT typeof(v), typeof(CAST({literal} AS {alias})), v = CAST({literal} AS {alias}) FROM t"),
            Is.EqualTo($"{type}|{type}|1"), alias);
        Exec("DROP TABLE t");
      }
    }
  }

  [TestCase("NUMBER(29)")]
  [TestCase("NUMBER(0)")]
  [TestCase("NUMBER(10,-1)")]
  [TestCase("NUMBER(5,6)")]
  [TestCase("NUMBER(1.5)")]
  [TestCase("NUMBER UNSIGNED")]
  [TestCase("INT UNSIGNED")]
  [TestCase("TIMESTAMP WITH TIME ZONE")]
  [TestCase("INTEGER MISSPELLED")]
  [TestCase("TEXT SURPRISE")]
  [TestCase("BLOB SUB_TYPE UNKNOWN")]
  [TestCase("DATETIME2(-1)")]
  [TestCase("DATETIME2(8)")]
  [TestCase("DateTime64(9)")]
  [TestCase("DateTime64(2,1)")]
  [TestCase("UNKNOWN_TYPE")]
  public void RejectsUnsupportedDeclarations(string type)
  {
    Assert.Throws<ZoneTreeSqlException>(() => Exec($"CREATE TABLE t(v {type})"));
    Assert.Throws<ZoneTreeSqlException>(() => Query($"SELECT CAST(1 AS {type})"));
  }

  [Test]
  public void UnrecognizedTypeSuffixCannotAlterExistingRows()
  {
    Exec("CREATE TABLE t(id INTEGER); INSERT INTO t VALUES(1)");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("ALTER TABLE t ADD COLUMN n INT UNSIGNED DEFAULT -1"));
    Assert.That(Query("SELECT * FROM t"), Is.EqualTo("1"));
  }

  [Test]
  public void BareNumberRequiresAnExplicitSessionChoice()
  {
    Assert.That(Query("PRAGMA number_type"), Is.EqualTo("DEFAULT"));
    var error = Assert.Throws<ZoneTreeSqlException>(() => Exec("CREATE TABLE t(salary NuMbEr)"));
    Assert.That(error.Message, Does.Contain("Ambiguous data type: NUMBER").And.Contain("t.salary")
        .And.Contain("INTEGER, REAL or DECIMAL").And.Contain("-c \"PRAGMA number_type = INTEGER\" before -f"));
    Exec("PRAGMA number_type = integer; CREATE TABLE t(salary NuMbEr)");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("PRAGMA number_type = TEXT"));
    Assert.That(Query("PRAGMA number_type"), Is.EqualTo("INTEGER"));
    Exec("PRAGMA number_type = DEFAULT");
    Assert.That(Query("PRAGMA number_type"), Is.EqualTo("DEFAULT"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("ALTER TABLE t ADD COLUMN bonus NUMBER"));
    Exec("INSERT INTO t VALUES(42)");
    Assert.That(Query("SELECT typeof(salary) FROM t"), Is.EqualTo("integer"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO t VALUES(3.75)"));
  }

  [Test]
  public void NumberTypeOnlyAffectsNewBareColumnDeclarations()
  {
    Exec("""
        PRAGMA number_type = integer;
        CREATE TABLE t(i NUMBER, p NUMBER(6), s NUMBER(8,2), n NUMERIC, d DECIMAL);
        PRAGMA number_type = Real;
        ALTER TABLE t ADD COLUMN r NUMBER;
        PRAGMA number_type = DECIMAL;
        ALTER TABLE t ADD COLUMN x NUMBER;
        PRAGMA number_type = DEFAULT;
        INSERT INTO t VALUES (7, 1.6, 1.005, 3, 4, 5.5, 123456789012345678.125);
        """);
    Assert.That(Query("SELECT typeof(i), p, s, typeof(n), typeof(d), typeof(r), typeof(x), x FROM t"),
        Is.EqualTo("integer|2|1.01|decimal|decimal|real|decimal|123456789012345678.125"));
    Assert.That(Query("SELECT sql FROM sqlite_schema WHERE name='t'"),
        Is.EqualTo("CREATE TABLE t(i INTEGER, p NUMBER(6), s NUMBER(8,2), n NUMERIC, d DECIMAL, r REAL, x DECIMAL)"));
    Exec("PRAGMA number_type=INTEGER");
    Assert.That(Query("SELECT typeof(CAST(1 AS NUMBER)), CAST(1.005 AS NUMBER(5,2))"), Is.EqualTo("decimal|1.01"));
  }

  [Test]
  public void PreparedDdlUsesTheExecutingSessionAndResetClearsTheChoice()
  {
    const string sql = "CREATE TEMP TABLE tmp(v NUMBER)";
    using var other = Database.OpenSession();
    using var create = Session.Prepare(sql);
    Exec("PRAGMA number_type = INTEGER");
    Assert.Throws<ZoneTreeSqlException>(() => other.Execute(sql));
    other.Execute("PRAGMA number_type=REAL; " + sql + "; INSERT INTO tmp VALUES(2)");
    create.Execute();
    Exec("INSERT INTO tmp VALUES(1)");
    Assert.That(Query("SELECT typeof(v) FROM tmp"), Is.EqualTo("integer"));
    Assert.That(other.ExecuteScalar("SELECT typeof(v) FROM tmp"), Is.EqualTo("real"));
    Session.Reset();
    Assert.That(Query("PRAGMA number_type"), Is.EqualTo("DEFAULT"));
    Assert.Throws<ZoneTreeSqlException>(() => create.Execute());
    Exec("PRAGMA number_type=DECIMAL");
    create.Execute();
    Assert.That(Query("PRAGMA table_info(tmp)"), Is.EqualTo("0|v|DECIMAL|0|NULL|0"));
  }

  [TestCase("id NUMBER PRIMARY KEY")]
  [TestCase("id NUMBER, PRIMARY KEY(id)")]
  public void IntegerMappedNumberKeysRemainExplicit(string definition)
  {
    Exec($"PRAGMA number_type=INTEGER; CREATE TABLE k({definition})");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO k DEFAULT VALUES"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("CREATE TABLE bad(id NUMBER PRIMARY KEY AUTOINCREMENT)"));
    var stored = Query("SELECT sql FROM sqlite_schema WHERE name='k'");
    Assert.That(stored, Does.Contain("id INT").And.Not.Contain("INTEGER"));
    Exec("DROP TABLE k; PRAGMA number_type=DEFAULT; " + stored);
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO k DEFAULT VALUES"));
    Exec("INSERT INTO k VALUES(42)");
    Assert.That(Query("SELECT id, typeof(id) FROM k"), Is.EqualTo("42|integer"));
  }

  [Test]
  public void NumberUsesExactDecimalRules()
  {
    Exec("CREATE TABLE t(v NUMBER(20,2)); INSERT INTO t VALUES(123456789012345678.125)");
    Assert.That(Query("SELECT v, CAST(-1.005 AS NUMBER(5,2)) FROM t"), Is.EqualTo("123456789012345678.13|-1.01"));
    Assert.That(Query("SELECT IF(TRUE, CAST(-123456789012345678.125 AS NUMBER(20,2)), NULL)"),
        Is.EqualTo("-123456789012345678.13"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO t VALUES(1000000000000000000)"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO t VALUES('not a number')"));
  }

  [Test]
  public void AliasesShareTypesAndArity()
  {
    Assert.That(Query("SELECT CHAR_LENGTH('a🎈'), CHARACTER_LENGTH('東京'), LCASE('AÖ'), UCASE('aö'), NVL(NULL,5), IF(TRUE,1,2), POWER(2,3)"),
        Is.EqualTo("2|2|aÖ|Aö|5|1|8"));
    Assert.That(Query("SELECT typeof(NVL(NULL, CAST(2 AS NUMBER))), IF(NULL,1,2)"), Is.EqualTo("decimal|2"));
    foreach (var call in new[] { "nvl(1)", "lcase()", "if(1)", "repeat(1)", "char_length(1,2)" })
      Assert.Throws<ZoneTreeSqlException>(() => Query($"SELECT {call}"), call);
  }

  [Test]
  public void BuiltInIfUsesTheSameTestAsCaseWithoutRelaxingBooleanStorage()
  {
    Assert.That(Query("SELECT IF(2,1,0),IIF(-2,1,0),IF(0.5,1,0),IIF(0,1,0),IF(NULL,1,0)"), Is.EqualTo("1|1|1|0|0"));
    Assert.That(Query("SELECT IF(?1,1,0), IIF(?1,1,0), CASE WHEN ?1 THEN 1 ELSE 0 END", 2L), Is.EqualTo("1|1|1"));
    Exec("CREATE TABLE flags(x INTEGER, b BOOLEAN); INSERT INTO flags(x) VALUES(2),(0),(-3),(NULL)");
    Assert.That(Query("SELECT IF(x,1,0),IIF(x,1,0),CASE WHEN x THEN 1 ELSE 0 END FROM flags ORDER BY rowid"),
        Is.EqualTo("1|1|1\n0|0|0\n1|1|1\n0|0|0"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO flags(b) VALUES(2)"));
  }

  [Test]
  public void ConditionalFunctionsOnlyEvaluateSelectedRows()
  {
    var calls = 0;
    Database.CreateFunction("checked_value", 1, SqlType.Integer, a =>
    {
      ++calls;
      Assert.That(a[0].Int64, Is.GreaterThan(0));
      return a[0];
    });
    Assert.That(Query(@"SELECT IF(TRUE,7,unistr('\bad!')), IIF(FALSE,abs(-9223372036854775808),5), NVL(8,checked_value(-1))"),
        Is.EqualTo("7|5|8"));
    Assert.That(calls, Is.Zero);
    Exec("CREATE TABLE t(id INTEGER, x INTEGER); INSERT INTO t VALUES (1,-2),(2,5),(3,NULL),(4,-4)");
    Assert.That(Query("SELECT IF(x>0,checked_value(x),-1), IIF(x<0,checked_value(-x),-1), NVL(x,checked_value(id)) FROM t ORDER BY id"),
        Is.EqualTo("-1|2|-2\n5|-1|5\n-1|-1|3\n-1|4|-4"));
    Assert.That(calls, Is.EqualTo(4));
    Assert.That(Query("SELECT sum(IF(value%2=0, value, -value)) FROM generate_series(1, 10000)"), Is.EqualTo("5000"));
  }

  [Test]
  public void ConditionalNamesRespectUserOverrides()
  {
    Database.CreateFunction("iif", 3, SqlType.Integer, a => a[2]);
    Database.CreateFunction("nvl", 2, SqlType.Integer, a => a[1]);
    Assert.That(Query("SELECT IIF(TRUE,1,2), IF(TRUE,1,2), NVL(3,4), IFNULL(3,4)"), Is.EqualTo("2|1|4|3"));
  }

  [Test]
  public void UnicodeStringsCountCodePointsAndCheckSizes()
  {
    Assert.That(Query("SELECT left('a🎈界',2),right('a🎈界',2),reverse('a🎈界'),repeat('🍋',3),replicate('é',2)"),
        Is.EqualTo("a🎈|🎈界|界🎈a|🍋🍋🍋|éé"));
    Assert.That(Query("SELECT left('abc',-1),right('abc',-1),left('abc',9223372036854775807),right('a',-9223372036854775808),repeat('x',-1),reverse(NULL)"),
        Is.EqualTo("ab|bc|abc|||NULL"));
    Assert.That(Query("SELECT repeat('',9223372036854775807),replicate(NULL,3),left('x',NULL),right('',0)"), Is.EqualTo("|NULL|NULL|"));
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT repeat('ab',9223372036854775807)")).Code,
        Is.EqualTo(ZoneTreeSqlErrorCode.TooBig));
  }

  [Test]
  public void UnicodeLiteralsRoundTrip()
  {
    Assert.That(Query(@"SELECT unistr('\0041\u0042\+01f388\U0001F388\\\uD83C\uDF88'), '\0041', unistr(NULL)"),
        Is.EqualTo("AB🎈🎈\\🎈|\\0041|NULL"));
    Assert.That(Query(@"SELECT unistr_quote('a\b'),unistr_quote('a''b'),unistr_quote(x'ff'),unistr_quote(NULL),unistr_quote(42)"),
        Is.EqualTo(@"'a\b'|'a''b'|X'FF'|NULL|42"));
    const string input = "a\nb\tc\\'🎈\0z";
    var quoted = (string)Session.ExecuteScalar("SELECT unistr_quote(?)", input);
    Assert.That(quoted, Is.EqualTo(@"unistr('a\u000ab\u0009c\\''🎈\u0000z')"));
    Assert.That(Session.ExecuteScalar("SELECT " + quoted), Is.EqualTo(input));
    foreach (var bad in new[] { @"\", @"\u12", @"\UFFFFFFFF", @"\+110000", @"\D800", @"\udfff", @"\uD800\0041", @"\n", @"\uZZZZ", "\\u123\0" })
      Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT unistr(?)", bad), bad);
  }
}
