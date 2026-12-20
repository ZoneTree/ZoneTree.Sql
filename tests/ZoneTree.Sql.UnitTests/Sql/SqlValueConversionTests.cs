using System.Globalization;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>SqlValue.ToInt64, ToDouble and ToDecimal convert as the statement's GetInt64, GetDouble and GetDecimal.</summary>
public sealed class SqlValueConversionTests : SqlTestBase
{
  /// <summary>A read's result, or the type and message of its error.</summary>
  static string Outcome<T>(Func<T> read)
  {
    try
    {
      return Convert.ToString(read(), CultureInfo.InvariantCulture);
    }
    catch (Exception e)
    {
      return e.GetType().Name + ": " + e.Message;
    }
  }

  [Test]
  public void AgreeWithTheStatementGettersOverEveryType()
  {
    Exec("""
        CREATE TABLE v (
          i INTEGER, r REAL, t TEXT, b BLOB, bo BOOLEAN, d DECIMAL(20, 4), da DATE, ti TIME, ts TIMESTAMP, u UUID, j JSON)
        """);
    Exec("""
        INSERT INTO v VALUES
          (42, -2.75, '12abc', X'3132', TRUE, 12.9999, '2024-02-29', '13:45:10.5', '2024-02-29 13:45:10', '0f8fad5b-d9cb-469f-a165-70867728950e', '{"a": 1}'),
          (-7, 1e30, '  3.5e2xyz', X'', FALSE, -12.5, '1970-01-01', '00:00:00', '1970-01-01 00:00:00', '00000000-0000-0000-0000-000000000000', '[1, 2]'),
          (9223372036854775807, -1e30, 'abc', X'FF00', TRUE, 0.0001, '0001-01-01', '23:59:59.999', '9999-12-31 23:59:59', 'ffffffff-ffff-ffff-ffff-ffffffffffff', '"7.5"'),
          (0, 0.5, '', X'2D3132', FALSE, 1234567890123456.7891, '2000-06-15', '12:00:00', '2000-06-15 12:00:00', '12345678-1234-1234-1234-123456789012', '-3'),
          (NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL)
        """);
    var texts = new[] { "-9223372036854775809", "9223372036854775808", "1e400", "-0.5", "0x10", " 42 ", "NaN", "12.99" };
    foreach (var text in texts)
      Exec("INSERT INTO v (t) VALUES (?1)", text);

    var checkedValues = 0;
    foreach (var sql in new[] { "SELECT * FROM v", "SELECT 1, 2.5, 'x', NULL, CAST(3 AS DECIMAL(5, 1)), TRUE, X'41'" })
    {
      using var s = Session.Prepare(sql);
      while (s.Step())
      {
        for (var c = 0; c < s.ColumnCount; ++c)
        {
          var value = s.GetValue(c);
          var where = $"{sql} column {c}: {value}";
          Assert.That(Outcome(value.ToInt64), Is.EqualTo(Outcome(() => s.GetInt64(c))), where);
          Assert.That(Outcome(value.ToDouble), Is.EqualTo(Outcome(() => s.GetDouble(c))), where);
          Assert.That(Outcome(value.ToDecimal), Is.EqualTo(Outcome(() => s.GetDecimal(c))), where);
          ++checkedValues;
        }
      }
    }
    Assert.That(checkedValues, Is.GreaterThan(100));

    // NULL of any type reads as 0.
    foreach (var type in Enum.GetValues<SqlType>())
    {
      var value = SqlValue.NullOf(type);
      Assert.That((value.ToInt64(), value.ToDouble(), value.ToDecimal()), Is.EqualTo((0L, 0d, 0m)), type.ToString());
    }
  }

  [Test]
  public void IntegerCastsAcceptCompleteWholeNumbersWithoutFloatingPointRounding()
  {
    Assert.That(Query("""
        SELECT CAST(' +123.00 ' AS INT), CAST('1.5e2' AS INTEGER), CAST(NULL AS INTEGER),
               CAST('9007199254740993.0' AS INTEGER), CAST(CAST('9007199254740993.0' AS BLOB) AS INTEGER),
               CAST('-9223372036854775808e0' AS INTEGER), CAST('9223372036854775807' AS INTEGER)
        """), Is.EqualTo("123|150|NULL|9007199254740993|9007199254740993|-9223372036854775808|9223372036854775807"));
    Assert.That(Query("SELECT CAST(?1 AS INTEGER)", " \u2003 -42 \u00a0 "), Is.EqualTo("-42"));
  }

  [TestCase("")]
  [TestCase("abc")]
  [TestCase("123abc")]
  [TestCase("123\0")]
  [TestCase("123.99")]
  [TestCase("-1.5e-2")]
  [TestCase("9007199254740993.9")]
  [TestCase("9223372036854775807.1")]
  [TestCase("1.000000000000000000000000000001")]
  [TestCase("1e-400")]
  [TestCase("0.999999999999999999999999999999e0")]
  [TestCase("9223372036854775808")]
  [TestCase("-9223372036854775809")]
  [TestCase("1e400")]
  public void IntegerCastsRejectInvalidOrInexactText(string text)
  {
    var error = Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT CAST(?1 AS INTEGER)", text));
    Assert.That(error.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Mismatch));
  }

  [Test]
  public void IntegerCastsTruncateNumbersButDoNotClampOverflow()
  {
    Assert.That(Query("SELECT CAST(123.99 AS INTEGER), CAST(-123.99 AS INTEGER), CAST(?1 AS INTEGER)", -12.9m),
        Is.EqualTo("123|-123|-12"));
    Assert.That(Query("SELECT CAST(?1 AS INTEGER), CAST(?2 AS INTEGER)", (double)long.MinValue, (decimal)long.MaxValue),
        Is.EqualTo("-9223372036854775808|9223372036854775807"));
    foreach (var value in new object[] { (double)long.MaxValue, Math.BitDecrement((double)long.MinValue),
        double.PositiveInfinity, double.NegativeInfinity, (decimal)long.MaxValue + 1, (decimal)long.MinValue - 1 })
    {
      var error = Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT CAST(?1 AS INTEGER)", value));
      Assert.That(error.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Range));
    }
    Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT CAST(1e400 AS INT)"));
    Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT CAST(X'313278' AS INTEGER)"));
  }

  [Test]
  public void IntegerStorageStaysLosslessAndFailedCastsLeaveTheTransactionUsable()
  {
    Exec("""
        CREATE TABLE t(id INTEGER PRIMARY KEY, source TEXT, n INTEGER);
        INSERT INTO t VALUES(1,'42','123.00'),(2,'5x','1.5e2'),(3,NULL,NULL);
        BEGIN;
        """);
    Assert.Throws<ZoneTreeSqlException>(() => Exec("UPDATE t SET n=CAST(source AS INTEGER)"));
    Assert.That(Query("SELECT n FROM t ORDER BY id"), Is.EqualTo("123\n150\nNULL"));
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Exec("UPDATE t SET n=1.5")).Constraint,
        Is.EqualTo(ZoneTreeSqlConstraint.DataType));
    Exec("UPDATE t SET n='2.5e1' WHERE id=2; INSERT INTO t(id,n) VALUES(4,CAST(-1.5 AS INTEGER)); COMMIT");
    Assert.That(Query("SELECT CAST(source AS INTEGER) FROM t WHERE id IN (1,3) ORDER BY id"), Is.EqualTo("42\nNULL"));
    Assert.That(Query("SELECT n FROM t ORDER BY id"), Is.EqualTo("123\n25\nNULL\n-1"));
  }

  [Test]
  public void StrictNumericCastsDoNotChangeGettersFormattingOrTruth()
  {
    using var s = Session.Prepare("SELECT '9007199254740993.9 kg', '12345e-2x', 1e400, 'bad', X'313278'");
    Assert.That(s.Step(), Is.True);
    Assert.That(s.GetInt64(0), Is.EqualTo(9_007_199_254_740_993L));
    Assert.That(s.GetValue(1).ToInt64(), Is.EqualTo(123));
    Assert.That(s.GetInt64(2), Is.EqualTo(long.MaxValue));
    Assert.That(s.GetDecimal(0), Is.EqualTo(9007199254740993.9m));
    Assert.That(s.GetDouble(1), Is.EqualTo(123.45));
    Assert.That(s.GetDecimal(3), Is.Zero);
    Assert.That(s.GetDecimal(4), Is.EqualTo(12m));
    Assert.That(Query("""
        SELECT printf('%d', '15kg'), CASE WHEN '5x' THEN 1 ELSE 0 END,
               CASE WHEN '1e-2x' THEN 1 ELSE CAST('bad' AS INT) END
        """), Is.EqualTo("15|1|1"));
  }

  [Test]
  public void DecimalCastsKeepSignificantDigitsInTextAndBlobs()
  {
    Assert.That(Query("""
        SELECT CAST(' 9007199254740993 ' AS DECIMAL),
               CAST(CAST('9007199254740993' AS BLOB) AS DECIMAL),
               CAST('123.45678901234567890123e2' AS DECIMAL)
        """), Is.EqualTo("9007199254740993|9007199254740993|12345.678901234567890123"));
  }

  [TestCase("REAL")]
  [TestCase("DECIMAL")]
  [TestCase("DECIMAL(8,2)")]
  public void NumericCastsRequireTheWholeTextOrBlob(string type)
  {
    var sql = $"SELECT CAST(?1 AS {type})";
    Assert.That(Query(sql, "\u2003 -1.255e1 \u00a0"), Is.EqualTo("-12.55"));
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Query($"SELECT CAST('bad' AS {type})")).Code,
        Is.EqualTo(ZoneTreeSqlErrorCode.Mismatch));
    Assert.That(Query($"SELECT CAST(X'312E3235' AS {type}), CAST(NULL AS {type})"), Is.EqualTo("1.25|NULL"));
    foreach (var value in new[] { "", "bad", "NaN", "15kg", "123\0", "12e", "1.25e2x" })
      Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Query(sql, value)).Code, Is.EqualTo(ZoneTreeSqlErrorCode.Mismatch), value);
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Query($"SELECT CAST(X'313278' AS {type})")).Code,
        Is.EqualTo(ZoneTreeSqlErrorCode.Mismatch));
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Query($"SELECT CAST('1e400' AS {type})")).Code,
        Is.EqualTo(ZoneTreeSqlErrorCode.Range));
  }

  [TestCase("REAL")]
  [TestCase("DECIMAL(10,2)")]
  public void InvalidAmountsCannotSilentlyChangeTotalsOrWrites(string type)
  {
    Exec($"CREATE TABLE invoice(raw TEXT, amount {type}); INSERT INTO invoice VALUES ('12.50', 1), ('bad', 2)");
    Assert.Throws<ZoneTreeSqlException>(() => Query($"SELECT sum(CAST(raw AS {type})) FROM invoice"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec($"UPDATE invoice SET amount = CAST(raw AS {type})"));
    Assert.That(Query("SELECT count(*) FROM invoice WHERE amount = rowid"), Is.EqualTo("2"));
    Assert.That(Query($"SELECT CASE WHEN 1 THEN 1 ELSE CAST('bad' AS {type}) END IS NOT NULL"), Is.EqualTo("1"));
  }

  [Test]
  public void IntegerKeysParseDecimalAndExponentTextExactly()
  {
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY)");
    Exec("INSERT INTO t VALUES('9007199254740993.0'),('1234567890123456789e0'),('2.5e1')");
    Assert.That(Query("SELECT id FROM t ORDER BY id"), Is.EqualTo("25\n9007199254740993\n1234567890123456789"));
    Exec("INSERT INTO t VALUES(?1), (?2)", "9223372036854775807.0", "-9223372036854775808e0");
    Assert.That(Query("SELECT min(id),max(id) FROM t"), Is.EqualTo("-9223372036854775808|9223372036854775807"));
  }

  [TestCase("1.0000000000000001")]
  [TestCase("15kg")]
  [TestCase("123\0")]
  [TestCase("5e-400")]
  [TestCase("9223372036854775808.0")]
  public void IntegerStorageRejectsTextThatOnlyRoundsToAnInteger(string text)
  {
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY)");
    var error = Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO t VALUES(?1)", text));
    Assert.That(error.Constraint, Is.EqualTo(ZoneTreeSqlConstraint.DataType));
  }

  [TestCase("INSERT INTO b SELECT 2")]
  [TestCase("INSERT INTO b SELECT x FROM t")]
  [TestCase("UPDATE t SET flag=x")]
  public void BooleanStorageRejectsNonBinaryIntegers(string sql)
  {
    Exec("CREATE TABLE b(flag BOOLEAN); CREATE TABLE t(x INTEGER, flag BOOLEAN); INSERT INTO t VALUES(1,0),(-1,0)");
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Exec(sql)).Constraint, Is.EqualTo(ZoneTreeSqlConstraint.DataType));
    Assert.That(Query("SELECT count(*) FROM b"), Is.EqualTo("0"));
    Assert.That(Query("SELECT count(*) FROM t WHERE flag"), Is.EqualTo("0"));
  }

  [Test]
  public void BooleanCastsAndStorageAcceptTheSameText()
  {
    Exec("""
        CREATE TABLE flags(raw TEXT, stored BOOLEAN);
        INSERT INTO flags(raw) VALUES ('true'), ('FALSE'), ('1'), ('0'), (NULL);
        UPDATE flags SET stored = raw;
        """);
    Assert.That(Query("SELECT CAST(raw AS BOOLEAN), stored FROM flags ORDER BY rowid"),
        Is.EqualTo("1|1\n0|0\n1|1\n0|0\nNULL|NULL"));
    Assert.That(Query("SELECT CAST('true' AS BOOLEAN), CAST(?1 AS BOOLEAN), CAST(?2 AS BOOLEAN)",
        "\u2003 TrUe \u00a0", " false "), Is.EqualTo("1|1|0"));
    Assert.That(Query("SELECT count(*) FROM flags WHERE CAST(raw AS BOOLEAN)"), Is.EqualTo("2"));

    // The two filters differ even though both produce a BOOLEAN from the same column.
    Assert.That(Query("SELECT count(*) FILTER (WHERE raw), count(*) FILTER (WHERE CAST(raw AS BOOLEAN)) FROM flags"),
        Is.EqualTo("1|2"));
  }

  [TestCase("5", "1")]
  [TestCase("5x", "1")]
  [TestCase("abc", "0")]
  [TestCase("yes", "0")]
  [TestCase("", "0")]
  public void InvalidBooleanTextFailsOnlyInExplicitCasts(string value, string truth)
  {
    Assert.That(Query("SELECT count(*) FROM (SELECT ?1 AS v) WHERE v", value), Is.EqualTo(truth));
    foreach (var sql in new[] { "SELECT CAST(?1 AS BOOLEAN)", "SELECT CAST(v AS BOOLEAN) FROM (SELECT ?1 AS v)" })
      Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Query(sql, value)).Code, Is.EqualTo(ZoneTreeSqlErrorCode.Mismatch));
  }

  [Test]
  public void BooleanStorageAcceptsBinaryIntegersAndExplicitTruthConversion()
  {
    Exec("CREATE TABLE t(x INTEGER, flag BOOLEAN); INSERT INTO t(x) VALUES(1),(0),(NULL); UPDATE t SET flag=x");
    Assert.That(Query("SELECT flag FROM t ORDER BY rowid"), Is.EqualTo("1\n0\nNULL"));
    Exec("UPDATE t SET flag=CAST(2 AS BOOLEAN) WHERE x IS NULL");
    Assert.That(Query("SELECT count(*) FROM t WHERE flag"), Is.EqualTo("2"));
  }

  [TestCase("INTEGER", "d")]
  [TestCase("REAL", "ts")]
  [TestCase("INTEGER", "tm")]
  [TestCase("DATE", "TRUE")]
  [TestCase("TIME", "FALSE")]
  [TestCase("TIMESTAMP", "TRUE")]
  public void VectorStorageDoesNotReinterpretTemporalValues(string target, string expression)
  {
    Exec("CREATE TABLE t(d DATE, tm TIME, ts TIMESTAMP); INSERT INTO t VALUES('2024-01-02','12:00','2024-01-02 12:00')");
    Exec($"CREATE TABLE dst(x {target})");
    var error = Assert.Throws<ZoneTreeSqlException>(() => Exec($"INSERT INTO dst SELECT {expression} FROM t"));
    Assert.That(error.Constraint, Is.EqualTo(ZoneTreeSqlConstraint.DataType));
    Assert.That(Query("SELECT count(*) FROM dst"), Is.EqualTo("0"));
  }

  [TestCase("INSERT INTO b VALUES ('abc')")]
  [TestCase("INSERT INTO b VALUES ('123')")]
  [TestCase("INSERT INTO b VALUES (X'61'), ('a')")]
  [TestCase("INSERT INTO b SELECT v FROM t")]
  [TestCase("UPDATE b SET v='abc'")]
  public void BlobStorageRequiresBinaryValues(string sql)
  {
    Exec("CREATE TABLE b(v BLOB) STRICT; INSERT INTO b VALUES(X'61'); CREATE TABLE t(v TEXT); INSERT INTO t VALUES('abc')");
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Exec(sql)).Constraint, Is.EqualTo(ZoneTreeSqlConstraint.DataType));
    Assert.That(Query("SELECT hex(v) FROM b"), Is.EqualTo("61"));
  }

  [Test]
  public void BlobParametersAndComparisonsDistinguishTextFromItsEncoding()
  {
    Exec("CREATE TABLE b(v BLOB)");
    var e = Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO b VALUES(?1)", "a"));
    Assert.That(e.Constraint, Is.EqualTo(ZoneTreeSqlConstraint.DataType));
    Exec("INSERT INTO b VALUES(?1)", new byte[] { 97 });
    Assert.That(Query("SELECT v='a', 'a'<v, v=CAST('a' AS BLOB) FROM b"), Is.EqualTo("0|1|1"));
    Exec("INSERT INTO b VALUES(CAST(?1 AS BLOB))", "ü\0");
    Assert.That(Query("SELECT hex(v) FROM b ORDER BY rowid"), Is.EqualTo("61\nC3BC00"));
  }

  [Test]
  public void HexDistinguishesNullFromEmptyAndEncodesAllBytes()
  {
    Assert.That(Query("SELECT typeof(hex(NULL)), quote(hex(NULL)), hex('€')"), Is.EqualTo("null|NULL|E282AC"));
    Exec("CREATE TABLE b(v BLOB); INSERT INTO b VALUES(X'00FF'), (NULL), (X'')");
    Assert.That(Query("SELECT quote(hex(v)) FROM b ORDER BY rowid"), Is.EqualTo("'00FF'\nNULL\n''"));
  }
}
