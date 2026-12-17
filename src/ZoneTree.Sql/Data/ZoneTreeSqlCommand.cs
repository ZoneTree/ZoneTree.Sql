using System.Buffers;
using System.Collections;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql;

/// <summary>A parameter of a <see cref="ZoneTreeSqlCommand"/>, bound by name or, without one, by position.</summary>
public sealed class ZoneTreeSqlParameter : DbParameter
{
  string parameterName = "";

  object value;

  DbType? dbType;

  /// <summary>Creates a parameter with no name and a null value.</summary>
  public ZoneTreeSqlParameter()
  {
  }

  /// <summary>Creates a parameter with a name and a value.</summary>
  public ZoneTreeSqlParameter(string name, object value)
  {
    ParameterName = name;
    Value = value;
  }

  /// <summary>
  /// The parameter's type. Unset, it follows <see cref="Value"/>. Set, it changes how the value binds
  /// in three cases: a <see cref="DateTime"/> as <see cref="DbType.Date"/> binds a DATE, as
  /// <see cref="DbType.Time"/> a TIME, and a string as <see cref="DbType.Guid"/> binds a UUID.
  /// </summary>
  public override DbType DbType
  {
    get => dbType ?? InferDbType(value);
    set => dbType = value;
  }

  static DbType InferDbType(object v) => v switch
  {
    null or DBNull => DbType.Object,
    long => DbType.Int64,
    int => DbType.Int32,
    short => DbType.Int16,
    byte => DbType.Byte,
    bool => DbType.Boolean,
    double => DbType.Double,
    float => DbType.Single,
    decimal => DbType.Decimal,
    string => DbType.String,
    byte[] => DbType.Binary,
    Guid => DbType.Guid,
    DateTime => DbType.DateTime,
    DateTimeOffset => DbType.DateTimeOffset,
    DateOnly => DbType.Date,
    TimeOnly => DbType.Time,
    TimeSpan => DbType.Time,
    _ => DbType.Object,
  };

  /// <summary>Always <see cref="ParameterDirection.Input"/>: setting another direction throws <see cref="NotSupportedException"/>.</summary>
  public override ParameterDirection Direction
  {
    get => ParameterDirection.Input;
    set
    {
      if (value != ParameterDirection.Input)
        throw new NotSupportedException("Only input parameters are supported.");
    }
  }

  /// <inheritdoc/>
  public override bool IsNullable { get; set; }

  /// <summary>
  /// The name, with or without its prefix ("@a", ":a", "$a" or "a"), matched without regard to
  /// case. An empty name binds by position, skipping slots already supplied by name.
  /// Null sets the empty name.
  /// </summary>
  [AllowNull]
  public override string ParameterName
  {
    get => parameterName;
    set => parameterName = value ?? "";
  }

  /// <summary>Not used: values bind whole.</summary>
  public override int Size { get; set; }

  /// <inheritdoc/>
  [AllowNull]
  public override string SourceColumn { get; set; } = "";

  /// <inheritdoc/>
  public override bool SourceColumnNullMapping { get; set; }

  /// <summary>The value to bind: null or <see cref="DBNull"/> for NULL, or a type <see cref="SqlValue.FromObject"/> converts.</summary>
  public override object Value
  {
    get => value;
    set => this.value = value;
  }

  /// <summary>Clears a set <see cref="DbType"/>, so it follows <see cref="Value"/> again.</summary>
  public override void ResetDbType() => dbType = null;

  /// <summary>Binds the value, honoring DbType where it changes the meaning.</summary>
  internal void Bind(ZoneTreeSqlStatement statement, int index)
  {
    var v = value;
    if (dbType is { } t)
    {
      switch (t)
      {
        case DbType.Date when v is DateTime dt:
          statement.Bind(index, SqlValue.Date(DateOnly.FromDateTime(dt)));
          return;
        case DbType.Time when v is DateTime dt:
          statement.Bind(index, SqlValue.Time(TimeOnly.FromDateTime(dt)));
          return;
        case DbType.Guid when v is string s:
          statement.Bind(index, SqlValue.Uuid(Guid.Parse(s)));
          return;
      }
    }
    statement.Bind(index, v);
  }
}

/// <summary>
/// The parameters of a <see cref="ZoneTreeSqlCommand"/>. Names match with or without their prefix,
/// without regard to case.
/// </summary>
public sealed class ZoneTreeSqlParameterCollection : DbParameterCollection
{
  readonly List<ZoneTreeSqlParameter> parameters = [];

  /// <inheritdoc/>
  public override int Count => parameters.Count;

  /// <inheritdoc/>
  public override object SyncRoot => ((ICollection)parameters).SyncRoot;

  /// <summary>The parameter at an index.</summary>
  public new ZoneTreeSqlParameter this[int index]
  {
    get => parameters[index];
    set => parameters[index] = value;
  }

  /// <summary>The parameter with a name; <see cref="IndexOutOfRangeException"/> when there is none.</summary>
  public new ZoneTreeSqlParameter this[string name]
  {
    get => parameters[IndexOfChecked(name)];
    set => parameters[IndexOfChecked(name)] = value;
  }

  int IndexOfChecked(string name)
  {
    var i = IndexOf(name);
    if (i < 0)
      throw new IndexOutOfRangeException($"no parameter named {name}");
    return i;
  }

  /// <summary>Adds a parameter and returns it.</summary>
  public ZoneTreeSqlParameter Add(ZoneTreeSqlParameter parameter)
  {
    parameters.Add(parameter);
    return parameter;
  }

  /// <summary>Adds a parameter with a name and a value and returns it.</summary>
  public ZoneTreeSqlParameter AddWithValue(string name, object value) => Add(new ZoneTreeSqlParameter(name, value));

  /// <inheritdoc/>
  public override int Add(object value)
  {
    parameters.Add((ZoneTreeSqlParameter)value);
    return parameters.Count - 1;
  }

  /// <inheritdoc/>
  public override void AddRange(Array values)
  {
    foreach (var v in values)
      Add(v);
  }

  /// <inheritdoc/>
  public override void Clear() => parameters.Clear();

  /// <inheritdoc/>
  public override bool Contains(object value) => parameters.Contains((ZoneTreeSqlParameter)value);

  /// <inheritdoc/>
  public override bool Contains(string value) => IndexOf(value) >= 0;

  /// <inheritdoc/>
  public override void CopyTo(Array array, int index) => ((ICollection)parameters).CopyTo(array, index);

  /// <inheritdoc/>
  public override IEnumerator GetEnumerator() => parameters.GetEnumerator();

  /// <inheritdoc/>
  public override int IndexOf(object value) => parameters.IndexOf((ZoneTreeSqlParameter)value);

  /// <inheritdoc/>
  public override int IndexOf(string parameterName)
  {
    for (var i = 0; i < parameters.Count; ++i)
    {
      if (NameMatches(parameters[i].ParameterName, parameterName))
        return i;
    }
    return -1;
  }

  static bool NameMatches(string a, string b)
  {
    a = Strip(a);
    b = Strip(b);
    return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
  }

  static string Strip(string name) =>
      name.Length > 0 && name[0] is '@' or ':' or '$' ? name[1..] : name;

  /// <inheritdoc/>
  public override void Insert(int index, object value) => parameters.Insert(index, (ZoneTreeSqlParameter)value);

  /// <inheritdoc/>
  public override void Remove(object value) => parameters.Remove((ZoneTreeSqlParameter)value);

  /// <inheritdoc/>
  public override void RemoveAt(int index) => parameters.RemoveAt(index);

  /// <inheritdoc/>
  public override void RemoveAt(string parameterName) => parameters.RemoveAt(IndexOfChecked(parameterName));

  /// <inheritdoc/>
  protected override DbParameter GetParameter(int index) => parameters[index];

  /// <inheritdoc/>
  protected override DbParameter GetParameter(string parameterName) => parameters[IndexOfChecked(parameterName)];

  /// <inheritdoc/>
  protected override void SetParameter(int index, DbParameter value) => parameters[index] = (ZoneTreeSqlParameter)value;

  /// <inheritdoc/>
  protected override void SetParameter(string parameterName, DbParameter value) =>
      parameters[IndexOfChecked(parameterName)] = (ZoneTreeSqlParameter)value;

  internal List<ZoneTreeSqlParameter> Items => parameters;
}

/// <summary>
/// An ADO.NET command. Its statements come from the connection's statement cache, so
/// a command created per call (as Dapper does) reuses the plans of earlier calls.
/// </summary>
public sealed class ZoneTreeSqlCommand : DbCommand
{
  string commandText = "";

  ZoneTreeSqlConnection connection;

  readonly ZoneTreeSqlParameterCollection parameters = new();

  List<ZoneTreeSqlStatement> statements;

  ZoneTreeSqlSession statementsSession;

  internal bool HasOriginalSession => statementsSession != null && statementsSession == connection?.Session;

  string statementsText;

  internal ZoneTreeSqlDataReader ActiveReader { get; set; }

  /// <summary>Creates a command with no text and no connection.</summary>
  public ZoneTreeSqlCommand()
  {
  }

  /// <summary>Creates a command with its SQL text and, optionally, its connection.</summary>
  public ZoneTreeSqlCommand(string commandText, ZoneTreeSqlConnection connection = null)
  {
    CommandText = commandText;
    Connection = connection;
  }

  /// <summary>The SQL text: one statement, or several separated by semicolons. Null sets the empty text.</summary>
  [AllowNull]
  public override string CommandText
  {
    get => commandText;
    set
    {
      if (value != commandText)
        ReturnStatements();
      commandText = value ?? "";
    }
  }

  int commandTimeout = 30;

  /// <summary>
  /// Seconds each step of a statement's work may take, 30 by default; 0 sets no limit (see
  /// <see cref="ZoneTreeSqlStatement.Timeout"/>). Work that runs longer fails with
  /// <see cref="ZoneTreeSqlErrorCode.Interrupt"/>.
  /// </summary>
  public override int CommandTimeout
  {
    get => commandTimeout;
    set
    {
      ArgumentOutOfRangeException.ThrowIfNegative(value);
      commandTimeout = value;
    }
  }

  /// <summary>Always <see cref="CommandType.Text"/>: setting another type throws <see cref="NotSupportedException"/>.</summary>
  public override CommandType CommandType
  {
    get => CommandType.Text;
    set
    {
      if (value != CommandType.Text)
        throw new NotSupportedException("Only CommandType.Text is supported.");
    }
  }

  /// <inheritdoc/>
  public override bool DesignTimeVisible { get; set; }

  /// <inheritdoc/>
  public override UpdateRowSource UpdatedRowSource { get; set; }

  /// <summary>The connection the command runs on.</summary>
  public new ZoneTreeSqlConnection Connection
  {
    get => connection;
    set
    {
      if (value != connection)
        ReturnStatements();
      connection = value;
    }
  }

  /// <inheritdoc/>
  protected override DbConnection DbConnection
  {
    get => connection;
    set => Connection = (ZoneTreeSqlConnection)value;
  }

  /// <summary>The parameters, bound by name or, without one, by position. Omitted scalar parameters are NULL.</summary>
  public new ZoneTreeSqlParameterCollection Parameters => parameters;

  /// <inheritdoc/>
  protected override DbParameterCollection DbParameterCollection => parameters;

  /// <summary>
  /// The transaction the command belongs to. When set, it must still be active on this
  /// connection. When unset, statements use the connection's current transaction.
  /// </summary>
  public new ZoneTreeSqlTransaction Transaction { get; set; }

  /// <inheritdoc/>
  protected override DbTransaction DbTransaction
  {
    get => Transaction;
    set => Transaction = (ZoneTreeSqlTransaction)value;
  }

  /// <summary>Creates a parameter.</summary>
  public new ZoneTreeSqlParameter CreateParameter() => new();

  /// <inheritdoc/>
  protected override DbParameter CreateDbParameter() => CreateParameter();

  /// <summary>
  /// Interrupts the statements running on the connection, from any thread, as
  /// <see cref="ZoneTreeSqlSession.Interrupt"/> does: each fails with <see cref="ZoneTreeSqlErrorCode.Interrupt"/>
  /// at its next check. The async methods do not call it: their cancellation token stops the statement they
  /// run at the same checks.
  /// </summary>
  public override void Cancel() => connection?.Session?.Interrupt();

  /// <summary>
  /// Parses the text and takes its statements from the connection's statement cache. Binding and
  /// planning happen at the first execution. The connection must be open.
  /// </summary>
  public override void Prepare() => Statements();

  ZoneTreeSqlSession Session
  {
    get
    {
      if (connection == null || connection.State != ConnectionState.Open)
        throw new InvalidOperationException("The command needs an open connection.");
      if (Transaction != null && Transaction != connection.Transaction)
        throw new InvalidOperationException("The command's transaction is no longer active on this connection.");
      return connection.Session;
    }
  }

  internal List<ZoneTreeSqlStatement> Statements()
  {
    var session = Session;
    if (statements == null || !ReferenceEquals(statementsSession, session) || statementsText != commandText)
    {
      ReturnStatements();
      var parsed = session.Database.Parse(commandText);
      statements = new List<ZoneTreeSqlStatement>(parsed.Count);
      foreach (var s in parsed)
        statements.Add(session.RentStatement(commandText, s));
      statementsSession = session;
      statementsText = commandText;
    }
    var timeout = commandTimeout == 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(commandTimeout);
    foreach (var s in statements)
      s.Timeout = timeout;
    return statements;
  }

  void ReturnStatements()
  {
    if (statements == null)
      return;
    ActiveReader?.Close();
    if (statementsSession != null)
    {
      foreach (var s in statements)
      {
        try
        {
          statementsSession.ReturnStatement(s);
        }
        catch (ObjectDisposedException)
        {
        }
      }
    }
    statements = null;
    statementsSession = null;
  }

  int NamedIndex(ZoneTreeSqlStatement statement, ref string name)
  {
    var index = statement.ParameterIndex(name);
    if (index != 0 || !statement.HasNamedParameters || name[0] is not ('@' or ':' or '$'))
      return index;
    // Fall back to the bare name only if the script has no exact match.
    // Otherwise a value for @id could overwrite :id in another statement.
    var bare = name[1..];
    index = statement.ParameterIndex(bare);
    if (index == 0)
      return 0;
    if (statements.Count > 1)
      foreach (var other in statements)
        if (other != statement && other.ParameterIndex(name) != 0)
          return 0;
    name = bare;
    return index;
  }

  // A numbered reference can reuse a slot named in an earlier statement.
  // Mixed collections also need to know which slots are already claimed.
  bool NeedsSlotMap(ZoneTreeSqlStatement statement)
  {
    var items = parameters.Items;
    if (items.Count == 0)
      return false;
    if (statements.Count > 1)
      foreach (var parameter in statement.Syntax.ParameterSpan)
        if (parameter.Name == null)
          return items.Exists(static p => p.ParameterName.Length != 0);

    var positional = items[0].ParameterName.Length == 0;
    for (var i = 1; i < items.Count; ++i)
      if ((items[i].ParameterName.Length == 0) != positional)
        return true;
    return false;
  }

  void BindBySlot(ZoneTreeSqlStatement statement)
  {
    var count = statement.ParameterCount;
    if (count <= 256)
    {
      BindBySlot(statement, stackalloc int[count]);
      return;
    }
    var rented = ArrayPool<int>.Shared.Rent(count);
    try
    {
      BindBySlot(statement, rented.AsSpan(0, count));
    }
    finally
    {
      ArrayPool<int>.Shared.Return(rented);
    }
  }

  void BindBySlot(ZoneTreeSqlStatement statement, Span<int> slots)
  {
    var items = parameters.Items;
    var count = slots.Length;
    // One-based collection positions leave zero for a missing parameter.
    slots.Clear();
    foreach (var s in statements)
    {
      if (!s.HasNamedParameters)
        continue;
      for (var i = 0; i < items.Count; ++i)
      {
        var name = items[i].ParameterName;
        if (name.Length == 0)
          continue;
        var index = NamedIndex(s, ref name);
        if (index > 0 && index <= count)
          slots[index - 1] = i + 1;
        if (index > 0 && s.HasNameAliases)
          foreach (var alias in s.Syntax.ParameterSpan)
            if (alias.Index <= count && ZoneTreeSqlStatement.MatchesName(alias.Name, name))
              slots[alias.Index - 1] = i + 1;
      }
    }
    var slot = 0;
    for (var i = 0; i < items.Count; ++i)
    {
      if (items[i].ParameterName.Length != 0)
        continue;
      while (slot < count && slots[slot] != 0)
        ++slot;
      if (slot == count)
        break;
      slots[slot++] = i + 1;
    }
    foreach (var parameter in statement.Syntax.ParameterSpan)
    {
      ref var source = ref slots[parameter.Index - 1];
      if (source != 0)
      {
        items[source - 1].Bind(statement, parameter.Index);
        source = 0;
      }
    }
  }

  /// <summary>Binds the command's parameters to a statement: by name, or by position.</summary>
  internal void Bind(ZoneTreeSqlStatement statement)
  {
    var items = parameters.Items;
    if (statement.ParameterCount == 0)
      return;
    // Reset preserves native bindings. A command's collection can change
    // between executions, and each statement can use a different subset.
    statement.ClearBindings();
    if ((statements.Count > 1 || items.Count > 1 && statement.HasNamedParameters) && NeedsSlotMap(statement))
    {
      BindBySlot(statement);
      return;
    }
    var positional = 0;
    foreach (var p in items)
    {
      var name = p.ParameterName;
      int index;
      if (string.IsNullOrEmpty(name))
        index = ++positional;
      else
      {
        index = NamedIndex(statement, ref name);
        if (index == 0)
          continue;
      }
      if (index > statement.ParameterCount)
        continue;
      p.Bind(statement, index);
      if (statement.HasNameAliases && !string.IsNullOrEmpty(name))
        statement.BindNameAliases(name, index);
    }
  }

  /// <summary>
  /// Runs every statement of the text. Returns the rows its INSERT, UPDATE and DELETE statements
  /// changed, summed, or -1 when it has none.
  /// </summary>
  public override int ExecuteNonQuery()
  {
    ActiveReader?.Close();
    var list = Statements();
    long changes = -1;
    foreach (var s in list)
    {
      s.Reset();
      Bind(s);
      var c = s.Execute();
      if (s.Syntax is Parsing.InsertStatement or Parsing.UpdateStatement or Parsing.DeleteStatement)
        changes = (changes < 0 ? 0 : changes) + c;
    }
    return (int)Math.Min(changes, int.MaxValue);
  }

  /// <summary>
  /// Runs every statement of the text as <see cref="ExecuteNonQuery"/> does, without holding the thread
  /// while a statement waits for the writer gate or for the sync of a durable commit
  /// (<see cref="ZoneTreeSqlStatement.ExecuteAsync"/>). When nothing waits, it completes synchronously. A
  /// token cancelled before the call cancels the task; cancelled while it runs, it interrupts the
  /// statement, as <see cref="Cancel"/> does.
  /// </summary>
  public override Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken) =>
      cancellationToken.IsCancellationRequested ? Task.FromCanceled<int>(cancellationToken) : RunNonQueryAsync(cancellationToken);

  /// <summary>The body of <see cref="ExecuteNonQueryAsync"/>, which a batch runs for each command.</summary>
  internal async Task<int> RunNonQueryAsync(CancellationToken cancellationToken)
  {
    if (ActiveReader != null)
      await ActiveReader.CloseAsync().ConfigureAwait(false);
    var list = Statements();
    long changes = -1;
    for (var i = 0; i < list.Count; ++i)
    {
      var s = list[i];
      s.Reset();
      Bind(s);
      var c = await s.ExecuteAsync(cancellationToken).ConfigureAwait(false);
      if (s.Syntax is Parsing.InsertStatement or Parsing.UpdateStatement or Parsing.DeleteStatement)
        changes = (changes < 0 ? 0 : changes) + c;
    }
    return (int)Math.Min(changes, int.MaxValue);
  }

  /// <summary>
  /// Runs every statement of the text. Returns the first column of the first row a statement
  /// returns, <see cref="DBNull"/> for a NULL, or null when none returns a row.
  /// </summary>
  public override object ExecuteScalar()
  {
    ActiveReader?.Close();
    var list = Statements();
    object result = null;
    var found = false;
    foreach (var s in list)
    {
      s.Reset();
      Bind(s);
      if (!found)
      {
        // PRAGMA and EXPLAIN know their columns only once they run: step first.
        if (s.Step() && s.ColumnCount > 0)
        {
          result = s.GetValue(0).ToObject();
          found = true;
        }
        s.Reset();
      }
      else
        s.Execute();
    }
    return result;
  }

  /// <summary>
  /// Runs every statement of the text as <see cref="ExecuteScalar"/> does, without holding the thread
  /// while a statement waits (see <see cref="ExecuteNonQueryAsync"/>).
  /// </summary>
  public override Task<object> ExecuteScalarAsync(CancellationToken cancellationToken) =>
      cancellationToken.IsCancellationRequested ? Task.FromCanceled<object>(cancellationToken) : RunScalarAsync(cancellationToken);

  /// <summary>The body of <see cref="ExecuteScalarAsync"/>, which a batch runs for its first command.</summary>
  internal async Task<object> RunScalarAsync(CancellationToken cancellationToken)
  {
    if (ActiveReader != null)
      await ActiveReader.CloseAsync().ConfigureAwait(false);
    var list = Statements();
    object result = null;
    var found = false;
    for (var i = 0; i < list.Count; ++i)
    {
      var s = list[i];
      s.Reset();
      Bind(s);
      if (!found)
      {
        // PRAGMA and EXPLAIN know their columns only once they run: step first.
        if (await s.StepAsync(cancellationToken).ConfigureAwait(false) && s.ColumnCount > 0)
        {
          result = s.GetValue(0).ToObject();
          found = true;
        }
        s.Reset();
      }
      else
        await s.ExecuteAsync(cancellationToken).ConfigureAwait(false);
    }
    return result;
  }

  /// <summary>Runs the text and returns a reader over its result sets.</summary>
  public new ZoneTreeSqlDataReader ExecuteReader() => ExecuteReader(CommandBehavior.Default);

  /// <summary>
  /// Runs the text and returns a reader over its result sets. A reader of this command that is
  /// still open closes first.
  /// </summary>
  public new ZoneTreeSqlDataReader ExecuteReader(CommandBehavior behavior)
  {
    if (ActiveReader != null)
      ActiveReader.Close();
    var reader = new ZoneTreeSqlDataReader(this, Statements(), behavior);
    reader.Start();
    ActiveReader = reader;
    return reader;
  }

  /// <inheritdoc/>
  protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => ExecuteReader(behavior);

  /// <summary>
  /// Runs the text as <see cref="ExecuteReader(CommandBehavior)"/> does, up to the first result set, without
  /// holding the thread while a statement waits (see <see cref="ExecuteNonQueryAsync"/>).
  /// </summary>
  protected override Task<DbDataReader> ExecuteDbDataReaderAsync(CommandBehavior behavior, CancellationToken cancellationToken) =>
      cancellationToken.IsCancellationRequested ? Task.FromCanceled<DbDataReader>(cancellationToken) : RunReaderAsync(behavior, cancellationToken);

  async Task<DbDataReader> RunReaderAsync(CommandBehavior behavior, CancellationToken cancellationToken)
  {
    if (ActiveReader != null)
      await ActiveReader.CloseAsync().ConfigureAwait(false);
    var reader = new ZoneTreeSqlDataReader(this, Statements(), behavior);
    await reader.StartAsync(cancellationToken).ConfigureAwait(false);
    ActiveReader = reader;
    return reader;
  }

  /// <inheritdoc/>
  protected override void Dispose(bool disposing)
  {
    if (disposing)
      ReturnStatements();
    base.Dispose(disposing);
  }
}
