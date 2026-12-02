using ZoneTree.Sql.Binding;
using ZoneTree.Sql.Execution;
using ZoneTree.Sql.Expressions;
using ZoneTree.Sql.Parsing;
using ZoneTree.Sql.Storage;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Catalog;

/// <summary>
/// The key columns of an index, bound over its table: their types, the bound expressions
/// the planner matches a query's expressions against, and the compiled expressions that
/// compute an entry's key from a row.
/// </summary>
internal sealed class IndexKeyExpressions
{
  /// <summary>Each key column's type.</summary>
  public readonly SqlType[] Types;

  /// <summary>Each expression column bound over the table's columns, rowid last; null for plain columns.</summary>
  public readonly BoundExpr[] Bound;

  readonly VExpr[] compiled;

  readonly SqlType[] rowTypes;

  readonly object gate = new();

  DataChunk chunk;

  ExecContext context;

  public IndexKeyExpressions(IndexDef index)
  {
    var table = index.Table;
    var n = index.Columns.Length;
    Types = new SqlType[n];
    Bound = new BoundExpr[n];
    compiled = new VExpr[n];
    rowTypes = [.. table.Columns.Select(c => c.Type), SqlType.Integer];
    for (var i = 0; i < n; ++i)
    {
      var c = index.Columns[i];
      if (!c.IsExpression)
      {
        Types[i] = c.Ordinal == table.Columns.Length ? SqlType.Integer : table.Columns[c.Ordinal].Type;
        continue;
      }
      var bound = Bind(index.Expressions[i], table, null);
      Bound[i] = bound;
      Types[i] = bound.Type;
      compiled[i] = new ExpressionCompiler(null).Compile(bound);
    }
  }

  /// <summary>
  /// Binds an index expression over its table. With a catalog, checks it as CREATE INDEX
  /// does: only the table's columns, deterministic functions, no subqueries or parameters.
  /// </summary>
  public static BoundExpr Bind(Expr expr, TableDef table, CatalogSnapshot catalog)
  {
    if (catalog != null)
      Check(expr);
    var bound = new Binder(catalog, null, null, false).BindOverTable(expr, table);
    if (catalog == null)
      return bound;
    if (BoundExprs.Any(bound, x => x is BoundFunction { Function.Deterministic: false }))
      throw ZoneTreeSqlException.Error("non-deterministic functions prohibited in index expressions");
    // The entries are computed where the application's functions are not known.
    if (BoundExprs.Any(bound, x => x is BoundFunction { Function.Registered: true }))
      throw ZoneTreeSqlException.Error("application-defined functions prohibited in index expressions");
    if (BoundExprs.Any(bound, x => x is BoundAggregate or BoundWindow))
      throw ZoneTreeSqlException.Error("misuse of aggregate function in index expression");
    if (bound.Type == SqlType.Null)
      throw ZoneTreeSqlException.Error("an index expression must have a type");
    return bound;
  }

  /// <summary>Rejects what an index expression must not hold, before binding.</summary>
  static void Check(Expr expr)
  {
    foreach (var e in SqlNodes.Descendants(expr))
    {
      switch (e)
      {
        case ParameterExpr:
          throw ZoneTreeSqlException.Error("parameters prohibited in index expressions");
        case SubqueryExpr or ExistsExpr or InExpr { Subquery: not null } or InExpr { Table: not null }:
          throw ZoneTreeSqlException.Error("subqueries prohibited in index expressions");
      }
    }
  }

  /// <summary>
  /// An expression column's value for a row. Text and blobs are copied: the value
  /// outlives the next call.
  /// </summary>
  public SqlValue Evaluate(int position, ReadOnlySpan<SqlValue> row)
  {
    lock (gate)
    {
      chunk ??= new DataChunk(rowTypes, 1);
      context ??= new ExecContext();
      var width = Math.Min(rowTypes.Length, row.Length);
      for (var c = 0; c < width; ++c)
        chunk.Columns[c].Set(0, in row[c]);
      chunk.Count = 1;
      var v = compiled[position].Evaluate(chunk, context).Get(0);
      if (v.IsNull)
        return SqlValue.NullOf(Types[position]);
      return v.Type switch
      {
        SqlType.Text => SqlValue.Text(v.Span.ToArray()),
        SqlType.Blob => SqlValue.Blob(v.Span.ToArray()),
        _ => v,
      };
    }
  }
}
