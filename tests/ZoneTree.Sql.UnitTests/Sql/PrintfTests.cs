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
}
