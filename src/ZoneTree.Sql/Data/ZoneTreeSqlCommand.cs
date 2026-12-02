using System.Collections;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql;

public sealed class ZoneTreeSqlParameter : DbParameter
{
  string parameterName = "";

  object value;

  DbType? dbType;

  public ZoneTreeSqlParameter()
  {
  }

  public ZoneTreeSqlParameter(string name, object value)
  {
    ParameterName = name;
    Value = value;
  }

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

  public override ParameterDirection Direction
  {
    get => ParameterDirection.Input;
    set
    {
      if (value != ParameterDirection.Input)
        throw new NotSupportedException("Only input parameters are supported.");
    }
  }

  public override bool IsNullable { get; set; }

  [AllowNull]
  public override string ParameterName
  {
    get => parameterName;
    set => parameterName = value ?? "";
  }

  public override int Size { get; set; }

  [AllowNull]
  public override string SourceColumn { get; set; } = "";

  public override bool SourceColumnNullMapping { get; set; }

  public override object Value
  {
    get => value;
    set => this.value = value;
  }

  public override void ResetDbType() => dbType = null;

  /// <summary>The value as a SQL value, honoring DbType where it changes the meaning.</summary>
  internal SqlValue ToSqlValue()
  {
    var v = value;
    if (dbType is { } t)
    {
      switch (t)
      {
        case DbType.Date when v is DateTime dt:
          return SqlValue.Date(DateOnly.FromDateTime(dt));
        case DbType.Time when v is DateTime dt:
          return SqlValue.Time(TimeOnly.FromDateTime(dt));
        case DbType.Guid when v is string s:
          return SqlValue.Uuid(Guid.Parse(s));
      }
    }
    return SqlValue.FromObject(v);
  }
}

public sealed class ZoneTreeSqlParameterCollection : DbParameterCollection
{
  readonly List<ZoneTreeSqlParameter> parameters = [];

  public override int Count => parameters.Count;

  public override object SyncRoot => ((ICollection)parameters).SyncRoot;

  public new ZoneTreeSqlParameter this[int index]
  {
    get => parameters[index];
    set => parameters[index] = value;
  }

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

  public ZoneTreeSqlParameter Add(ZoneTreeSqlParameter parameter)
  {
    parameters.Add(parameter);
    return parameter;
  }

  public ZoneTreeSqlParameter AddWithValue(string name, object value) => Add(new ZoneTreeSqlParameter(name, value));

  public override int Add(object value)
  {
    parameters.Add((ZoneTreeSqlParameter)value);
    return parameters.Count - 1;
  }

  public override void AddRange(Array values)
  {
    foreach (var v in values)
      Add(v);
  }

  public override void Clear() => parameters.Clear();

  public override bool Contains(object value) => parameters.Contains((ZoneTreeSqlParameter)value);

  public override bool Contains(string value) => IndexOf(value) >= 0;

  public override void CopyTo(Array array, int index) => ((ICollection)parameters).CopyTo(array, index);

  public override IEnumerator GetEnumerator() => parameters.GetEnumerator();

  public override int IndexOf(object value) => parameters.IndexOf((ZoneTreeSqlParameter)value);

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

  internal static string Strip(string name) =>
      name.Length > 0 && name[0] is '@' or ':' or '$' ? name[1..] : name;

  public override void Insert(int index, object value) => parameters.Insert(index, (ZoneTreeSqlParameter)value);

  public override void Remove(object value) => parameters.Remove((ZoneTreeSqlParameter)value);

  public override void RemoveAt(int index) => parameters.RemoveAt(index);

  public override void RemoveAt(string parameterName) => parameters.RemoveAt(IndexOfChecked(parameterName));

  protected override DbParameter GetParameter(int index) => parameters[index];

  protected override DbParameter GetParameter(string parameterName) => parameters[IndexOfChecked(parameterName)];

  protected override void SetParameter(int index, DbParameter value) => parameters[index] = (ZoneTreeSqlParameter)value;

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

  string statementsText;

  internal ZoneTreeSqlDataReader ActiveReader { get; set; }

  public ZoneTreeSqlCommand()
  {
  }

  public ZoneTreeSqlCommand(string commandText, ZoneTreeSqlConnection connection = null)
  {
    CommandText = commandText;
    Connection = connection;
  }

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

  public override CommandType CommandType
  {
    get => CommandType.Text;
    set
    {
      if (value != CommandType.Text)
        throw new NotSupportedException("Only CommandType.Text is supported.");
    }
  }

  public override bool DesignTimeVisible { get; set; }

  public override UpdateRowSource UpdatedRowSource { get; set; }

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

  protected override DbConnection DbConnection
  {
    get => connection;
    set => Connection = (ZoneTreeSqlConnection)value;
  }

  public new ZoneTreeSqlParameterCollection Parameters => parameters;

  protected override DbParameterCollection DbParameterCollection => parameters;

  public new ZoneTreeSqlTransaction Transaction { get; set; }

  protected override DbTransaction DbTransaction
  {
    get => Transaction;
    set => Transaction = (ZoneTreeSqlTransaction)value;
  }

  public new ZoneTreeSqlParameter CreateParameter() => new();

  protected override DbParameter CreateDbParameter() => CreateParameter();

  /// <summary>
  /// Interrupts the statement running on the connection, from any thread; it fails with
  /// <see cref="ZoneTreeSqlErrorCode.Interrupt"/>. The base class's async methods call it when
  /// their cancellation token is cancelled.
  /// </summary>
  public override void Cancel() => connection?.Session?.Interrupt();

  public override void Prepare() => Statements();

  ZoneTreeSqlSession Session
  {
    get
    {
      if (connection == null || connection.State != ConnectionState.Open)
        throw new InvalidOperationException("The command needs an open connection.");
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

  /// <summary>Binds the command's parameters to a statement: by name, or by position.</summary>
  internal void Bind(ZoneTreeSqlStatement statement)
  {
    var items = parameters.Items;
    if (statement.ParameterCount == 0)
      return;
    var positional = 0;
    var bound = 0;
    foreach (var p in items)
    {
      var name = p.ParameterName;
      int index;
      if (string.IsNullOrEmpty(name))
        index = ++positional;
      else
      {
        index = statement.ParameterIndex(name);
        if (index == 0)
          index = statement.ParameterIndex(ZoneTreeSqlParameterCollection.Strip(name));
        if (index == 0)
          continue;
      }
      if (index > statement.ParameterCount)
        continue;
      statement.Bind(index, p.ToSqlValue());
      ++bound;
    }
    _ = bound;
  }

  public override int ExecuteNonQuery()
  {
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

  public override object ExecuteScalar()
  {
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

  public new ZoneTreeSqlDataReader ExecuteReader() => ExecuteReader(CommandBehavior.Default);

  public new ZoneTreeSqlDataReader ExecuteReader(CommandBehavior behavior)
  {
    if (ActiveReader != null)
      ActiveReader.Close();
    var reader = new ZoneTreeSqlDataReader(this, Statements(), behavior);
    ActiveReader = reader;
    return reader;
  }

  protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => ExecuteReader(behavior);

  protected override void Dispose(bool disposing)
  {
    if (disposing)
      ReturnStatements();
    base.Dispose(disposing);
  }
}
