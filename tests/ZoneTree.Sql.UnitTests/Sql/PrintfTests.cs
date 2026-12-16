namespace ZoneTree.Sql.UnitTests.Sql;

[TestFixture("memory")]
[TestFixture("single-file")]
public sealed class PrintfTests(string storage) : SqlTestBase(storage)
{

  [Test]
  public void IntegerFormatsHonorRadixSignPrecisionAndGrouping()
  {
    Assert.That(Query("SELECT printf('%#6x:%#X:%#o:%#x',15,15,15,0)"), Is.EqualTo("   0xf:0XF:017:0"));
    Assert.That(Query("SELECT printf('%+06d:%,d:%#.3x:%#.3o',23,1234567,15,15)"), Is.EqualTo("+00023:1,234,567:0x00f:0017"));
    Assert.That(Query("SELECT printf('%d:%u:%x',-9223372036854775808,-1,-1)"),
        Is.EqualTo("-9223372036854775808:18446744073709551615:ffffffffffffffff"));
  }

  [Test]
  public void FormatConsumesDynamicFieldsAndBoundsSizesBeforeAllocating()
  {
    Assert.That(Query("SELECT format('%*.*d:%d',-5,3,7,8),printf(NULL),printf(12)"), Is.EqualTo("007  :8|NULL|12"));
    Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT printf('%*d',-9223372036854775808,1)"));
    Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT format('%99999999999999d',1)"));
  }

  [Test]
  public void RealFormatsRoundBeforeChoosingNotationAndPreserveSignificantZeros()
  {
    Assert.That(Query("SELECT printf('%1.1e:%g:%.2E',0.001,1.0e-20,1.0e123)"),
        Is.EqualTo("1.0e-03:1e-20:1.00E+123"));
    Assert.That(Query("SELECT printf('%#g:%#g:%#g:%#g',0.001,0,-99.99999,3140000000.0)"),
        Is.EqualTo("0.00100000:0.00000:-100.000:3.14000e+09"));
    Assert.That(Query("SELECT printf('% *.*f:%+5.0g:%010g',3,2,3e-110,1.234,1e-20)"),
        Is.EqualTo(" 0.00:   +1:000001e-20"));
    Assert.That(Query("SELECT format('%!.0f:%.1f:%,.2f:%#.0e',1.0,1.25,1234.5,2.0)"),
        Is.EqualTo("1.0:1.3:1,234.50:2.e+00"));
    Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT printf('%.1000000000f',1.0)"));
  }

  [Test]
  public void CharacterPrecisionRepeatsTheWholeFirstCodePoint()
  {
    Assert.That(Query("SELECT printf('%c:%5.2c:%-.0c', '😀z','😀','ä'), hex(format('%c%c', NULL,''))"),
        Is.EqualTo("😀:   😀😀:ä|0000"));
    Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT printf('%.300000000c','😀')"));
  }

  [Test]
  public void TextPrecisionUsesBytesOrCodePointsBeforeEscaping()
  {
    Assert.That(Query("SELECT printf('🦉%6s:%!6s:%!.1s','😀ä','😀ä','😀ä'), hex(printf('%.2s','😀'))"),
        Is.EqualTo("🦉😀ä:    😀ä:😀|"));
    Assert.That(Query("""SELECT format('%!.2Q:%.2w:%w:%q:%.2Q','ä''c','a"b',NULL,NULL,NULL)"""),
        Is.EqualTo("'ä''':a\"\":(NULL):(NULL):NU"));
    Assert.That(Query("SELECT format('%.3s:%.4s:%.5s:%.6s','a😀b','a😀b','a😀b','a😀b')"),
        Is.EqualTo("a:a:a😀:a😀b"));
    Assert.That(Query("SELECT format('%3.1s|%.2Q|%.2s', 'ä', '€', 'ä')"), Is.EqualTo("   |''|ä"));
    Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT format('%s',X'FF')"));
  }

  [Test]
  public void FormattingPreservesEmbeddedZerosAndProducesRoundTrippableSql()
  {
    Assert.That(Query("SELECT hex(printf('%s/%z',x'610062', x'6263'))"), Is.EqualTo("6100622F6263"));
    Assert.That(Query("SELECT hex(format(?1, ?2))", "a\0%s", "b\0c"), Is.EqualTo("6100620063"));
    const string input = "a\0'\\b";
    var sql = (string)Session.ExecuteScalar("SELECT printf('%Q', ?)", input);
    Assert.That(Session.ExecuteScalar("SELECT " + sql), Is.EqualTo(input));
    Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT format('%q', ?)", input));
    Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT format('%w', ?)", input));
  }

  [Test]
  public void AlternateQuotingEscapesControlsAfterApplyingPrecision()
  {
    const string input = "ä\n\\'x";
    var quoted = (string)Session.ExecuteScalar("SELECT printf('%#Q', ?)", input);
    Assert.That(quoted, Is.EqualTo(@"unistr('ä\u000a\\''x')"));
    Assert.That(Session.ExecuteScalar("SELECT " + quoted), Is.EqualTo(input));
    Assert.That(Query(@"SELECT printf('%#q:%#Q:%#q',?1,'a\b','a\b'),format('%#!.1Q:%#8q',?1,char(10))", input),
        Is.EqualTo(@"ä\u000a\\''x:'a\b':a\\b|'ä':  \u000a"));
  }

  [Test]
  public void PercentAndNoOpDirectivesDoNotConsumeValues()
  {
    Assert.That(Query("SELECT printf('a%n%5%:%d:%-3%:%s:%%',7,'end'), format('%*n:%s',3,'ok')"),
        Is.EqualTo("a    %:7:%  :end:%|:ok"));
  }

  [Test]
  public void NumericDirectivesDoNotFallBackToPrintingTheArgumentAsText()
  {
    Assert.That(Query("SELECT printf('%p:%#p:%r:%r:%r:%05r:%.4r',42,42,11,-22,103,1,2)"),
        Is.EqualTo("2A:0x2A:11th:-22nd:103rd:001st:02nd"));
  }

  [TestCase("prefix%k%s")]
  [TestCase("prefix%")]
  [TestCase("prefix%10.")]
  [TestCase("%ll")]
  public void InvalidDirectivesCannotSilentlyTruncateOutput(string format)
  {
    var error = Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT format(?1,'ignored','tail')", format));
    Assert.That(error.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Error));
    Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT printf(?1)", format));
  }

  [Test]
  public void MissingFormatReturnsNullLikeAnExplicitNull()
  {
    Assert.That(Query("SELECT format(), printf(), format(NULL,1,2), printf(NULL)"), Is.EqualTo("NULL|NULL|NULL|NULL"));
  }
}
