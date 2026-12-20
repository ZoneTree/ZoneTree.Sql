#pragma warning disable CS1591

namespace ZoneTree.Sql.Parsing;

/// <summary>
/// A node of the syntax tree, with its span in the SQL text.
/// </summary>
public abstract class SqlNode
{
  /// <summary>The offset of the first character of the node.</summary>
  public int Start { get; set; }

  /// <summary>The offset after the last character of the node.</summary>
  public int End { get; set; }
}

// ───────────────────────────── Statements ─────────────────────────────

public abstract class Statement : SqlNode
{
  List<ParameterExpr> parameters;

  // An oversized script is reparsed on each use. Its nodes cannot hit an identity cache.
  internal bool SkipSessionCache { get; set; }

  /// <summary>The parameters the statement's text contains, in order of appearance.</summary>
  public List<ParameterExpr> Parameters
  {
    get => parameters ??= [];
    set => parameters = value;
  }

#if !NETSTANDARD2_0
  // Reading cached syntax must not allocate an empty list or mutate the shared tree.
  internal ReadOnlySpan<ParameterExpr> ParameterSpan =>
      System.Runtime.InteropServices.CollectionsMarshal.AsSpan(parameters);
#endif
}

public enum ConflictAction : byte
{
  /// <summary>No OR clause was written.</summary>
  Default,
  Rollback,
  Abort,
  Fail,
  Ignore,
  Replace,
}

public sealed class SelectStatement : Statement
{
  public SelectQuery Query { get; set; }
}

public sealed class InsertStatement : Statement
{
#if !NETSTANDARD2_0
  internal bool IsSimpleValuesRow =>
      With == null && OrAction == ConflictAction.Default && !IsReplace && Alias == null && ParameterSpan.IsEmpty &&
      Upserts.Count == 0 && Returning == null && Values is [_];

  /// <summary>A single row of constants, as written by a SQL dump. Its values can be bound
  /// afresh without planning the table's defaults, generated columns and checks again.</summary>
  internal bool IsLiteralRow =>
      IsSimpleValuesRow && Values[0].TrueForAll(static e => e is LiteralExpr { Kind: LiteralKind.Null or LiteralKind.Integer or
          LiteralKind.Real or LiteralKind.String or LiteralKind.Blob or LiteralKind.True or LiteralKind.False });

  internal bool SameTarget(InsertStatement other) =>
      Table.Name == other.Table.Name && Table.Schema == other.Table.Schema &&
      (Columns == other.Columns || Columns != null && other.Columns != null && Columns.SequenceEqual(other.Columns));
#endif

  public WithClause With { get; set; }
  public ConflictAction OrAction { get; set; }
  /// <summary>True for REPLACE INTO.</summary>
  public bool IsReplace { get; set; }
  public ObjectName Table { get; set; }
  public string Alias { get; set; }
  /// <summary>The target columns, or null when none were listed.</summary>
  public List<string> Columns { get; set; }
  /// <summary>VALUES rows, or null.</summary>
  public List<List<Expr>> Values { get; set; }
  /// <summary>The source query, or null.</summary>
  public SelectQuery Select { get; set; }
  public bool DefaultValues { get; set; }
  public List<UpsertClause> Upserts { get; set; } = [];
  /// <summary>RETURNING columns, or null.</summary>
  public List<ResultColumn> Returning { get; set; }
}

public sealed class UpsertClause : SqlNode
{
  /// <summary>The conflict target columns, or null for a clause without a target.</summary>
  public List<IndexedColumn> Target { get; set; }
  public Expr TargetWhere { get; set; }
  /// <summary>True for DO NOTHING.</summary>
  public bool DoNothing { get; set; }
  public List<SetClause> Sets { get; set; }
  public Expr Where { get; set; }
}

public sealed class SetClause : SqlNode
{
  /// <summary>One column, or several for (a, b) = (...).</summary>
  public List<string> Columns { get; set; }
  public Expr Value { get; set; }
}

public sealed class UpdateStatement : Statement
{
  public WithClause With { get; set; }
  public ConflictAction OrAction { get; set; }
  public ObjectName Table { get; set; }
  public string Alias { get; set; }
  public List<SetClause> Sets { get; set; }
  public TableSource From { get; set; }
  public Expr Where { get; set; }
  public List<ResultColumn> Returning { get; set; }
  public List<OrderingTerm> OrderBy { get; set; }
  public Expr Limit { get; set; }
  public Expr Offset { get; set; }
}

public sealed class DeleteStatement : Statement
{
  public WithClause With { get; set; }
  public ObjectName Table { get; set; }
  public string Alias { get; set; }
  public Expr Where { get; set; }
  public List<ResultColumn> Returning { get; set; }
  public List<OrderingTerm> OrderBy { get; set; }
  public Expr Limit { get; set; }
  public Expr Offset { get; set; }
}

public sealed class TypeName : SqlNode
{
  internal bool IsBareNumber => Arguments.Count == 0 && Name.Equals("NUMBER", StringComparison.OrdinalIgnoreCase);

  /// <summary>The name as written, with multi-word names joined by one space, e.g. "DOUBLE PRECISION".</summary>
  public string Name { get; set; }
  /// <summary>The numbers in parentheses, e.g. 10 and 2 for DECIMAL(10, 2).</summary>
  public List<string> Arguments { get; set; } = [];
}

public sealed class ColumnDefinition : SqlNode
{
  public string Name { get; set; }
  /// <summary>The declared type, or null when none was written.</summary>
  public TypeName Type { get; set; }
  public List<ColumnConstraint> Constraints { get; set; } = [];
}

public enum ColumnConstraintKind : byte
{
  PrimaryKey,
  NotNull,
  Null,
  Unique,
  Check,
  Default,
  Collate,
  References,
  Generated,
}

public sealed class ColumnConstraint : SqlNode
{
  /// <summary>The CONSTRAINT name, or null.</summary>
  public string Name { get; set; }
  public ColumnConstraintKind Kind { get; set; }
  /// <summary>PRIMARY KEY DESC.</summary>
  public bool Descending { get; set; }
  public bool AutoIncrement { get; set; }
  public ConflictAction OnConflict { get; set; }
  /// <summary>CHECK, DEFAULT and GENERATED expressions.</summary>
  public Expr Expression { get; set; }
  /// <summary>COLLATE name.</summary>
  public string Collation { get; set; }
  public ForeignKeyClause ForeignKey { get; set; }
  /// <summary>GENERATED ... STORED.</summary>
  public bool Stored { get; set; }
}

public enum TableConstraintKind : byte
{
  PrimaryKey,
  Unique,
  Check,
  ForeignKey,
}

public sealed class TableConstraint : SqlNode
{
  public string Name { get; set; }
  public TableConstraintKind Kind { get; set; }
  public List<IndexedColumn> Columns { get; set; }
  /// <summary>PRIMARY KEY (column AUTOINCREMENT).</summary>
  public bool AutoIncrement { get; set; }
  public ConflictAction OnConflict { get; set; }
  public Expr Check { get; set; }
  /// <summary>FOREIGN KEY (columns): the local columns.</summary>
  public List<string> ForeignKeyColumns { get; set; }
  public ForeignKeyClause ForeignKey { get; set; }
}

public enum ForeignKeyAction : byte
{
  NoAction,
  Restrict,
  SetNull,
  SetDefault,
  Cascade,
}

public sealed class ForeignKeyClause : SqlNode
{
  public string Table { get; set; }
  /// <summary>The referenced columns, or null for the parent's primary key.</summary>
  public List<string> Columns { get; set; }
  public ForeignKeyAction OnDelete { get; set; }
  public ForeignKeyAction OnUpdate { get; set; }
  public bool Deferrable { get; set; }
  public bool InitiallyDeferred { get; set; }
}

public sealed class IndexedColumn : SqlNode
{
  /// <summary>A ColumnExpr for a plain column, any expression otherwise.</summary>
  public Expr Expression { get; set; }
  public string Collation { get; set; }
  public bool Descending { get; set; }
  public NullsOrder Nulls { get; set; }

  // Keep old stored definitions parseable when reopening a catalog.
  // Reject this modifier when binding new statements.
  internal bool MisplacedAutoIncrement { get; set; }
}

public sealed class CreateTableStatement : Statement
{
  public bool Temporary { get; set; }
  public bool IfNotExists { get; set; }
  public ObjectName Name { get; set; }
  public List<ColumnDefinition> Columns { get; set; } = [];
  public List<TableConstraint> Constraints { get; set; } = [];
  public bool WithoutRowid { get; set; }
  public bool Strict { get; set; }
  /// <summary>CREATE TABLE ... AS SELECT, or null.</summary>
  public SelectQuery AsSelect { get; set; }
}

public sealed class CreateIndexStatement : Statement
{
  public bool Unique { get; set; }
  public bool IfNotExists { get; set; }
  public ObjectName Name { get; set; }
  public string Table { get; set; }
  public List<IndexedColumn> Columns { get; set; } = [];
  /// <summary>INCLUDE (columns), an extension for covering indexes.</summary>
  public List<string> Include { get; set; }
  public Expr Where { get; set; }
}

public sealed class CreateViewStatement : Statement
{
  public bool Temporary { get; set; }
  public bool IfNotExists { get; set; }
  public ObjectName Name { get; set; }
  public List<string> Columns { get; set; }
  public SelectQuery Query { get; set; }
}

public enum TriggerTime : byte
{
  Before,
  After,
  InsteadOf,
}

public enum TriggerEvent : byte
{
  Delete,
  Insert,
  Update,
}

public sealed class CreateTriggerStatement : Statement
{
  public bool Temporary { get; set; }
  public bool IfNotExists { get; set; }
  public ObjectName Name { get; set; }
  public TriggerTime Time { get; set; }
  public TriggerEvent Event { get; set; }
  /// <summary>UPDATE OF columns, or null.</summary>
  public List<string> UpdateColumns { get; set; }
  public string Table { get; set; }
  public bool ForEachRow { get; set; }
  public Expr When { get; set; }
  public List<Statement> Body { get; set; } = [];
}

public enum ObjectKind : byte
{
  Table,
  Index,
  View,
  Trigger,
}

public sealed class DropStatement : Statement
{
  public ObjectKind Kind { get; set; }
  public bool IfExists { get; set; }
  public ObjectName Name { get; set; }
}

public enum AlterTableAction : byte
{
  RenameTable,
  RenameColumn,
  AddColumn,
  DropColumn,
}

public sealed class AlterTableStatement : Statement
{
  public ObjectName Table { get; set; }
  public AlterTableAction Action { get; set; }
  /// <summary>The new table name, or the new column name.</summary>
  public string NewName { get; set; }
  /// <summary>The renamed or dropped column.</summary>
  public string ColumnName { get; set; }
  public ColumnDefinition AddedColumn { get; set; }
}

public enum TransactionMode : byte
{
  Deferred,
  Immediate,
  Exclusive,
}

public sealed class BeginStatement : Statement
{
  public TransactionMode Mode { get; set; }
  /// <summary>BEGIN ... READ ONLY (extension).</summary>
  public bool ReadOnly { get; set; }
  /// <summary>BEGIN ... ISOLATION LEVEL SNAPSHOT (extension).</summary>
  public bool Snapshot { get; set; }
}

public sealed class CommitStatement : Statement
{
}

public sealed class RollbackStatement : Statement
{
  /// <summary>ROLLBACK TO savepoint, or null for the whole transaction.</summary>
  public string Savepoint { get; set; }
}

public sealed class SavepointStatement : Statement
{
  public string Name { get; set; }
}

public sealed class ReleaseStatement : Statement
{
  public string Name { get; set; }
}

public sealed class PragmaStatement : Statement
{
  public ObjectName Name { get; set; }
  /// <summary>PRAGMA name = value or PRAGMA name(value), or null.</summary>
  public Expr Value { get; set; }
}

public sealed class ExplainStatement : Statement
{
  public bool QueryPlan { get; set; }
  public bool Analyze { get; set; }
  public Statement Statement { get; set; }
}

public sealed class AnalyzeStatement : Statement
{
  public ObjectName Name { get; set; }
}

public sealed class VacuumStatement : Statement
{
  public Expr Into { get; set; }
}

public sealed class ReindexStatement : Statement
{
  public ObjectName Name { get; set; }
}

// ───────────────────────────── Administration ─────────────────────────────

/// <summary>
/// A statement that administers the server a session belongs to, which the session's host runs
/// (<see cref="IZoneTreeSqlAdministration"/>): ZoneTree.Sql's own, not SQLite's (docs/differences.md).
/// </summary>
public abstract class AdministrationStatement : Statement
{
}

/// <summary>CREATE DATABASE [IF NOT EXISTS] name [SINGLE FILE].</summary>
public sealed class CreateDatabaseStatement : AdministrationStatement
{
  public bool IfNotExists { get; set; }
  public string Name { get; set; }
  public bool SingleFile { get; set; }
}

/// <summary>DROP DATABASE [IF EXISTS] name.</summary>
public sealed class DropDatabaseStatement : AdministrationStatement
{
  public bool IfExists { get; set; }
  public string Name { get; set; }
}

/// <summary>ALTER DATABASE name SET OFFLINE | SET ONLINE.</summary>
public sealed class AlterDatabaseStatement : AdministrationStatement
{
  public string Name { get; set; }
  /// <summary>True for SET OFFLINE, false for SET ONLINE.</summary>
  public bool Offline { get; set; }
}

/// <summary>BACKUP DATABASE name [TO 'backup'] [AS SINGLE FILE | AS DIRECTORY].</summary>
public sealed class BackupDatabaseStatement : AdministrationStatement
{
  public string Name { get; set; }
  /// <summary>The backup's name, or null for one the host makes, or for a parameter.</summary>
  public string Backup { get; set; }
  /// <summary>TO ?, a parameter in place of the name's string; null for none.</summary>
  public ParameterExpr BackupParameter { get; set; }
  /// <summary>True for AS SINGLE FILE, false for AS DIRECTORY, null for neither.</summary>
  public bool? SingleFile { get; set; }
}

/// <summary>CREATE USER name PASSWORD 'verifier' [ADMIN], or CREATE USER name WITH CERTIFICATE [ADMIN].</summary>
public sealed class CreateUserStatement : AdministrationStatement
{
  public string Name { get; set; }
  /// <summary>The PASSWORD string, with its span in the text; null for WITH CERTIFICATE, and for a parameter.</summary>
  public LiteralExpr Password { get; set; }
  /// <summary>PASSWORD ?, a parameter in place of the string; null for none.</summary>
  public ParameterExpr PasswordParameter { get; set; }
  public bool Admin { get; set; }
}

public enum AlterUserAction : byte
{
  /// <summary>PASSWORD 'verifier'.</summary>
  Password,
  /// <summary>WITH CERTIFICATE.</summary>
  Certificate,
  /// <summary>ADMIN.</summary>
  Admin,
  /// <summary>NOADMIN.</summary>
  NoAdmin,
}

/// <summary>ALTER USER name PASSWORD 'verifier' | WITH CERTIFICATE | ADMIN | NOADMIN.</summary>
public sealed class AlterUserStatement : AdministrationStatement
{
  public string Name { get; set; }
  public AlterUserAction Action { get; set; }
  /// <summary>The PASSWORD string, with its span in the text; null for the other actions, and for a parameter.</summary>
  public LiteralExpr Password { get; set; }
  /// <summary>PASSWORD ?, a parameter in place of the string; null for none.</summary>
  public ParameterExpr PasswordParameter { get; set; }
}

/// <summary>DROP USER [IF EXISTS] name.</summary>
public sealed class DropUserStatement : AdministrationStatement
{
  public bool IfExists { get; set; }
  public string Name { get; set; }
}

/// <summary>GRANT READ | WRITE | OWNER ON DATABASE name | ON ALL DATABASES TO user.</summary>
public sealed class GrantStatement : AdministrationStatement
{
  public ZoneTreeSqlDatabaseRole Role { get; set; }
  /// <summary>The database, or null for ALL DATABASES.</summary>
  public string Database { get; set; }
  public string User { get; set; }
}

/// <summary>REVOKE ON DATABASE name | ON ALL DATABASES FROM user.</summary>
public sealed class RevokeStatement : AdministrationStatement
{
  /// <summary>The database, or null for ALL DATABASES.</summary>
  public string Database { get; set; }
  public string User { get; set; }
}

/// <summary>KILL SESSION id.</summary>
public sealed class KillSessionStatement : AdministrationStatement
{
  public long Session { get; set; }
  /// <summary>KILL SESSION ?, a parameter in place of the id; null for none.</summary>
  public ParameterExpr SessionParameter { get; set; }
}

/// <summary>SHUTDOWN [WITH TIMEOUT seconds].</summary>
public sealed class ShutdownStatement : AdministrationStatement
{
  /// <summary>WITH TIMEOUT, or null for the server's own, and for a parameter.</summary>
  public TimeSpan? Timeout { get; set; }
  /// <summary>WITH TIMEOUT ?, a parameter in place of the seconds; null for none.</summary>
  public ParameterExpr TimeoutParameter { get; set; }
}

// ───────────────────────────── Queries ─────────────────────────────

/// <summary>A possibly schema-qualified name.</summary>
public sealed class ObjectName : SqlNode
{
  public string Schema { get; set; }
  public string Name { get; set; }

  public override string ToString() => Schema == null ? Name : Schema + "." + Name;
}

public sealed class WithClause : SqlNode
{
  public bool Recursive { get; set; }
  public List<CommonTableExpression> Tables { get; set; } = [];
}

public sealed class CommonTableExpression : SqlNode
{
  public string Name { get; set; }
  public List<string> Columns { get; set; }
  /// <summary>True for AS MATERIALIZED, false for AS NOT MATERIALIZED, null otherwise.</summary>
  public bool? Materialized { get; set; }
  public SelectQuery Query { get; set; }
}

/// <summary>
/// A query: an optional WITH, a body, and ORDER BY / LIMIT applying to the whole body.
/// </summary>
public sealed class SelectQuery : SqlNode
{
  public WithClause With { get; set; }
  public QueryBody Body { get; set; }
  public List<OrderingTerm> OrderBy { get; set; }
  public Expr Limit { get; set; }
  public Expr Offset { get; set; }
}

public abstract class QueryBody : SqlNode
{
}

public sealed class SelectCore : QueryBody
{
  public bool Distinct { get; set; }
  public List<ResultColumn> Columns { get; set; } = [];
  public TableSource From { get; set; }
  public Expr Where { get; set; }
  public List<Expr> GroupBy { get; set; }
  public Expr Having { get; set; }
  public List<NamedWindow> Windows { get; set; }
}

public sealed class ValuesBody : QueryBody
{
  public ValuesBody() : this([]) { }

  internal ValuesBody(List<List<Expr>> rows) => Rows = rows;

  public List<List<Expr>> Rows { get; set; }
}

public enum CompoundOperator : byte
{
  Union,
  UnionAll,
  Intersect,
  Except,
}

public sealed class CompoundBody : QueryBody
{
  public QueryBody Left { get; set; }
  public CompoundOperator Operator { get; set; }
  public QueryBody Right { get; set; }
}

public sealed class ResultColumn : SqlNode
{
  /// <summary>The expression, or null for * and table.*.</summary>
  public Expr Expression { get; set; }
  public string Alias { get; set; }
  public bool IsStar { get; set; }
  /// <summary>The table of table.*, or null for *.</summary>
  public string StarTable { get; set; }
}

public abstract class TableSource : SqlNode
{
}

public sealed class TableReference : TableSource
{
  public ObjectName Name { get; set; }
  public string Alias { get; set; }
  /// <summary>INDEXED BY name, or null.</summary>
  public string IndexedBy { get; set; }
  public bool NotIndexed { get; set; }
}

/// <summary>A table-valued function: json_each(...), generate_series(...).</summary>
public sealed class TableFunctionReference : TableSource
{
  public ObjectName Name { get; set; }
  public List<Expr> Arguments { get; set; } = [];
  public string Alias { get; set; }
}

public sealed class SubqueryReference : TableSource
{
  public SelectQuery Query { get; set; }
  public string Alias { get; set; }
}

public enum JoinKind : byte
{
  Inner,
  Left,
  Right,
  Full,
  Cross,
}

public sealed class JoinSource : TableSource
{
  public TableSource Left { get; set; }
  public TableSource Right { get; set; }
  public JoinKind Kind { get; set; }
  public bool Natural { get; set; }
  public Expr On { get; set; }
  public List<string> Using { get; set; }
}

public enum NullsOrder : byte
{
  Default,
  First,
  Last,
}

public sealed class OrderingTerm : SqlNode
{
  public Expr Expression { get; set; }
  public bool Descending { get; set; }
  public NullsOrder Nulls { get; set; }
}

public sealed class NamedWindow : SqlNode
{
  public string Name { get; set; }
  public WindowSpec Spec { get; set; }
}

public enum FrameUnit : byte
{
  Rows,
  Range,
  Groups,
}

public enum FrameBoundKind : byte
{
  UnboundedPreceding,
  Preceding,
  CurrentRow,
  Following,
  UnboundedFollowing,
}

public enum FrameExclude : byte
{
  NoOthers,
  CurrentRow,
  Group,
  Ties,
}

public sealed class FrameBound : SqlNode
{
  public FrameBoundKind Kind { get; set; }
  /// <summary>The offset of n PRECEDING / n FOLLOWING.</summary>
  public Expr Offset { get; set; }
}

public sealed class WindowFrame : SqlNode
{
  public FrameUnit Unit { get; set; }
  public FrameBound StartBound { get; set; }
  /// <summary>The end bound, or null for a frame written with one bound.</summary>
  public FrameBound EndBound { get; set; }
  // An explicit EXCLUDE NO OTHERS is observable for nth_value on empty frames.
  internal FrameExclude? ExcludeClause { get; private set; }
  public FrameExclude Exclude
  {
    get => ExcludeClause.GetValueOrDefault();
    set => ExcludeClause = value;
  }
}

public sealed class WindowSpec : SqlNode
{
  /// <summary>The window this one extends, or null.</summary>
  public string BaseName { get; set; }
  public List<Expr> PartitionBy { get; set; }
  public List<OrderingTerm> OrderBy { get; set; }
  public WindowFrame Frame { get; set; }
}

// ───────────────────────────── Expressions ─────────────────────────────

public abstract class Expr : SqlNode
{
}

public enum LiteralKind : byte
{
  Null,
  Integer,
  Real,
  String,
  Blob,
  True,
  False,
  CurrentTime,
  CurrentDate,
  CurrentTimestamp,
}

public sealed class LiteralExpr : Expr
{
  public LiteralKind Kind { get; set; }
  public long Integer { get; set; }
  public double Real { get; set; }
  /// <summary>The text of a string literal, or the digits of a numeric literal as written.</summary>
  public string Text { get; set; }
  public byte[] Blob { get; set; }
}

public sealed class ColumnExpr : Expr
{
  public string Schema { get; set; }
  public string Table { get; set; }
  public string Column { get; set; }
}

public sealed class ParameterExpr : Expr
{
  /// <summary>True for the collection in IN @ids or NOT IN @ids.</summary>
  public bool IsList { get; set; }

  /// <summary>The name with its prefix (":a", "@a", "$a"), or null for ? and ?NNN.</summary>
  public string Name { get; set; }
  /// <summary>
  /// The 1-based parameter number: NNN for ?NNN, and the next free number for ? and
  /// named parameters, assigned as SQLite assigns them.
  /// </summary>
  public int Index { get; set; }
}

public enum UnaryOperator : byte
{
  Negate,
  Plus,
  Not,
  BitwiseNot,
}

public sealed class UnaryExpr : Expr
{
  public UnaryOperator Operator { get; set; }
  public Expr Operand { get; set; }
}

public enum BinaryOperator : byte
{
  Add,
  Subtract,
  Multiply,
  Divide,
  Modulo,
  Concat,
  Equal,
  NotEqual,
  Less,
  LessOrEqual,
  Greater,
  GreaterOrEqual,
  And,
  Or,
  BitwiseAnd,
  BitwiseOr,
  ShiftLeft,
  ShiftRight,
  /// <summary>IS, and IS NOT DISTINCT FROM.</summary>
  Is,
  /// <summary>IS NOT, and IS DISTINCT FROM.</summary>
  IsNot,
  JsonExtract,
  JsonExtractText,
}

public sealed class BinaryExpr : Expr
{
  public BinaryOperator Operator { get; set; }
  public Expr Left { get; set; }
  public Expr Right { get; set; }
}

public sealed class BetweenExpr : Expr
{
  public Expr Operand { get; set; }
  public Expr Low { get; set; }
  public Expr High { get; set; }
  public bool Not { get; set; }
}

public sealed class InExpr : Expr
{
  public Expr Operand { get; set; }
  /// <summary>The list, or null for a subquery or a table.</summary>
  public List<Expr> Values { get; set; }
  public SelectQuery Subquery { get; set; }
  /// <summary>x IN table_name, or null.</summary>
  public ObjectName Table { get; set; }
  public bool Not { get; set; }
}

public enum LikeKind : byte
{
  Like,
  Glob,
  Regexp,
  Match,
}

public sealed class LikeExpr : Expr
{
  public LikeKind Kind { get; set; }
  public Expr Operand { get; set; }
  public Expr Pattern { get; set; }
  public Expr Escape { get; set; }
  public bool Not { get; set; }
}

/// <summary>x IS NULL, x ISNULL, x NOTNULL, x NOT NULL, x IS NOT NULL.</summary>
public sealed class IsNullExpr : Expr
{
  public Expr Operand { get; set; }
  public bool Not { get; set; }
}

public sealed class CaseExpr : Expr
{
  public Expr Operand { get; set; }
  public List<(Expr When, Expr Then)> Branches { get; set; } = [];
  public Expr Else { get; set; }
}

public sealed class CastExpr : Expr
{
  // Set only on generated child-key comparisons, never on a user's CAST.
  internal bool ForeignKeyComparison { get; set; }

  public Expr Operand { get; set; }
  public TypeName Type { get; set; }
}

public sealed class CollateExpr : Expr
{
  public Expr Operand { get; set; }
  public string Collation { get; set; }
}

public sealed class FunctionExpr : Expr
{
  public string Name { get; set; }
  public List<Expr> Arguments { get; set; } = [];
  public bool Distinct { get; set; }
  /// <summary>count(*).</summary>
  public bool Star { get; set; }
  /// <summary>ORDER BY inside the argument list: group_concat(x ORDER BY y).</summary>
  public List<OrderingTerm> OrderBy { get; set; }
  /// <summary>FILTER (WHERE ...), or null.</summary>
  public Expr Filter { get; set; }
  /// <summary>OVER (...), or null.</summary>
  public WindowSpec Over { get; set; }
  /// <summary>OVER name, or null.</summary>
  public string OverName { get; set; }
}

public sealed class ExistsExpr : Expr
{
  public SelectQuery Query { get; set; }
  public bool Not { get; set; }
}

/// <summary>A scalar subquery.</summary>
public sealed class SubqueryExpr : Expr
{
  public SelectQuery Query { get; set; }
}

/// <summary>A row value: (a, b, c).</summary>
public sealed class RowValueExpr : Expr
{
  public List<Expr> Items { get; set; } = [];
}

/// <summary>RAISE(IGNORE | ROLLBACK, msg | ABORT, msg | FAIL, msg) inside triggers.</summary>
public sealed class RaiseExpr : Expr
{
  public ConflictAction Action { get; set; }
  public Expr Message { get; set; }
}

/// <summary>
/// A syntax error, with its position: a <see cref="ZoneTreeSqlException"/> with the code
/// <see cref="ZoneTreeSqlErrorCode.Error"/>, as SQLite reports one.
/// </summary>
public sealed class SqlSyntaxException : ZoneTreeSqlException
{
  /// <summary>The error's offset in the SQL text, from 0.</summary>
  public int Position { get; }

  /// <summary>The error's line, from 1.</summary>
  public int Line { get; }

  /// <summary>The error's column in its line, from 1.</summary>
  public int Column { get; }

  /// <summary>
  /// What is wrong, without the location: <see cref="Exception.Message"/> is it followed by
  /// " (line L, column C)". Given to the constructor with <see cref="Position"/>, <see cref="Line"/> and
  /// <see cref="Column"/>, it makes an exception with the same message, as a client does with an error a
  /// server sent.
  /// </summary>
  public string Reason { get; }

  /// <summary>
  /// Creates a syntax error. Its message is <paramref name="message"/> followed by the line and column.
  /// </summary>
  /// <param name="message">What is wrong, without the location (<see cref="Reason"/>).</param>
  /// <param name="position">The error's offset in the SQL text, from 0.</param>
  /// <param name="line">The error's line, from 1.</param>
  /// <param name="column">The error's column in its line, from 1.</param>
  public SqlSyntaxException(string message, int position, int line, int column)
      : base(ZoneTreeSqlErrorCode.Error, $"{message} (line {line}, column {column})")
  {
    Reason = message;
    Position = position;
    Line = line;
    Column = column;
  }
}
