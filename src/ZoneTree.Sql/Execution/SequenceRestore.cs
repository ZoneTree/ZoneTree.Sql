using ZoneTree.Sql.Catalog;
using ZoneTree.Sql.Expressions;
using ZoneTree.Sql.Parsing;

namespace ZoneTree.Sql.Execution;

/// <summary>
/// A SQLite dump clears sqlite_sequence and then inserts the largest previously
/// issued id for each table. Recognize only that grammar. No catalog table is
/// created or exposed, and clearing the dump's table never lowers a local counter.
/// </summary>
internal sealed class SequenceRestore
{
  readonly List<(TableDef Table, long Value)> entries = [];
  bool accepting;
  TableDef onlyTable;

  static bool Named(string name, string expected) => string.Equals(name, expected, StringComparison.OrdinalIgnoreCase);

  // sqlite3 also escapes control characters in table names. Decode this
  // literal form directly, without invoking SQL or a user-defined function.
  static string TableName(Expr expression) => expression switch
  {
    LiteralExpr { Kind: LiteralKind.String } literal => literal.Text,
    FunctionExpr
    {
      Name: var name, Arguments: [LiteralExpr { Kind: LiteralKind.String } literal],
      Distinct: false, Star: false, OrderBy: null, Filter: null, Over: null, OverName: null,
    } when Named(name, "unistr") => UnicodeLiterals.Decode(literal.Text),
    _ => throw ZoneTreeSqlException.Error("expected a literal table name in sqlite_sequence"),
  };

  static TableDef ResolveTable(ZoneTreeSqlSession session, Expr expression)
  {
    var name = TableName(expression);
    var table = session.Catalog.ForSchema("main").FindTable(name);
    if (table is not { AutoIncrement: true, Temporary: false })
      throw ZoneTreeSqlException.Error($"sqlite_sequence requires an AUTOINCREMENT table: {name}");
    return table;
  }

  public static bool TargetsSequence(Statement statement)
  {
    var target = statement switch
    {
      CreateTableStatement c => c.Name,
      DeleteStatement d => d.Table,
      InsertStatement i => i.Table,
      _ => null,
    };
    return target != null && Named(target.Name, "sqlite_sequence") &&
        (target.Schema == null || Named(target.Schema, "main"));
  }

  public static void Execute(ZoneTreeSqlSession session, Statement statement)
  {
    session.EnsureWritable();
    var tx = session.ExplicitTransaction(write: true)
        ?? throw ZoneTreeSqlException.Error("sqlite_sequence restoration requires an explicit transaction");
    switch (statement)
    {
      case CreateTableStatement
        {
          IfNotExists: true, Temporary: false, Strict: false, WithoutRowid: false, AsSelect: null, Constraints: [],
          Columns: [{ Name: var first, Type: null, Constraints: [] }, { Name: var second, Type: null, Constraints: [] }]
        } when Named(first, "name") && Named(second, "seq"):
        return;
      case DeleteStatement { With: null, Alias: null, Where: var where, OrderBy: null, Limit: null, Offset: null, Returning: null }:
        // sqlite3 clears every entry. ztsql scopes each pair to the exported table
        // so that a partial dump also preserves other counters when read by SQLite.
        var only = where switch
        {
          null => null,
          BinaryExpr
          {
            Operator: BinaryOperator.Equal, Left: ColumnExpr { Schema: null, Table: null, Column: var column }, Right: var value
          } when Named(column, "name") => ResolveTable(session, value),
          _ => throw ZoneTreeSqlException.Error("expected WHERE name = a literal table name in sqlite_sequence"),
        };
        var restore = tx.Sequences ??= new SequenceRestore();
        restore.onlyTable = only;
        restore.accepting = true;
        session.Changes = 0;
        return;
      case InsertStatement
        {
          IsSimpleValuesRow: true, Columns: var columns,
          Values: [[var target, LiteralExpr { Kind: LiteralKind.Integer, Integer: >= 0 } id]]
        } when tx.Sequences is { accepting: true } &&
            (columns == null || columns is [var n, var s] && Named(n, "name") && Named(s, "seq")):
        var table = ResolveTable(session, target);
        if (tx.Sequences.onlyTable is { } expected && expected.StorageId != table.StorageId)
          throw ZoneTreeSqlException.Error($"expected a sqlite_sequence entry for {expected.Name}");
        tx.Sequences.entries.Add((table, id.Integer));
        session.Changes = 1;
        ++session.TotalChanges;
        return;
      default:
        throw ZoneTreeSqlException.Error("expected a SQLite dump sequence block (DELETE FROM sqlite_sequence followed by literal name, seq rows)");
    }
  }

  public void Close() => accepting = false;

  public readonly record struct RestorePoint(int Count, bool Accepting, TableDef OnlyTable);

  public RestorePoint Mark => new(entries.Count, accepting, onlyTable);

  public void UndoTo(RestorePoint mark)
  {
    entries.RemoveRange(mark.Count, entries.Count - mark.Count);
    accepting = mark.Accepting;
    onlyTable = mark.OnlyTable;
  }

  public long Minimum(TableDef table)
  {
    long floor = 0;
    foreach (var (target, value) in entries)
      if (target.StorageId == table.StorageId)
        floor = Math.Max(floor, value);
    return floor;
  }

  // Called under the schema lock. Validate the entire list before advancing
  // any counter, in case another session replaced a table during this import.
  public void Apply(ZoneTreeSqlDatabase database, CatalogSnapshot catalog)
  {
    foreach (var (table, _) in entries)
      if (catalog.FindTable(table.Name)?.StorageId != table.StorageId)
        throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Schema, $"the schema of table {table.Name} changed during sequence restoration");
    foreach (var (table, value) in entries)
      database.Runtime(table).Restore(database, table, value);
  }
}
