using ZoneTree.Sql.Parsing;

namespace ZoneTree.Sql.UnitTests.Parsing;

public sealed class ExpressionParserTests
{
  [Test]
  public void TokenBufferGrowsWithTokenCountEvenWhenOneLiteralIsLarge()
  {
    var sql = "SELECT '" + new string('a', 1 << 20) + "'";
    var tokens = Lexer.Tokenize(sql);
    Assert.That(tokens, Has.Count.EqualTo(3));
    Assert.That(tokens.Capacity, Is.LessThanOrEqualTo(Lexer.ReusableTokenCapacity));
    Assert.That(tokens[1].End, Is.EqualTo(sql.Length));

    var many = "SELECT " + string.Join(",", Enumerable.Repeat("1", 1024));
    Assert.That(Lexer.Tokenize(many, tokens), Has.Count.EqualTo(2049));
    Assert.That(tokens[^1].Kind, Is.EqualTo(TokenKind.End));
  }

  [Test]
  public void SingleTokenListItemsPreserveNamesParametersAndOperators()
  {
    const string sql = "INSERT INTO t VALUES (?, :p, NULL, col, [NULL], TRUE, FALSE, :p + ?, t.col, NOT FALSE, :p)";
    var row = P.One<InsertStatement>(sql).Values[0];
    Assert.That(row.Select(ExprPrinter.Print), Is.EqualTo(new[]
    {
      "?#1", ":p#2", "NULL", "col", "NULL", "TRUE", "FALSE", "(:p#2 + ?#3)", "t.col", "(NOT FALSE)", ":p#2",
    }));
    Assert.That(row[2], Is.TypeOf<LiteralExpr>());
    Assert.That(row[4], Is.TypeOf<ColumnExpr>());
    Assert.That(sql[row[4].Start..row[4].End], Is.EqualTo("[NULL]"));
  }

  [TestCase("")]
  [TestCase("plain text")]
  [TestCase("''")]
  [TestCase("'café''東京'🐈'")]
  public void Utf8LiteralMatchesParsedText(string text)
  {
    var sql = "'" + text.Replace("'", "''") + "'";
    var token = Lexer.Tokenize(sql)[0];
    var bytes = Lexer.UnquoteStringUtf8(sql.AsSpan(token.Start + 1, token.Length - 2));
    Assert.That(bytes, Is.EqualTo(System.Text.Encoding.UTF8.GetBytes(text)));
  }

  [TestCase("1 + 2 * 3", "(1 + (2 * 3))")]
  [TestCase("1 * 2 + 3", "((1 * 2) + 3)")]
  [TestCase("1 - 2 - 3", "((1 - 2) - 3)")]
  [TestCase("a OR b AND c", "(a OR (b AND c))")]
  [TestCase("a AND b OR c AND d", "((a AND b) OR (c AND d))")]
  [TestCase("NOT a = b", "(NOT (a = b))")]
  [TestCase("NOT a AND b", "((NOT a) AND b)")]
  [TestCase("a = b AND c < d", "((a = b) AND (c < d))")]
  [TestCase("a < b = c", "((a < b) = c)")]
  [TestCase("a = b = c", "((a = b) = c)")]
  [TestCase("a & b + c", "(a & (b + c))")]
  [TestCase("a << 1 < b", "((a << 1) < b)")]
  [TestCase("a | b & c", "((a | b) & c)")]
  [TestCase("a || b * c", "((a || b) * c)")]
  [TestCase("a || b COLLATE nocase", "(a || (b COLLATE nocase))")]
  [TestCase("-a COLLATE nocase", "((-a) COLLATE nocase)")]
  [TestCase("- - a", "(-(-a))")]
  [TestCase("~a + 1", "((~a) + 1)")]
  [TestCase("+a", "(+a)")]
  [TestCase("a -> '$.x' ->> 'y'", "((a -> '$.x') ->> 'y')")]
  [TestCase("a == b", "(a = b)")]
  [TestCase("a != b", "(a <> b)")]
  [TestCase("a <> b", "(a <> b)")]
  [TestCase("a >= b", "(a >= b)")]
  [TestCase("a <= b", "(a <= b)")]
  [TestCase("a >> b", "(a >> b)")]
  [TestCase("a % b / c", "((a % b) / c)")]
  [TestCase("a IS b", "(a IS b)")]
  [TestCase("a IS NOT b", "(a IS NOT b)")]
  [TestCase("a IS NULL", "(a IS NULL)")]
  [TestCase("a IS NOT NULL", "(a IS NOT NULL)")]
  [TestCase("a ISNULL", "(a IS NULL)")]
  [TestCase("a NOTNULL", "(a IS NOT NULL)")]
  [TestCase("a NOT NULL", "(a IS NOT NULL)")]
  [TestCase("a IS DISTINCT FROM b", "(a IS NOT b)")]
  [TestCase("a IS NOT DISTINCT FROM b", "(a IS b)")]
  [TestCase("a BETWEEN 1 AND 2", "(a BETWEEN 1 AND 2)")]
  [TestCase("a NOT BETWEEN 1 AND 2 AND c", "((a NOT BETWEEN 1 AND 2) AND c)")]
  [TestCase("a BETWEEN b + 1 AND c * 2", "(a BETWEEN (b + 1) AND (c * 2))")]
  [TestCase("a IN (1, 2, 3)", "(a IN (1, 2, 3))")]
  [TestCase("a NOT IN (1)", "(a NOT IN (1))")]
  [TestCase("a IN ()", "(a IN ())")]
  [TestCase("a IN (SELECT x FROM t)", "(a IN (subquery))")]
  [TestCase("a IN t", "(a IN t)")]
  [TestCase("a IN main.t", "(a IN main.t)")]
  [TestCase("a LIKE 'x%'", "(a LIKE 'x%')")]
  [TestCase("a NOT LIKE 'x%' ESCAPE '!'", "(a NOT LIKE 'x%' ESCAPE '!')")]
  [TestCase("a GLOB 'x*'", "(a GLOB 'x*')")]
  [TestCase("a NOT GLOB 'x*'", "(a NOT GLOB 'x*')")]
  [TestCase("a REGEXP 'x'", "(a REGEXP 'x')")]
  [TestCase("a MATCH 'x'", "(a MATCH 'x')")]
  [TestCase("a LIKE b < c", "(a LIKE (b < c))")]
  [TestCase("a = 1 OR b LIKE 'x' AND c IS NULL", "((a = 1) OR ((b LIKE 'x') AND (c IS NULL)))")]
  [TestCase("x = NOT y", "(x = (NOT y))")]
  [TestCase("(a + b) * c", "((a + b) * c)")]
  [TestCase("(a, b) = (1, 2)", "((a, b) = (1, 2))")]
  [TestCase("t.a + s.t.b", "(t.a + s.t.b)")]
  [TestCase("CAST(a AS INTEGER)", "CAST(a AS INTEGER)")]
  [TestCase("CAST(a AS DOUBLE PRECISION)", "CAST(a AS DOUBLE PRECISION)")]
  [TestCase("CASE WHEN a THEN 1 ELSE 2 END", "CASE WHEN a THEN 1 ELSE 2 END")]
  [TestCase("CASE a WHEN 1 THEN 'x' WHEN 2 THEN 'y' END", "CASE a WHEN 1 THEN 'x' WHEN 2 THEN 'y' END")]
  [TestCase("EXISTS (SELECT 1)", "EXISTS(subquery)")]
  [TestCase("NOT EXISTS (SELECT 1)", "NOT EXISTS(subquery)")]
  [TestCase("(SELECT 1) + 1", "((subquery) + 1)")]
  [TestCase("count(*)", "count(*)")]
  [TestCase("count(DISTINCT a)", "count(DISTINCT a)")]
  [TestCase("coalesce(a, b, 1)", "coalesce(a, b, 1)")]
  [TestCase("random()", "random()")]
  [TestCase("replace(a, 'x', 'y')", "replace(a, 'x', 'y')")]
  [TestCase("like(a, b)", "like(a, b)")]
  [TestCase("glob(a, b)", "glob(a, b)")]
  [TestCase("NULL", "NULL")]
  [TestCase("TRUE AND FALSE", "(TRUE AND FALSE)")]
  [TestCase("CURRENT_TIMESTAMP", "CURRENTTIMESTAMP")]
  [TestCase("-9223372036854775808", "-9223372036854775808")]
  [TestCase("9223372036854775808", "r9.223372036854776E+18")]
  [TestCase("0x10", "16")]
  [TestCase("0xFFFFFFFFFFFFFFFF", "-1")]
  [TestCase("1.5e3", "r1500")]
  [TestCase(".5", "r0.5")]
  [TestCase("1.", "r1")]
  [TestCase("X'0aFF'", "X'0AFF'")]
  [TestCase("'it''s'", "'it's'")]
  public void Precedence(string expression, string expected)
  {
    Assert.That(P.Print(expression), Is.EqualTo(expected));
  }

  [Test]
  public void ParameterNumbering()
  {
    var core = P.Core("SELECT ?, ?, ?5, ?, :a, @b, :a, $c, ?2");
    var printed = core.Columns.Select(c => ExprPrinter.Print(c.Expression)).ToArray();
    Assert.That(printed, Is.EqualTo(new[] { "?#1", "?#2", "?#5", "?#6", ":a#7", "@b#8", ":a#7", "$c#9", "?#2" }));
  }

  [Test]
  public void ParameterNumberingSpansTheScript()
  {
    var statements = SqlParser.Parse("SELECT ?; SELECT ?, :x; SELECT :x");
    var last = (SelectCore)((SelectStatement)statements[2]).Query.Body;
    Assert.That(((ParameterExpr)last.Columns[0].Expression).Index, Is.EqualTo(3));
  }

  [Test]
  public void ParameterNumberOutOfRange()
  {
    var e = P.Fails("SELECT ?0");
    Assert.That(e.Message, Does.Contain("?1 and ?32766"));
  }

  /// <summary>
  /// A text numbers at most 32,766 parameters, as SQLite does: ? and names past them are too many, which the
  /// slots a statement keeps for its parameters would otherwise grow with.
  /// </summary>
  [Test]
  public void ParametersPastTheLargestNumberAreTooMany()
  {
    Assert.That(SqlParser.Parse("SELECT " + string.Join(", ", Enumerable.Repeat("?", 32766))), Has.Count.EqualTo(1));
    Assert.That(P.Fails("SELECT ?32766, ?").Message, Does.StartWith("too many SQL variables"));
    Assert.That(P.Fails("SELECT " + string.Join(", ", Enumerable.Repeat("?", 32767))).Message, Does.StartWith("too many SQL variables"));
    Assert.That(P.Fails("SELECT " + string.Join(", ", Enumerable.Range(0, 32767).Select(i => ":p" + i))).Message, Does.StartWith("too many SQL variables"));
    Assert.That(P.Fails("SELECT ?32766; SELECT :a").Message, Does.StartWith("too many SQL variables"));
  }

  [Test]
  public void FunctionWithOrderByFilterAndWindow()
  {
    var f = (FunctionExpr)P.Expr("group_concat(a, ',' ORDER BY b DESC) FILTER (WHERE a > 1) OVER (PARTITION BY c ORDER BY d ROWS BETWEEN 1 PRECEDING AND CURRENT ROW EXCLUDE TIES)");
    Assert.That(f.Name, Is.EqualTo("group_concat"));
    Assert.That(f.Arguments, Has.Count.EqualTo(2));
    Assert.That(f.OrderBy, Has.Count.EqualTo(1));
    Assert.That(f.OrderBy[0].Descending, Is.True);
    Assert.That(ExprPrinter.Print(f.Filter), Is.EqualTo("(a > 1)"));
    Assert.That(f.Over.PartitionBy, Has.Count.EqualTo(1));
    Assert.That(f.Over.OrderBy, Has.Count.EqualTo(1));
    Assert.That(f.Over.Frame.Unit, Is.EqualTo(FrameUnit.Rows));
    Assert.That(f.Over.Frame.StartBound.Kind, Is.EqualTo(FrameBoundKind.Preceding));
    Assert.That(ExprPrinter.Print(f.Over.Frame.StartBound.Offset), Is.EqualTo("1"));
    Assert.That(f.Over.Frame.EndBound.Kind, Is.EqualTo(FrameBoundKind.CurrentRow));
    Assert.That(f.Over.Frame.Exclude, Is.EqualTo(FrameExclude.Ties));
  }

  [Test]
  public void WindowFrames()
  {
    var f = (FunctionExpr)P.Expr("sum(x) OVER (w RANGE UNBOUNDED PRECEDING)");
    Assert.That(f.Over.BaseName, Is.EqualTo("w"));
    Assert.That(f.Over.Frame.Unit, Is.EqualTo(FrameUnit.Range));
    Assert.That(f.Over.Frame.StartBound.Kind, Is.EqualTo(FrameBoundKind.UnboundedPreceding));
    Assert.That(f.Over.Frame.EndBound, Is.Null);

    f = (FunctionExpr)P.Expr("sum(x) OVER (GROUPS BETWEEN CURRENT ROW AND UNBOUNDED FOLLOWING EXCLUDE NO OTHERS)");
    Assert.That(f.Over.Frame.Unit, Is.EqualTo(FrameUnit.Groups));
    Assert.That(f.Over.Frame.EndBound.Kind, Is.EqualTo(FrameBoundKind.UnboundedFollowing));
    Assert.That(f.Over.Frame.Exclude, Is.EqualTo(FrameExclude.NoOthers));

    f = (FunctionExpr)P.Expr("sum(x) OVER (ORDER BY y ROWS BETWEEN 2 PRECEDING AND 3 FOLLOWING EXCLUDE CURRENT ROW)");
    Assert.That(f.Over.Frame.EndBound.Kind, Is.EqualTo(FrameBoundKind.Following));
    Assert.That(f.Over.Frame.Exclude, Is.EqualTo(FrameExclude.CurrentRow));

    f = (FunctionExpr)P.Expr("row_number() OVER win");
    Assert.That(f.OverName, Is.EqualTo("win"));
    Assert.That(f.Arguments, Is.Empty);

    f = (FunctionExpr)P.Expr("rank() OVER ()");
    Assert.That(f.Over, Is.Not.Null);
    Assert.That(f.Over.OrderBy, Is.Null);
  }

  [Test]
  public void RaiseInTriggerBody()
  {
    Assert.That(P.Print("RAISE(IGNORE)"), Is.EqualTo("RAISE(Ignore)"));
    Assert.That(P.Print("RAISE(ABORT, 'bad')"), Is.EqualTo("RAISE(Abort, 'bad')"));
  }

  [Test]
  public void QuotedIdentifiers()
  {
    var core = P.Core("SELECT \"a\"\"b\", [c d], `e``f`, \"select\"");
    var names = core.Columns.Select(c => ((ColumnExpr)c.Expression).Column).ToArray();
    Assert.That(names, Is.EqualTo(new[] { "a\"b", "c d", "e`f", "select" }));
  }

  [Test]
  public void CollateIsKeptInsideTheExpression()
  {
    var c = (CollateExpr)P.Expr("name COLLATE \"NOCASE\"");
    Assert.That(c.Collation, Is.EqualTo("NOCASE"));
  }

  [Test]
  public void ExpressionSpans()
  {
    const string sql = "SELECT a + b * 2 FROM t";
    var e = P.Core(sql).Columns[0].Expression;
    Assert.That(sql[e.Start..e.End], Is.EqualTo("a + b * 2"));
    var right = ((BinaryExpr)e).Right;
    Assert.That(sql[right.Start..right.End], Is.EqualTo("b * 2"));
  }

  [Test]
  public void NumbersAndLiterals()
  {
    var lit = (LiteralExpr)P.Expr("12345678901");
    Assert.That(lit.Kind, Is.EqualTo(LiteralKind.Integer));
    Assert.That(lit.Integer, Is.EqualTo(12345678901L));
    Assert.That(lit.Text, Is.EqualTo("12345678901"));
    lit = (LiteralExpr)P.Expr("1e-3");
    Assert.That(lit.Kind, Is.EqualTo(LiteralKind.Real));
    Assert.That(lit.Real, Is.EqualTo(0.001));
    lit = (LiteralExpr)P.Expr("''");
    Assert.That(lit.Kind, Is.EqualTo(LiteralKind.String));
    Assert.That(lit.Text, Is.EqualTo(""));
    lit = (LiteralExpr)P.Expr("x''");
    Assert.That(lit.Blob, Is.Empty);
    Assert.That(P.Fails("SELECT 0x11112222333344445").Message, Does.Contain("hex literal too big"));
  }
}
