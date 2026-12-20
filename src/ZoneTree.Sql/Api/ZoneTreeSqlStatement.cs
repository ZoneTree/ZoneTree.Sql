using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using ZoneTree.Sql.Binding;
using ZoneTree.Sql.Catalog;
using ZoneTree.Sql.Execution;
using ZoneTree.Sql.Expressions;
using ZoneTree.Sql.Parsing;
using ZoneTree.Sql.Planning;
using ZoneTree.Sql.Transactions;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql;

/// <summary>What a statement is (<see cref="ZoneTreeSqlStatement.Kind"/>).</summary>
public enum ZoneTreeSqlStatementKind
{
  /// <summary>A query: SELECT, VALUES, or WITH with either.</summary>
  Query,

  /// <summary>INSERT or REPLACE, which changes rows.</summary>
  Insert,

  /// <summary>UPDATE, which changes rows.</summary>
  Update,

  /// <summary>DELETE, which changes rows.</summary>
  Delete,

  /// <summary>CREATE, ALTER or DROP of a table, index, view or trigger.</summary>
  Ddl,

  /// <summary>BEGIN.</summary>
  Begin,

  /// <summary>COMMIT or END.</summary>
  Commit,

  /// <summary>ROLLBACK, or ROLLBACK TO a savepoint.</summary>
  Rollback,

  /// <summary>SAVEPOINT.</summary>
  Savepoint,

  /// <summary>RELEASE of a savepoint.</summary>
  Release,

  /// <summary>PRAGMA.</summary>
  Pragma,

  /// <summary>EXPLAIN or EXPLAIN ANALYZE.</summary>
  Explain,

  /// <summary>REINDEX.</summary>
  Reindex,

  /// <summary>ANALYZE.</summary>
  Analyze,

  /// <summary>VACUUM or VACUUM INTO.</summary>
  Vacuum,

  /// <summary>
  /// A statement that administers the server the session belongs to, which the session's host runs
  /// (<see cref="ZoneTreeSqlSession.Administration"/>): CREATE, ALTER, DROP or BACKUP DATABASE, CREATE, ALTER or DROP
  /// USER, GRANT, REVOKE, KILL SESSION or SHUTDOWN. BACKUP DATABASE and SHUTDOWN return one row.
  /// </summary>
  Administration,
}

/// <summary>
/// A prepared statement: bind parameters, step through rows, read typed columns, reset.
/// Not thread-safe.
/// </summary>
/// <remarks>
/// Binding and planning happen at the first execution and are reused until the schema
/// changes. Readers of text can take UTF-8 spans that point into stored rows, without
/// creating strings.
/// </remarks>
public sealed class ZoneTreeSqlStatement : IDisposable
{
  readonly ZoneTreeSqlSession session;

  readonly ZoneTreeSqlStatementKind kind;

  readonly bool sequenceStatement;

  internal readonly bool HasNameAliases;

  SqlValue[] parameters;

  // Only for plain parameter inserts. Each slot owns its scratch space
  // independently of the current binding, which may be caller-owned UTF-8.
  byte[][] insertText;

  // Allocated only for IN parameters. A scalar slot is null, an unbound
  // collection slot holds default(SqlList), including after ClearBindings.
  SqlList?[] lists;

  readonly Dictionary<string, int> names;

  internal bool HasNamedParameters => names != null;

  CatalogSnapshot boundCatalog;

  ParameterHint[] boundHints;

  BoundStatement bound;

  ExecutablePlan plan;

  DmlExecutor dml;

  ExecContext context;

  bool started;

  bool done;

  Transaction ownTransaction;

  Operator root;

  DataChunk chunk;

  int row = -1;

  List<OutputColumn> columns;

  SqlValue[] converted;

  /// <summary>The session's interrupt and the timeout's deadline, for the current execution.</summary>
  Interruption interruption;

  StatementDeadline deadline;

  TimeSpan timeout;

  /// <summary>
  /// The statement EXPLAIN ANALYZE runs: its operators measure their rows, loops and time, and its plan is its
  /// own, neither taken from the session's plans nor given back, so no other execution carries the measuring.
  /// </summary>
  bool analyzing;

  /// <summary>
  /// Limits each step of the statement's work: its start, which runs DML, an autocommit statement's
  /// conflict retries and their waits included, and DDL and opens a query, and each fetch of a chunk
  /// of rows. Work that runs longer fails with
  /// <see cref="ZoneTreeSqlErrorCode.Interrupt"/>; time the caller spends between rows does not
  /// count. <see cref="TimeSpan.Zero"/>, the default, sets no limit.
  /// </summary>
  public TimeSpan Timeout
  {
    get => timeout;
    set
    {
      ArgumentOutOfRangeException.ThrowIfLessThan(value, TimeSpan.Zero);
      timeout = value;
    }
  }

  internal ZoneTreeSqlStatement(ZoneTreeSqlSession session, string sql, Statement syntax)
  {
    this.session = session;
    Sql = sql;
    Syntax = syntax;
    sequenceStatement = SequenceRestore.TargetsSequence(syntax);
    kind = syntax switch
    {
      SelectStatement => ZoneTreeSqlStatementKind.Query,
      InsertStatement => ZoneTreeSqlStatementKind.Insert,
      UpdateStatement => ZoneTreeSqlStatementKind.Update,
      DeleteStatement => ZoneTreeSqlStatementKind.Delete,
      CreateTableStatement or CreateIndexStatement or CreateViewStatement or DropStatement or AlterTableStatement or CreateTriggerStatement
          => ZoneTreeSqlStatementKind.Ddl,
      BeginStatement => ZoneTreeSqlStatementKind.Begin,
      CommitStatement => ZoneTreeSqlStatementKind.Commit,
      RollbackStatement => ZoneTreeSqlStatementKind.Rollback,
      SavepointStatement => ZoneTreeSqlStatementKind.Savepoint,
      ReleaseStatement => ZoneTreeSqlStatementKind.Release,
      PragmaStatement => ZoneTreeSqlStatementKind.Pragma,
      ExplainStatement => ZoneTreeSqlStatementKind.Explain,
      AnalyzeStatement => ZoneTreeSqlStatementKind.Analyze,
      VacuumStatement => ZoneTreeSqlStatementKind.Vacuum,
      ReindexStatement => ZoneTreeSqlStatementKind.Reindex,
      AdministrationStatement => ZoneTreeSqlStatementKind.Administration,
      _ => throw ZoneTreeSqlException.Error($"unsupported statement: {syntax.GetType().Name}"),
    };
    // The host's restrictions refuse a statement here, and again when it runs: they may change in between.
    if (kind is ZoneTreeSqlStatementKind.Pragma or ZoneTreeSqlStatementKind.Vacuum)
      session.Restrictions?.Authorize(syntax);
    var count = 0;
    var hasLists = false;
    foreach (var p in syntax.ParameterSpan)
    {
      count = Math.Max(count, p.Index);
      hasLists |= p.IsList;
      if (p.Name != null)
      {
        names ??= new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        names.TryAdd(p.Name, p.Index);
        var bare = p.Name[1..];
        if (!names.TryAdd(bare, p.Index) && names[bare] != p.Index)
          HasNameAliases = true;
      }
    }
    // A statement of a script numbers its parameters after the earlier statements': keep slots up to the largest.
    ParameterCount = count;
    // Stored expressions run in future statements, outside this statement's parameter slots.
    // CREATE TABLE AS stores only the output columns and rows of its source query.
    if (count != 0 && kind == ZoneTreeSqlStatementKind.Ddl && syntax is not CreateTableStatement { AsSelect: not null })
      throw ZoneTreeSqlException.Error(syntax is CreateIndexStatement
          ? "parameters prohibited in index expressions"
          : "parameters prohibited in stored schema definitions");
    if (hasLists)
    {
      lists = new SqlList?[count];
      foreach (var p in syntax.ParameterSpan)
        if (p.IsList)
          lists[p.Index - 1] = default(SqlList);
      foreach (var p in syntax.ParameterSpan)
        if (!p.IsList && lists[p.Index - 1].HasValue)
          throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Mismatch, $"Parameter {p.Index} cannot be both a scalar and a collection.");
    }
    parameters = count == 0 ? [] : new SqlValue[count];
    for (var i = 0; i < count; ++i)
      parameters[i] = SqlValue.Null;
  }

  /// <summary>The SQL text the statement was prepared from: for a statement of a script, the whole script.</summary>
  public string Sql { get; }

  // A copy of an old lease must never return the statement a second time.
  internal long LeaseGeneration;

  /// <summary>The statement's syntax tree, which the database's parse cache shares among sessions: read only.</summary>
  internal Statement Syntax { get; }

  /// <summary>The target types of the placeholders in a prepared INSERT ... VALUES row.</summary>
  internal SqlType[] InsertParameterTypes()
  {
    EnsurePlan();
    return bound.ParameterTypes;
  }

  /// <summary>
  /// What the statement is. <see cref="ZoneTreeSqlStatementKind.Insert"/>, <see cref="ZoneTreeSqlStatementKind.Update"/>
  /// and <see cref="ZoneTreeSqlStatementKind.Delete"/> change rows, whose number <see cref="Execute"/> returns, as the
  /// ADO.NET provider sums them for RecordsAffected.
  /// </summary>
  public ZoneTreeSqlStatementKind Kind => kind;

  internal bool IsBroken { get; private set; }

  /// <summary>The session the statement runs in.</summary>
  public ZoneTreeSqlSession Session => session;

  /// <summary>The largest parameter number.</summary>
  public int ParameterCount { get; }

  /// <summary>The number of a named parameter (":a", "@a", "$a" or just "a"), or 0.</summary>
  public int ParameterIndex(string name) =>
      names != null && names.TryGetValue(name, out var index) ? index : 0;

  /// <summary>The names of the named parameters, as the SQL writes them: ":a", "@a" or "$a".</summary>
  public IEnumerable<string> ParameterNames => names?.Keys.Where(k => k.Length > 0 && k[0] is ':' or '@' or '$') ?? [];

  // ───────────────────────────── Binding ─────────────────────────────

  ZoneTreeSqlException InvalidIndex(int index) =>
      new(ZoneTreeSqlErrorCode.Range, $"parameter index {index} out of range 1..{ParameterCount}");

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  void CheckIndex(int index)
  {
    if ((uint)(index - 1) >= (uint)parameters.Length)
      throw InvalidIndex(index);
    if (started)
      Reset();
  }

  /// <summary>
  /// Binds a value to a parameter, numbered from 1. A number outside 1 to <see cref="ParameterCount"/>
  /// fails with <see cref="ZoneTreeSqlErrorCode.Range"/>. Binding during an execution resets the
  /// statement first; other bindings stay.
  /// </summary>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public void Bind(int index, in SqlValue value)
  {
    CheckIndex(index);
    if (lists != null && lists[index - 1].HasValue)
      throw ExpectedList(index);
    parameters[index - 1] = value;
  }

  /// <summary>Binds an INTEGER.</summary>
  public void Bind(int index, long value) => Bind(index, SqlValue.Integer(value));

  /// <summary>Binds an INTEGER.</summary>
  public void Bind(int index, int value) => Bind(index, SqlValue.Integer(value));

  /// <summary>Binds a REAL; NaN binds NULL.</summary>
  public void Bind(int index, double value) => Bind(index, SqlValue.Real(value));

  /// <summary>Binds a BOOLEAN.</summary>
  public void Bind(int index, bool value) => Bind(index, SqlValue.Boolean(value));

  /// <summary>Binds a DECIMAL.</summary>
  public void Bind(int index, decimal value) => Bind(index, SqlValue.Decimal(value));

  /// <summary>Binds a UUID.</summary>
  public void Bind(int index, Guid value) => Bind(index, SqlValue.Uuid(value));

  /// <summary>Binds a TIMESTAMP: the ticks of the value; its <see cref="DateTime.Kind"/> is not kept.</summary>
  public void Bind(int index, DateTime value) => Bind(index, SqlValue.Timestamp(value));

  /// <summary>Binds a DATE.</summary>
  public void Bind(int index, DateOnly value) => Bind(index, SqlValue.Date(value));

  /// <summary>Binds a TIME.</summary>
  public void Bind(int index, TimeOnly value) => Bind(index, SqlValue.Time(value));

  /// <summary>Binds TEXT; null binds NULL.</summary>
  public void Bind(int index, string value)
  {
    if (value is { Length: > 0 and <= 1024 } && plan is InsertPlan { PrivateBindings: true } &&
        !HasNameAliases && ReferenceEquals(boundCatalog, session.Catalog))
    {
      CheckIndex(index);
      var slot = index - 1;
      if (slot < bound.ParameterTypes.Length && bound.ParameterTypes[slot] == SqlType.Text)
      {
        insertText ??= new byte[parameters.Length][];
        ref var bytes = ref insertText[slot];
        var capacity = Encoding.UTF8.GetMaxByteCount(value.Length);
        if (bytes == null || bytes.Length < capacity)
          bytes = new byte[Math.Max(capacity, 64)];
        var length = Encoding.UTF8.GetBytes(value, bytes);
        parameters[slot] = SqlValue.Text(bytes, 0, length);
        return;
      }
    }
    Bind(index, value == null ? SqlValue.Null : SqlValue.Text(value));
  }

  /// <summary>Binds UTF-8 text without converting it.</summary>
  public void BindUtf8(int index, byte[] utf8) => Bind(index, utf8 == null ? SqlValue.Null : SqlValue.Text(utf8));

  /// <summary>Binds a BLOB without copying the array; null binds NULL.</summary>
  public void Bind(int index, byte[] value) => Bind(index, value == null ? SqlValue.Null : SqlValue.Blob(value));

  /// <summary>Binds NULL.</summary>
  public void BindNull(int index) => Bind(index, SqlValue.Null);

  /// <summary>Binds a .NET value, converted as <see cref="SqlValue.FromObject"/> converts it.</summary>
  public void Bind(int index, object value)
  {
    if (value is string text)
    {
      Bind(index, text);
      return;
    }
    var scalar = SqlValue.FromParameter(value, out var list);
    if (list == null)
      Bind(index, in scalar);
    else
      BindList(index, SqlList.From(list));
  }

  static ZoneTreeSqlException ExpectedList(int index) =>
      new(ZoneTreeSqlErrorCode.Mismatch, $"IN parameter {index} requires a typed collection. Use BindList or supply an array.");

  /// <summary>
  /// Binds an array or typed list to IN ? or NOT IN ?. Keep the input unchanged until
  /// rebound or cleared. An empty list is valid. A null list is not a SQL NULL element.
  /// </summary>
  public void BindList<T>(int index, IReadOnlyList<T> values) => BindList(index, SqlList.From(values));

  /// <summary>Binds a collection by parameter name.</summary>
  public void BindList<T>(string name, IReadOnlyList<T> values)
  {
    var index = ParameterIndex(name);
    BindList(index, values);
    if (HasNameAliases)
      BindNameAliases(name, index);
  }

  internal void BindList(int index, in SqlList list)
  {
    CheckIndex(index);
    if (lists == null || !lists[index - 1].HasValue)
    {
      // Numbering spans a script. An earlier statement may own this slot.
      foreach (var p in Syntax.ParameterSpan)
        if (p.Index == index)
          throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Mismatch, $"Parameter {index} is scalar. Use IN ? or IN @name for a collection.");
      return;
    }
    lists[index - 1] = list;
    // The expression reads the collection separately. Its scalar slot only
    // needs the element type, including when a cached plan is rebound.
    parameters[index - 1] = SqlValue.NullOf(list.Type);
  }

  /// <summary>
  /// Binds a .NET value to a named parameter: ":a", "@a", "$a" or just "a". A name the
  /// statement does not have fails with <see cref="ZoneTreeSqlErrorCode.Range"/>.
  /// </summary>
  public void Bind(string name, object value)
  {
    var index = ParameterIndex(name);
    if (index == 0)
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Range, $"no such parameter: {name}");
    Bind(index, value);
    if (HasNameAliases)
      BindNameAliases(name, index);
  }

  // The parser preserves distinct slots for positional callers. By name,
  // @id and @ID match, and a bare id also matches :id and $id.
  internal static bool MatchesName(string placeholder, string name) =>
      placeholder != null && placeholder.AsSpan(name[0] is '@' or ':' or '$' ? 0 : 1).Equals(name, StringComparison.OrdinalIgnoreCase);

  internal void BindNameAliases(string name, int index)
  {
    foreach (var p in Syntax.ParameterSpan)
    {
      if (p.Index == index || !MatchesName(p.Name, name))
        continue;
      if (lists?[index - 1] is { } list)
        BindList(p.Index, in list);
      else
        Bind(p.Index, in parameters[index - 1]);
    }
  }

  /// <summary>Binds values to ?1, ?2, ... in order.</summary>
  public void BindAll(object[] values)
  {
    if (values == null)
      return;
    for (var i = 0; i < values.Length && i < ParameterCount; ++i)
      Bind(i + 1, values[i]);
  }

  internal void ClearLists()
  {
    if (lists != null)
      for (var i = 0; i < lists.Length; ++i)
        if (lists[i].HasValue)
          lists[i] = default(SqlList);
  }

  /// <summary>Clears every binding. Collection parameters must be bound again before execution.</summary>
  public void ClearBindings()
  {
    if (started)
      Reset();
    for (var i = 0; i < parameters.Length; ++i)
      parameters[i] = SqlValue.Null;
    ClearLists();
    // A cached statement must also release any text or blobs held by its last conversion.
    if (converted != null)
      Array.Clear(converted);
  }

  // ───────────────────────────── Columns ─────────────────────────────

  /// <summary>
  /// The number of result columns: a query's, or the RETURNING columns of an INSERT, UPDATE or
  /// DELETE; 0 for other statements. PRAGMA and EXPLAIN have theirs once they run. An execution keeps
  /// its plan to its end, whatever the schema becomes meanwhile, and between its rows the columns
  /// are that plan's.
  /// </summary>
  public int ColumnCount
  {
    get
    {
      EnsureColumns();
      return columns?.Count(c => !c.Hidden) ?? 0;
    }
  }

  void EnsureColumns()
  {
    if (sequenceStatement || started && columns != null)
      return;
    if (kind is ZoneTreeSqlStatementKind.Query or ZoneTreeSqlStatementKind.Insert or ZoneTreeSqlStatementKind.Update
        or ZoneTreeSqlStatementKind.Delete)
    {
      // Only an idle statement follows new bindings and schema changes.
      // Its columns can outlive a large plan released after the previous run.
      if (!started)
      {
        CheckLifetime();
        if (columns != null)
        {
          var catalog = session.Catalog;
          if (BindingMatches(catalog, FunctionsVersion(catalog)))
            return;
        }
      }
      if (!started || plan == null)
        EnsurePlan();
      columns = plan switch
      {
        QueryPlan q => q.Columns,
        InsertPlan i => i.Returning?.Columns ?? [],
        UpdatePlan u => u.Returning?.Columns ?? [],
        DeletePlan d => d.Returning?.Columns ?? [],
        _ => [],
      };
    }
  }

  /// <summary>The name of a result column, numbered from 0.</summary>
  public string GetName(int column)
  {
    EnsureColumns();
    return columns[column].Name;
  }

  /// <summary>The type of a result column, numbered from 0.</summary>
  public SqlType GetColumnType(int column)
  {
    EnsureColumns();
    return columns[column].Type;
  }

  /// <summary>The declared type of a column read from a table, or the type name.</summary>
  public string GetDeclaredType(int column)
  {
    EnsureColumns();
    var c = columns[column];
    return c.Source?.DeclaredType ?? c.Type.DeclaredName();
  }

  internal OutputColumn Column(int column)
  {
    EnsureColumns();
    return columns[column];
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  Vector Current(int column)
  {
    if (chunk == null || row < 0)
      throw NoCurrentRow();
    return chunk.Columns[column];
  }

  static ZoneTreeSqlException NoCurrentRow() => new(ZoneTreeSqlErrorCode.Misuse, "no current row");

  /// <summary>The keys of out-of-row chunks this statement reads.</summary>
  Storage.KeyBuilder chunkKeys;

  /// <summary>
  /// The current row's column with its value read: a query's scan may leave a large value out of
  /// row as a reference to its chunks (docs/design.md §3.1), read here, in the statement's
  /// transaction, when the application first asks for it. The vector keeps the value for later reads.
  /// </summary>
  Vector Value(int column)
  {
    var v = Current(column);
    if (v.Bytes == null || v.IsNull(row))
      return v;
    var r = v.IsConstant ? 0 : row;
    if (Storage.Overflow.IsReference(in v.Bytes[r]))
      Read(v, r);
    return v;
  }

  /// <summary>
  /// The bytes of a TEXT or BLOB vector's value at an index, its out-of-row value read when it is still a
  /// reference: the vector keeps the value for later reads.
  /// </summary>
  internal ReadOnlySpan<byte> Read(Vector v, int index)
  {
    ref var bytes = ref v.Bytes[index];
    if (Storage.Overflow.IsReference(in bytes))
      bytes = Storage.Overflow.Read(context.Transaction, chunkKeys ??= new(), in bytes);
    return bytes.Span;
  }

  /// <summary>
  /// The current row's value at a column when it is still a reference to an out-of-row value,
  /// for reads of a part of it: ADO.NET's GetBytes, GetChars and GetStream.
  /// </summary>
  internal bool TryGetOutOfRow(int column, out Storage.OutOfRowValue value)
  {
    var v = Current(column);
    var r = v.IsConstant ? 0 : row;
    if (v.Type.Physical() != PhysicalType.Bytes || v.HasNulls && v.Nulls[r] != 0 || !Storage.Overflow.IsReference(in v.Bytes[r]))
    {
      value = null;
      return false;
    }
    value = new Storage.OutOfRowValue(context.Transaction, v.Bytes[r]);
    return true;
  }

  /// <summary>Counts the rows stepped to, so a part read of a value can tell that the row moved on.</summary>
  internal long RowNumber { get; private set; }

  /// <summary>The out-of-row values of the current row that <see cref="ReadBytes"/> reads, by column, for the row <see cref="partsRow"/>.</summary>
  Storage.OutOfRowValue[] parts;

  long partsRow = -1;

  /// <summary>
  /// The length in bytes of the current row's value at a column, numbered from 0, as
  /// <see cref="ReadBytes"/> reads it: a BLOB's bytes, the UTF-8 of TEXT and JSON, or the UTF-8 of
  /// another type's text (<see cref="GetUtf8"/>); -1 for NULL, which tells it from an empty value.
  /// A value stored out of row is not read: its row holds its length.
  /// </summary>
  public long GetLength(int column)
  {
    var v = Current(column);
    var r = v.IsConstant ? 0 : row;
    if (v.HasNulls && v.Nulls[r] != 0)
      return -1;
    // A reference to an out-of-row value has the value's length.
    if (v.Type.Physical() == PhysicalType.Bytes)
      return v.Bytes[r].Length;
    return GetUtf8(column).Length;
  }

  /// <summary>
  /// Copies bytes of the current row's value at a column, numbered from 0, from a byte offset into
  /// a destination: a BLOB's bytes, or the UTF-8 of text as <see cref="GetLength"/> counts it. Returns
  /// how many it copied: as many as fit, fewer at the end of the value, and 0 past the end, for NULL
  /// or for an empty destination. A value stored out of row (docs/design.md §3.1) is read only in
  /// the 64 KiB chunks the call needs, so a large value can be streamed without reading it whole;
  /// sequential calls read each chunk once.
  /// </summary>
  /// <remarks>
  /// It reads as ADO.NET's GetBytes does: in the statement's transaction, while the row is current.
  /// Once <see cref="Step"/> moves on or the statement is reset, the row is gone and reading fails
  /// with <see cref="ZoneTreeSqlErrorCode.Misuse"/>. A negative offset throws
  /// <see cref="ArgumentOutOfRangeException"/>.
  /// </remarks>
  public int ReadBytes(int column, long offset, Span<byte> destination)
  {
    ArgumentOutOfRangeException.ThrowIfNegative(offset);
    var v = Current(column);
    var r = v.IsConstant ? 0 : row;
    if (v.HasNulls && v.Nulls[r] != 0)
      return 0;
    if (v.Type.Physical() != PhysicalType.Bytes)
      return CopyPart(GetUtf8(column), offset, destination);
    ref var bytes = ref v.Bytes[r];
    if (!Storage.Overflow.IsReference(in bytes))
      return CopyPart(bytes.Span, offset, destination);
    if (offset >= bytes.Length)
      return 0;
    var n = (int)Math.Min(destination.Length, bytes.Length - offset);
    if (partsRow != RowNumber || parts == null || parts.Length <= column)
    {
      if (parts == null || parts.Length <= column)
        parts = new Storage.OutOfRowValue[Math.Max(column + 1, chunk.Columns.Length)];
      else
        Array.Clear(parts);
      partsRow = RowNumber;
    }
    var value = parts[column] ??= new Storage.OutOfRowValue(context.Transaction, bytes);
    value.Read(offset, destination[..n]);
    return n;
  }

  static int CopyPart(ReadOnlySpan<byte> value, long offset, Span<byte> destination)
  {
    if (offset >= value.Length)
      return 0;
    var n = Math.Min(destination.Length, value.Length - (int)offset);
    value.Slice((int)offset, n).CopyTo(destination);
    return n;
  }

  /// <summary>
  /// True when the current row's value at a column, numbered from 0, is NULL. Reading a column
  /// with no current row fails with <see cref="ZoneTreeSqlErrorCode.Misuse"/>.
  /// </summary>
  public bool IsNull(int column) => Current(column).IsNull(row);

  /// <summary>The current row's value at a column. TEXT and BLOB values point into the stored row: no copy.</summary>
  public SqlValue GetValue(int column) => Value(column).Get(row);

  /// <summary>
  /// The current row's value at a column as an integer. A REAL is truncated toward zero and
  /// saturates at the range of <see cref="long"/>; a DECIMAL is truncated; BOOLEAN, DATE, TIME and
  /// TIMESTAMP give their 64-bit form (0 or 1, day number, ticks); other types convert their text's
  /// leading number, as SQLite does. NULL reads as 0.
  /// </summary>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public long GetInt64(int column)
  {
    var v = Current(column);
    var r = v.IsConstant ? 0 : row;
    if (v.HasNulls && v.Nulls[r] != 0)
      return 0;
    return v.I64 != null ? v.I64[r] : ConvertToInt64(column, v, r);
  }

  long ConvertToInt64(int column, Vector v, int r)
  {
    if (v.F64 != null)
      return Conversions.RealToInteger(v.F64[r]);
    if (v.Dec != null)
      return (long)v.Dec[r];
    return Value(column).Get(row).ToInt64();
  }

  /// <summary>
  /// <see cref="GetInt64"/> as an <see cref="int"/>; a value out of its range throws
  /// <see cref="OverflowException"/>.
  /// </summary>
  public int GetInt32(int column) => checked((int)GetInt64(column));

  /// <summary>
  /// The current row's value at a column as a double. INTEGER and DECIMAL convert, BOOLEAN, DATE,
  /// TIME and TIMESTAMP give their 64-bit form, other types convert their text's leading number.
  /// NULL reads as 0.
  /// </summary>
  public double GetDouble(int column)
  {
    var v = Current(column);
    var r = v.IsConstant ? 0 : row;
    if (v.HasNulls && v.Nulls[r] != 0)
      return 0;
    return v.Type.Physical() switch
    {
      PhysicalType.Double => v.F64[r],
      PhysicalType.Int64 => v.I64[r],
      PhysicalType.Decimal => (double)v.Dec[r],
      _ => Value(column).Get(row).ToDouble(),
    };
  }

  /// <summary>
  /// The current row's value at a column as a decimal, as <see cref="SqlValue.ToDecimal"/> converts it.
  /// TEXT and UTF-8 BLOBs use the leading number. NULL reads as 0.
  /// </summary>
  public decimal GetDecimal(int column) => GetValue(column).ToDecimal();

  /// <summary>True when <see cref="GetInt64"/> is not 0.</summary>
  public bool GetBoolean(int column) => GetInt64(column) != 0;

  /// <summary>The text of a column as UTF-8, pointing into the stored row: no copy.</summary>
  public ReadOnlySpan<byte> GetUtf8(int column)
  {
    var v = Current(column);
    var r = v.IsConstant ? 0 : row;
    if (v.HasNulls && v.Nulls[r] != 0)
      return default;
    if (v.Bytes != null)
      return Read(v, r);
    return Encoding.UTF8.GetBytes(v.Get(row).ToString());
  }

  /// <summary>
  /// The current row's value at a column as a string: TEXT decoded from UTF-8, other types as
  /// <see cref="SqlValue.ToString"/> writes them. Null for NULL.
  /// </summary>
  public string GetString(int column)
  {
    var v = Value(column);
    var r = v.IsConstant ? 0 : row;
    if (v.HasNulls && v.Nulls[r] != 0)
      return null;
    if (v.Type == SqlType.Text)
    {
      var b = v.Bytes[r];
      return Encoding.UTF8.GetString(b.Array, b.Offset, b.Length);
    }
    return v.Get(row).ToString();
  }

  /// <summary>
  /// The current row's value at a column copied to a new array: the bytes of a BLOB, the UTF-8 of
  /// TEXT, or the UTF-8 of another type's text. Null for NULL.
  /// </summary>
  public byte[] GetBlob(int column)
  {
    var v = Value(column);
    var r = v.IsConstant ? 0 : row;
    if (v.HasNulls && v.Nulls[r] != 0)
      return null;
    if (v.Type.Physical() == PhysicalType.Bytes)
      return v.Bytes[r].ToArray();
    return Encoding.UTF8.GetBytes(v.Get(row).ToString());
  }

  // ───────────────────────────── Chunks ─────────────────────────────

  /// <summary>
  /// The number of rows of the current chunk from the current row on, the current row included: the rows
  /// <see cref="GetChunkColumn"/> reads and <see cref="Advance"/> moves over. 0 with no current row.
  /// </summary>
  /// <remarks>
  /// A statement's rows come in chunks, as its operators compute them (docs/design.md §9.2): up to 2,048 rows
  /// from a scan, and a buffered result, such as RETURNING's, in one. <see cref="Step"/> moves through the
  /// current chunk, and fetches the next once it is past the last row. Reading the chunk a column at a time
  /// costs a span per column where the getters cost a call per value, which a server encoding a result pays.
  /// </remarks>
  public int ChunkRows => chunk == null || row < 0 ? 0 : chunk.Count - row;

  /// <summary>
  /// A result column, numbered from 0, over the rows of the current chunk from the current row on
  /// (<see cref="ChunkRows"/> of them): its values' type, their NULLs and their physical values, in place, which
  /// are what the getters read row by row (<see cref="ZoneTreeSqlChunkColumn"/>). Reading a column with no
  /// current row fails with <see cref="ZoneTreeSqlErrorCode.Misuse"/>.
  /// </summary>
  /// <remarks>
  /// The view is valid until the statement steps past the chunk's last row or is reset, as the chunk's arrays
  /// may then hold the next chunk's values; <see cref="Advance"/> leaves them as they are.
  /// </remarks>
  public ZoneTreeSqlChunkColumn GetChunkColumn(int column)
  {
    var v = Current(column);
    return new ZoneTreeSqlChunkColumn(this, v, row, chunk.Count - row);
  }

  /// <summary>
  /// Moves the current row <paramref name="rows"/> rows on within the current chunk, as as many calls of
  /// <see cref="Step"/> would, each returning true: from 0 to <see cref="ChunkRows"/> - 1 rows. Moving past the
  /// chunk's last row is Step's, which fetches the next chunk and checks for an interrupt and the timeout. A
  /// number outside that range throws <see cref="ArgumentOutOfRangeException"/>; with no current row, it fails
  /// with <see cref="ZoneTreeSqlErrorCode.Misuse"/>.
  /// </summary>
  /// <remarks>
  /// The row it moves to is current as a stepped-to row is: the getters, <see cref="GetLength"/> and
  /// <see cref="ReadBytes"/> read it, and part reads of the rows it moves past end.
  /// </remarks>
  public void Advance(int rows)
  {
    if (chunk == null || row < 0)
      throw NoCurrentRow();
    ArgumentOutOfRangeException.ThrowIfNegative(rows);
    ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(rows, chunk.Count - row);
    row += rows;
    RowNumber += rows;
  }

  // ───────────────────────────── Execution ─────────────────────────────

  /// <summary>
  /// A bound and planned statement. A disposed statement leaves it to its session, and the
  /// next statement of the same SQL takes it: no binding or planning, and the operators'
  /// buffers are reused.
  /// </summary>
  internal sealed class PlanState
  {
    public Statement Syntax;
    public CatalogSnapshot Catalog;
    public ParameterHint[] Hints;
    public int[] Hinted;
    public BoundStatement Bound;
    public ExecutablePlan Plan;
    public DmlExecutor Dml;
    public long Functions;
    public bool? CaseSensitiveLike;
  }

  /// <summary>The version of the database's registered functions the plan was bound with.</summary>
  long boundFunctions;

  /// <summary>The PRAGMA case_sensitive_like the plan's LIKE was bound with; null when the plan has no LIKE.</summary>
  bool? boundCaseSensitiveLike;

  static long FunctionsVersion(CatalogSnapshot catalog) => catalog.Functions?.Version ?? 0;

  /// <summary>The catalog a plan that lists the schema listed; null when it lists none.</summary>
  CatalogSnapshot boundSchemaCatalog;

  bool BindingMatches(CatalogSnapshot catalog, long functions) =>
      ReferenceEquals(boundCatalog, catalog) && boundFunctions == functions
      && (boundCaseSensitiveLike is not { } like || like == session.CaseSensitiveLike) && HintsMatch()
      && (boundSchemaCatalog == null || ReferenceEquals(boundSchemaCatalog, session.SchemaCatalog));

  void EnsurePlan()
  {
    if (kind is not (ZoneTreeSqlStatementKind.Query or ZoneTreeSqlStatementKind.Insert or ZoneTreeSqlStatementKind.Update
        or ZoneTreeSqlStatementKind.Delete))
      return;
    var catalog = session.Catalog;
    if (plan == null && !analyzing && session.TakePlan(Syntax) is { } cached && ReferenceEquals(cached.Catalog, catalog))
    {
      // Only a plain, single-row INSERT can take a plan from different SQL. Bind the new
      // literals before attaching it, so a failed conversion discards the whole plan.
      if (!ReferenceEquals(cached.Syntax, Syntax))
        ((InsertPlan)cached.Plan).BindRow(((InsertStatement)Syntax).Values[0]);
      plan = cached.Plan;
      bound = cached.Bound;
      boundHints = cached.Hints;
      hinted = cached.Hinted;
      dml = cached.Dml;
      boundFunctions = cached.Functions;
      boundCaseSensitiveLike = cached.CaseSensitiveLike;
      boundSchemaCatalog = null;
      boundCatalog = catalog;
      columns = null;
      root = (plan as QueryPlan)?.Root;
    }
    // A plan is valid for the schema, functions and LIKE case rule it was bound with, and its parameters' types.
    var functions = FunctionsVersion(catalog);
    if (plan != null && BindingMatches(catalog, functions))
      return;
    columns = null;
    var hints = ParameterHints();
    // The executor also holds compiled trigger and cascade programs.
    if (boundFunctions != functions)
      dml = null;
    boundFunctions = functions;
    var schemaCatalog = session.SchemaCatalog;
    var binder = new Binder(catalog, Sql, hints, session.CaseSensitiveLike)
    {
      SchemaCatalog = ReferenceEquals(schemaCatalog, catalog) ? null : schemaCatalog,
    };
    try
    {
      bound = binder.Bind(Syntax);
    }
    catch
    {
      plan = null;
      throw;
    }
    boundHints = hints;
    hinted = binder.HintedParameters;
    boundCaseSensitiveLike = binder.ReadsCaseSensitiveLike ? session.CaseSensitiveLike : null;
    boundSchemaCatalog = binder.ReadsSchema ? schemaCatalog : null;
    // A query's rows go to the API, which reads an out-of-row value only when asked for it.
    var planner = new Planner(session.Database, catalog) { ResultReferences = kind == ZoneTreeSqlStatementKind.Query };
    plan = null;
    plan = planner.Build(bound, lists);
    dml ??= new DmlExecutor(session.Database);
    boundCatalog = catalog;
    root = (plan as QueryPlan)?.Root;
  }

  ParameterHint[] ParameterHints()
  {
    if (parameters.Length == 0)
      return [];
    var hints = new ParameterHint[parameters.Length];
    for (var i = 0; i < hints.Length; ++i)
      hints[i] = new ParameterHint(ParameterType(i), parameters[i].Int64);
    return hints;
  }

  // Bind once before the destination can shadow the source. Only the resulting schema
  // and rows survive the statement, so these values and lists stay local to execution.
  internal QueryPlan PlanCreateSource(SelectQuery query, Transaction tx, out SqlValue[] values, out SqlList?[] collections)
  {
    var catalog = session.Catalog;
    var binder = new Binder(catalog, Sql, ParameterHints(), session.CaseSensitiveLike);
    var source = binder.Bind(new SelectStatement { Query = query, Start = query.Start, End = query.End });
    binder.RequireVisibleRelations(tx);
    values = ConvertParameters(source.ParameterTypes);
    collections = lists;
    return (QueryPlan)new Planner(session.Database, catalog).Build(source, lists);
  }

  int[] hinted;

  // Use the same hint when checking a cached plan as when binding a fresh one.
  // A scalar NULL supplies no type, even if a previous execution supplied one.
  SqlType ParameterType(int i) => parameters[i].IsNull ? lists?[i]?.Type ?? SqlType.Null : parameters[i].Type;

  bool HintsMatch()
  {
    if (hinted == null)
      return true;
    if (lists != null && plan != null && !plan.ListSizesMatch(lists))
      return false;
    foreach (var i in hinted)
      if (!boundHints[i].Matches(ParameterType(i), in parameters[i]))
        return false;
    return true;
  }

  // Execution reads bindings until Reset. Only a coercion (including a typed
  // NULL) needs a separate buffer, since the original must survive replanning.
  SqlValue[] ConvertParameters(SqlType[] types)
  {
    if (lists != null)
      for (var i = 0; i < lists.Length; ++i)
        if (lists[i] is { Type: SqlType.Null })
          throw ExpectedList(i + 1);
    var count = Math.Min(parameters.Length, types.Length);
    for (var i = 0; i < count; ++i)
      if (types[i] != SqlType.Null && types[i] != parameters[i].Type)
        return ConvertParameters(types, i, count);
    // Release any large values from the previous, converted execution.
    if (converted != null && context?.Parameters == converted)
      Array.Clear(converted);
    return parameters;
  }

  SqlValue[] ConvertParameters(SqlType[] types, int first, int count)
  {
    converted ??= new SqlValue[parameters.Length];
    if (first > 0)
      parameters.AsSpan(0, first).CopyTo(converted);
    for (var i = first; i < parameters.Length; ++i)
    {
      ref readonly var v = ref parameters[i];
      var target = i < count ? types[i] : SqlType.Null;
      if (target == SqlType.Null || v.Type == target)
        converted[i] = v;
      else
        converted[i] = v.IsNull ? SqlValue.NullOf(target) : Conversions.ConvertImplicit(in v, target);
    }
    return converted;
  }

  void PrepareContext()
  {
    // Schema changes can add triggers or checks between Bind and Step.
    // The existing bindings stay valid, but their buffers must never be
    // overwritten once the new plan can expose them to application code.
    if (insertText != null && plan is not InsertPlan { PrivateBindings: true })
    {
      for (var i = 0; i < parameters.Length; ++i)
        if (insertText[i] != null && parameters[i].Bytes.Array == insertText[i])
          parameters[i] = SqlValue.Text(parameters[i].Span.ToArray());
      insertText = null;
    }
    var values = ConvertParameters(bound.ParameterTypes);
    context ??= new ExecContext { Database = session.Database, Session = session, Lists = lists };
    context.Parameters = values;
    context.Interruption = interruption;
    context.Profiling = analyzing;
  }

  ExecContext StartAttempt(Transaction tx)
  {
    // Discard the previous attempt's reservations and spill files together
    // with its snapshot. Without a memory limit there is no budget to allocate.
    EndMemory();
    memory = session.NewQueryMemory();
    context.Memory = memory;
    context.TriggerDepth = 0;
    context.NewExecution(tx);
    return context;
  }

  /// <summary>The current execution's memory budget and spill files, or null.</summary>
  QueryMemory memory;

  /// <summary>Ends the execution's budget: its spill files are deleted.</summary>
  void EndMemory()
  {
    if (memory == null)
      return;
    memory.Dispose();
    memory = null;
    if (context != null)
      context.Memory = null;
  }

  // Check once at execution start, before any async gate wait or host call.
  void CheckLifetime()
  {
    ObjectDisposedException.ThrowIf(disposed, this);
    session.ThrowIfDisposed();
  }

  /// <summary>Advances to the next row. Returns false when there are no more rows.</summary>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public bool Step()
  {
    // Finish and Reset clear the chunk. Within it, stepping is just
    // Advance(1), including invalidating part reads of the previous row.
    if (chunk != null && row + 1 < chunk.Count)
    {
      ++row;
      ++RowNumber;
      return true;
    }
    return StepCore();
  }

  bool StepCore()
  {
    if (!started)
    {
      CheckLifetime();
      started = true;
      // An async method's attempt after a wait to retry goes on with the execution it retries: an interrupt
      // that came in the wait stops it, and its timeout runs on. The statement EXPLAIN ANALYZE runs goes on
      // with the EXPLAIN's (ExplainAnalyze).
      if (!retries.Resume && !analyzing)
      {
        StatementDeadline limit = null;
        if (timeout > TimeSpan.Zero)
        {
          if (deadline == null || deadline.Limit != timeout)
            deadline = new StatementDeadline(timeout);
          limit = deadline;
          limit.Restart();
        }
        interruption = new Interruption(session.StartExecution(), limit, session);
      }
      try
      {
        Start();
      }
      catch
      {
        Finish(failed: true);
        throw;
      }
      // An execution with rows to come holds them, and a query its snapshot, until it ends:
      // the session ends it in Reset.
      if (!done)
        session.Track(this);
    }
    if (done)
      return false;
    if (rolledBack)
    {
      // The current row stays readable; no row after it is.
      Finish(failed: true);
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Misuse, "the transaction the statement reads in was rolled back");
    }
    try
    {
      while (true)
      {
        ++RowNumber;
        if (chunk != null && ++row < chunk.Count)
          return true;
        if (root == null)
        {
          Finish(failed: false);
          return false;
        }
        interruption.Deadline?.Restart();
        chunk = root.Next(context);
        row = -1;
        if (chunk == null)
        {
          Finish(failed: false);
          return false;
        }
      }
    }
    catch (Exception e) when (e is not ZoneTreeSqlException && context?.Transaction is { IsEnded: true })
    {
      // A query of a read-write transaction reads through it, and once COMMIT or ROLLBACK ended it the query has
      // only the rows it holds (a read-only one stays the query's: ZoneTreeSqlSession.EndReadOnly).
      Finish(failed: true);
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Misuse, "the transaction the statement reads in has ended", e);
    }
    catch
    {
      Finish(failed: true);
      throw;
    }
  }

  /// <summary>Runs the statement to the end; returns the number of rows a DML statement changed.</summary>
  public long Execute()
  {
    if (started)
      Reset();
    var before = session.TotalChanges;
    while (Step())
    {
    }
    var changes = kind is ZoneTreeSqlStatementKind.Insert or ZoneTreeSqlStatementKind.Update or ZoneTreeSqlStatementKind.Delete
        ? session.Changes
        : 0;
    Reset();
    _ = before;
    return changes;
  }

  /// <summary>
  /// Advances to the next row as <see cref="Step"/> does, without holding the thread while the statement
  /// waits: for the sync of its durable commit (<see cref="ZoneTreeSqlSession.Synchronous"/> FULL), and in
  /// serialized-writer mode for the writer gate. It returns once the commit is durable and visible, as
  /// Step does. When nothing waits, as under NORMAL and for queries, it completes synchronously and
  /// allocates no task.
  /// </summary>
  /// <remarks>
  /// A token cancelled before the statement starts fails it with <see cref="ZoneTreeSqlErrorCode.Interrupt"/>
  /// and runs nothing; cancelled while the statement waits for the writer gate or works, it interrupts the
  /// statement as <see cref="ZoneTreeSqlSession.Interrupt"/> does. A commit, once started, is not abandoned:
  /// its sync is awaited to the end.
  /// </remarks>
  [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
  public async ValueTask<bool> StepAsync(CancellationToken cancellationToken = default)
  {
    var resume = default(ZoneTreeSqlSession.AutocommitRetries);
    while (true)
    {
      if (!started)
        await BeforeStartAsync(cancellationToken).ConfigureAwait(false);
      bool row;
      try
      {
        using (session.EnterAsync(cancellationToken))
        {
          retries = resume;
          row = Step();
        }
      }
      catch (ZoneTreeSqlException) when (retries.Stopped)
      {
        resume = await WaitToRetryAsync(cancellationToken).ConfigureAwait(false);
        continue;
      }
      finally
      {
        retries = default;
        // A commit that stands is awaited even when the work failed after it.
        if (session.HasPendingSync)
          await session.AwaitSync().ConfigureAwait(false);
      }
      return row;
    }
  }

  /// <summary>
  /// Runs the statement to the end as <see cref="Execute"/> does, and returns the number of rows a DML
  /// statement changed, without holding the thread while it waits (see <see cref="StepAsync"/>).
  /// </summary>
  [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
  public async ValueTask<long> ExecuteAsync(CancellationToken cancellationToken = default)
  {
    var resume = default(ZoneTreeSqlSession.AutocommitRetries);
    while (true)
    {
      if (started)
        Reset();
      await BeforeStartAsync(cancellationToken).ConfigureAwait(false);
      long changes;
      try
      {
        using (session.EnterAsync(cancellationToken))
        {
          retries = resume;
          changes = Execute();
        }
      }
      catch (ZoneTreeSqlException) when (retries.Stopped)
      {
        resume = await WaitToRetryAsync(cancellationToken).ConfigureAwait(false);
        continue;
      }
      finally
      {
        retries = default;
        if (session.HasPendingSync)
          await session.AwaitSync().ConfigureAwait(false);
      }
      return changes;
    }
  }

  /// <summary>
  /// The conflict retries of the execution's autocommit DML, which <see cref="ZoneTreeSqlSession.RunAutocommit"/>
  /// goes on with or stops at a wait; default outside an async method's run of the statement.
  /// </summary>
  ZoneTreeSqlSession.AutocommitRetries retries;

  /// <summary>
  /// Awaits the wait at which an autocommit statement's conflict retries stopped, where a synchronous method
  /// blocks its thread, and ends the failed attempt; returns the retries for the next, which goes on with
  /// them in the same execution. The wait belongs to the execution, as the synchronous one does: the
  /// session's <see cref="ZoneTreeSqlSession.Interrupt"/> and a token cancelled meanwhile end it at once
  /// and fail the statement with <see cref="ZoneTreeSqlErrorCode.Interrupt"/>, and so does a timeout that
  /// ran out.
  /// </summary>
  async ValueTask<ZoneTreeSqlSession.AutocommitRetries> WaitToRetryAsync(CancellationToken cancellationToken)
  {
    var resume = retries;
    resume.Resume = true;
    Reset();
    var interrupt = interruption.Token;
    try
    {
      if (cancellationToken.CanBeCanceled)
      {
        using var either = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, interrupt);
        await Task.Delay(resume.Wait, either.Token).ConfigureAwait(false);
      }
      else
        await Task.Delay(resume.Wait, interrupt).ConfigureAwait(false);
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || interrupt.IsCancellationRequested)
    {
      throw ZoneTreeSqlException.Interrupted();
    }
    if (cancellationToken.IsCancellationRequested)
      throw ZoneTreeSqlException.Interrupted();
    interruption.Check();
    return resume;
  }

  /// <summary>
  /// Before an async method starts the statement: a token cancelled already fails it, and in
  /// serialized-writer mode the writer gate the statement takes is awaited, so that Step finds it
  /// held. A failure ends the execution as a Step whose start failed.
  /// </summary>
  ValueTask BeforeStartAsync(CancellationToken cancellationToken)
  {
    CheckLifetime();
    if (cancellationToken.IsCancellationRequested)
    {
      FailStart();
      return ValueTask.FromException(ZoneTreeSqlException.Interrupted());
    }
    if (!session.NeedsWriterGate(Syntax))
      return kind == ZoneTreeSqlStatementKind.Administration ? AdministerAsync(cancellationToken) : default;
    // Step binds DML before it takes the gate: a statement that fails to bind fails without waiting.
    if (kind is ZoneTreeSqlStatementKind.Insert or ZoneTreeSqlStatementKind.Update or ZoneTreeSqlStatementKind.Delete
        && !sequenceStatement && !TryPlan())
      return default;
    return TakeWriterGateAsync(cancellationToken);
  }

  [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
  async ValueTask TakeWriterGateAsync(CancellationToken cancellationToken)
  {
    try
    {
      await session.TakeWriterGateAheadAsync(cancellationToken).ConfigureAwait(false);
    }
    catch
    {
      FailStart();
      throw;
    }
  }

  /// <summary>
  /// The result of the administration statement an async method ran before the start (<see cref="AdministerAsync"/>),
  /// which the start takes; null otherwise.
  /// </summary>
  (List<OutputColumn> Columns, ColumnStore Rows)? administered;

  /// <summary>
  /// Before an async method starts an administration statement: awaits the session's host, without holding the
  /// thread, and keeps its result for the start. A failure ends the execution as a Step whose start failed.
  /// </summary>
  async ValueTask AdministerAsync(CancellationToken cancellationToken)
  {
    try
    {
      administered = await AdministrationStatements.RunAsync(session, (AdministrationStatement)Syntax, parameters, session.StartExecution(), cancellationToken, timeout)
          .ConfigureAwait(false);
    }
    catch
    {
      FailStart();
      throw;
    }
  }

  /// <summary>
  /// Starts an administration statement: with the result an async method awaited, or by waiting for the host. BACKUP
  /// DATABASE and SHUTDOWN have one row.
  /// </summary>
  void Administer()
  {
    var result = administered;
    administered = null;
    if (result == null)
    {
      var run = AdministrationStatements.RunAsync(session, (AdministrationStatement)Syntax, parameters, interruption.Token, session.AsyncCancellation, timeout);
      result = run.IsCompletedSuccessfully ? run.Result : run.AsTask().GetAwaiter().GetResult();
    }
    if (result.Value.Rows == null)
      Done();
    else
      SetBuffered(result.Value);
  }

  /// <summary>Binds and plans ahead of the start; false when that fails, which the start then reports.</summary>
  bool TryPlan()
  {
    try
    {
      EnsurePlan();
      ConvertParameters(bound.ParameterTypes);
      return true;
    }
    catch (Exception)
    {
      return false;
    }
  }

  /// <summary>Ends an execution that failed before it started, as Step ends one whose start failed.</summary>
  void FailStart()
  {
    started = true;
    Finish(failed: true);
  }

  void Start()
  {
    if (sequenceStatement)
    {
      SequenceRestore.Execute(session, Syntax);
      Done();
      return;
    }
    switch (kind)
    {
      case ZoneTreeSqlStatementKind.Query:
        StartQuery();
        break;
      case ZoneTreeSqlStatementKind.Insert:
      case ZoneTreeSqlStatementKind.Update:
      case ZoneTreeSqlStatementKind.Delete:
      case ZoneTreeSqlStatementKind.Ddl:
      case ZoneTreeSqlStatementKind.Reindex:
        try
        {
          if (kind is ZoneTreeSqlStatementKind.Ddl or ZoneTreeSqlStatementKind.Reindex)
          {
            session.ExecuteDdl(this, interruption);
            Done();
          }
          else
            RunDml();
        }
        finally
        {
          if (!session.InTransaction)
            session.EndForeignKeyChecks();
        }
        break;
      case ZoneTreeSqlStatementKind.Begin:
        session.Begin((BeginStatement)Syntax);
        Done();
        break;
      case ZoneTreeSqlStatementKind.Commit:
        session.Commit();
        Done();
        break;
      case ZoneTreeSqlStatementKind.Rollback:
        {
          var r = (RollbackStatement)Syntax;
          if (r.Savepoint != null)
            session.RollbackTo(r.Savepoint);
          else
            session.Rollback();
          Done();
          break;
        }
      case ZoneTreeSqlStatementKind.Savepoint:
        session.Savepoint(((SavepointStatement)Syntax).Name);
        Done();
        break;
      case ZoneTreeSqlStatementKind.Release:
        session.Release(((ReleaseStatement)Syntax).Name);
        Done();
        break;
      case ZoneTreeSqlStatementKind.Pragma:
        session.Restrictions?.Authorize(Syntax);
        SetBuffered(Pragmas.Execute(session, (PragmaStatement)Syntax, Sql, interruption));
        break;
      case ZoneTreeSqlStatementKind.Explain:
        SetBuffered(((ExplainStatement)Syntax).Analyze ? ExplainAnalyze((ExplainStatement)Syntax) : Explain((ExplainStatement)Syntax));
        break;
      case ZoneTreeSqlStatementKind.Analyze:
        Execution.Analyzer.Analyze(session, (AnalyzeStatement)Syntax, interruption);
        Done();
        break;
      case ZoneTreeSqlStatementKind.Vacuum:
        {
          session.Restrictions?.Authorize(Syntax);
          if (session.InTransaction)
            throw ZoneTreeSqlException.Error("cannot VACUUM from within a transaction");
          var into = ((VacuumStatement)Syntax).Into;
          if (into == null)
          {
            // VACUUM: dropped tables purged, memory segments to disk, and the disk segments merged into one.
            session.EnsureWritable();
            session.Database.Purger.Wait();
            session.Database.Store.Compact();
            Done();
            break;
          }
          var target = into switch
          {
            LiteralExpr { Kind: LiteralKind.String } l => l.Text,
            ParameterExpr p => parameters[p.Index - 1].IsNull ? null : parameters[p.Index - 1].ToString(),
            _ => throw ZoneTreeSqlException.Error("VACUUM INTO takes a string or a parameter"),
          };
          Execution.Vacuum.Into(session.Database, target, interruption);
          Done();
          break;
        }
      case ZoneTreeSqlStatementKind.Administration:
        Administer();
        break;
    }
  }

  void Done()
  {
    root = null;
    chunk = null;
    done = true;
    EndMemory();
    ReleaseLargePlan();
  }

  /// <summary>
  /// At the end of an execution, lets go of a plan whose operators' batches take more than
  /// <see cref="ZoneTreeSqlOptions.PlanBufferLimit"/> (<see cref="ExecutablePlan.BufferBytes"/>), as a join of many
  /// tables' does. A statement kept for later, in the session's caches or a server's, then holds its text and
  /// columns, and the next execution plans again. Every other plan stays, so a statement that runs again plans
  /// nothing and reuses its batches.
  /// </summary>
  void ReleaseLargePlan()
  {
    if (plan == null || analyzing)
      return;
    var limit = session.Database.Options.PlanBufferLimit;
    if (limit == 0 || plan.BufferBytes <= limit)
      return;
    // The columns stay readable after the execution.
    EnsureColumns();
    root = null;
    plan = null;
  }

  /// <summary>Whether the statement holds a plan, which its next execution runs without planning (tests).</summary>
  internal bool HoldsPlan => plan != null;

  void SetBuffered((List<OutputColumn> Columns, ColumnStore Rows) result)
  {
    columns = result.Columns;
    root = null;
    if (result.Rows == null || result.Rows.Count == 0)
    {
      chunk = null;
      done = result.Rows == null;
      if (result.Rows != null)
        done = true;
      return;
    }
    chunk = new DataChunk(result.Rows.Columns, result.Rows.Count);
    row = -1;
  }

  void StartQuery()
  {
    for (var attempt = 0; ; ++attempt)
    {
      EnsurePlan();
      PrepareContext();
      var tx = session.ExplicitTransaction(write: false);
      if (tx == null)
      {
        ownTransaction = session.AcquireReadTransaction();
        tx = ownTransaction;
      }
      var ctx = StartAttempt(tx);
      if (!SchemaCurrent(tx))
      {
        EndOwnTransaction();
        if (session.InTransaction)
          throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Schema, "the schema changed after the transaction began");
        plan = null;
        if (attempt < 10)
          continue;
        throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Schema, "the schema keeps changing");
      }
      root = ((QueryPlan)plan).Root;
      root.Open(ctx);
      return;
    }
  }

  bool SchemaCurrent(Transaction tx)
  {
    foreach (var t in bound.Relations)
    {
      if (!t.IsCurrent && session.Catalog.FindTable(t.Name) != t)
        return false;
      if (session.InTransaction && t.Version > tx.SnapshotTimestamp)
        return false;
      if (t is ViewDef view)
        tx.TrackSerializableRead(view);
    }
    return true;
  }

  void RunDml()
  {
    session.EnsureWritable();
    for (var attempt = 0; ; ++attempt)
    {
      EnsurePlan();
      PrepareContext();
      DmlResult result;
      try
      {
        var explicitTx = session.ExplicitTransaction(write: true);
        if (explicitTx != null)
        {
          if (!SchemaCurrent(explicitTx))
            throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Schema, "the schema changed after the transaction began");
          var mark = session.MarkUndo(explicitTx);
          try
          {
            result = RunPlan(explicitTx);
          }
          catch (ZoneTreeSqlException e) when (e.Resolution == ConflictAction.Rollback)
          {
            session.Rollback();
            throw;
          }
          catch (ZoneTreeSqlException e) when (e.Resolution == ConflictAction.Fail)
          {
            // Preserve earlier rows and any enclosing savepoint's undo log.
            throw;
          }
          catch
          {
            session.UndoTo(explicitTx, mark);
            throw;
          }
          finally
          {
            if (!explicitTx.IsEnded && !session.KeepsUndo)
              explicitTx.ReleaseUndo(mark.Writes);
          }
        }
        else if (Syntax is DeleteStatement delete && plan is DeletePlan deletePlan
            && session.TryTruncate(delete, deletePlan, Sql, out var removed))
          result = new DmlResult { Changes = removed };
        else
          result = session.RunAutocommit(this, ref retries);
      }
      catch (ZoneTreeSqlException e) when (e.Code is not (ZoneTreeSqlErrorCode.Busy or ZoneTreeSqlErrorCode.Schema))
      {
        // A retry must still see the previous changes(). A failed write
        // reports zero for runtime errors as well as constraints, except
        // for the successful prefix kept by FAIL.
        session.Changes = e.CompletedChanges;
        session.TotalChanges += e.CompletedChanges;
        throw;
      }
      catch (ZoneTreeSqlException e) when (e.Code == ZoneTreeSqlErrorCode.Schema && !session.InTransaction && attempt < 10)
      {
        plan = null;
        continue;
      }
      session.Changes = result.Changes;
      session.TotalChanges += result.Changes;
      if (result.Returning != null)
      {
        EnsureColumns();
        chunk = result.Returning.Count == 0 ? null : new DataChunk(result.Returning.Columns, result.Returning.Count);
        row = -1;
        root = null;
        if (chunk == null)
          done = true;
        // The rows are buffered: the plan has done its work.
        ReleaseLargePlan();
      }
      else
      {
        spareResult = result;
        Done();
      }
      return;
    }
  }

  // Only recycle completed results without RETURNING rows. Each attempt owns
  // its result until its changes have been applied to the session counters.
  DmlResult spareResult;

  internal Transaction SpareAutocommit;

  internal DmlResult RunPlan(Transaction tx)
  {
    // Each attempt of an autocommit statement's conflict retries: an interrupt or the timeout stops them.
    context.CheckCancellation();
    var ctx = StartAttempt(tx);
    if (!SchemaCurrent(tx))
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Schema, "the schema changed");
    var result = spareResult ?? new DmlResult();
    spareResult = null;
    result.Changes = 0;
    try
    {
      var completed = plan switch
      {
        InsertPlan p => dml.Insert(p, ctx, result),
        UpdatePlan p => dml.Update(p, ctx, result),
        DeletePlan p => dml.Delete(p, ctx, result),
        _ => throw new InvalidOperationException(),
      };
      if (ctx.ImmediateKeys != null)
        session.CheckKeys(ctx, ctx.ImmediateKeys);
      return completed;
    }
    catch (ZoneTreeSqlException e) when (e.Resolution == ConflictAction.Fail)
    {
      // FAIL preserves earlier rows only if that prefix satisfies its foreign keys.
      if (ctx.ImmediateKeys != null)
        session.CheckKeys(ctx, ctx.ImmediateKeys);
      e.CompletedChanges = result.Changes;
      throw;
    }
    finally
    {
      // A retry or the next execution can reuse this context.
      ctx.ImmediateKeys = null;
      // Collection lookups are charged to the current attempt's budget.
      ctx.ListSets?.Clear();
    }
  }

  (List<OutputColumn>, ColumnStore) Explain(ExplainStatement explain)
  {
    var inner = explain.Statement;
    var binder = new Binder(session.Catalog, Sql, ParameterHints(), session.CaseSensitiveLike);
    var boundInner = binder.Bind(inner);
    var planner = new Planner(session.Database, session.Catalog);
    var built = planner.Build(boundInner, lists);
    return PlanRows(TopOperator(built), measured: false, []);
  }

  /// <summary>
  /// EXPLAIN ANALYZE: runs the statement, with a DML statement's changes, and lists its plan as EXPLAIN does,
  /// each operator with the rows it returned, how often it opened and its time, its inputs' included; then the
  /// planning and execution times. The plan is built for this run alone.
  /// </summary>
  (List<OutputColumn>, ColumnStore) ExplainAnalyze(ExplainStatement explain)
  {
    // The statement runs in this execution: its interrupt and timeout, and an async method's retries of its DML.
    using var inner = new ZoneTreeSqlStatement(session, Sql, explain.Statement) { analyzing = true, interruption = interruption, retries = retries };
    inner.parameters = (SqlValue[])parameters.Clone();
    inner.lists = lists;
    var watch = Stopwatch.StartNew();
    inner.EnsurePlan();
    var planning = watch.Elapsed.TotalMilliseconds;
    watch.Restart();
    long rows = 0;
    try
    {
      while (inner.Step())
        ++rows;
    }
    catch (ZoneTreeSqlException) when (inner.retries.Stopped)
    {
      // Its retries stopped at a wait: the async method awaits it, and runs EXPLAIN ANALYZE again to go on.
      retries = inner.retries;
      throw;
    }
    var execution = watch.Elapsed.TotalMilliseconds;
    var dmlStatement = inner.kind is ZoneTreeSqlStatementKind.Insert or ZoneTreeSqlStatementKind.Update or ZoneTreeSqlStatementKind.Delete;
    var count = dmlStatement ? session.Changes : rows;
    // Only a buffered INSERT ... VALUES runs the source operator.
    var top = inner.plan is InsertPlan { ValuesRows: not null, Source.Profile: null } ? null : TopOperator(inner.plan);
    return PlanRows(top, measured: true,
    [
      string.Create(CultureInfo.InvariantCulture, $"Planning time: {planning:0.###} ms"),
      string.Create(CultureInfo.InvariantCulture, $"Execution time: {execution:0.###} ms ({count} {(dmlStatement ? "rows changed" : count == 1 ? "row" : "rows")})"),
    ]);
  }

  static Operator TopOperator(object built) => built switch
  {
    QueryPlan q => q.Root,
    InsertPlan i => i.Source,
    UpdatePlan u => u.Source,
    DeletePlan d => d.Source,
    _ => null,
  };

  /// <summary>
  /// A plan as EXPLAIN's rows, SQLite's four columns: each operator under its parent, measured ones with what
  /// EXPLAIN ANALYZE measured, then the notes at the top level.
  /// </summary>
  static (List<OutputColumn>, ColumnStore) PlanRows(Operator top, bool measured, IReadOnlyList<string> notes)
  {
    var cols = new List<OutputColumn>
    {
      new("id", SqlType.Integer),
      new("parent", SqlType.Integer),
      new("notused", SqlType.Integer),
      new("detail", SqlType.Text),
    };
    var store = new ColumnStore([SqlType.Integer, SqlType.Integer, SqlType.Integer, SqlType.Text]);
    var oneRow = new DataChunk([SqlType.Integer, SqlType.Integer, SqlType.Integer, SqlType.Text], 1);
    var id = 0;
    int Row(string detail, int parent)
    {
      var me = ++id;
      oneRow.Columns[0].Set(0, SqlValue.Integer(me));
      oneRow.Columns[1].Set(0, SqlValue.Integer(parent));
      oneRow.Columns[2].Set(0, SqlValue.Integer(0));
      oneRow.Columns[3].Set(0, SqlValue.Text(detail));
      oneRow.Count = 1;
      store.AppendRow(oneRow, 0);
      return me;
    }
    void Add(Operator op, int parent)
    {
      var me = Row(measured ? op.Describe() + " " + OperatorProfile.Describe(op.Profile) : op.Describe(), parent);
      foreach (var child in op.Children)
        Add(child, me);
    }
    if (top != null)
      Add(top, 0);
    foreach (var note in notes)
      Row(note, 0);
    return (cols, store);
  }

  void EndOwnTransaction()
  {
    if (ownTransaction == null)
      return;
    var tx = ownTransaction;
    ownTransaction = null;
    // An explicit transaction that executions kept as it ended goes on while one of them reads in it.
    if (keptTransaction)
    {
      keptTransaction = false;
      if (session.KeepsTransaction(tx))
        return;
    }
    session.ReleaseReadTransaction(tx);
  }

  /// <summary>The own transaction is an explicit one the execution kept as it ended (<see cref="KeepTransaction"/>).</summary>
  bool keptTransaction;

  /// <summary>
  /// Keeps a read-only explicit transaction that COMMIT or ROLLBACK ends while the execution reads in it, as an
  /// autocommit query keeps its own: the execution reads on to its end, as in SQLite. Other executions may keep it
  /// too, and the last of them ends it. True when the execution reads in it.
  /// </summary>
  internal bool KeepTransaction(Transaction tx)
  {
    if (ownTransaction != null || !ReferenceEquals(context?.Transaction, tx))
      return false;
    ownTransaction = tx;
    keptTransaction = true;
    return true;
  }

  /// <summary>Whether the execution keeps a transaction as its own.</summary>
  internal bool Keeps(Transaction tx) => ReferenceEquals(ownTransaction, tx);

  bool rolledBack;

  /// <summary>
  /// Ends an execution that reads in a transaction a rollback ended: its next step fails, as even the rows it
  /// holds were read in the transaction.
  /// </summary>
  internal void EndAfterRollback(Transaction tx)
  {
    if (!ReferenceEquals(context?.Transaction, tx))
      return;
    rolledBack = true;
    // A view of the held rows up to the current one: it stays readable, and Step's in-chunk path ends
    // there, so the next step reaches StepCore, which fails it, at no cost to stepping otherwise.
    if (chunk != null)
      chunk = new DataChunk(chunk.Columns, Math.Min(chunk.Count, row + 1));
  }

  void Finish(bool failed)
  {
    ++RowNumber;
    if (root != null)
    {
      try
      {
        root.Close();
      }
      catch
      {
        IsBroken = true;
      }
    }
    EndOwnTransaction();
    EndMemory();
    context?.ListSets?.Clear();
    done = true;
    chunk = null;
    // The part reads' last chunks go with the rows.
    if (parts != null)
      Array.Clear(parts);
    if (Running)
      session.Untrack(this);
    if (failed)
      IsBroken = IsBroken || false;
    ReleaseLargePlan();
  }

  /// <summary>
  /// In the session's list of statements in the middle of an execution (<see cref="ZoneTreeSqlSession.Reset"/>),
  /// from the start of an execution that has rows to come until it ends.
  /// </summary>
  internal bool Running;

  internal ZoneTreeSqlStatement PreviousRunning;

  internal ZoneTreeSqlStatement NextRunning;

  /// <summary>Ends the current execution so the statement can run again; bindings stay.</summary>
  public void Reset()
  {
    ++RowNumber;
    if (started && !done)
      Finish(failed: false);
    EndMemory();
    started = false;
    done = false;
    rolledBack = false;
    chunk = null;
    row = -1;
    if (kind is ZoneTreeSqlStatementKind.Pragma or ZoneTreeSqlStatementKind.Explain)
      columns = null;
  }

  bool disposed;

  /// <summary>
  /// Ends the statement. Its plan goes back to the session, and the next statement of the same SQL
  /// in the session takes it instead of planning again.
  /// </summary>
  public void Dispose()
  {
    if (disposed)
      return;
    disposed = true;
    ++LeaseGeneration;
    Reset();
    // A plan that listed the schema holds the catalog it listed: never another statement's.
    if (plan != null && !IsBroken && !analyzing && !Syntax.SkipSessionCache && boundSchemaCatalog == null)
      session.DonatePlan(new PlanState { Syntax = Syntax, Catalog = boundCatalog, Hints = boundHints, Hinted = hinted, Bound = bound, Plan = plan, Dml = dml, Functions = boundFunctions, CaseSensitiveLike = boundCaseSensitiveLike });
    root = null;
    plan = null;
    bound = null;
    dml = null;
  }
}
