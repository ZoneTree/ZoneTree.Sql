using ZoneTree.Sql.Parsing;

namespace ZoneTree.Sql.UnitTests.Parsing;

public sealed class QueryParserTests
{
  [Test]
  public void SimpleSelect()
  {
    var core = P.Core("SELECT a, b AS x, c y, d 'z', * , t.* FROM t WHERE a > 1");
    Assert.That(core.Columns, Has.Count.EqualTo(6));
    Assert.That(core.Columns[1].Alias, Is.EqualTo("x"));
    Assert.That(core.Columns[2].Alias, Is.EqualTo("y"));
    Assert.That(core.Columns[3].Alias, Is.EqualTo("z"));
    Assert.That(core.Columns[4].IsStar, Is.True);
    Assert.That(core.Columns[4].StarTable, Is.Null);
    Assert.That(core.Columns[5].IsStar, Is.True);
    Assert.That(core.Columns[5].StarTable, Is.EqualTo("t"));
    Assert.That(((TableReference)core.From).Name.Name, Is.EqualTo("t"));
    Assert.That(ExprPrinter.Print(core.Where), Is.EqualTo("(a > 1)"));
  }

  [Test]
  public void SelectWithoutFrom()
  {
    var core = P.Core("SELECT 1");
    Assert.That(core.From, Is.Null);
    Assert.That(core.Columns, Has.Count.EqualTo(1));
  }

  [Test]
  public void DistinctGroupByHavingOrderLimit()
  {
    var query = P.Query("SELECT DISTINCT a, count(*) FROM t GROUP BY a, b HAVING count(*) > 1 ORDER BY a DESC NULLS LAST, 2 ASC NULLS FIRST, b LIMIT 10 OFFSET 5");
    var core = (SelectCore)query.Body;
    Assert.That(core.Distinct, Is.True);
    Assert.That(core.GroupBy, Has.Count.EqualTo(2));
    Assert.That(ExprPrinter.Print(core.Having), Is.EqualTo("(count(*) > 1)"));
    Assert.That(query.OrderBy, Has.Count.EqualTo(3));
    Assert.That(query.OrderBy[0].Descending, Is.True);
    Assert.That(query.OrderBy[0].Nulls, Is.EqualTo(NullsOrder.Last));
    Assert.That(query.OrderBy[1].Descending, Is.False);
    Assert.That(query.OrderBy[1].Nulls, Is.EqualTo(NullsOrder.First));
    Assert.That(query.OrderBy[2].Nulls, Is.EqualTo(NullsOrder.Default));
    Assert.That(ExprPrinter.Print(query.Limit), Is.EqualTo("10"));
    Assert.That(ExprPrinter.Print(query.Offset), Is.EqualTo("5"));
  }

  [Test]
  public void LimitCommaForm()
  {
    var query = P.Query("SELECT a FROM t LIMIT 5, 10");
    Assert.That(ExprPrinter.Print(query.Limit), Is.EqualTo("10"));
    Assert.That(ExprPrinter.Print(query.Offset), Is.EqualTo("5"));
  }

  [Test]
  public void HavingWithoutGroupByAndSelectAll()
  {
    var core = P.Core("SELECT ALL count(*) FROM t HAVING count(*) > 0");
    Assert.That(core.Distinct, Is.False);
    Assert.That(core.GroupBy, Is.Null);
    Assert.That(core.Having, Is.Not.Null);
  }

  [Test]
  public void CompoundIsLeftAssociativeAndOrderAppliesToWhole()
  {
    var query = P.Query("SELECT 1 UNION ALL SELECT 2 EXCEPT SELECT 3 INTERSECT VALUES (4) ORDER BY 1 LIMIT 2");
    var top = (CompoundBody)query.Body;
    Assert.That(top.Operator, Is.EqualTo(CompoundOperator.Intersect));
    Assert.That(top.Right, Is.TypeOf<ValuesBody>());
    var middle = (CompoundBody)top.Left;
    Assert.That(middle.Operator, Is.EqualTo(CompoundOperator.Except));
    var bottom = (CompoundBody)middle.Left;
    Assert.That(bottom.Operator, Is.EqualTo(CompoundOperator.UnionAll));
    Assert.That(query.OrderBy, Has.Count.EqualTo(1));
    Assert.That(query.Limit, Is.Not.Null);
    Assert.That(P.Query("SELECT 1 UNION SELECT 2").Body, Is.TypeOf<CompoundBody>().With.Property("Operator").EqualTo(CompoundOperator.Union));
  }

  [Test]
  public void ValuesStatement()
  {
    var values = (ValuesBody)P.Query("VALUES (1, 'a'), (2, 'b')").Body;
    Assert.That(values.Rows, Has.Count.EqualTo(2));
    Assert.That(values.Rows[1], Has.Count.EqualTo(2));
  }

  [Test]
  public void WithRecursiveAndMaterialized()
  {
    var query = P.Query("WITH RECURSIVE cnt(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM cnt WHERE x < 10), m AS MATERIALIZED (SELECT 2), n AS NOT MATERIALIZED (SELECT 3) SELECT x FROM cnt");
    Assert.That(query.With.Recursive, Is.True);
    Assert.That(query.With.Tables, Has.Count.EqualTo(3));
    Assert.That(query.With.Tables[0].Name, Is.EqualTo("cnt"));
    Assert.That(query.With.Tables[0].Columns, Is.EqualTo(new[] { "x" }));
    Assert.That(query.With.Tables[0].Materialized, Is.Null);
    Assert.That(query.With.Tables[1].Materialized, Is.True);
    Assert.That(query.With.Tables[2].Materialized, Is.False);
    Assert.That(query.With.Tables[0].Query.Body, Is.TypeOf<CompoundBody>());
  }

  [Test]
  public void WithNamedRecursiveIsATable()
  {
    var query = P.Query("WITH recursive AS (SELECT 1) SELECT * FROM recursive");
    Assert.That(query.With.Recursive, Is.False);
    Assert.That(query.With.Tables[0].Name, Is.EqualTo("recursive"));
  }

  [Test]
  public void Joins()
  {
    var core = P.Core("SELECT * FROM a JOIN b ON a.id = b.id LEFT JOIN c USING (id, x) LEFT OUTER JOIN d ON 1 RIGHT JOIN e ON 1 FULL OUTER JOIN f ON 1 CROSS JOIN g INNER JOIN h ON 1 NATURAL JOIN i NATURAL LEFT JOIN j, k");
    var kinds = new List<(JoinKind, bool)>();
    var source = core.From;
    while (source is JoinSource join)
    {
      kinds.Add((join.Kind, join.Natural));
      source = join.Left;
    }
    kinds.Reverse();
    Assert.That(kinds, Is.EqualTo(new[]
    {
      (JoinKind.Inner, false),
      (JoinKind.Left, false),
      (JoinKind.Left, false),
      (JoinKind.Right, false),
      (JoinKind.Full, false),
      (JoinKind.Cross, false),
      (JoinKind.Inner, false),
      (JoinKind.Inner, true),
      (JoinKind.Left, true),
      (JoinKind.Cross, false),
    }));
    var top = (JoinSource)core.From;
    Assert.That(((TableReference)top.Right).Name.Name, Is.EqualTo("k"));
    var usingJoin = (JoinSource)((JoinSource)((JoinSource)((JoinSource)((JoinSource)((JoinSource)((JoinSource)((JoinSource)top.Left).Left).Left).Left).Left).Left).Left).Left;
    Assert.That(usingJoin.Using, Is.EqualTo(new[] { "id", "x" }));
  }

  [Test]
  public void TableSources()
  {
    var core = P.Core("SELECT * FROM main.t AS a, u b, (SELECT 1) s, (SELECT 2) AS s2, generate_series(1, 10) AS g, json_each('[1]'), v INDEXED BY ix, w NOT INDEXED, (x JOIN y ON 1), (p JOIN q) pq");
    var sources = new List<TableSource>();
    var s = core.From;
    while (s is JoinSource join && join.Kind == JoinKind.Cross && !join.Natural && join.On == null)
    {
      sources.Add(join.Right);
      s = join.Left;
    }
    sources.Add(s);
    sources.Reverse();
    Assert.That(sources, Has.Count.EqualTo(10));
    var t = (TableReference)sources[0];
    Assert.That(t.Name.Schema, Is.EqualTo("main"));
    Assert.That(t.Alias, Is.EqualTo("a"));
    Assert.That(((TableReference)sources[1]).Alias, Is.EqualTo("b"));
    Assert.That(((SubqueryReference)sources[2]).Alias, Is.EqualTo("s"));
    Assert.That(((SubqueryReference)sources[3]).Alias, Is.EqualTo("s2"));
    var g = (TableFunctionReference)sources[4];
    Assert.That(g.Name.Name, Is.EqualTo("generate_series"));
    Assert.That(g.Arguments, Has.Count.EqualTo(2));
    Assert.That(g.Alias, Is.EqualTo("g"));
    Assert.That(((TableFunctionReference)sources[5]).Alias, Is.Null);
    Assert.That(((TableReference)sources[6]).IndexedBy, Is.EqualTo("ix"));
    Assert.That(((TableReference)sources[7]).NotIndexed, Is.True);
    Assert.That(sources[8], Is.TypeOf<JoinSource>());
    Assert.That(((SubqueryReference)sources[9]).Alias, Is.EqualTo("pq"));
  }

  [Test]
  public void WindowClause()
  {
    var core = P.Core("SELECT sum(x) OVER w FROM t WINDOW w AS (PARTITION BY y), v AS (w ORDER BY z)");
    Assert.That(core.Windows, Has.Count.EqualTo(2));
    Assert.That(core.Windows[0].Name, Is.EqualTo("w"));
    Assert.That(core.Windows[0].Spec.PartitionBy, Has.Count.EqualTo(1));
    Assert.That(core.Windows[1].Spec.BaseName, Is.EqualTo("w"));
    Assert.That(((TableReference)core.From).Alias, Is.Null);
  }

  [Test]
  public void KeywordsAsIdentifiers()
  {
    var core = P.Core("SELECT key, value, type, name, text, date, time, action, count, replace, first, last, filter, row, rows, range, temp, view, window, over, end, begin, if, offset FROM t");
    var names = core.Columns.Select(c => ((ColumnExpr)c.Expression).Column).ToArray();
    Assert.That(names, Has.Length.EqualTo(24));
    Assert.That(names[0], Is.EqualTo("key"));
    Assert.That(names[^1], Is.EqualTo("offset"));
    Assert.That(core.Columns.All(c => c.Alias == null), Is.True);

    var create = P.One<CreateTableStatement>("CREATE TABLE key(value TEXT, type INT, filter INT, \"left\" INT, right INT, replace INT)");
    Assert.That(create.Name.Name, Is.EqualTo("key"));
    Assert.That(create.Columns.Select(c => c.Name), Is.EqualTo(new[] { "value", "type", "filter", "left", "right", "replace" }));

    var aliased = P.Core("SELECT a key FROM t view WHERE view.key = 1");
    Assert.That(aliased.Columns[0].Alias, Is.EqualTo("key"));
    Assert.That(((TableReference)aliased.From).Alias, Is.EqualTo("view"));
  }

  [Test]
  public void ReservedWordsAreNotIdentifiers()
  {
    Assert.That(P.Fails("SELECT select FROM t").Message, Does.Contain("near \"select\""));
    Assert.That(P.Fails("SELECT a FROM where").Message, Does.Contain("near \"where\""));
    Assert.That(P.Fails("SELECT order FROM t").Message, Does.Contain("near \"order\""));
  }

  [Test]
  public void SubqueriesInExpressions()
  {
    var core = P.Core("SELECT (SELECT max(x) FROM u) FROM t WHERE a IN (SELECT b FROM u WHERE u.c = t.c) AND EXISTS (SELECT 1 FROM v)");
    Assert.That(core.Columns[0].Expression, Is.TypeOf<SubqueryExpr>());
    var and = (BinaryExpr)core.Where;
    Assert.That(((InExpr)and.Left).Subquery, Is.Not.Null);
    Assert.That(and.Right, Is.TypeOf<ExistsExpr>());
  }
}
