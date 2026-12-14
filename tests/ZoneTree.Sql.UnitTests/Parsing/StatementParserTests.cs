using ZoneTree.Sql.Parsing;

namespace ZoneTree.Sql.UnitTests.Parsing;

public sealed class StatementParserTests
{
  [Test]
  public void InsertValues()
  {
    var insert = P.One<InsertStatement>("INSERT INTO main.t AS x (a, b) VALUES (1, 'x'), (?, :b) RETURNING a, b AS bb");
    Assert.That(insert.Table.Schema, Is.EqualTo("main"));
    Assert.That(insert.Alias, Is.EqualTo("x"));
    Assert.That(insert.Columns, Is.EqualTo(new[] { "a", "b" }));
    Assert.That(insert.Values, Has.Count.EqualTo(2));
    Assert.That(insert.Select, Is.Null);
    Assert.That(insert.Returning, Has.Count.EqualTo(2));
    Assert.That(insert.Returning[1].Alias, Is.EqualTo("bb"));
    Assert.That(insert.OrAction, Is.EqualTo(ConflictAction.Default));
  }

  [Test]
  public void InsertValuesKeepsQueryClausesAndSourceSpans()
  {
    const string sql = "INSERT INTO t VALUES (1), (2) ORDER BY 1 LIMIT 1 RETURNING *";
    var insert = P.One<InsertStatement>(sql);
    Assert.That(insert.Values, Is.Null);
    var query = insert.Select;
    var body = (ValuesBody)query.Body;
    Assert.That(body.Rows, Has.Count.EqualTo(2));
    Assert.That(sql[body.Start..body.End], Is.EqualTo("VALUES (1), (2)"));
    Assert.That(sql[query.Start..query.End], Is.EqualTo("VALUES (1), (2) ORDER BY 1 LIMIT 1"));
    Assert.That(insert.Returning, Has.Count.EqualTo(1));
  }

  [Test]
  public void InsertSelectDefaultValuesAndOrActions()
  {
    var insert = P.One<InsertStatement>("INSERT OR IGNORE INTO t SELECT * FROM u WHERE x > 1");
    Assert.That(insert.OrAction, Is.EqualTo(ConflictAction.Ignore));
    Assert.That(insert.Select, Is.Not.Null);
    Assert.That(insert.Values, Is.Null);

    insert = P.One<InsertStatement>("INSERT INTO t DEFAULT VALUES");
    Assert.That(insert.DefaultValues, Is.True);

    insert = P.One<InsertStatement>("REPLACE INTO t VALUES (1)");
    Assert.That(insert.IsReplace, Is.True);
    Assert.That(insert.OrAction, Is.EqualTo(ConflictAction.Replace));

    foreach (var (text, action) in new[] { ("ROLLBACK", ConflictAction.Rollback), ("ABORT", ConflictAction.Abort), ("FAIL", ConflictAction.Fail), ("REPLACE", ConflictAction.Replace) })
      Assert.That(P.One<InsertStatement>($"INSERT OR {text} INTO t VALUES (1)").OrAction, Is.EqualTo(action));

    insert = P.One<InsertStatement>("INSERT INTO t VALUES (1) UNION ALL SELECT 2");
    Assert.That(insert.Select, Is.Not.Null);

    insert = P.One<InsertStatement>("WITH c AS (SELECT 1) INSERT INTO t SELECT * FROM c");
    Assert.That(insert.With, Is.Not.Null);
    Assert.That(insert.Select, Is.Not.Null);
  }

  [Test]
  public void Upserts()
  {
    var insert = P.One<InsertStatement>("INSERT INTO t (a, b) VALUES (1, 2) ON CONFLICT (a) WHERE b > 0 DO UPDATE SET b = excluded.b, (c, d) = (1, 2) WHERE t.b < 5 ON CONFLICT DO NOTHING RETURNING *");
    Assert.That(insert.Upserts, Has.Count.EqualTo(2));
    var first = insert.Upserts[0];
    Assert.That(first.Target, Has.Count.EqualTo(1));
    Assert.That(first.TargetWhere, Is.Not.Null);
    Assert.That(first.DoNothing, Is.False);
    Assert.That(first.Sets, Has.Count.EqualTo(2));
    Assert.That(first.Sets[0].Columns, Is.EqualTo(new[] { "b" }));
    Assert.That(first.Sets[1].Columns, Is.EqualTo(new[] { "c", "d" }));
    Assert.That(first.Where, Is.Not.Null);
    Assert.That(insert.Upserts[1].DoNothing, Is.True);
    Assert.That(insert.Upserts[1].Target, Is.Null);
    Assert.That(insert.Returning[0].IsStar, Is.True);

    insert = P.One<InsertStatement>("INSERT INTO t SELECT * FROM a JOIN b ON a.x = b.x ON CONFLICT DO NOTHING");
    Assert.That(insert.Upserts, Has.Count.EqualTo(1));
    Assert.That(((JoinSource)((SelectCore)insert.Select.Body).From).On, Is.Not.Null);
  }

  [Test]
  public void Update()
  {
    var update = P.One<UpdateStatement>("UPDATE OR REPLACE t AS x SET a = a + 1, (b, c) = (SELECT 1, 2) FROM u WHERE x.id = u.id RETURNING a ORDER BY a LIMIT 3 OFFSET 1");
    Assert.That(update.OrAction, Is.EqualTo(ConflictAction.Replace));
    Assert.That(update.Alias, Is.EqualTo("x"));
    Assert.That(update.Sets, Has.Count.EqualTo(2));
    Assert.That(update.Sets[1].Value, Is.TypeOf<SubqueryExpr>());
    Assert.That(update.From, Is.TypeOf<TableReference>());
    Assert.That(update.Where, Is.Not.Null);
    Assert.That(update.Returning, Has.Count.EqualTo(1));
    Assert.That(update.OrderBy, Has.Count.EqualTo(1));
    Assert.That(ExprPrinter.Print(update.Limit), Is.EqualTo("3"));
    Assert.That(ExprPrinter.Print(update.Offset), Is.EqualTo("1"));
  }

  [Test]
  public void Delete()
  {
    var delete = P.One<DeleteStatement>("DELETE FROM t INDEXED BY ix WHERE a = 1 RETURNING * ORDER BY a LIMIT 1");
    Assert.That(delete.Table.Name, Is.EqualTo("t"));
    Assert.That(delete.Where, Is.Not.Null);
    Assert.That(delete.Returning, Has.Count.EqualTo(1));
    Assert.That(delete.OrderBy, Has.Count.EqualTo(1));
    Assert.That(delete.Limit, Is.Not.Null);
    Assert.That(P.One<DeleteStatement>("DELETE FROM t").Where, Is.Null);
    Assert.That(P.One<DeleteStatement>("WITH x AS (SELECT 1) DELETE FROM t WHERE a IN x").With, Is.Not.Null);
  }

  [Test]
  public void CreateTableWithEveryConstraint()
  {
    const string sql = "CREATE TEMP TABLE IF NOT EXISTS s.t (" +
        "id INTEGER PRIMARY KEY DESC ON CONFLICT REPLACE AUTOINCREMENT, " +
        "name VARCHAR(255) CONSTRAINT nn NOT NULL ON CONFLICT FAIL COLLATE NOCASE, " +
        "price DECIMAL(10, -2) DEFAULT -1.5 CHECK (price > 0), " +
        "amount DOUBLE PRECISION DEFAULT (1 + 2), " +
        "flag BOOLEAN DEFAULT TRUE, " +
        "big UNSIGNED BIG INT NULL UNIQUE, " +
        "created TIMESTAMP DEFAULT CURRENT_TIMESTAMP, " +
        "label TEXT DEFAULT abc, " +
        "neg INT DEFAULT -9223372036854775808, " +
        "parent INT REFERENCES p(id) ON DELETE CASCADE ON UPDATE SET NULL MATCH SIMPLE DEFERRABLE INITIALLY DEFERRED, " +
        "total INT GENERATED ALWAYS AS (price * 2) STORED, " +
        "half INT AS (price / 2) VIRTUAL, " +
        "untyped, " +
        "CONSTRAINT pk UNIQUE (name COLLATE BINARY DESC, flag) ON CONFLICT IGNORE, " +
        "CHECK (amount >= 0) " +
        "FOREIGN KEY (parent, big) REFERENCES p (a, b) ON DELETE SET DEFAULT ON UPDATE NO ACTION NOT DEFERRABLE" +
        ") WITHOUT ROWID, STRICT";
    var create = P.One<CreateTableStatement>(sql);
    Assert.That(create.Temporary, Is.True);
    Assert.That(create.IfNotExists, Is.True);
    Assert.That(create.Name.Schema, Is.EqualTo("s"));
    Assert.That(create.WithoutRowid, Is.True);
    Assert.That(create.Strict, Is.True);
    Assert.That(create.Columns, Has.Count.EqualTo(13));
    Assert.That(create.Constraints, Has.Count.EqualTo(3));
    Assert.That(sql[create.Start..create.End], Is.EqualTo(sql));

    var id = create.Columns[0];
    Assert.That(id.Type.Name, Is.EqualTo("INTEGER"));
    var pk = id.Constraints.Single();
    Assert.That(pk.Kind, Is.EqualTo(ColumnConstraintKind.PrimaryKey));
    Assert.That(pk.Descending, Is.True);
    Assert.That(pk.OnConflict, Is.EqualTo(ConflictAction.Replace));
    Assert.That(pk.AutoIncrement, Is.True);

    var name = create.Columns[1];
    Assert.That(name.Type.Name, Is.EqualTo("VARCHAR"));
    Assert.That(name.Type.Arguments, Is.EqualTo(new[] { "255" }));
    Assert.That(name.Constraints[0].Name, Is.EqualTo("nn"));
    Assert.That(name.Constraints[0].Kind, Is.EqualTo(ColumnConstraintKind.NotNull));
    Assert.That(name.Constraints[0].OnConflict, Is.EqualTo(ConflictAction.Fail));
    Assert.That(name.Constraints[1].Collation, Is.EqualTo("NOCASE"));

    var price = create.Columns[2];
    Assert.That(price.Type.Arguments, Is.EqualTo(new[] { "10", "-2" }));
    var def = (LiteralExpr)price.Constraints[0].Expression;
    Assert.That(def.Real, Is.EqualTo(-1.5));
    Assert.That(price.Constraints[1].Kind, Is.EqualTo(ColumnConstraintKind.Check));

    Assert.That(create.Columns[3].Type.Name, Is.EqualTo("DOUBLE PRECISION"));
    Assert.That(create.Columns[3].Constraints[0].Expression, Is.TypeOf<BinaryExpr>());
    Assert.That(((LiteralExpr)create.Columns[4].Constraints[0].Expression).Kind, Is.EqualTo(LiteralKind.True));
    Assert.That(create.Columns[5].Type.Name, Is.EqualTo("UNSIGNED BIG INT"));
    Assert.That(create.Columns[5].Constraints.Select(c => c.Kind), Is.EqualTo(new[] { ColumnConstraintKind.Null, ColumnConstraintKind.Unique }));
    Assert.That(((LiteralExpr)create.Columns[6].Constraints[0].Expression).Kind, Is.EqualTo(LiteralKind.CurrentTimestamp));
    var label = (LiteralExpr)create.Columns[7].Constraints[0].Expression;
    Assert.That(label.Kind, Is.EqualTo(LiteralKind.String));
    Assert.That(label.Text, Is.EqualTo("abc"));
    var neg = (LiteralExpr)create.Columns[8].Constraints[0].Expression;
    Assert.That(neg.Kind, Is.EqualTo(LiteralKind.Integer));
    Assert.That(neg.Integer, Is.EqualTo(long.MinValue));

    var fk = create.Columns[9].Constraints[0].ForeignKey;
    Assert.That(fk.Table, Is.EqualTo("p"));
    Assert.That(fk.Columns, Is.EqualTo(new[] { "id" }));
    Assert.That(fk.OnDelete, Is.EqualTo(ForeignKeyAction.Cascade));
    Assert.That(fk.OnUpdate, Is.EqualTo(ForeignKeyAction.SetNull));
    Assert.That(fk.Deferrable, Is.True);
    Assert.That(fk.InitiallyDeferred, Is.True);

    var total = create.Columns[10].Constraints[0];
    Assert.That(total.Kind, Is.EqualTo(ColumnConstraintKind.Generated));
    Assert.That(total.Stored, Is.True);
    Assert.That(create.Columns[11].Constraints[0].Stored, Is.False);
    Assert.That(create.Columns[12].Type, Is.Null);
    Assert.That(create.Columns[12].Constraints, Is.Empty);

    var unique = create.Constraints[0];
    Assert.That(unique.Name, Is.EqualTo("pk"));
    Assert.That(unique.Kind, Is.EqualTo(TableConstraintKind.Unique));
    Assert.That(unique.Columns[0].Collation, Is.EqualTo("BINARY"));
    Assert.That(unique.Columns[0].Descending, Is.True);
    Assert.That(unique.OnConflict, Is.EqualTo(ConflictAction.Ignore));
    Assert.That(create.Constraints[1].Kind, Is.EqualTo(TableConstraintKind.Check));
    var tableFk = create.Constraints[2];
    Assert.That(tableFk.ForeignKeyColumns, Is.EqualTo(new[] { "parent", "big" }));
    Assert.That(tableFk.ForeignKey.OnDelete, Is.EqualTo(ForeignKeyAction.SetDefault));
    Assert.That(tableFk.ForeignKey.OnUpdate, Is.EqualTo(ForeignKeyAction.NoAction));
    Assert.That(tableFk.ForeignKey.Deferrable, Is.False);
  }

  [Test]
  public void CreateTablePrimaryKeyConstraintAndAsSelect()
  {
    var create = P.One<CreateTableStatement>("CREATE TABLE t (a INT, b TEXT, PRIMARY KEY (a AUTOINCREMENT))");
    Assert.That(create.Constraints[0].Kind, Is.EqualTo(TableConstraintKind.PrimaryKey));
    Assert.That(create.Constraints[0].AutoIncrement, Is.True);

    create = P.One<CreateTableStatement>("CREATE TABLE t (a, b, PRIMARY KEY (a, b DESC)) STRICT");
    Assert.That(create.Constraints[0].Columns, Has.Count.EqualTo(2));
    Assert.That(create.Strict, Is.True);
    Assert.That(create.WithoutRowid, Is.False);

    create = P.One<CreateTableStatement>("CREATE TABLE copy AS SELECT * FROM t");
    Assert.That(create.AsSelect, Is.Not.Null);
    Assert.That(create.Columns, Is.Empty);
  }

  [Test]
  public void StoredSpansExcludeTheSemicolon()
  {
    const string sql = "  CREATE TABLE a (x INT) ;\n CREATE INDEX i ON a (x);CREATE VIEW v AS SELECT x FROM a; ";
    var statements = SqlParser.Parse(sql);
    Assert.That(statements, Has.Count.EqualTo(3));
    Assert.That(sql[statements[0].Start..statements[0].End], Is.EqualTo("CREATE TABLE a (x INT)"));
    Assert.That(sql[statements[1].Start..statements[1].End], Is.EqualTo("CREATE INDEX i ON a (x)"));
    Assert.That(sql[statements[2].Start..statements[2].End], Is.EqualTo("CREATE VIEW v AS SELECT x FROM a"));
  }

  [Test]
  public void CreateIndex()
  {
    var create = P.One<CreateIndexStatement>("CREATE UNIQUE INDEX IF NOT EXISTS s.ix ON t (a COLLATE NOCASE DESC, lower(b), c ASC NULLS LAST) INCLUDE (d, e) WHERE a IS NOT NULL");
    Assert.That(create.Unique, Is.True);
    Assert.That(create.IfNotExists, Is.True);
    Assert.That(create.Name.Schema, Is.EqualTo("s"));
    Assert.That(create.Name.Name, Is.EqualTo("ix"));
    Assert.That(create.Table, Is.EqualTo("t"));
    Assert.That(create.Columns, Has.Count.EqualTo(3));
    Assert.That(create.Columns[0].Collation, Is.EqualTo("NOCASE"));
    Assert.That(create.Columns[0].Descending, Is.True);
    Assert.That(create.Columns[1].Expression, Is.TypeOf<FunctionExpr>());
    Assert.That(create.Columns[2].Nulls, Is.EqualTo(NullsOrder.Last));
    Assert.That(create.Include, Is.EqualTo(new[] { "d", "e" }));
    Assert.That(create.Where, Is.TypeOf<IsNullExpr>());
    Assert.That(P.One<CreateIndexStatement>("CREATE INDEX i ON t(a)").Unique, Is.False);
  }

  [Test]
  public void CreateView()
  {
    var create = P.One<CreateViewStatement>("CREATE TEMPORARY VIEW IF NOT EXISTS v (x, y) AS SELECT a, b FROM t UNION SELECT 1, 2");
    Assert.That(create.Temporary, Is.True);
    Assert.That(create.IfNotExists, Is.True);
    Assert.That(create.Columns, Is.EqualTo(new[] { "x", "y" }));
    Assert.That(create.Query.Body, Is.TypeOf<CompoundBody>());
  }

  [Test]
  public void CreateTrigger()
  {
    const string sql = "CREATE TRIGGER IF NOT EXISTS tr AFTER UPDATE OF a, b ON t FOR EACH ROW WHEN new.a > old.a BEGIN " +
        "INSERT INTO log VALUES (new.a); UPDATE t2 SET x = 1 WHERE id = old.id; DELETE FROM t3; " +
        "SELECT RAISE(ABORT, 'no') WHERE new.a < 0; END";
    var create = P.One<CreateTriggerStatement>(sql);
    Assert.That(create.Time, Is.EqualTo(TriggerTime.After));
    Assert.That(create.Event, Is.EqualTo(TriggerEvent.Update));
    Assert.That(create.UpdateColumns, Is.EqualTo(new[] { "a", "b" }));
    Assert.That(create.Table, Is.EqualTo("t"));
    Assert.That(create.ForEachRow, Is.True);
    Assert.That(create.When, Is.Not.Null);
    Assert.That(create.Body, Has.Count.EqualTo(4));
    Assert.That(create.Body[0], Is.TypeOf<InsertStatement>());
    Assert.That(create.Body[3], Is.TypeOf<SelectStatement>());
    Assert.That(sql[create.Start..create.End], Is.EqualTo(sql));

    var instead = P.One<CreateTriggerStatement>("CREATE TRIGGER x INSTEAD OF DELETE ON v BEGIN SELECT 1; END");
    Assert.That(instead.Time, Is.EqualTo(TriggerTime.InsteadOf));
    Assert.That(instead.Event, Is.EqualTo(TriggerEvent.Delete));
    var before = P.One<CreateTriggerStatement>("CREATE TEMP TRIGGER x INSERT ON t BEGIN SELECT 1; END");
    Assert.That(before.Time, Is.EqualTo(TriggerTime.Before));
    Assert.That(before.Temporary, Is.True);
  }

  [Test]
  public void DropAndAlter()
  {
    var drop = P.One<DropStatement>("DROP TABLE IF EXISTS main.t");
    Assert.That(drop.Kind, Is.EqualTo(ObjectKind.Table));
    Assert.That(drop.IfExists, Is.True);
    Assert.That(drop.Name.Schema, Is.EqualTo("main"));
    Assert.That(P.One<DropStatement>("DROP INDEX i").Kind, Is.EqualTo(ObjectKind.Index));
    Assert.That(P.One<DropStatement>("DROP VIEW v").Kind, Is.EqualTo(ObjectKind.View));
    Assert.That(P.One<DropStatement>("DROP TRIGGER tr").Kind, Is.EqualTo(ObjectKind.Trigger));

    var alter = P.One<AlterTableStatement>("ALTER TABLE t RENAME TO u");
    Assert.That(alter.Action, Is.EqualTo(AlterTableAction.RenameTable));
    Assert.That(alter.NewName, Is.EqualTo("u"));
    alter = P.One<AlterTableStatement>("ALTER TABLE t RENAME COLUMN a TO b");
    Assert.That(alter.Action, Is.EqualTo(AlterTableAction.RenameColumn));
    Assert.That(alter.ColumnName, Is.EqualTo("a"));
    Assert.That(alter.NewName, Is.EqualTo("b"));
    alter = P.One<AlterTableStatement>("ALTER TABLE t RENAME a TO b");
    Assert.That(alter.Action, Is.EqualTo(AlterTableAction.RenameColumn));
    alter = P.One<AlterTableStatement>("ALTER TABLE t ADD COLUMN c TEXT NOT NULL DEFAULT 'x'");
    Assert.That(alter.Action, Is.EqualTo(AlterTableAction.AddColumn));
    Assert.That(alter.AddedColumn.Name, Is.EqualTo("c"));
    Assert.That(alter.AddedColumn.Constraints, Has.Count.EqualTo(2));
    alter = P.One<AlterTableStatement>("ALTER TABLE t ADD d INT");
    Assert.That(alter.AddedColumn.Name, Is.EqualTo("d"));
    alter = P.One<AlterTableStatement>("ALTER TABLE t DROP COLUMN c");
    Assert.That(alter.Action, Is.EqualTo(AlterTableAction.DropColumn));
    Assert.That(alter.ColumnName, Is.EqualTo("c"));
  }

  [Test]
  public void Transactions()
  {
    Assert.That(P.One<BeginStatement>("BEGIN").Mode, Is.EqualTo(TransactionMode.Deferred));
    Assert.That(P.One<BeginStatement>("BEGIN IMMEDIATE TRANSACTION").Mode, Is.EqualTo(TransactionMode.Immediate));
    Assert.That(P.One<BeginStatement>("BEGIN EXCLUSIVE").Mode, Is.EqualTo(TransactionMode.Exclusive));
    Assert.That(P.One<BeginStatement>("BEGIN TRANSACTION READ ONLY").ReadOnly, Is.True);
    Assert.That(P.One<BeginStatement>("BEGIN READ ONLY").ReadOnly, Is.True);
    Assert.That(P.One<BeginStatement>("BEGIN ISOLATION LEVEL SNAPSHOT").Snapshot, Is.True);
    Assert.That(P.One<BeginStatement>("BEGIN TRANSACTION ISOLATION LEVEL SERIALIZABLE").Snapshot, Is.False);
    Assert.That(P.One<BeginStatement>("BEGIN TRANSACTION mytx").Mode, Is.EqualTo(TransactionMode.Deferred));
    Assert.That(P.One<Statement>("COMMIT"), Is.TypeOf<CommitStatement>());
    Assert.That(P.One<Statement>("END TRANSACTION"), Is.TypeOf<CommitStatement>());
    Assert.That(P.One<RollbackStatement>("ROLLBACK").Savepoint, Is.Null);
    Assert.That(P.One<RollbackStatement>("ROLLBACK TRANSACTION TO SAVEPOINT sp").Savepoint, Is.EqualTo("sp"));
    Assert.That(P.One<RollbackStatement>("ROLLBACK TO sp").Savepoint, Is.EqualTo("sp"));
    Assert.That(P.One<SavepointStatement>("SAVEPOINT sp").Name, Is.EqualTo("sp"));
    Assert.That(P.One<ReleaseStatement>("RELEASE SAVEPOINT sp").Name, Is.EqualTo("sp"));
    Assert.That(P.One<ReleaseStatement>("RELEASE sp").Name, Is.EqualTo("sp"));
  }

  [Test]
  public void PragmaExplainAndAdministration()
  {
    var pragma = P.One<PragmaStatement>("PRAGMA main.table_info(t)");
    Assert.That(pragma.Name.Schema, Is.EqualTo("main"));
    Assert.That(pragma.Name.Name, Is.EqualTo("table_info"));
    Assert.That(((LiteralExpr)pragma.Value).Text, Is.EqualTo("t"));
    pragma = P.One<PragmaStatement>("PRAGMA foreign_keys = ON");
    Assert.That(((LiteralExpr)pragma.Value).Text, Is.EqualTo("ON"));
    pragma = P.One<PragmaStatement>("PRAGMA cache_size = -2000");
    Assert.That(((LiteralExpr)pragma.Value).Integer, Is.EqualTo(-2000));
    pragma = P.One<PragmaStatement>("PRAGMA journal_mode = 'wal'");
    Assert.That(((LiteralExpr)pragma.Value).Text, Is.EqualTo("wal"));
    pragma = P.One<PragmaStatement>("PRAGMA integrity_check");
    Assert.That(pragma.Value, Is.Null);

    var explain = P.One<ExplainStatement>("EXPLAIN QUERY PLAN SELECT 1");
    Assert.That(explain.QueryPlan, Is.True);
    Assert.That(explain.Statement, Is.TypeOf<SelectStatement>());
    explain = P.One<ExplainStatement>("EXPLAIN ANALYZE SELECT 1");
    Assert.That(explain.Analyze, Is.True);
    // EXPLAIN of the statement ANALYZE t, not EXPLAIN ANALYZE: it has no plan.
    Assert.That(P.Fails("EXPLAIN ANALYZE t").Message, Does.Contain("ANALYZE has none"));
    explain = P.One<ExplainStatement>("EXPLAIN UPDATE t SET a = 1");
    Assert.That(explain.Statement, Is.TypeOf<UpdateStatement>());

    Assert.That(P.One<AnalyzeStatement>("ANALYZE").Name, Is.Null);
    Assert.That(P.One<VacuumStatement>("VACUUM").Into, Is.Null);
    Assert.That(P.One<VacuumStatement>("VACUUM main INTO 'backup.db'").Into, Is.TypeOf<LiteralExpr>());
    Assert.That(P.One<ReindexStatement>("REINDEX ix").Name.Name, Is.EqualTo("ix"));
  }

  [Test]
  public void ScriptsSplitOnSemicolons()
  {
    Assert.That(SqlParser.Parse(";; SELECT 1;; SELECT 2;"), Has.Count.EqualTo(2));
    Assert.That(SqlParser.Parse("  -- only a comment\n /* block */ "), Is.Empty);
    Assert.That(SqlParser.Parse("SELECT 1 -- trailing\n"), Has.Count.EqualTo(1));
    Assert.That(SqlParser.Parse("SELECT /* inline */ 1"), Has.Count.EqualTo(1));
  }

  [Test]
  public void ScriptKeepsParameterOccurrencesSeparateAndNumberingShared()
  {
    var script = SqlParser.Parse("SELECT :n, ?3; SELECT 1; INSERT INTO t VALUES (?, :n); SELECT ?;");
    Assert.That(script[0].Parameters.Select(p => p.Index), Is.EqualTo(new[] { 1, 3 }));
    Assert.That(script[1].Parameters, Is.Empty);
    Assert.That(script[2].Parameters.Select(p => p.Index), Is.EqualTo(new[] { 4, 1 }));
    Assert.That(script[3].Parameters.Single().Index, Is.EqualTo(5));
    Assert.That(script[2].Parameters[0], Is.SameAs(((InsertStatement)script[2]).Values[0][0]));
  }

  [Test]
  public void ParseOneRequiresExactlyOneStatement()
  {
    var e = Assert.Throws<SqlSyntaxException>(() => SqlParser.ParseOne("SELECT 1; SELECT 2"));
    Assert.That(e.Position, Is.EqualTo(10));
    Assert.Throws<SqlSyntaxException>(() => SqlParser.ParseOne(" ; "));
    Assert.That(SqlParser.ParseOne(";;SELECT ?;;").Parameters.Single().Index, Is.EqualTo(1));
    var syntax = Assert.Throws<SqlSyntaxException>(() => SqlParser.ParseOne("SELECT 1; SELECT 2; SELECT FROM"));
    Assert.That(syntax.Message, Does.Contain("near \"FROM\""));
  }

  [Test]
  public void ErrorMessagesAndPositions()
  {
    var e = P.Fails("SELECT FROM t");
    Assert.That(e.Message, Does.StartWith("near \"FROM\": syntax error"));
    Assert.That(e.Position, Is.EqualTo(7));
    Assert.That(e.Line, Is.EqualTo(1));
    Assert.That(e.Column, Is.EqualTo(8));

    e = P.Fails("SELECT a,\n  b\nFROM t WHERE");
    Assert.That(e.Message, Does.StartWith("incomplete input"));

    e = P.Fails("SELECT 1\nFROM t\n  WHERE x = = 1");
    Assert.That(e.Message, Does.StartWith("near \"=\": syntax error"));
    Assert.That(e.Line, Is.EqualTo(3));
    Assert.That(e.Column, Is.EqualTo(13));

    Assert.That(P.Fails("SELECT 'abc").Message, Does.StartWith("unrecognized token: \"'abc\""));
    Assert.That(P.Fails("SELECT 12abc").Message, Does.StartWith("unrecognized token: \"12abc\""));
    Assert.That(P.Fails("SELECT X'ABC'").Message, Does.StartWith("unrecognized token"));
    Assert.That(P.Fails("SELECT a ! b").Message, Does.StartWith("unrecognized token: \"!\""));
    Assert.That(P.Fails("SELECT 1 SELECT 2").Message, Does.StartWith("near \"SELECT\""));
    Assert.That(P.Fails("SELECT CASE END").Message, Does.StartWith("near \"END\""));
    Assert.That(P.Fails("CREATE TABLE t (a INT, PRIMARY KEY (a), b INT)").Message, Does.StartWith("near \"b\""));
    Assert.That(P.Fails("ATTACH 'x' AS y").Message, Does.StartWith("near \"ATTACH\""));
  }

  [Test]
  public void TrickyStatements()
  {
    // Every statement here must parse.
    string[] statements =
    [
      "SELECT * FROM t WHERE a = 1 AND b IN (SELECT c FROM u) ORDER BY 1 DESC LIMIT -1",
      "SELECT count(*) AS n, typeof(x) FROM (SELECT 1 AS x) GROUP BY typeof(x)",
      "SELECT a FROM t1 NATURAL JOIN t2 USING (a)",
      "SELECT -1 - -2, 1--2\n",
      "SELECT 'a' || 'b' || 'c'",
      "SELECT CASE WHEN a IS NULL THEN 'null' WHEN a < 0 THEN 'neg' ELSE 'pos' END FROM t",
      "SELECT DISTINCT ON_ FROM t",
      "SELECT * FROM t WHERE x NOT BETWEEN 1 AND 10 OR y NOT IN (1, 2) AND z NOT LIKE '%a%'",
      "SELECT row_number() OVER (ORDER BY a), lag(a, 1, 0) OVER (PARTITION BY b ORDER BY a) FROM t",
      "SELECT json_extract(j, '$.a'), j -> '$.b', j ->> 'c' FROM t",
      "SELECT max(a) FILTER (WHERE a > 0) FROM t",
      "WITH a(x) AS (VALUES (1), (2)) SELECT x FROM a",
      "SELECT * FROM t LIMIT 10 OFFSET 20",
      "SELECT a.b.c FROM a",
      "SELECT [select] FROM [from]",
      "SELECT x FROM t WHERE x = :name OR x = @name OR x = $name",
      "INSERT INTO \"Table With Space\" (\"Col 1\") VALUES ('v')",
      "UPDATE t SET a = CASE WHEN b THEN 1 ELSE 2 END WHERE rowid = 5",
      "SELECT * FROM t AS a LEFT JOIN t AS b ON a.id = b.parent WHERE b.id IS NULL",
      "SELECT 1 WHERE 1 IN (1, 2) AND (1, 2) IN (SELECT 1, 2)",
      "SELECT CAST('12' AS INTEGER) + CAST(1 AS TEXT)",
      "SELECT x FROM t ORDER BY x COLLATE NOCASE DESC",
      "SELECT ~1, 1 << 2 >> 1, 5 & 3 | 2",
      "SELECT a FROM t WHERE a IS NOT DISTINCT FROM NULL",
      "CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT UNIQUE NOT NULL, score REAL DEFAULT 0.0)",
      "CREATE TABLE \"t\" ('a' INT)",
      "CREATE INDEX ix ON t (a, b DESC)",
      "SELECT a FROM t WHERE a GLOB '*x*' ESCAPE '\\'",
      "SELECT a FROM t WHERE b MATCH 'term'",
      "SELECT 1 FROM t1, t2 ON t1.a = t2.a",
      "SELECT * FROM (SELECT * FROM t) AS s JOIN u ON s.a = u.a",
      "SELECT date('now'), time('now'), datetime('now', '+1 day')",
    ];
    foreach (var sql in statements)
      Assert.DoesNotThrow(() => SqlParser.ParseOne(sql), sql);
  }
}
