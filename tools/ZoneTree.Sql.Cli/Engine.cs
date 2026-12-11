using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Cli;

/// <summary>
/// The session the shell runs SQL in: an embedded session of a database this process opened
/// (<see cref="EmbeddedSession"/>), or a session of a server's (<see cref="RemoteSession"/>). Statements,
/// result printing, schema reads, imports and dumps go through it.
/// </summary>
abstract class ShellSession : IDisposable
{
  /// <summary>Prepares one statement.</summary>
  public abstract ShellStatement Prepare(string sql);

  /// <summary>Prepares the statements of a text, in order; the caller disposes them.</summary>
  public abstract List<ShellStatement> PrepareScript(string sql);

  /// <summary>The names and declared types of the columns a query returns, without reading its rows.</summary>
  public abstract List<(string Name, string DeclaredType)> Columns(string query);

  /// <summary>An INSERT that .import runs for many rows.</summary>
  public abstract RowInserter PrepareInsert(string sql);

  /// <summary>Runs every statement of a text.</summary>
  public abstract void Execute(string sql);

  public abstract void BeginTransaction();

  public abstract void Commit();

  public abstract void Rollback();

  /// <summary>The rows the last INSERT, UPDATE or DELETE changed.</summary>
  public abstract long Changes { get; }

  public abstract bool InTransaction { get; }

  /// <summary>Whether the session refuses changes.</summary>
  public abstract bool ReadOnly { get; }

  /// <summary>Stops the statement running; safe from any thread, such as a Ctrl+C handler.</summary>
  public abstract void Interrupt();

  public abstract void Dispose();
}

/// <summary>A statement of a <see cref="ShellSession"/>, with the parts of ZoneTree.Sql's statement API the shell reads.</summary>
abstract class ShellStatement : IDisposable
{
  /// <summary>Advances to the next row; false when there are no more. The first call runs the statement.</summary>
  public abstract bool Step();

  public abstract int ColumnCount { get; }

  public abstract string GetName(int column);

  public abstract string GetDeclaredType(int column);

  public abstract SqlType GetColumnType(int column);

  public abstract SqlValue GetValue(int column);

  public abstract bool IsNull(int column);

  public abstract long GetInt64(int column);

  public abstract string GetString(int column);

  public abstract void Dispose();
}

/// <summary>Inserts rows: each row's values are bound, then <see cref="Add"/> inserts the row or queues it.</summary>
abstract class RowInserter : IDisposable
{
  /// <summary>Binds a value to a parameter, numbered from 1.</summary>
  public abstract void Bind(int index, object value);

  /// <summary>Binds text.</summary>
  public abstract void Bind(int index, string value);

  public abstract void BindNull(int index);

  /// <summary>The row is bound: inserts it, or queues it for <see cref="Flush"/>. Errors name the row's line.</summary>
  public abstract void Add(int line);

  /// <summary>Inserts the rows queued.</summary>
  public abstract void Flush();

  public abstract void Dispose();
}

/// <summary>A session of a database in this process.</summary>
sealed class EmbeddedSession(ZoneTreeSqlSession session) : ShellSession
{
  public ZoneTreeSqlSession Session => session;

  public override ShellStatement Prepare(string sql) => new EmbeddedStatement(session.Prepare(sql));

  public override List<ShellStatement> PrepareScript(string sql)
  {
    var statements = session.PrepareScript(sql);
    var list = new List<ShellStatement>(statements.Count);
    foreach (var s in statements)
      list.Add(new EmbeddedStatement(s));
    return list;
  }

  public override List<(string Name, string DeclaredType)> Columns(string query)
  {
    // A prepared statement knows its columns before it runs.
    using var statement = session.Prepare(query);
    var columns = new List<(string, string)>(statement.ColumnCount);
    for (var c = 0; c < statement.ColumnCount; ++c)
      columns.Add((statement.GetName(c), statement.GetDeclaredType(c)));
    return columns;
  }

  public override RowInserter PrepareInsert(string sql) => new Inserter(session.Prepare(sql));

  public override void Execute(string sql) => session.Execute(sql);

  public override void BeginTransaction() => session.BeginTransaction();

  public override void Commit() => session.Commit();

  public override void Rollback() => session.Rollback();

  public override long Changes => session.Changes;

  public override bool InTransaction => session.InTransaction;

  public override bool ReadOnly => session.ReadOnly;

  public override void Interrupt() => session.Interrupt();

  public override void Dispose() => session.Dispose();

  /// <summary>Inserts each row as it comes: an embedded statement costs no round trip.</summary>
  sealed class Inserter(ZoneTreeSqlStatement insert) : RowInserter
  {
    public override void Bind(int index, object value) => insert.Bind(index, value);

    public override void Bind(int index, string value) => insert.Bind(index, value);

    public override void BindNull(int index) => insert.BindNull(index);

    public override void Add(int line)
    {
      try
      {
        insert.Execute();
      }
      catch (ZoneTreeSqlException e)
      {
        throw new ShellException($"line {line}: {e.Message}");
      }
    }

    public override void Flush()
    {
    }

    public override void Dispose() => insert.Dispose();
  }
}

sealed class EmbeddedStatement(ZoneTreeSqlStatement statement) : ShellStatement
{
  public override bool Step() => statement.Step();

  public override int ColumnCount => statement.ColumnCount;

  public override string GetName(int column) => statement.GetName(column);

  public override string GetDeclaredType(int column) => statement.GetDeclaredType(column);

  public override SqlType GetColumnType(int column) => statement.GetColumnType(column);

  public override SqlValue GetValue(int column) => statement.GetValue(column);

  public override bool IsNull(int column) => statement.IsNull(column);

  public override long GetInt64(int column) => statement.GetInt64(column);

  public override string GetString(int column) => statement.GetString(column);

  public override void Dispose() => statement.Dispose();
}

/// <summary>Rows the shell made, such as the server's lists, as a statement, so they print in every output mode.</summary>
sealed class RowsStatement(IReadOnlyList<(string Name, SqlType Type)> columns, List<SqlValue[]> rows) : ShellStatement
{
  int row = -1;

  public override bool Step() => ++row < rows.Count;

  public override int ColumnCount => columns.Count;

  public override string GetName(int column) => columns[column].Name;

  public override string GetDeclaredType(int column) => columns[column].Type.ToString().ToUpperInvariant();

  public override SqlType GetColumnType(int column) => columns[column].Type;

  public override SqlValue GetValue(int column) => rows[row][column];

  public override bool IsNull(int column) => rows[row][column].IsNull;

  public override long GetInt64(int column) => rows[row][column].ToInt64();

  public override string GetString(int column) => rows[row][column].IsNull ? null : rows[row][column].ToString();

  public override void Dispose()
  {
  }
}
