namespace ZoneTree.Sql.Parsing;

/// <summary>
/// Walks expression trees: for DDL to check and rewrite stored expressions. Subqueries
/// are leaves: the walk does not enter their queries.
/// </summary>
internal static class SqlNodes
{
  public static void CheckKeyModifiers(IndexedColumn column)
  {
    if (column.MisplacedAutoIncrement)
      throw ZoneTreeSqlException.Error("AUTOINCREMENT is only allowed on an INTEGER PRIMARY KEY");
    // Key encoding fixes NULL placement by direction. Explicit placement
    // belongs to ORDER BY and cannot be preserved in a key definition.
    if (column.Nulls != NullsOrder.Default)
      throw ZoneTreeSqlException.Error(column.Nulls == NullsOrder.First
          ? "unsupported use of NULLS FIRST" : "unsupported use of NULLS LAST");
  }

  /// <summary>Stored row expressions have no query or parameter context.</summary>
  public static void RequireRowLocal(Expr expr, string context)
  {
    foreach (var e in Descendants(expr))
    {
      switch (e)
      {
        case ParameterExpr:
          throw ZoneTreeSqlException.Error($"parameters prohibited in {context}");
        case SubqueryExpr or ExistsExpr or InExpr { Subquery: not null } or InExpr { Table: not null }:
          throw ZoneTreeSqlException.Error($"subqueries prohibited in {context}");
      }
    }
  }

  /// <summary>The direct child expressions of an expression.</summary>
  public static IEnumerable<Expr> Children(SqlNode node)
  {
    switch (node)
    {
      case UnaryExpr u:
        yield return u.Operand;
        break;
      case BinaryExpr b:
        yield return b.Left;
        yield return b.Right;
        break;
      case BetweenExpr b:
        yield return b.Operand;
        yield return b.Low;
        yield return b.High;
        break;
      case InExpr i:
        yield return i.Operand;
        foreach (var v in i.Values ?? [])
          yield return v;
        break;
      case LikeExpr l:
        yield return l.Operand;
        yield return l.Pattern;
        if (l.Escape != null)
          yield return l.Escape;
        break;
      case IsNullExpr n:
        yield return n.Operand;
        break;
      case CaseExpr c:
        if (c.Operand != null)
          yield return c.Operand;
        foreach (var (when, then) in c.Branches)
        {
          yield return when;
          yield return then;
        }
        if (c.Else != null)
          yield return c.Else;
        break;
      case CastExpr c:
        yield return c.Operand;
        break;
      case CollateExpr c:
        yield return c.Operand;
        break;
      case FunctionExpr f:
        foreach (var a in f.Arguments)
          yield return a;
        foreach (var o in f.OrderBy ?? [])
          yield return o.Expression;
        if (f.Filter != null)
          yield return f.Filter;
        break;
      case RowValueExpr r:
        foreach (var item in r.Items)
          yield return item;
        break;
      case RaiseExpr r:
        if (r.Message != null)
          yield return r.Message;
        break;
    }
  }

  /// <summary>An expression and all its descendants, depth first.</summary>
  public static IEnumerable<Expr> Descendants(Expr expr)
  {
    if (expr == null)
      yield break;
    var stack = new Stack<Expr>();
    stack.Push(expr);
    while (stack.Count > 0)
    {
      var e = stack.Pop();
      yield return e;
      foreach (var child in Children(e))
      {
        if (child != null)
          stack.Push(child);
      }
    }
  }
}
