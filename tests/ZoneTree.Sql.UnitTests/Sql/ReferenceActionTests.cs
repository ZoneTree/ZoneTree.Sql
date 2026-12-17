namespace ZoneTree.Sql.UnitTests.Sql;

[TestFixture("memory")]
[TestFixture("single-file")]
public sealed class ReferenceActionTests(string storage) : SqlTestBase(storage)
{
  const string Tree = "CREATE TABLE tree(id INT PRIMARY KEY, parent INT REFERENCES tree(id)); ";

  [TestCase("INSERT INTO tree VALUES(2,1),(1,NULL)", "1|NULL\n2|1")]
  [TestCase("INSERT INTO tree VALUES(1,2),(2,1)", "1|2\n2|1")]
  [TestCase("INSERT INTO tree VALUES(1,NULL),(2,1); UPDATE tree SET id=id+10,parent=parent+10", "11|NULL\n12|11")]
  [TestCase("INSERT INTO tree VALUES(1,NULL),(2,1); DELETE FROM tree WHERE id>0", "")]
  public void ImmediateReferencesSeeTheWholeStatement(string change, string expected)
  {
    Exec(Tree + change);
    Assert.That(Query("SELECT * FROM tree ORDER BY id"), Is.EqualTo(expected));
    Assert.That(Query("PRAGMA foreign_key_check"), Is.Empty);
  }

  [Test]
  public void ImmediateChecksFinishBeforeReturningAndKeepEarlierDeferredKeys()
  {
    Exec(Tree + "CREATE TABLE later(k INT REFERENCES tree DEFERRABLE INITIALLY DEFERRED); " +
         "BEGIN; INSERT INTO later VALUES(7); INSERT INTO tree VALUES(1,NULL); SAVEPOINT s");
    const string sql = "INSERT INTO tree VALUES (2,?1),(3,1) RETURNING id";
    var error = Assert.Throws<ZoneTreeSqlException>(() => Query(sql, 4));
    Assert.That(error.Constraint, Is.EqualTo(ZoneTreeSqlConstraint.ForeignKey));
    Assert.That(Query("SELECT id FROM tree"), Is.EqualTo("1"));
    Assert.That(Query(sql, 3), Is.EqualTo("2\n3"));
    Exec("RELEASE s");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("COMMIT"));
    Exec("INSERT INTO tree VALUES(7,1); COMMIT");
    Assert.That(Query("PRAGMA foreign_key_check"), Is.Empty);
  }

  [TestCase(false)]
  [TestCase(true)]
  public void FailCannotKeepAPrefixWithAnImmediateOrphan(bool transaction)
  {
    Exec(Tree + (transaction ? "BEGIN" : ""));
    const string insert = "INSERT OR FAIL INTO tree VALUES(1,2),(1,NULL)";
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Exec(insert)).Constraint,
        Is.EqualTo(ZoneTreeSqlConstraint.ForeignKey));
    Assert.That(Query("SELECT id FROM tree"), Is.Empty);
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT OR FAIL INTO tree VALUES(1,2),(2,NULL),(1,NULL)"));
    Assert.That(Query("SELECT id FROM tree ORDER BY id"), Is.EqualTo("1\n2"));
    if (transaction)
      Exec("COMMIT");
  }

  [Test]
  public void TriggerStepsCanRepairEitherSideBeforeTheStatementEnds()
  {
    Exec("""
        CREATE TABLE p(id INT PRIMARY KEY);
        CREATE TABLE c(pid INT REFERENCES p);
        CREATE TRIGGER add_parent AFTER INSERT ON c BEGIN INSERT INTO p VALUES(NEW.pid); END;
        CREATE TRIGGER remove_child AFTER DELETE ON p BEGIN DELETE FROM c WHERE pid=OLD.id; END;
        BEGIN;
        INSERT INTO c VALUES(1);
        DELETE FROM p;
        COMMIT;
        """);
    Assert.That(Query("SELECT count(*) FROM c"), Is.EqualTo("0"));
    Assert.That(Query("PRAGMA foreign_key_check"), Is.Empty);
  }

  [Test]
  public void RestrictStillFailsBeforeAnAfterTriggerCanRepairTheKey()
  {
    Exec("""
        CREATE TABLE p(id INT PRIMARY KEY);
        CREATE TABLE c(pid INT REFERENCES p ON DELETE RESTRICT);
        INSERT INTO p VALUES(1);
        INSERT INTO c VALUES(1);
        CREATE TRIGGER restore AFTER DELETE ON p BEGIN INSERT INTO p VALUES(OLD.id); END;
        """);
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Exec("DELETE FROM p")).Constraint,
        Is.EqualTo(ZoneTreeSqlConstraint.ForeignKey));
  }

  [TestCase("")]
  [TestCase("TEMP")]
  public void AddingAGeneratedReferenceChecksTheNewSchema(string schema)
  {
    Exec($"CREATE {schema} TABLE p(id INT PRIMARY KEY); CREATE {schema} TABLE c(v INT); " +
         "INSERT INTO c VALUES(1); BEGIN");
    const string add = "ALTER TABLE c ADD pid INT AS (v+1) REFERENCES p(id)";
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Exec(add)).Constraint,
        Is.EqualTo(ZoneTreeSqlConstraint.ForeignKey));
    Exec("INSERT INTO p VALUES(2); " + add + "; COMMIT");
    Assert.That(Query("SELECT pid FROM c"), Is.EqualTo("2"));
  }

  [Test]
  public void ImmediateDropCascadeChecksNestedWritesBeforePublishing()
  {
    Exec("""
        CREATE TABLE p(id INT PRIMARY KEY);
        CREATE TABLE c(pid INT REFERENCES p ON DELETE CASCADE);
        CREATE TABLE log(pid INT REFERENCES p);
        INSERT INTO p VALUES(1);
        INSERT INTO c VALUES(1);
        CREATE TRIGGER archive AFTER DELETE ON c BEGIN INSERT INTO log VALUES(OLD.pid); END;
        BEGIN;
        """);
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Exec("DROP TABLE p")).Constraint,
        Is.EqualTo(ZoneTreeSqlConstraint.ForeignKey));
    Exec("COMMIT");
    Assert.That(Query("SELECT * FROM p JOIN c ON p.id=c.pid"), Is.EqualTo("1|1"));
    Assert.That(Query("SELECT * FROM log"), Is.Empty);
  }

  [TestCase("CREATE TABLE c(x INT REFERENCES p(a,b))")]
  [TestCase("CREATE TABLE c(x INT, FOREIGN KEY(x) REFERENCES p(a,b))")]
  [TestCase("CREATE TABLE c(x INT, y INT, FOREIGN KEY(x,y) REFERENCES p(a))")]
  [TestCase("ALTER TABLE existing ADD x INT REFERENCES p(a,b)")]
  public void ExplicitForeignKeyWidthsMustMatchAtDeclaration(string ddl)
  {
    Exec("CREATE TABLE p(a INT UNIQUE,b INT,PRIMARY KEY(a,b)); CREATE TABLE existing(i INT); " +
         "PRAGMA foreign_keys=OFF; BEGIN");
    Assert.Throws<ZoneTreeSqlException>(() => Exec(ddl));
    Exec("CREATE TABLE c(x INT, y INT, FOREIGN KEY(x,y) REFERENCES p(a,b)); " +
         "ALTER TABLE existing ADD x INT REFERENCES p(a); COMMIT");
  }

  [TestCase("x TEXT REFERENCES p", "NULL")]
  [TestCase("x TEXT, y TEXT, z TEXT, FOREIGN KEY(x,y,z) REFERENCES p", "NULL,NULL,NULL")]
  public void NullChildCannotHideAnInvalidParentKeyWidth(string columns, string values)
  {
    Exec($"CREATE TABLE p(a TEXT, b TEXT, PRIMARY KEY(a,b)); CREATE TABLE c({columns})");
    Assert.That(() => Exec($"INSERT INTO c VALUES({values})"),
        Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("foreign key mismatch"));
    Assert.That(Query("SELECT count(*) FROM c"), Is.EqualTo("0"));
  }

  [TestCase("UNIQUE(a,a)", "x,y", "p(a,a)")]
  [TestCase("PRIMARY KEY(a,a)", "x,y", "p")]
  [TestCase("PRIMARY KEY(a,b)", "y,y", "p(a,b)")]
  public void CompositeReferencesCannotOverwriteAKeyComponent(string key, string childKey, string target)
  {
    Exec($"CREATE TABLE p(a INTEGER,b INTEGER,{key}); INSERT INTO p VALUES(2,2); CREATE TABLE c(x INTEGER,y INTEGER, " +
         $"FOREIGN KEY({childKey}) REFERENCES {target} ON UPDATE CASCADE)");
    Assert.That(() => Exec("INSERT INTO c VALUES(1,2)"),
        Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("foreign key mismatch"));
    Assert.Throws<ZoneTreeSqlException>(() => Query("PRAGMA foreign_key_check"));
  }

  [Test]
  public void CompositeParentKeyCanIndexTheIntegerPrimaryKeyByItsRowidAlias()
  {
    Exec("""
        CREATE TABLE p(id INTEGER PRIMARY KEY, code TEXT COLLATE NOCASE);
        CREATE UNIQUE INDEX uk ON p(code,oid DESC);
        CREATE TABLE c(pid INTEGER, code TEXT,
            FOREIGN KEY(pid,code) REFERENCES p(id,code) ON UPDATE CASCADE ON DELETE CASCADE);
        INSERT INTO p VALUES(7,'abc'),(8,'xyz');
        INSERT INTO c VALUES(7,'ABC');
        """);
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO c VALUES(8,'abc')")).Constraint,
        Is.EqualTo(ZoneTreeSqlConstraint.ForeignKey));
    Exec("UPDATE p SET rowid=9,code='new' WHERE id=7");
    Assert.That(Query("SELECT * FROM c"), Is.EqualTo("9|new"));
    Assert.That(Query("PRAGMA foreign_key_check"), Is.Empty);
    Exec("DELETE FROM p WHERE id=9");
    Assert.That(Query("SELECT * FROM c"), Is.Empty);
  }

  [TestCase("code,oid")]
  [TestCase("code,rowid+0")]
  [TestCase("code COLLATE NOCASE,rowid")]
  [TestCase("id,rowid")]
  public void CompositeParentKeyNeedsEveryDeclaredColumnAndCollation(string key)
  {
    Exec($"CREATE TABLE p(id INTEGER PRIMARY KEY, code TEXT, oid INTEGER); CREATE UNIQUE INDEX uk ON p({key}); " +
         "CREATE TABLE c(pid INTEGER, code TEXT, FOREIGN KEY(pid,code) REFERENCES p(id,code))");
    Assert.That(() => Exec("INSERT INTO c VALUES(1,'x')"),
        Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("foreign key mismatch"));
  }

  [Test]
  public void UpdatingANullableKeyValidatesItsDefinitionEvenAfterALeadingNull()
  {
    Exec("CREATE TABLE p(k INTEGER PRIMARY KEY); " +
         "CREATE TABLE c(x INTEGER, y INTEGER, FOREIGN KEY(x,y) REFERENCES p); " +
         "PRAGMA foreign_keys=OFF; INSERT INTO c VALUES(NULL,1); PRAGMA foreign_keys=ON");
    Assert.That(() => Exec("UPDATE c SET y=NULL"),
        Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("foreign key mismatch"));
    Assert.That(Query("SELECT * FROM c"), Is.EqualTo("NULL|1"));
  }

  [Test]
  public void ValidCompositeKeyExemptsRowsWithAnyNullComponent()
  {
    Exec("CREATE TABLE p(a TEXT, b TEXT, PRIMARY KEY(a,b)); " +
         "CREATE TABLE c(x TEXT, y TEXT, FOREIGN KEY(x,y) REFERENCES p); " +
         "INSERT INTO c VALUES(NULL,'b'),('a',NULL),(NULL,NULL)");
    Assert.That(Query("SELECT count(*) FROM c"), Is.EqualTo("3"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("UPDATE c SET y='b' WHERE x='a'"));
    Assert.That(Query("PRAGMA foreign_key_check"), Is.Empty);
  }

  [TestCase("BINARY", "NOCASE", "A")]
  [TestCase("NOCASE", "BINARY", "")]
  public void CascadeUsesParentComparison(string parent, string child, string expected)
  {
    Exec($"CREATE TABLE p(k TEXT COLLATE {parent} UNIQUE); CREATE TABLE c(k TEXT COLLATE {child} REFERENCES p(k) ON DELETE CASCADE)");
    Exec("INSERT INTO p VALUES('a')");
    if (parent == "BINARY")
      Exec("INSERT INTO p VALUES('A')");
    Exec("INSERT INTO c VALUES('A'); DELETE FROM p WHERE k='a'");
    Assert.That(Query("SELECT k FROM c"), Is.EqualTo(expected));
    Assert.That(Query("PRAGMA foreign_key_check"), Is.Empty);
  }

  [Test]
  public void ImplicitParentKeyUsesItsCollationInBothDirections()
  {
    Exec("CREATE TABLE p(k TEXT, PRIMARY KEY(k COLLATE NOCASE)); " +
         "CREATE TABLE c(pid TEXT REFERENCES p ON UPDATE CASCADE ON DELETE CASCADE); " +
         "INSERT INTO p VALUES('abc'); INSERT INTO c VALUES('ABC'); UPDATE p SET k='new'");
    Assert.That(Query("SELECT pid FROM c"), Is.EqualTo("new"));
    Exec("DELETE FROM p");
    Assert.That(Query("SELECT pid FROM c"), Is.Empty);
    Assert.That(Query("PRAGMA foreign_key_check"), Is.Empty);
  }

  [Test]
  public void ImplicitBinaryKeyDoesNotCascadeToAnotherParent()
  {
    Exec("CREATE TABLE p(k TEXT COLLATE NOCASE, PRIMARY KEY(k COLLATE BINARY)); " +
         "CREATE TABLE c(pid TEXT REFERENCES p ON DELETE CASCADE); " +
         "INSERT INTO p VALUES('A'),('a'); INSERT INTO c VALUES('A'),('a'); DELETE FROM p WHERE k COLLATE BINARY='a'");
    Assert.That(Query("SELECT pid FROM c"), Is.EqualTo("A"));
    Assert.That(Query("PRAGMA foreign_key_check"), Is.Empty);
  }

  [Test]
  public void CaseOnlyChangeCanLoseAnImplicitBinaryKey()
  {
    Exec("CREATE TABLE p(k TEXT COLLATE NOCASE, PRIMARY KEY(k COLLATE BINARY)); " +
         "CREATE TABLE c(pid TEXT REFERENCES p); INSERT INTO p VALUES('a'); INSERT INTO c VALUES('a')");
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Exec("UPDATE p SET k='A'")).Constraint,
        Is.EqualTo(ZoneTreeSqlConstraint.ForeignKey));
    Assert.That(Query("PRAGMA foreign_key_check"), Is.Empty);
  }

  [Test]
  public void SelfReferenceUsesTheActualPrimaryKeyComparison()
  {
    Exec("CREATE TABLE t(k TEXT COLLATE NOCASE, pid TEXT REFERENCES t, PRIMARY KEY(k COLLATE BINARY))");
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO t VALUES('A','a')")).Constraint,
        Is.EqualTo(ZoneTreeSqlConstraint.ForeignKey));
  }

  [Test]
  public void DeferredParentUsesItsOwnComparison()
  {
    Exec("""
        CREATE TABLE p(k TEXT COLLATE NOCASE UNIQUE);
        CREATE TABLE c(k TEXT REFERENCES p(k) DEFERRABLE INITIALLY DEFERRED);
        INSERT INTO p VALUES('a'); INSERT INTO c VALUES('A');
        BEGIN; DELETE FROM p;
        """);
    Assert.Throws<ZoneTreeSqlException>(() => Exec("COMMIT"));
    Exec("ROLLBACK");
  }

  [TestCase("STORED")]
  [TestCase("VIRTUAL")]
  public void DerivedChildKeyIsCheckedOnUpdate(string mode)
  {
    Exec($"""
        CREATE TABLE p(id INTEGER PRIMARY KEY); INSERT INTO p VALUES(1);
        CREATE TABLE c(k INTEGER,pid INTEGER GENERATED ALWAYS AS (k+1) {mode} REFERENCES p(id));
        INSERT INTO c(k) VALUES(0);
        """);
    Assert.Throws<ZoneTreeSqlException>(() => Exec("UPDATE c SET k=9"));
    Assert.That(Query("SELECT k,pid FROM c"), Is.EqualTo("0|1"));
  }

  [TestCase("")]
  [TestCase("CREATE UNIQUE INDEX u ON p(k) WHERE k IS NOT NULL")]
  [TestCase("CREATE UNIQUE INDEX u ON p(k COLLATE NOCASE)")]
  public void ParentKeyMustBeUniqueWithTheDeclaredComparison(string index)
  {
    Exec("CREATE TABLE p(k TEXT); INSERT INTO p VALUES('a'); CREATE TABLE c(k TEXT REFERENCES p(k));" + index);
    Assert.That(() => Exec("INSERT INTO c VALUES('a')"), Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("foreign key mismatch"));
    Assert.Throws<ZoneTreeSqlException>(() => Query("PRAGMA foreign_key_check"));
  }

  [Test]
  public void RowMayReferenceItsOwnNewKey()
  {
    Exec("CREATE TABLE p(id INTEGER PRIMARY KEY, pid INTEGER REFERENCES p(id)); INSERT INTO p VALUES(1,1)");
    Exec("UPDATE p SET id=2,pid=2");
    Assert.That(Query("SELECT * FROM p"), Is.EqualTo("2|2"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("UPDATE p SET pid=3"));
  }

  [TestCase("INSERT OR REPLACE INTO p VALUES(3,'a')")]
  [TestCase("UPDATE OR REPLACE p SET k='a' WHERE id=2")]
  public void DisplacingAParentCannotLeaveOrphans(string sql)
  {
    Exec("""
        CREATE TABLE p(id INTEGER PRIMARY KEY,k TEXT UNIQUE);
        CREATE TABLE c(pid INTEGER REFERENCES p(id));
        INSERT INTO p VALUES(1,'a'),(2,'b'); INSERT INTO c VALUES(1);
        """);
    Assert.Throws<ZoneTreeSqlException>(() => Exec(sql));
    Assert.That(Query("SELECT * FROM p ORDER BY id"), Is.EqualTo("1|a\n2|b"));
    Assert.That(Query("PRAGMA foreign_key_check"), Is.Empty);
  }

  [TestCase("NO ACTION", "1")]
  [TestCase("CASCADE", "")]
  [TestCase("SET NULL", "NULL")]
  [TestCase("RESTRICT", "1")]
  public void ReplacingTheSameKeyRunsDeleteActions(string action, string expected)
  {
    Exec($"CREATE TABLE p(id INTEGER PRIMARY KEY); CREATE TABLE c(pid INTEGER REFERENCES p(id) ON DELETE {action});" +
        "INSERT INTO p VALUES(1); INSERT INTO c VALUES(1)");
    const string sql = "REPLACE INTO p VALUES(1)";
    if (action == "RESTRICT")
      Assert.Throws<ZoneTreeSqlException>(() => Exec(sql));
    else
      Exec(sql);
    Assert.That(Query("SELECT pid FROM c"), Is.EqualTo(expected));
  }

  [Test]
  public void AssignedChildIdIsCheckedAgainstTheParent()
  {
    Exec("CREATE TABLE p(id INTEGER PRIMARY KEY); CREATE TABLE c(id INTEGER PRIMARY KEY REFERENCES p(id),k INTEGER)");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO c(k) VALUES(3)"));
    Assert.That(Query("SELECT * FROM c"), Is.Empty);
  }

  [TestCase("IGNORE")]
  [TestCase("FAIL")]
  [TestCase("REPLACE")]
  public void ChildPolicyCannotSuppressOrPartiallyCommitAReferentialAction(string action)
  {
    Exec($"""
        CREATE TABLE p(id INTEGER PRIMARY KEY);
        CREATE TABLE c(pid INTEGER NOT NULL ON CONFLICT {action} DEFAULT 2 REFERENCES p(id) ON DELETE SET NULL);
        INSERT INTO p VALUES(1),(2); INSERT INTO c VALUES(1);
        """);
    Assert.Throws<ZoneTreeSqlException>(() => Exec("DELETE FROM p WHERE id=1"));
    Assert.That(Query("SELECT pid FROM c"), Is.EqualTo("1"));
    Assert.That(Query("PRAGMA foreign_key_check"), Is.Empty);
  }

  [TestCase("IGNORE")]
  [TestCase("FAIL,'stop'")]
  public void InterruptedCascadeCannotLeaveAnOrphan(string raise)
  {
    Exec($"""
        CREATE TABLE p(id INTEGER PRIMARY KEY);
        CREATE TABLE c(pid INTEGER REFERENCES p(id) ON DELETE CASCADE);
        INSERT INTO p VALUES(1); INSERT INTO c VALUES(1);
        CREATE TRIGGER t BEFORE DELETE ON c BEGIN SELECT RAISE({raise}); END;
        """);
    Assert.Catch<ZoneTreeSqlException>(() => Exec("DELETE FROM p"));
    Assert.That(Query("SELECT * FROM p"), Is.EqualTo("1"));
    Assert.That(Query("PRAGMA foreign_key_check"), Is.Empty);
  }

  [Test]
  public void UnchangedDefaultStillRequiresAParent()
  {
    Exec("""
        CREATE TABLE p(id INTEGER PRIMARY KEY);
        CREATE TABLE c(pid INTEGER DEFAULT 1 REFERENCES p(id) ON DELETE SET DEFAULT);
        INSERT INTO p VALUES(1); INSERT INTO c VALUES(1);
        """);
    Assert.Throws<ZoneTreeSqlException>(() => Exec("DELETE FROM p"));
    Exec("BEGIN; PRAGMA defer_foreign_keys=ON; DELETE FROM p; INSERT INTO p VALUES(1); COMMIT");
    Assert.That(Query("PRAGMA foreign_key_check"), Is.Empty);
  }
}
