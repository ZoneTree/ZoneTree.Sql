using System.Globalization;
using System.Text;
using ZoneTree.Sql.Parsing;

namespace ZoneTree.Sql.UnitTests.Parsing;

/// <summary>
/// Renders expressions fully parenthesized, so precedence tests compare text.
/// </summary>
static class ExprPrinter
{
  public static string Print(Expr e)
  {
    switch (e)
    {
      case LiteralExpr l:
        return l.Kind switch
        {
          LiteralKind.Null => "NULL",
          LiteralKind.Integer => l.Integer.ToString(CultureInfo.InvariantCulture),
          LiteralKind.Real => "r" + l.Real.ToString("R", CultureInfo.InvariantCulture),
          LiteralKind.String => "'" + l.Text + "'",
          LiteralKind.Blob => "X'" + Convert.ToHexString(l.Blob) + "'",
          LiteralKind.True => "TRUE",
          LiteralKind.False => "FALSE",
          _ => l.Kind.ToString().ToUpperInvariant(),
        };
      case ColumnExpr c:
        return (c.Schema != null ? c.Schema + "." : "") + (c.Table != null ? c.Table + "." : "") + c.Column;
      case ParameterExpr p:
        return (p.Name ?? "?") + "#" + p.Index;
      case UnaryExpr u:
        return "(" + u.Operator switch
        {
          UnaryOperator.Negate => "-",
          UnaryOperator.Plus => "+",
          UnaryOperator.Not => "NOT ",
          _ => "~",
        } + Print(u.Operand) + ")";
      case BinaryExpr b:
        return "(" + Print(b.Left) + " " + Op(b.Operator) + " " + Print(b.Right) + ")";
      case BetweenExpr bt:
        return "(" + Print(bt.Operand) + (bt.Not ? " NOT" : "") + " BETWEEN " + Print(bt.Low) + " AND " + Print(bt.High) + ")";
      case InExpr i:
        {
          var target = i.Values != null ? "(" + string.Join(", ", i.Values.Select(Print)) + ")"
              : i.Subquery != null ? "(subquery)" : i.Table.ToString();
          return "(" + Print(i.Operand) + (i.Not ? " NOT" : "") + " IN " + target + ")";
        }
      case LikeExpr k:
        return "(" + Print(k.Operand) + (k.Not ? " NOT " : " ") + k.Kind.ToString().ToUpperInvariant() + " " + Print(k.Pattern) +
            (k.Escape != null ? " ESCAPE " + Print(k.Escape) : "") + ")";
      case IsNullExpr n:
        return "(" + Print(n.Operand) + (n.Not ? " IS NOT NULL" : " IS NULL") + ")";
      case CollateExpr co:
        return "(" + Print(co.Operand) + " COLLATE " + co.Collation + ")";
      case CastExpr ca:
        return "CAST(" + Print(ca.Operand) + " AS " + ca.Type.Name + ")";
      case CaseExpr cs:
        {
          var sb = new StringBuilder("CASE");
          if (cs.Operand != null)
            sb.Append(' ').Append(Print(cs.Operand));
          foreach (var (when, then) in cs.Branches)
            sb.Append(" WHEN ").Append(Print(when)).Append(" THEN ").Append(Print(then));
          if (cs.Else != null)
            sb.Append(" ELSE ").Append(Print(cs.Else));
          return sb.Append(" END").ToString();
        }
      case FunctionExpr f:
        {
          var args = f.Star ? "*" : (f.Distinct ? "DISTINCT " : "") + string.Join(", ", f.Arguments.Select(Print));
          return f.Name + "(" + args + ")";
        }
      case ExistsExpr ex:
        return (ex.Not ? "NOT " : "") + "EXISTS(subquery)";
      case SubqueryExpr:
        return "(subquery)";
      case RowValueExpr r:
        return "(" + string.Join(", ", r.Items.Select(Print)) + ")";
      case RaiseExpr ra:
        return "RAISE(" + ra.Action + (ra.Message != null ? ", " + Print(ra.Message) : "") + ")";
      default:
        return e.GetType().Name;
    }
  }

  static string Op(BinaryOperator op) => op switch
  {
    BinaryOperator.Add => "+",
    BinaryOperator.Subtract => "-",
    BinaryOperator.Multiply => "*",
    BinaryOperator.Divide => "/",
    BinaryOperator.Modulo => "%",
    BinaryOperator.Concat => "||",
    BinaryOperator.Equal => "=",
    BinaryOperator.NotEqual => "<>",
    BinaryOperator.Less => "<",
    BinaryOperator.LessOrEqual => "<=",
    BinaryOperator.Greater => ">",
    BinaryOperator.GreaterOrEqual => ">=",
    BinaryOperator.And => "AND",
    BinaryOperator.Or => "OR",
    BinaryOperator.BitwiseAnd => "&",
    BinaryOperator.BitwiseOr => "|",
    BinaryOperator.ShiftLeft => "<<",
    BinaryOperator.ShiftRight => ">>",
    BinaryOperator.Is => "IS",
    BinaryOperator.IsNot => "IS NOT",
    BinaryOperator.JsonExtract => "->",
    BinaryOperator.JsonExtractText => "->>",
    _ => op.ToString(),
  };
}

static class P
{
  public static T One<T>(string sql) where T : Statement => (T)SqlParser.ParseOne(sql);

  public static SelectQuery Query(string sql) => One<SelectStatement>(sql).Query;

  public static SelectCore Core(string sql) => (SelectCore)Query(sql).Body;

  public static Expr Expr(string expression) => Core("SELECT " + expression).Columns[0].Expression;

  public static string Print(string expression) => ExprPrinter.Print(Expr(expression));

  public static SqlSyntaxException Fails(string sql) => Assert.Throws<SqlSyntaxException>(() => SqlParser.Parse(sql));
}
