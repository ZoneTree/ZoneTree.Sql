namespace ZoneTree.Sql.UnitTests.Sql;

[TestFixture("memory")]
[TestFixture("single-file")]
public sealed class MixedForeignKeyTests(string storage) : SqlTestBase(storage)
{

  const string Setup = "CREATE TABLE p(id INTEGER PRIMARY KEY); INSERT INTO p VALUES(1); " +
      "CREATE TABLE c(pid TEXT REFERENCES p(id) ";

  [Test]
  public void ConvertingTextToNullCannotExemptAChildKey()
  {
    Exec("""
        CREATE TABLE p(k REAL PRIMARY KEY);
        INSERT INTO p VALUES(1);
        CREATE TABLE c(k TEXT REFERENCES p);
        INSERT INTO c VALUES(NULL),('01');
        """);
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO c VALUES('NaN')")).Constraint,
        Is.EqualTo(ZoneTreeSqlConstraint.ForeignKey));
    Exec("BEGIN; PRAGMA defer_foreign_keys=ON");
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO c VALUES('bad')")).Constraint,
        Is.EqualTo(ZoneTreeSqlConstraint.DataType));
    Exec("UPDATE c SET k='NaN' WHERE k IS NOT NULL");
    Assert.That(Query("PRAGMA foreign_key_check"), Is.EqualTo("c|2|p|0"));
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Exec("COMMIT")).Constraint,
        Is.EqualTo(ZoneTreeSqlConstraint.ForeignKey));
    Exec("UPDATE c SET k='1.0' WHERE k='NaN'; COMMIT");
    Assert.That(Query("PRAGMA foreign_key_check"), Is.Empty);
  }

  [Test]
  public void ConvertedNullCannotMatchANullSelfReference()
  {
    Exec("CREATE TABLE t(k REAL UNIQUE, parent TEXT REFERENCES t(k))");
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO t VALUES(NULL,'NaN')")).Constraint,
        Is.EqualTo(ZoneTreeSqlConstraint.ForeignKey));
    Exec("INSERT INTO t VALUES(NULL,NULL),(1,'01')");
    Assert.That(Query("PRAGMA foreign_key_check"), Is.Empty);
  }

  [Test]
  public void IntegerChildMustEqualTheRealParentWithoutRounding()
  {
    Exec("""
        CREATE TABLE p(k REAL PRIMARY KEY);
        INSERT INTO p VALUES(9007199254740992.0),(9223372036854775808.0),(-9223372036854775808.0);
        CREATE TABLE c(k INTEGER REFERENCES p(k));
        INSERT INTO c VALUES(9007199254740992),(-9223372036854775808);
        """);
    foreach (var key in new[] { 9007199254740993L, long.MaxValue })
      Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO c VALUES(?)", key)).Constraint,
          Is.EqualTo(ZoneTreeSqlConstraint.ForeignKey));
    Assert.That(Query("SELECT count(*) FROM c JOIN p ON c.k=p.k"), Is.EqualTo("2"));
    Exec("CREATE TABLE self(k REAL PRIMARY KEY, ref INTEGER REFERENCES self(k))");
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() =>
        Exec("INSERT INTO self VALUES(9007199254740992.0,9007199254740993)")).Constraint,
        Is.EqualTo(ZoneTreeSqlConstraint.ForeignKey));
  }

  [Test]
  public void CascadesAndForeignKeyCheckDistinguishAdjacentLargeIntegers()
  {
    Exec("""
        CREATE TABLE p(k REAL PRIMARY KEY);
        INSERT INTO p VALUES(9007199254740992.0);
        CREATE TABLE c(k INTEGER REFERENCES p(k) ON UPDATE CASCADE ON DELETE CASCADE);
        PRAGMA foreign_keys=OFF;
        INSERT INTO c VALUES(9007199254740992),(9007199254740993);
        PRAGMA foreign_keys=ON;
        """);
    Assert.That(Query("PRAGMA foreign_key_check"), Is.EqualTo("c|2|p|0"));
    Exec("UPDATE p SET k=8");
    Assert.That(Query("SELECT k FROM c ORDER BY rowid"), Is.EqualTo("8\n9007199254740993"));
    Exec("UPDATE p SET k=9007199254740992.0; DELETE FROM p");
    Assert.That(Query("SELECT k FROM c"), Is.EqualTo("9007199254740993"));
  }

  [Test]
  public void DeferredCheckLooksForTheOriginalIntegerChildKey()
  {
    Exec("""
        CREATE TABLE p(k REAL, tag TEXT, PRIMARY KEY(k,tag));
        CREATE TABLE c(k INTEGER, tag TEXT, FOREIGN KEY(k,tag) REFERENCES p(k,tag) DEFERRABLE INITIALLY DEFERRED);
        INSERT INTO p VALUES(9007199254740992.0,'a');
        BEGIN;
        INSERT INTO c VALUES(9007199254740992,'a'),(9007199254740993,'a');
        """);
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Exec("COMMIT")).Constraint,
        Is.EqualTo(ZoneTreeSqlConstraint.ForeignKey));
    Exec("DELETE FROM c WHERE k=9007199254740993; COMMIT");
    Assert.That(Query("SELECT k FROM c"), Is.EqualTo("9007199254740992"));
    Assert.That(Query("PRAGMA foreign_key_check"), Is.Empty);
  }

  [TestCase("DATE", "TIMESTAMP", "'2020-01-02'", "'2020-01-02 00:00:00.0000001'")]
  [TestCase("DECIMAL", "REAL", "1", "1.0000000000000002")]
  public void NarrowingCannotMakeDifferentKeysMatch(string parent, string child, string key, string different)
  {
    Exec($"""
        CREATE TABLE p(k {parent} PRIMARY KEY);
        INSERT INTO p VALUES({key});
        CREATE TABLE c(k {child} REFERENCES p(k) ON DELETE CASCADE DEFERRABLE INITIALLY DEFERRED);
        INSERT INTO c VALUES({key});
        BEGIN;
        INSERT INTO c VALUES({different});
        """);
    Assert.That(Query("SELECT c.k=p.k FROM c CROSS JOIN p ORDER BY c.rowid"), Is.EqualTo("1\n0"));
    Assert.That(Query("PRAGMA foreign_key_check"), Is.EqualTo("c|2|p|0"));
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Exec("COMMIT")).Constraint,
        Is.EqualTo(ZoneTreeSqlConstraint.ForeignKey));
    Exec("DELETE FROM p");
    Assert.That(Query("SELECT rowid FROM c"), Is.EqualTo("2"));
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Exec("COMMIT")).Constraint,
        Is.EqualTo(ZoneTreeSqlConstraint.ForeignKey));
    Exec("DELETE FROM c; COMMIT");
  }

  [TestCase("DECIMAL", "1", "1.0")]
  [TestCase("REAL", "0.0", "-0.0")]
  public void NumericUpdateCannotOrphanATextReference(string type, string original, string next)
  {
    Exec($"""
        CREATE TABLE p(k TEXT PRIMARY KEY);
        INSERT INTO p VALUES('{original}');
        CREATE TABLE c(k {type} REFERENCES p(k) ON DELETE CASCADE);
        INSERT INTO c VALUES('{original}');
        """);
    var update = $"UPDATE c SET k='{next}'";
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Exec(update)).Constraint,
        Is.EqualTo(ZoneTreeSqlConstraint.ForeignKey));
    Assert.That(Query("SELECT CAST(k AS TEXT) FROM c"), Is.EqualTo(original));
    Exec($"INSERT INTO p VALUES('{next}'); {update}; DELETE FROM p WHERE k='{original}'");
    Assert.That(Query("SELECT CAST(k AS TEXT) FROM c"), Is.EqualTo(next));
    Assert.That(Query("PRAGMA foreign_key_check"), Is.Empty);
  }

  [TestCase("DECIMAL", "1.0", "1")]
  [TestCase("REAL", "-0.0", "0.0")]
  public void TextParentMustMatchTheStoredPrimaryKey(string type, string input, string stored)
  {
    Exec($"""
        CREATE TABLE p(k TEXT PRIMARY KEY);
        INSERT INTO p VALUES('{input}');
        CREATE TABLE c(k {type} PRIMARY KEY REFERENCES p(k) ON DELETE CASCADE);
        """);
    var insert = $"INSERT INTO c VALUES('{input}')";
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Exec(insert)).Constraint,
        Is.EqualTo(ZoneTreeSqlConstraint.ForeignKey));
    Exec($"INSERT INTO p VALUES('{stored}'); {insert}");
    Assert.That(Query("PRAGMA foreign_key_check"), Is.Empty);
    Exec($"DELETE FROM p WHERE k='{stored}'");
    Assert.That(Query("SELECT count(*) FROM c"), Is.EqualTo("0"));
  }

  [TestCase("DECIMAL", "1", "1.0")]
  [TestCase("REAL", "0.0", "-0.0")]
  public void DeferredChecksKeepDistinctTextFormsOfEqualNumbers(string type, string first, string second)
  {
    Exec($"""
        CREATE TABLE p(k TEXT PRIMARY KEY);
        CREATE TABLE c(k {type} REFERENCES p(k) DEFERRABLE INITIALLY DEFERRED);
        BEGIN;
        INSERT INTO c VALUES('{first}'),('{second}');
        INSERT INTO p VALUES('{first}');
        """);
    Assert.That(Query("PRAGMA foreign_key_check"), Is.EqualTo("c|2|p|0"));
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Exec("COMMIT")).Constraint,
        Is.EqualTo(ZoneTreeSqlConstraint.ForeignKey));
    Exec($"INSERT INTO p VALUES('{second}'); COMMIT");
    Assert.That(Query("PRAGMA foreign_key_check"), Is.Empty);
  }

  [TestCase("CASCADE", "")]
  [TestCase("SET NULL", "NULL")]
  public void ChildActionsUseParentConversion(string action, string expected)
  {
    Exec(Setup + $"ON DELETE {action}); INSERT INTO c VALUES('01'); DELETE FROM p");
    Assert.That(Query("SELECT pid FROM c"), Is.EqualTo(expected));
    Assert.That(Query("PRAGMA foreign_key_check"), Is.Empty);
  }

  [TestCase("RESTRICT")]
  [TestCase("NO ACTION")]
  public void CannotDeleteParentOfEquivalentTextKey(string action)
  {
    Exec(Setup + $"ON DELETE {action}); INSERT INTO c VALUES('01')");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("DELETE FROM p"));
    Assert.That(Query("PRAGMA foreign_key_check"), Is.Empty);
  }

  [Test]
  public void DeferredParentDeleteFindsNoncanonicalChildValue()
  {
    Exec(Setup + "DEFERRABLE INITIALLY DEFERRED); INSERT INTO c VALUES('01'); BEGIN; DELETE FROM p");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("COMMIT"));
    Exec("ROLLBACK");
  }

  [Test]
  public void InvalidTextDoesNotMatchByLossyCast()
  {
    Exec(Setup + "ON DELETE CASCADE); PRAGMA foreign_keys=OFF; INSERT INTO c VALUES('01'),('1x'); " +
         "PRAGMA foreign_keys=ON; DELETE FROM p");
    Assert.That(Query("SELECT pid FROM c"), Is.EqualTo("1x"));
    Assert.That(Query("PRAGMA foreign_key_check"), Is.EqualTo("c|2|p|0"));
  }

  [Test]
  public void UpdateCascadeUsesParentValueThenConvertsToChildType()
  {
    Exec(Setup + "ON UPDATE CASCADE); INSERT INTO c VALUES('01'); UPDATE p SET id=2");
    Assert.That(Query("SELECT pid FROM c"), Is.EqualTo("2"));
  }

  [TestCase("TEXT", "'X'")]
  [TestCase("REAL", "2.5")]
  public void CascadeRequiresAStorableNewKeyOnlyForMatchingChildren(string parentType, string next)
  {
    Exec($"""
        CREATE TABLE p(k {parentType}, tag INTEGER, PRIMARY KEY(k, tag));
        CREATE TABLE c(k INTEGER, tag INTEGER, FOREIGN KEY(k, tag) REFERENCES p(k, tag) ON UPDATE CASCADE);
        INSERT INTO p VALUES(1,1),(1,2);
        INSERT INTO c VALUES(1,2);
        """);
    Exec($"UPDATE p SET k={next} WHERE tag=1");
    Assert.That(Query($"SELECT tag FROM p WHERE k={next}"), Is.EqualTo("1"));
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Exec($"UPDATE p SET k={next} WHERE tag=2")).Constraint,
        Is.EqualTo(ZoneTreeSqlConstraint.DataType));
    Assert.That(Query("SELECT k,tag FROM c"), Is.EqualTo("1|2"));
    Assert.That(Query("PRAGMA foreign_key_check"), Is.Empty);
  }

  [Test]
  public void CascadeCannotClearAReferenceWhenTheNewParentKeyIsNotNull()
  {
    Exec("""
        CREATE TABLE p(id INTEGER PRIMARY KEY, k TEXT UNIQUE);
        CREATE TABLE c(k REAL REFERENCES p(k) ON UPDATE CASCADE);
        INSERT INTO p VALUES(1,'1.0'),(2,'2.0');
        INSERT INTO c VALUES(1);
        UPDATE p SET k='NaN' WHERE id=2;
        """);
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Exec("UPDATE p SET k='nan' WHERE id=1")).Constraint,
        Is.EqualTo(ZoneTreeSqlConstraint.DataType));
    Assert.That(Query("SELECT k FROM p ORDER BY id"), Is.EqualTo("1.0\nNaN"));
    Assert.That(Query("SELECT count(*) FROM c WHERE k=1"), Is.EqualTo("1"));
    Exec("UPDATE p SET k=NULL WHERE id=1");
    Assert.That(Query("SELECT k FROM c"), Is.EqualTo("NULL"));
  }

  [TestCase("TEXT", "INTEGER", "'1'", "'01'")]
  [TestCase("DECIMAL(10,3)", "DECIMAL(10,2)", "1", "1.001")]
  public void CascadeCannotLeaveTheOldKeyAfterChildConversion(string parent, string child, string original, string next)
  {
    Exec($"CREATE TABLE p(k {parent} PRIMARY KEY); CREATE TABLE c(k {child} REFERENCES p(k) ON UPDATE CASCADE); " +
         $"INSERT INTO p VALUES({original}); INSERT INTO c VALUES(1)");
    var update = $"UPDATE p SET k={next}";
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Exec(update)).Constraint, Is.EqualTo(ZoneTreeSqlConstraint.ForeignKey));
    Assert.That(Query("PRAGMA foreign_key_check"), Is.Empty);
    Exec("BEGIN; PRAGMA defer_foreign_keys=ON; " + update);
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Exec("COMMIT")).Constraint, Is.EqualTo(ZoneTreeSqlConstraint.ForeignKey));
    Exec($"INSERT INTO p VALUES({original}); COMMIT");
    Assert.That(Query("PRAGMA foreign_key_check"), Is.Empty);
  }
}
