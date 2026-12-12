using ZoneTree.Sql.Execution;
using ZoneTree.Sql.Expressions;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql;

/// <summary>
/// The rows a table-valued function adds for a query (<see cref="ZoneTreeSqlDatabase.CreateTableFunction"/>). Each
/// value goes to its column as a scalar function's result goes to its type: NULL, a value of the type, or a value
/// that converts to it without loss; anything else fails the query. Valid only while the function runs: the query
/// keeps the rows in it, and reuses it for its next execution.
/// </summary>
/// <remarks>
/// TEXT and BLOB values are kept as they are, not copied: an array given in one must not change until the query is
/// done with its rows.
/// </remarks>
public sealed class ZoneTreeSqlTableRows
{
  readonly TableFunction function;

  internal ZoneTreeSqlTableRows(TableFunction function)
  {
    this.function = function;
    Rows = new ColumnStore(function.Types, 16);
  }

  /// <summary>The rows added, column by column.</summary>
  internal ColumnStore Rows { get; }

  /// <summary>The function's columns.</summary>
  public int ColumnCount => function.Types.Length;

  /// <summary>The rows added so far.</summary>
  public int Count => Rows.Count;

  /// <summary>Adds a row: one value for each column, in the order the columns were given.</summary>
  /// <exception cref="ZoneTreeSqlException">
  /// The row has another number of values, or a value does not convert to its column's type
  /// (<see cref="ZoneTreeSqlErrorCode.Error"/>).
  /// </exception>
  public void Add(params ReadOnlySpan<SqlValue> values)
  {
    var types = function.Types;
    if (values.Length != types.Length)
      throw ZoneTreeSqlException.Error($"{function.Name}() has {types.Length} column{(types.Length == 1 ? "" : "s")}: a row of {values.Length} values does not fit");
    var row = Rows.Count;
    for (var c = 0; c < types.Length; ++c)
    {
      var column = Rows.Columns[c];
      column.EnsureCapacity(row + 1);
      var value = values[c];
      if (!value.IsNull && value.Type != types[c] && !Conversions.TryConvertImplicit(in value, types[c], out value))
        throw ZoneTreeSqlException.Error($"{function.Name}() gave a {values[c].Type.DeclaredName()} value for its {types[c].DeclaredName()} column {function.Names[c]}");
      column.Set(row, in value);
    }
    Rows.Count = row + 1;
  }

  /// <summary>Forgets the rows, for the next run of the function.</summary>
  internal void Clear() => Rows.Clear();
}
