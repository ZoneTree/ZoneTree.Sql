using System.Collections;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql;

/// <summary>
/// Reads the results of a command's statements, one result set per statement that
/// returns rows. Text getters can read UTF-8 in place through GetFieldValue&lt;ReadOnlyMemory&lt;byte&gt;&gt;.
/// <see cref="CommandBehavior.SchemaOnly"/> describes queries and RETURNING clauses without
/// executing the script. PRAGMA, EXPLAIN and administration commands require execution to
/// discover their columns and throw <see cref="NotSupportedException"/> in this mode.
/// </summary>
public sealed class ZoneTreeSqlDataReader : DbDataReader
{
  readonly ZoneTreeSqlCommand command;

  readonly List<ZoneTreeSqlStatement> statements;

  readonly CommandBehavior behavior;

  bool SchemaOnly => (behavior & CommandBehavior.SchemaOnly) != 0;

  int index = -1;

  ZoneTreeSqlStatement current;

  long transactionVersion;

  ZoneTreeSqlSession.ReaderScope savepoint;

  bool firstRowPending;

  bool hasRows;

  bool closed;

  int recordsAffected = -1;

  /// <summary>Creates a reader; <see cref="Start"/> or <see cref="StartAsync"/> runs it to its first result set.</summary>
  internal ZoneTreeSqlDataReader(ZoneTreeSqlCommand command, List<ZoneTreeSqlStatement> statements, CommandBehavior behavior)
  {
    this.command = command;
    this.statements = statements;
    this.behavior = behavior;
  }

  // Capture this execution's parameter values in the statements themselves.
  // The caller can change the command before NextResult or Close runs.
  // A batch supplies the command that owns each statement only for binding.
  void BindStatements(List<ZoneTreeSqlCommand> owners)
  {
    for (var i = 0; i < statements.Count; ++i)
    {
      var statement = statements[i];
      statement.Reset();
      (owners?[i] ?? command).Bind(statement);
    }
  }

  /// <summary>Runs the statements up to the first that returns rows; a failure closes the reader.</summary>
  internal void Start(List<ZoneTreeSqlCommand> owners = null)
  {
    try
    {
      BindStatements(owners);
      Advance();
    }
    catch
    {
      Stop();
      Close();
      throw;
    }
  }

  /// <summary>
  /// Runs the statements up to the first that returns rows as <see cref="Start"/> does, awaiting what
  /// they wait for (<see cref="ZoneTreeSqlStatement.StepAsync"/>); a failure closes the reader.
  /// </summary>
  internal async Task StartAsync(CancellationToken cancellationToken, List<ZoneTreeSqlCommand> owners = null)
  {
    try
    {
      BindStatements(owners);
      await AdvanceAsync(cancellationToken).ConfigureAwait(false);
    }
    catch
    {
      Stop();
      await CloseAsync().ConfigureAwait(false);
      throw;
    }
  }

  /// <summary>Runs statements until one returns rows; steps to its first row.</summary>
  bool Advance()
  {
    current = null;
    hasRows = false;
    while (++index < statements.Count)
    {
      var s = statements[index];
      try
      {
        if (SchemaOnly)
        {
          // Binding exposes query and RETURNING columns without opening a cursor.
          if (s.Kind is ZoneTreeSqlStatementKind.Pragma or ZoneTreeSqlStatementKind.Explain or ZoneTreeSqlStatementKind.Administration)
            throw new NotSupportedException($"SchemaOnly cannot describe {s.Kind} without executing it.");
          if (s.ColumnCount == 0)
            continue;
          current = s;
          return true;
        }
        hasRows = s.Step();
        if (ReachedResultSet(s))
          return true;
      }
      catch
      {
        Stop();
        throw;
      }
    }
    return false;
  }

  /// <summary>As <see cref="Advance"/>, through the statements' async methods.</summary>
  [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
  async ValueTask<bool> AdvanceAsync(CancellationToken cancellationToken)
  {
    if (SchemaOnly)
      return Advance();
    current = null;
    hasRows = false;
    while (++index < statements.Count)
    {
      var s = statements[index];
      try
      {
        hasRows = await s.StepAsync(cancellationToken).ConfigureAwait(false);
        if (ReachedResultSet(s))
          return true;
      }
      catch
      {
        Stop();
        throw;
      }
    }
    return false;
  }

  /// <summary>
  /// A statement failed: the statements after it do not run, as SQLite stops at an error, neither on the
  /// way to the next result set nor when the reader closes; and no result set is open, so Read reads nothing.
  /// </summary>
  void Stop()
  {
    index = statements.Count;
    current = null;
    firstRowPending = false;
    hasRows = false;
  }

  /// <summary>After the first step of a statement that may return rows: whether it is a result set.</summary>
  bool ReachedResultSet(ZoneTreeSqlStatement s)
  {
    if (s.Syntax is Parsing.InsertStatement or Parsing.UpdateStatement or Parsing.DeleteStatement)
      recordsAffected = (recordsAffected < 0 ? 0 : recordsAffected) + (int)s.Session.Changes;
    // PRAGMA, EXPLAIN and host commands report their columns only after Step.
    if (s.ColumnCount == 0)
    {
      s.Reset();
      return false;
    }
    current = s;
    firstRowPending = true;
    // The script itself may contain BEGIN or COMMIT. Remember where it
    // paused, after running those statements and before yielding to the caller.
    if (index + 1 < statements.Count)
    {
      transactionVersion = s.Session.TransactionVersion;
      savepoint = s.Session.CaptureReaderScope();
    }
    return true;
  }

  void FinishResult()
  {
    if (SchemaOnly)
    {
      // No cursor or transaction to finish. Closing discards the rest of the script.
      if (closed)
        Stop();
      return;
    }
    if (current == null)
      return;
    current.Reset();
    if (index + 1 < statements.Count && (current.Session != command.Connection?.Session ||
        current.Session.TransactionVersion != transactionVersion || savepoint?.IsValid() == false))
      Stop();
  }

  /// <inheritdoc/>
  public override bool Read()
  {
    LeaveRow();
    // Step starts a new execution after Reset. An old reader must never
    // restart its statement, especially a write with RETURNING.
    if (current == null || !current.Running)
      return false;
    if (firstRowPending)
    {
      firstRowPending = false;
      return hasRows;
    }
    try
    {
      return current.Step();
    }
    catch
    {
      Stop();
      throw;
    }
  }

  /// <summary>
  /// Reads the next row as <see cref="Read"/> does and returns a completed task: a statement waits only
  /// before its first row, which the reader stepped to when it reached the statement. A token cancelled
  /// before the call cancels the task.
  /// </summary>
  public override Task<bool> ReadAsync(CancellationToken cancellationToken)
  {
    if (cancellationToken.IsCancellationRequested)
      return Task.FromCanceled<bool>(cancellationToken);
    try
    {
      return Read() ? TrueTask : FalseTask;
    }
    catch (Exception e)
    {
      return Task.FromException<bool>(e);
    }
  }

  static readonly Task<bool> TrueTask = Task.FromResult(true);

  static readonly Task<bool> FalseTask = Task.FromResult(false);

  /// <summary>Moves to the next statement that returns rows; the statements before it run on the way.</summary>
  public override bool NextResult()
  {
    LeaveRow();
    if (closed)
      return false;
    FinishResult();
    return Advance();
  }

  /// <summary>
  /// Moves to the next statement that returns rows as <see cref="NextResult"/> does, without holding the
  /// thread while a statement waits for the writer gate or for the sync of a durable commit. When nothing
  /// waits, it completes synchronously. A token cancelled before the call cancels the task.
  /// </summary>
  public override Task<bool> NextResultAsync(CancellationToken cancellationToken)
  {
    if (cancellationToken.IsCancellationRequested)
      return Task.FromCanceled<bool>(cancellationToken);
    LeaveRow();
    if (closed)
      return FalseTask;
    try
    {
      FinishResult();
      // As NextResult, which the token does not interrupt once it runs.
      var next = AdvanceAsync(CancellationToken.None);
      if (next.IsCompletedSuccessfully)
        return next.Result ? TrueTask : FalseTask;
      return next.AsTask();
    }
    catch (Exception e)
    {
      return Task.FromException<bool>(e);
    }
  }

  /// <inheritdoc/>
  public override int Depth => 0;

  /// <inheritdoc/>
  public override bool IsClosed => closed;

  /// <summary>
  /// The rows the INSERT, UPDATE and DELETE statements the reader has run so far changed, or -1 when
  /// it has run none. Statements that <see cref="Close"/> runs are not counted.
  /// </summary>
  public override int RecordsAffected => recordsAffected;

  /// <inheritdoc/>
  public override bool HasRows => hasRows;

  /// <inheritdoc/>
  public override int FieldCount => current?.ColumnCount ?? 0;

  /// <inheritdoc/>
  public override object this[int ordinal] => GetValue(ordinal);

  /// <inheritdoc/>
  public override object this[string name] => GetValue(GetOrdinal(name));

  ZoneTreeSqlStatement Current => current ?? throw new InvalidOperationException("No result set is open.");

  // A value needs a current row: a result set has none before its first Read, as in ADO.NET.
  ZoneTreeSqlStatement Row => firstRowPending
      ? throw new InvalidOperationException("No row is available. Call Read first.")
      : Current;

  /// <inheritdoc/>
  public override string GetName(int ordinal) => Current.GetName(ordinal);

  /// <summary>
  /// The ordinal of a column by name: an exact match first, then one without regard to case.
  /// Throws <see cref="IndexOutOfRangeException"/> when none matches.
  /// </summary>
  public override int GetOrdinal(string name)
  {
    var s = Current;
    for (var i = 0; i < s.ColumnCount; ++i)
    {
      if (string.Equals(s.GetName(i), name, StringComparison.Ordinal))
        return i;
    }
    for (var i = 0; i < s.ColumnCount; ++i)
    {
      if (string.Equals(s.GetName(i), name, StringComparison.OrdinalIgnoreCase))
        return i;
    }
    throw new IndexOutOfRangeException($"no column named {name}");
  }

  /// <summary>
  /// The declared type of a column read from a table, as its CREATE TABLE wrote it; otherwise the
  /// name of the column's type.
  /// </summary>
  public override string GetDataTypeName(int ordinal) => Current.GetDeclaredType(ordinal);

  /// <summary>
  /// The .NET type <see cref="GetValue"/> returns for a column: long, double, string, byte[], bool,
  /// decimal, DateOnly, TimeOnly, DateTime or Guid, by its SQL type.
  /// </summary>
  [return: DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicProperties)]
  public override Type GetFieldType(int ordinal) => Current.GetColumnType(ordinal) switch
  {
    SqlType.Integer => typeof(long),
    SqlType.Real => typeof(double),
    SqlType.Text => typeof(string),
    SqlType.Blob => typeof(byte[]),
    SqlType.Boolean => typeof(bool),
    SqlType.Decimal => typeof(decimal),
    SqlType.Date => typeof(DateOnly),
    SqlType.Time => typeof(TimeOnly),
    SqlType.Timestamp => typeof(DateTime),
    SqlType.Uuid => typeof(Guid),
    _ => typeof(object),
  };

  /// <inheritdoc/>
  public override bool IsDBNull(int ordinal) => Row.IsNull(ordinal);

  /// <summary>A column's value as the type <see cref="GetFieldType"/> gives, or <see cref="DBNull"/>.</summary>
  public override object GetValue(int ordinal) => Row.GetValue(ordinal).ToObject();

  /// <inheritdoc/>
  public override int GetValues(object[] values)
  {
    var n = Math.Min(values.Length, FieldCount);
    for (var i = 0; i < n; ++i)
      values[i] = GetValue(i);
    return n;
  }

  /// <summary>True when a column's value is not 0, as <see cref="ZoneTreeSqlStatement.GetBoolean"/> reads it.</summary>
  public override bool GetBoolean(int ordinal) => Row.GetBoolean(ordinal);

  /// <summary>
  /// A column's value as <see cref="ZoneTreeSqlStatement.GetInt64"/> reads it, as a byte; a value out of range
  /// throws <see cref="OverflowException"/>.
  /// </summary>
  public override byte GetByte(int ordinal) => checked((byte)Row.GetInt64(ordinal));

  /// <summary>
  /// A column's value as <see cref="ZoneTreeSqlStatement.GetInt64"/> reads it, as a short; a value out of range
  /// throws <see cref="OverflowException"/>.
  /// </summary>
  public override short GetInt16(int ordinal) => checked((short)Row.GetInt64(ordinal));

  /// <summary>
  /// A column's value as <see cref="ZoneTreeSqlStatement.GetInt64"/> reads it, as an int; a value out of range
  /// throws <see cref="OverflowException"/>.
  /// </summary>
  public override int GetInt32(int ordinal) => checked((int)Row.GetInt64(ordinal));

  /// <summary>A column's value as <see cref="ZoneTreeSqlStatement.GetInt64"/> reads it.</summary>
  public override long GetInt64(int ordinal) => Row.GetInt64(ordinal);

  /// <summary>A column's value as <see cref="ZoneTreeSqlStatement.GetDouble"/> reads it, narrowed to a float.</summary>
  public override float GetFloat(int ordinal) => (float)Row.GetDouble(ordinal);

  /// <summary>A column's value as <see cref="ZoneTreeSqlStatement.GetDouble"/> reads it.</summary>
  public override double GetDouble(int ordinal) => Row.GetDouble(ordinal);

  /// <summary>A column's value as <see cref="ZoneTreeSqlStatement.GetDecimal"/> reads it.</summary>
  public override decimal GetDecimal(int ordinal) => Row.GetDecimal(ordinal);

  /// <summary>A column's value as <see cref="ZoneTreeSqlStatement.GetString"/> reads it: any type reads as text.</summary>
  public override string GetString(int ordinal) => Row.GetString(ordinal);

  /// <summary>The first character of a column's text; '\0' for empty text or NULL.</summary>
  public override char GetChar(int ordinal)
  {
    var s = Row.GetString(ordinal);
    return string.IsNullOrEmpty(s) ? '\0' : s[0];
  }

  /// <summary>
  /// A column's value as a GUID: a UUID, TEXT parsed, or a 16-byte BLOB as its bytes. Other types
  /// throw <see cref="InvalidCastException"/>.
  /// </summary>
  public override Guid GetGuid(int ordinal)
  {
    var v = Row.GetValue(ordinal);
    return v.Type switch
    {
      SqlType.Uuid => v.Guid,
      SqlType.Text => Guid.Parse(v.TextValue),
      SqlType.Blob => new Guid(v.Span),
      _ => throw new InvalidCastException($"cannot read {v.Type.DeclaredName()} as Guid"),
    };
  }

  /// <summary>
  /// A column's value as a DateTime: a TIMESTAMP; a DATE at midnight; TEXT parsed as a date and
  /// time with any explicit offset applied to obtain UTC; an INTEGER as Unix seconds.
  /// Other types throw <see cref="InvalidCastException"/>.
  /// </summary>
  public override DateTime GetDateTime(int ordinal)
  {
    var v = Row.GetValue(ordinal);
    return v.Type switch
    {
      SqlType.Timestamp => v.TimestampValue,
      SqlType.Date => v.DateValue.ToDateTime(TimeOnly.MinValue),
      SqlType.Text => ParseDateTime(v.TextValue),
      SqlType.Integer => DateTime.UnixEpoch.AddSeconds(v.Int64),
      _ => throw new InvalidCastException($"cannot read {v.Type.DeclaredName()} as DateTime"),
    };

    static DateTime ParseDateTime(string text) =>
        Expressions.Conversions.TryParseTimestamp(text, out var value) ? value :
        new DateTime(DateTimeOffset.Parse(text, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal).UtcTicks);
  }

  // ───────────────────────── Parts of out-of-row values ─────────────────────────
  //
  // A query's scan leaves a large value that goes to the results untouched out of row, as a
  // reference to its chunks (docs/design.md §3.1). GetBytes, GetChars and GetStream then read
  // only the chunks they need, in the transaction of the statement, while the reader is on the row.

  /// <summary>The streams handed out for the current row, which read the rest of their values when it moves on.</summary>
  List<OutOfRowStream> streams;

  /// <summary>The out-of-row values of the current row's columns, so sequential part reads read each chunk once.</summary>
  Dictionary<int, Storage.OutOfRowValue> parts;

  /// <summary>The text cursors of the current row's columns, so sequential GetChars calls decode once.</summary>
  Dictionary<int, OutOfRowText> texts;

  long partsRow = -1;

  void LeaveRow()
  {
    if (streams != null)
    {
      foreach (var stream in streams)
      {
        if (!stream.IsDisposed)
          stream.Detach();
      }
      streams = null;
    }
    parts = null;
    texts = null;
  }

  /// <summary>The current row's value at a column when it is out of row and unread, for part reads; else null.</summary>
  Storage.OutOfRowValue Part(int ordinal)
  {
    var s = Row;
    if (parts == null || partsRow != s.RowNumber)
    {
      parts = [];
      texts = null;
      partsRow = s.RowNumber;
    }
    if (parts.TryGetValue(ordinal, out var value))
      return value;
    if (!s.TryGetOutOfRow(ordinal, out value))
      return null;
    parts[ordinal] = value;
    return value;
  }

  OutOfRowText Text(int ordinal, Storage.OutOfRowValue value)
  {
    texts ??= [];
    if (!texts.TryGetValue(ordinal, out var text))
      texts[ordinal] = text = new OutOfRowText(value);
    return text;
  }

  /// <summary>
  /// Copies bytes of a column's value from <paramref name="dataOffset"/>: a BLOB's bytes, or the UTF-8 of text.
  /// Returns the number copied, or the whole length when <paramref name="buffer"/> is null. A value
  /// stored out of row is read only in the chunks the call needs.
  /// </summary>
  public override long GetBytes(int ordinal, long dataOffset, byte[] buffer, int bufferOffset, int length)
  {
    if (Part(ordinal) is { } value)
    {
      if (buffer == null)
        return value.Length;
      var count = (int)Math.Max(0, Math.Min(length, value.Length - dataOffset));
      value.Read(dataOffset, buffer.AsSpan(bufferOffset, count));
      return count;
    }
    var span = Row.GetUtf8(ordinal);
    if (buffer == null)
      return span.Length;
    var n = (int)Math.Max(0, Math.Min(length, span.Length - dataOffset));
    span.Slice((int)dataOffset, n).CopyTo(buffer.AsSpan(bufferOffset));
    return n;
  }

  /// <summary>
  /// Copies characters of a column's text from <paramref name="dataOffset"/>. Returns the number
  /// copied, or the whole length when <paramref name="buffer"/> is null. Sequential reads of a value
  /// stored out of row decode it once.
  /// </summary>
  public override long GetChars(int ordinal, long dataOffset, char[] buffer, int bufferOffset, int length)
  {
    if (Row.GetColumnType(ordinal) == SqlType.Text && Part(ordinal) is { } value)
    {
      var text = Text(ordinal, value);
      if (buffer == null)
        return text.CharCount();
      return text.Read(dataOffset, buffer.AsSpan(bufferOffset, length));
    }
    var s = Row.GetString(ordinal) ?? "";
    if (buffer == null)
      return s.Length;
    var n = (int)Math.Max(0, Math.Min(length, s.Length - dataOffset));
    s.CopyTo((int)dataOffset, buffer, bufferOffset, n);
    return n;
  }

  /// <summary>
  /// A read-only stream over a column's bytes: a BLOB's, or the UTF-8 of text. A value stored out of
  /// row is read chunk by chunk; when the reader leaves the row, an open stream reads the rest of the
  /// value into memory first, so it stays usable.
  /// </summary>
  public override Stream GetStream(int ordinal)
  {
    if (Row.TryGetOutOfRow(ordinal, out var value))
    {
      // Its own value: a stream reads apart from GetBytes and from other streams.
      var stream = new OutOfRowStream(value);
      (streams ??= []).Add(stream);
      return stream;
    }
    var v = Row.GetValue(ordinal);
    if (v.Type is SqlType.Text or SqlType.Blob && !v.IsNull)
    {
      // The bytes are immutable: the stream reads them in place.
      var b = v.Bytes;
      return new MemoryStream(b.Array, b.Offset, b.Length, writable: false);
    }
    return new MemoryStream(Row.GetBlob(ordinal) ?? [], writable: false);
  }

  /// <summary>A reader over a column's text; a value stored out of row is decoded as it is read.</summary>
  public override TextReader GetTextReader(int ordinal) =>
      Row.TryGetOutOfRow(ordinal, out _)
          ? new StreamReader(GetStream(ordinal), Encoding.UTF8, detectEncodingFromByteOrderMarks: false)
          : new StringReader(Row.GetString(ordinal) ?? "");

  /// <summary>
  /// A column's value as <typeparamref name="T"/>. <see cref="ReadOnlyMemory{T}"/> of bytes reads TEXT (UTF-8)
  /// or a BLOB in place, without a copy; DateTimeOffset reads a timestamp as UTC; an enum reads the
  /// integer value; Stream and TextReader read as <see cref="GetStream"/> and <see cref="GetTextReader"/>.
  /// Other types convert <see cref="GetValue"/>'s result with <see cref="Convert.ChangeType(object, Type, IFormatProvider)"/>.
  /// </summary>
  public override T GetFieldValue<T>(int ordinal)
  {
    var s = Row;
    if (typeof(T) == typeof(long))
      return (T)(object)s.GetInt64(ordinal);
    if (typeof(T) == typeof(int))
      return (T)(object)GetInt32(ordinal);
    if (typeof(T) == typeof(string))
      return (T)(object)s.GetString(ordinal);
    if (typeof(T) == typeof(double))
      return (T)(object)s.GetDouble(ordinal);
    if (typeof(T) == typeof(bool))
      return (T)(object)s.GetBoolean(ordinal);
    if (typeof(T) == typeof(byte[]))
      return (T)(object)s.GetBlob(ordinal);
    if (typeof(T) == typeof(ReadOnlyMemory<byte>))
    {
      var v = s.GetValue(ordinal);
      return (T)(object)(v.IsNull ? ReadOnlyMemory<byte>.Empty : v.Type is SqlType.Text or SqlType.Blob ? new ReadOnlyMemory<byte>(v.Bytes.Array, v.Bytes.Offset, v.Bytes.Length) : Encoding.UTF8.GetBytes(v.ToString()));
    }
    if (typeof(T) == typeof(decimal))
      return (T)(object)s.GetDecimal(ordinal);
    if (typeof(T) == typeof(Guid))
      return (T)(object)GetGuid(ordinal);
    if (typeof(T) == typeof(DateTime))
      return (T)(object)GetDateTime(ordinal);
    if (typeof(T) == typeof(DateOnly))
    {
      var v = s.GetValue(ordinal);
      return (T)(object)(v.Type == SqlType.Date ? v.DateValue : DateOnly.FromDateTime(GetDateTime(ordinal)));
    }
    if (typeof(T) == typeof(TimeOnly))
    {
      var v = s.GetValue(ordinal);
      return (T)(object)(v.Type == SqlType.Time ? v.TimeValue : TimeOnly.Parse(v.ToString(), System.Globalization.CultureInfo.InvariantCulture));
    }
    if (typeof(T) == typeof(TimeSpan))
    {
      var v = s.GetValue(ordinal);
      return (T)(object)(v.Type == SqlType.Time ? v.TimeValue.ToTimeSpan() : TimeSpan.Parse(v.ToString(), System.Globalization.CultureInfo.InvariantCulture));
    }
    if (typeof(T) == typeof(DateTimeOffset))
      return (T)(object)new DateTimeOffset(DateTime.SpecifyKind(GetDateTime(ordinal), DateTimeKind.Utc));
    if (typeof(T) == typeof(short))
      return (T)(object)GetInt16(ordinal);
    if (typeof(T) == typeof(byte))
      return (T)(object)GetByte(ordinal);
    if (typeof(T) == typeof(float))
      return (T)(object)GetFloat(ordinal);
    if (typeof(T) == typeof(char))
      return (T)(object)GetChar(ordinal);
    if (typeof(T) == typeof(Stream))
      return (T)(object)GetStream(ordinal);
    if (typeof(T) == typeof(TextReader))
      return (T)(object)GetTextReader(ordinal);
    if (s.IsNull(ordinal) && default(T) == null)
      return default;
    var value = GetValue(ordinal);
    if (value is T t)
      return t;
    var target = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
    if (target.IsEnum)
      return (T)Enum.ToObject(target, s.GetInt64(ordinal));
    return (T)Convert.ChangeType(value, target, System.Globalization.CultureInfo.InvariantCulture);
  }

  /// <inheritdoc/>
  public override IEnumerator GetEnumerator() => new DbEnumerator(this, closeReader: false);

  /// <summary>
  /// Describes the current result set's columns: ColumnName, ColumnOrdinal, ColumnSize (always -1),
  /// DataType, DataTypeName, AllowDBNull, BaseColumnName, BaseTableName and IsKey.
  /// </summary>
  [UnconditionalSuppressMessage("Trimming", "IL2111", Justification = "The DataType column holds System.Type values of primitive types, which are always kept.")]
  public override DataTable GetSchemaTable()
  {
    var table = new DataTable("SchemaTable");
    table.Columns.Add("ColumnName", typeof(string));
    table.Columns.Add("ColumnOrdinal", typeof(int));
    table.Columns.Add("ColumnSize", typeof(int));
    table.Columns.Add("DataType", typeof(Type));
    table.Columns.Add("DataTypeName", typeof(string));
    table.Columns.Add("AllowDBNull", typeof(bool));
    table.Columns.Add("BaseColumnName", typeof(string));
    table.Columns.Add("BaseTableName", typeof(string));
    table.Columns.Add("IsKey", typeof(bool));
    for (var i = 0; i < FieldCount; ++i)
    {
      var column = Current.Column(i);
      var row = table.NewRow();
      row["ColumnName"] = column.Name;
      row["ColumnOrdinal"] = i;
      row["ColumnSize"] = -1;
      row["DataType"] = GetFieldType(i);
      row["DataTypeName"] = GetDataTypeName(i);
      row["AllowDBNull"] = !(column.Source?.NotNull ?? false);
      row["BaseColumnName"] = column.Source?.Name ?? (object)DBNull.Value;
      row["BaseTableName"] = column.Table ?? (object)DBNull.Value;
      row["IsKey"] = column.Source?.IsPrimaryKey ?? false;
      table.Rows.Add(row);
    }
    return table;
  }

  /// <summary>
  /// Closes the reader. Remaining statements run unless this is a schema-only reader, a statement failed or the caller
  /// changed the session or transaction or rolled back the reader's savepoint while reading a result set.
  /// With <see cref="CommandBehavior.CloseConnection"/> the original connection closes too. A
  /// statement that fails here fails the close, which still closes the reader, and the connection.
  /// </summary>
  public override void Close()
  {
    if (closed)
      return;
    LeaveRow();
    closed = true;
    try
    {
      FinishResult();
      while (++index < statements.Count)
        statements[index].Execute();
    }
    finally
    {
      // A statement that failed fails the close, which still ends.
      EndClose();
    }
  }

  /// <summary>
  /// Closes the reader as <see cref="Close"/> does, without holding the thread while the statements it
  /// has not reached wait for the writer gate or for the sync of a durable commit.
  /// </summary>
  public override async Task CloseAsync()
  {
    if (closed)
      return;
    LeaveRow();
    closed = true;
    try
    {
      FinishResult();
      while (++index < statements.Count)
        await statements[index].ExecuteAsync().ConfigureAwait(false);
    }
    finally
    {
      EndClose();
    }
  }

  void EndClose()
  {
    current = null;
    if (command.ActiveReader == this)
      command.ActiveReader = null;
    // The command remembers its session even for empty or comment-only SQL.
    if ((behavior & CommandBehavior.CloseConnection) != 0 && command.HasOriginalSession)
      command.Connection.Close();
  }

  /// <inheritdoc/>
  protected override void Dispose(bool disposing)
  {
    if (disposing)
      Close();
    base.Dispose(disposing);
  }

  /// <summary>Closes the reader as <see cref="CloseAsync"/> does, then disposes it.</summary>
  public override async ValueTask DisposeAsync()
  {
    await CloseAsync().ConfigureAwait(false);
    Dispose();
  }
}
