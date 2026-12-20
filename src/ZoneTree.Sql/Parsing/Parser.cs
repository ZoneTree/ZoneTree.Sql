#pragma warning disable CS1591

using System.Globalization;

namespace ZoneTree.Sql.Parsing;

/// <summary>
/// Parses SQL text in the SQLite dialect into syntax trees.
/// </summary>
public static class SqlParser
{
  // Only token offsets, never SQL text. Each parse borrows the buffer exclusively.
  [ThreadStatic]
  static List<Token> spareTokens;

  /// <summary>
  /// Parses a script of statements separated by semicolons. Empty statements are skipped.
  /// Parameter numbers span the whole script.
  /// </summary>
  public static List<Statement> Parse(string sql)
  {
    var statements = new List<Statement>();
    ParseCore(sql, statements);
    return statements;
  }

  /// <summary>
  /// Parses exactly one statement.
  /// </summary>
  public static Statement ParseOne(string sql) => ParseCore(sql, null);

  static Statement ParseCore(string sql, List<Statement> script)
  {
    if (sql == null) throw new ArgumentNullException(nameof(sql));
    var tokens = spareTokens;
    spareTokens = null;
    tokens = Lexer.Tokenize(sql, tokens);
    try
    {
      var parser = new Parser(sql, tokens);
      if (script != null)
      {
        while (parser.NextStatement() is { } statement)
          script.Add(statement);
        return null;
      }
      return parser.ParseOne();
    }
    finally
    {
      if (tokens.Capacity <= Lexer.ReusableTokenCapacity)
        spareTokens = tokens;
    }
  }
}

/// <summary>
/// A recursive-descent parser over the token list of one script.
/// </summary>
internal sealed class Parser
{
  // The only decimal integer magnitude that fits Int64 exclusively with a minus sign.
  internal const string MinInt64Magnitude = "9223372036854775808";

  readonly string sql;

  readonly List<Token> tokens;

  int position;

  int largestParameter;

  Dictionary<string, int> namedParameters;

  /// <summary>How deeply the construct being parsed nests (<see cref="Enter"/>).</summary>
  int depth;

  public Parser(string sql, List<Token> tokens)
  {
    this.sql = sql;
    this.tokens = tokens;
  }

  // ───────────────────────────── Token helpers ─────────────────────────────

  Token Current => tokens[position];

  Token Peek(int offset)
  {
    var i = position + offset;
    return i < tokens.Count ? tokens[i] : tokens[tokens.Count - 1];
  }

  int PreviousEnd => position == 0 ? 0 : tokens[position - 1].End;

  T Node<T>(T node, int start) where T : SqlNode
  {
    node.Start = start;
    node.End = Math.Max(start, PreviousEnd);
    return node;
  }

  bool Is(Keyword keyword)
  {
    var t = tokens[position];
    return t.Kind == TokenKind.Identifier && t.Keyword == keyword;
  }

  bool PeekIs(int offset, Keyword keyword)
  {
    var t = Peek(offset);
    return t.Kind == TokenKind.Identifier && t.Keyword == keyword;
  }

  bool Accept(Keyword keyword)
  {
    if (!Is(keyword))
      return false;
    ++position;
    return true;
  }

  void Expect(Keyword keyword)
  {
    if (!Accept(keyword))
      throw ErrorNear(Current);
  }

  bool Accept(TokenKind kind)
  {
    if (tokens[position].Kind != kind)
      return false;
    ++position;
    return true;
  }

  void Expect(TokenKind kind)
  {
    if (!Accept(kind))
      throw ErrorNear(Current);
  }

  /// <summary>Whether the current token is the bare word, case-insensitively.</summary>
  bool IsWord(string word) => IsWordAt(0, word);

  bool IsWordAt(int offset, string word)
  {
    var t = Peek(offset);
    return t.Kind == TokenKind.Identifier &&
        sql.AsSpan(t.Start, t.Length).Equals(word.AsSpan(), StringComparison.OrdinalIgnoreCase);
  }

  bool AcceptWord(string word)
  {
    if (!IsWord(word))
      return false;
    ++position;
    return true;
  }

  void ExpectWord(string word)
  {
    if (!AcceptWord(word))
      throw ErrorNear(Current);
  }

  SqlSyntaxException ErrorNear(Token token)
  {
    if (token.Kind == TokenKind.End)
      return SqlErrors.Create(sql, "incomplete input", token.Start);
    return SqlErrors.Create(sql, $"near \"{sql.Substring(token.Start, token.Length)}\": syntax error", token.Start);
  }

  SqlSyntaxException Error(string message, Token token) => SqlErrors.Create(sql, message, token.Start);

  /// <summary>
  /// Enters a nested construct: an expression, a query, or a parenthesized FROM clause. Past
  /// <see cref="SqlDepth.Max"/> levels, or with the thread's stack low, the text is too deep to parse; the caller
  /// leaves with <c>--depth</c>.
  /// </summary>
  void Enter()
  {
    if (++depth > SqlDepth.Max)
      throw SqlErrors.Create(sql, SqlDepth.Message, Current.Start);
    SqlDepth.EnsureStack();
  }

  /// <summary>
  /// Whether a token can be a name: a bare identifier or a keyword that falls back to one,
  /// a quoted identifier, and optionally a string literal or a join keyword.
  /// </summary>
  static bool IsName(in Token token, bool allowString = false, bool allowJoinKeywords = false)
  {
    switch (token.Kind)
    {
      case TokenKind.QuotedIdentifier:
        return true;
      case TokenKind.String:
        return allowString;
      case TokenKind.Identifier:
        return !KeywordTable.IsReserved(token.Keyword) ||
            (allowJoinKeywords && KeywordTable.IsJoinKeyword(token.Keyword));
      default:
        return false;
    }
  }

  string NameOf(in Token token) => token.Kind switch
  {
    TokenKind.QuotedIdentifier => Lexer.UnquoteIdentifier(sql, token),
    TokenKind.String => Lexer.UnquoteString(sql, token),
    _ => sql.Substring(token.Start, token.Length),
  };

  string ParseName(bool allowString = true, bool allowJoinKeywords = false)
  {
    var t = Current;
    if (!IsName(t, allowString, allowJoinKeywords))
      throw ErrorNear(t);
    ++position;
    return NameOf(t);
  }

  ObjectName ParseObjectName()
  {
    var start = Current.Start;
    var first = ParseName(allowJoinKeywords: true);
    if (Accept(TokenKind.Dot))
    {
      var second = ParseName(allowJoinKeywords: true);
      return Node(new ObjectName { Schema = first, Name = second }, start);
    }
    return Node(new ObjectName { Name = first }, start);
  }

  List<string> ParseNameList()
  {
    Expect(TokenKind.LeftParen);
    var names = new List<string>();
    do
      names.Add(ParseName(allowJoinKeywords: true));
    while (Accept(TokenKind.Comma));
    Expect(TokenKind.RightParen);
    return names;
  }

  bool IsQueryStart(int offset) =>
      PeekIs(offset, Keyword.Select) || PeekIs(offset, Keyword.Values) || PeekIs(offset, Keyword.With);

  // ───────────────────────────── Scripts and statements ─────────────────────────────

  public Statement ParseOne()
  {
    var first = NextStatement() ?? throw SqlErrors.Create(sql, "incomplete input", sql.Length);
    if (NextStatement() is { } second)
    {
      // As with Parse, syntax errors anywhere in the script take precedence.
      while (NextStatement() != null) { }
      throw SqlErrors.Create(sql, "expected exactly one statement", second.Start);
    }
    return first;
  }

  // Numbering and names span the script. Only the occurrences belong to one statement.
  List<ParameterExpr> parameters;

  public Statement NextStatement()
  {
    while (Accept(TokenKind.Semicolon)) { }
    if (Current.Kind == TokenKind.End)
      return null;
    var statement = ParseStatement();
    if (parameters != null)
    {
      statement.Parameters = parameters;
      parameters = null;
    }
    if (Current.Kind is not (TokenKind.Semicolon or TokenKind.End))
      throw ErrorNear(Current);
    return statement;
  }

  Statement ParseStatement()
  {
    var t = Current;
    if (t.Kind == TokenKind.Identifier)
    {
      switch (t.Keyword)
      {
        case Keyword.Explain:
          return ParseExplain();
        case Keyword.Select:
        case Keyword.Values:
          {
            var query = ParseSelectQuery();
            return Node(new SelectStatement { Query = query }, t.Start);
          }
        case Keyword.With:
          return ParseWithStatement();
        case Keyword.Insert:
        case Keyword.Replace:
          return ParseInsert(null, t.Start);
        case Keyword.Update:
          return ParseUpdate(null, t.Start);
        case Keyword.Delete:
          return ParseDelete(null, t.Start);
        case Keyword.Create:
          return ParseCreate();
        case Keyword.Drop:
          return ParseDrop();
        case Keyword.Alter:
          return ParseAlter();
        case Keyword.Begin:
          return ParseBegin();
        case Keyword.Commit:
        case Keyword.End:
          return ParseCommit();
        case Keyword.Rollback:
          return ParseRollback();
        case Keyword.Savepoint:
          {
            ++position;
            var name = ParseName();
            return Node(new SavepointStatement { Name = name }, t.Start);
          }
        case Keyword.Release:
          {
            ++position;
            Accept(Keyword.Savepoint);
            var name = ParseName();
            return Node(new ReleaseStatement { Name = name }, t.Start);
          }
        case Keyword.Pragma:
          return ParsePragma();
        case Keyword.Analyze:
          {
            ++position;
            var statement = new AnalyzeStatement();
            if (IsName(Current, allowString: true))
              statement.Name = ParseObjectName();
            return Node(statement, t.Start);
          }
        case Keyword.Vacuum:
          {
            ++position;
            var statement = new VacuumStatement();
            if (IsName(Current))
              ParseName();
            if (Accept(Keyword.Into))
              statement.Into = ParseExpr();
            return Node(statement, t.Start);
          }
        case Keyword.Reindex:
          {
            ++position;
            var statement = new ReindexStatement();
            if (IsName(Current, allowString: true))
              statement.Name = ParseObjectName();
            return Node(statement, t.Start);
          }
        case Keyword.None:
          // The administration statements that start with a word no SQLite statement starts with.
          if (IsWord("GRANT"))
            return ParseGrant();
          if (IsWord("REVOKE"))
            return ParseRevoke();
          if (IsWord("KILL"))
            return ParseKillSession();
          if (IsWord("SHUTDOWN"))
            return ParseShutdown();
          if (IsWord("BACKUP"))
            return ParseBackupDatabase();
          break;
      }
    }
    throw ErrorNear(t);
  }

  Statement ParseExplain()
  {
    var start = Current.Start;
    Expect(Keyword.Explain);
    var explain = new ExplainStatement();
    if (Is(Keyword.Query) && PeekIs(1, Keyword.Plan))
    {
      position += 2;
      explain.QueryPlan = true;
    }
    else if (Is(Keyword.Analyze) && IsDataStatementStart(1))
    {
      ++position;
      explain.Analyze = true;
    }
    var inner = Current;
    explain.Statement = ParseStatement();
    // Only these have a plan: EXPLAIN of any other statement is refused here, before it would run.
    if (explain.Statement is not (SelectStatement or InsertStatement or UpdateStatement or DeleteStatement))
      throw Error($"EXPLAIN shows the plan of a query, an INSERT, an UPDATE or a DELETE: {sql.Substring(inner.Start, inner.Length).ToUpperInvariant()} has none", inner);
    return Node(explain, start);
  }

  bool IsDataStatementStart(int offset) =>
      IsQueryStart(offset) || PeekIs(offset, Keyword.Insert) || PeekIs(offset, Keyword.Replace) ||
      PeekIs(offset, Keyword.Update) || PeekIs(offset, Keyword.Delete);

  Statement ParseWithStatement()
  {
    var start = Current.Start;
    var with = ParseWith();
    var t = Current;
    if (t.Kind == TokenKind.Identifier)
    {
      switch (t.Keyword)
      {
        case Keyword.Select:
        case Keyword.Values:
          {
            var query = ParseSelectQuery(with);
            return Node(new SelectStatement { Query = query }, start);
          }
        case Keyword.Insert:
        case Keyword.Replace:
          return ParseInsert(with, start);
        case Keyword.Update:
          return ParseUpdate(with, start);
        case Keyword.Delete:
          return ParseDelete(with, start);
      }
    }
    throw ErrorNear(t);
  }

  WithClause ParseWith()
  {
    var start = Current.Start;
    Expect(Keyword.With);
    var with = new WithClause();
    if (Is(Keyword.Recursive) && IsName(Peek(1)))
    {
      ++position;
      with.Recursive = true;
    }
    do
    {
      var cteStart = Current.Start;
      var cte = new CommonTableExpression { Name = ParseName() };
      if (Current.Kind == TokenKind.LeftParen)
        cte.Columns = ParseNameList();
      Expect(Keyword.As);
      if (Is(Keyword.Not) && PeekIs(1, Keyword.Materialized))
      {
        position += 2;
        cte.Materialized = false;
      }
      else if (Accept(Keyword.Materialized))
      {
        cte.Materialized = true;
      }
      Expect(TokenKind.LeftParen);
      cte.Query = ParseSelectQuery();
      Expect(TokenKind.RightParen);
      with.Tables.Add(Node(cte, cteStart));
    }
    while (Accept(TokenKind.Comma));
    return Node(with, start);
  }

  // ───────────────────────────── Queries ─────────────────────────────

  SelectQuery ParseSelectQuery(WithClause with = null)
  {
    Enter();
    var start = with?.Start ?? Current.Start;
    if (with == null && Is(Keyword.With))
      with = ParseWith();
    var query = FinishQuery(start, with, ParseSimpleBody());
    --depth;
    return query;
  }

  SelectQuery FinishQuery(int start, WithClause with, QueryBody first)
  {
    var query = new SelectQuery { With = with, Body = ParseCompound(first) };
    if (Is(Keyword.Order))
      query.OrderBy = ParseOrderBy();
    if (Accept(Keyword.Limit))
    {
      ParseLimit(out var limit, out var offset);
      query.Limit = limit;
      query.Offset = offset;
    }
    return Node(query, start);
  }

  /// <summary>Parses what follows LIMIT: x, x OFFSET y, or y, x.</summary>
  void ParseLimit(out Expr limit, out Expr offset)
  {
    var first = ParseExpr();
    if (Accept(Keyword.Offset))
    {
      limit = first;
      offset = ParseExpr();
    }
    else if (Accept(TokenKind.Comma))
    {
      offset = first;
      limit = ParseExpr();
    }
    else
    {
      limit = first;
      offset = null;
    }
  }

  QueryBody ParseCompound(QueryBody left)
  {
    var start = left.Start;
    var outer = depth;
    while (true)
    {
      CompoundOperator op;
      if (Accept(Keyword.Union))
        op = Accept(Keyword.All) ? CompoundOperator.UnionAll : CompoundOperator.Union;
      else if (Accept(Keyword.Intersect))
        op = CompoundOperator.Intersect;
      else if (Accept(Keyword.Except))
        op = CompoundOperator.Except;
      else
      {
        depth = outer;
        return left;
      }
      // Each term nests the terms before it one level deeper.
      Enter();
      var right = ParseSimpleBody();
      left = Node(new CompoundBody { Left = left, Operator = op, Right = right }, start);
    }
  }

  QueryBody ParseSimpleBody()
  {
    if (Is(Keyword.Select))
      return ParseSelectCore();
    if (Is(Keyword.Values))
    {
      var start = Current.Start;
      return Node(new ValuesBody(ParseValueRows()), start);
    }
    throw ErrorNear(Current);
  }

  List<List<Expr>> ParseValueRows()
  {
    Expect(Keyword.Values);
    var rows = new List<List<Expr>>(1);
    do
    {
      Expect(TokenKind.LeftParen);
      rows.Add(ParseExprList());
      Expect(TokenKind.RightParen);
    }
    while (Accept(TokenKind.Comma));
    return rows;
  }

  SelectCore ParseSelectCore()
  {
    var start = Current.Start;
    Expect(Keyword.Select);
    var core = new SelectCore();
    if (Accept(Keyword.Distinct))
      core.Distinct = true;
    else
      Accept(Keyword.All);
    do
      core.Columns.Add(ParseResultColumn());
    while (Accept(TokenKind.Comma));
    if (Accept(Keyword.From))
      core.From = ParseTableSources();
    if (Accept(Keyword.Where))
      core.Where = ParseExpr();
    if (Is(Keyword.Group))
    {
      ++position;
      Expect(Keyword.By);
      core.GroupBy = ParseExprList();
    }
    if (Accept(Keyword.Having))
      core.Having = ParseExpr();
    if (IsWindowClause())
    {
      ++position;
      core.Windows = [];
      do
      {
        var windowStart = Current.Start;
        var name = ParseName();
        Expect(Keyword.As);
        var spec = ParseWindowSpec();
        core.Windows.Add(Node(new NamedWindow { Name = name, Spec = spec }, windowStart));
      }
      while (Accept(TokenKind.Comma));
    }
    return Node(core, start);
  }

  bool IsWindowClause() =>
      Is(Keyword.Window) && IsName(Peek(1)) && PeekIs(2, Keyword.As);

  List<ResultColumn> ParseResultColumns()
  {
    var columns = new List<ResultColumn>();
    do
      columns.Add(ParseResultColumn());
    while (Accept(TokenKind.Comma));
    return columns;
  }

  ResultColumn ParseResultColumn()
  {
    var start = Current.Start;
    if (Accept(TokenKind.Star))
      return Node(new ResultColumn { IsStar = true }, start);
    if (IsName(Current, allowString: true, allowJoinKeywords: true) &&
        Peek(1).Kind == TokenKind.Dot && Peek(2).Kind == TokenKind.Star)
    {
      var table = NameOf(Current);
      position += 3;
      return Node(new ResultColumn { IsStar = true, StarTable = table }, start);
    }
    var column = new ResultColumn { Expression = ParseExpr() };
    if (Accept(Keyword.As))
      column.Alias = ParseName(allowString: true);
    else if (IsName(Current, allowString: true) && !IsWindowClause())
      column.Alias = NameOf(tokens[position++]);
    return Node(column, start);
  }

  TableSource ParseTableSources()
  {
    var start = Current.Start;
    var outer = depth;
    var left = ParseTablePrimary();
    while (true)
    {
      JoinKind kind;
      var natural = false;
      if (Accept(TokenKind.Comma))
      {
        kind = JoinKind.Cross;
      }
      else if (IsJoinStart())
      {
        natural = Accept(Keyword.Natural);
        kind = JoinKind.Inner;
        if (Accept(Keyword.Left))
        {
          Accept(Keyword.Outer);
          kind = JoinKind.Left;
        }
        else if (Accept(Keyword.Right))
        {
          Accept(Keyword.Outer);
          kind = JoinKind.Right;
        }
        else if (Accept(Keyword.Full))
        {
          Accept(Keyword.Outer);
          kind = JoinKind.Full;
        }
        else if (Accept(Keyword.Inner))
        {
          kind = JoinKind.Inner;
        }
        else if (Accept(Keyword.Cross))
        {
          kind = JoinKind.Cross;
        }
        Expect(Keyword.Join);
      }
      else
      {
        depth = outer;
        return left;
      }
      // Each join nests the tables before it one level deeper.
      Enter();
      var right = ParseTablePrimary();
      var join = new JoinSource { Left = left, Right = right, Kind = kind, Natural = natural };
      if (Is(Keyword.On) && !IsOnConflict())
      {
        ++position;
        join.On = ParseExpr();
      }
      else if (Is(Keyword.Using))
      {
        ++position;
        join.Using = ParseNameList();
      }
      left = Node(join, start);
    }
  }

  bool IsJoinStart() =>
      Is(Keyword.Join) || Is(Keyword.Natural) || Is(Keyword.Left) || Is(Keyword.Right) ||
      Is(Keyword.Full) || Is(Keyword.Inner) || Is(Keyword.Cross);

  bool IsOnConflict() => Is(Keyword.On) && PeekIs(1, Keyword.Conflict);

  TableSource ParseTablePrimary()
  {
    var start = Current.Start;
    if (Accept(TokenKind.LeftParen))
    {
      if (IsQueryStart(0))
      {
        var query = ParseSelectQuery();
        Expect(TokenKind.RightParen);
        var subquery = new SubqueryReference { Query = query, Alias = ParseOptionalAlias() };
        return Node(subquery, start);
      }
      Enter();
      var inner = ParseTableSources();
      --depth;
      Expect(TokenKind.RightParen);
      var alias = ParseOptionalAlias();
      if (alias == null)
        return inner;
      // (a JOIN b) AS x: a derived table over the join.
      var core = new SelectCore { From = inner, Start = inner.Start, End = inner.End };
      core.Columns.Add(new ResultColumn { IsStar = true, Start = inner.Start, End = inner.Start });
      var wrapped = new SelectQuery { Body = core, Start = inner.Start, End = inner.End };
      return Node(new SubqueryReference { Query = wrapped, Alias = alias }, start);
    }
    var name = ParseObjectName();
    if (Current.Kind == TokenKind.LeftParen)
    {
      ++position;
      var function = new TableFunctionReference { Name = name };
      if (Current.Kind != TokenKind.RightParen)
        ParseExprList(function.Arguments);
      Expect(TokenKind.RightParen);
      function.Alias = ParseOptionalAlias();
      return Node(function, start);
    }
    var table = new TableReference { Name = name, Alias = ParseOptionalAlias() };
    if (Is(Keyword.Indexed) && PeekIs(1, Keyword.By))
    {
      position += 2;
      table.IndexedBy = ParseName();
    }
    else if (Is(Keyword.Not) && PeekIs(1, Keyword.Indexed))
    {
      position += 2;
      table.NotIndexed = true;
    }
    return Node(table, start);
  }

  string ParseOptionalAlias()
  {
    if (Accept(Keyword.As))
      return ParseName(allowString: true);
    var t = Current;
    if (IsName(t, allowString: true) &&
        !(t.Keyword == Keyword.Indexed && PeekIs(1, Keyword.By)) &&
        !IsWindowClause())
    {
      ++position;
      return NameOf(t);
    }
    return null;
  }

  List<OrderingTerm> ParseOrderBy()
  {
    Expect(Keyword.Order);
    Expect(Keyword.By);
    var terms = new List<OrderingTerm>();
    do
    {
      var start = Current.Start;
      var term = new OrderingTerm { Expression = ParseExpr() };
      if (Accept(Keyword.Desc))
        term.Descending = true;
      else
        Accept(Keyword.Asc);
      term.Nulls = ParseNullsOrder();
      terms.Add(Node(term, start));
    }
    while (Accept(TokenKind.Comma));
    return terms;
  }

  NullsOrder ParseNullsOrder()
  {
    if (!Accept(Keyword.Nulls))
      return NullsOrder.Default;
    if (Accept(Keyword.First))
      return NullsOrder.First;
    Expect(Keyword.Last);
    return NullsOrder.Last;
  }

  List<Expr> ParseExprList(List<Expr> list = null)
  {
    list ??= [];
    do
      list.Add(ParseExpr());
    while (Accept(TokenKind.Comma));
    return list;
  }

  WindowSpec ParseWindowSpec()
  {
    var start = Current.Start;
    Expect(TokenKind.LeftParen);
    var spec = new WindowSpec();
    if (IsName(Current) && !Is(Keyword.Partition) && !IsFrameStart())
      spec.BaseName = ParseName();
    if (Is(Keyword.Partition) && PeekIs(1, Keyword.By))
    {
      position += 2;
      spec.PartitionBy = ParseExprList();
    }
    if (Is(Keyword.Order))
      spec.OrderBy = ParseOrderBy();
    if (IsFrameStart())
      spec.Frame = ParseFrame();
    Expect(TokenKind.RightParen);
    return Node(spec, start);
  }

  bool IsFrameStart() =>
      (Is(Keyword.Rows) || Is(Keyword.Range) || Is(Keyword.Groups)) &&
      Peek(1).Kind != TokenKind.RightParen &&
      !PeekIs(1, Keyword.Partition) && !PeekIs(1, Keyword.Order);

  WindowFrame ParseFrame()
  {
    var start = Current.Start;
    var frame = new WindowFrame();
    if (Accept(Keyword.Rows))
      frame.Unit = FrameUnit.Rows;
    else if (Accept(Keyword.Range))
      frame.Unit = FrameUnit.Range;
    else
    {
      Expect(Keyword.Groups);
      frame.Unit = FrameUnit.Groups;
    }
    if (Accept(Keyword.Between))
    {
      frame.StartBound = ParseFrameBound();
      Expect(Keyword.And);
      frame.EndBound = ParseFrameBound();
    }
    else
    {
      frame.StartBound = ParseFrameBound();
    }
    if (Accept(Keyword.Exclude))
    {
      if (Accept(Keyword.No))
      {
        Expect(Keyword.Others);
        frame.Exclude = FrameExclude.NoOthers;
      }
      else if (Accept(Keyword.Current))
      {
        Expect(Keyword.Row);
        frame.Exclude = FrameExclude.CurrentRow;
      }
      else if (Accept(Keyword.Group))
      {
        frame.Exclude = FrameExclude.Group;
      }
      else
      {
        Expect(Keyword.Ties);
        frame.Exclude = FrameExclude.Ties;
      }
    }
    return Node(frame, start);
  }

  FrameBound ParseFrameBound()
  {
    var start = Current.Start;
    var bound = new FrameBound();
    if (Accept(Keyword.Unbounded))
    {
      if (Accept(Keyword.Preceding))
      {
        bound.Kind = FrameBoundKind.UnboundedPreceding;
      }
      else
      {
        Expect(Keyword.Following);
        bound.Kind = FrameBoundKind.UnboundedFollowing;
      }
    }
    else if (Is(Keyword.Current) && PeekIs(1, Keyword.Row))
    {
      position += 2;
      bound.Kind = FrameBoundKind.CurrentRow;
    }
    else
    {
      bound.Offset = ParseExpr();
      if (Accept(Keyword.Preceding))
      {
        bound.Kind = FrameBoundKind.Preceding;
      }
      else
      {
        Expect(Keyword.Following);
        bound.Kind = FrameBoundKind.Following;
      }
    }
    return Node(bound, start);
  }

  // ───────────────────────────── DML ─────────────────────────────

  ConflictAction ParseConflictAction()
  {
    if (Accept(Keyword.Rollback))
      return ConflictAction.Rollback;
    if (Accept(Keyword.Abort))
      return ConflictAction.Abort;
    if (Accept(Keyword.Fail))
      return ConflictAction.Fail;
    if (Accept(Keyword.Ignore))
      return ConflictAction.Ignore;
    if (Accept(Keyword.Replace))
      return ConflictAction.Replace;
    throw ErrorNear(Current);
  }

  InsertStatement ParseInsert(WithClause with, int start)
  {
    var insert = new InsertStatement { With = with };
    if (Accept(Keyword.Replace))
    {
      insert.IsReplace = true;
      insert.OrAction = ConflictAction.Replace;
    }
    else
    {
      Expect(Keyword.Insert);
      if (Accept(Keyword.Or))
        insert.OrAction = ParseConflictAction();
    }
    Expect(Keyword.Into);
    insert.Table = ParseObjectName();
    if (Accept(Keyword.As))
      insert.Alias = ParseName();
    if (Current.Kind == TokenKind.LeftParen && !IsQueryStart(1))
      insert.Columns = ParseNameList();
    if (Accept(Keyword.Default))
    {
      Expect(Keyword.Values);
      insert.DefaultValues = true;
    }
    else if (Is(Keyword.Values))
    {
      // Plain VALUES belongs directly to the INSERT. Only a query continuation
      // such as UNION, ORDER BY or LIMIT needs a query and a VALUES body.
      Enter();
      var valuesStart = Current.Start;
      var rows = ParseValueRows();
      if (Current.Kind is TokenKind.Semicolon or TokenKind.End || IsOnConflict() || Is(Keyword.Returning))
        insert.Values = rows;
      else
        insert.Select = FinishQuery(valuesStart, null, Node(new ValuesBody(rows), valuesStart));
      --depth;
    }
    else
      insert.Select = ParseSelectQuery();
    while (IsOnConflict())
      insert.Upserts.Add(ParseUpsert());
    if (Accept(Keyword.Returning))
      insert.Returning = ParseResultColumns();
    return Node(insert, start);
  }

  UpsertClause ParseUpsert()
  {
    var start = Current.Start;
    Expect(Keyword.On);
    Expect(Keyword.Conflict);
    var upsert = new UpsertClause();
    if (Current.Kind == TokenKind.LeftParen)
    {
      upsert.Target = ParseIndexedColumns();
      if (Accept(Keyword.Where))
        upsert.TargetWhere = ParseExpr();
    }
    Expect(Keyword.Do);
    if (Accept(Keyword.Nothing))
    {
      upsert.DoNothing = true;
    }
    else
    {
      Expect(Keyword.Update);
      Expect(Keyword.Set);
      upsert.Sets = ParseSetList();
      if (Accept(Keyword.Where))
        upsert.Where = ParseExpr();
    }
    return Node(upsert, start);
  }

  List<SetClause> ParseSetList()
  {
    var sets = new List<SetClause>();
    do
    {
      var start = Current.Start;
      var set = new SetClause();
      if (Current.Kind == TokenKind.LeftParen)
        set.Columns = ParseNameList();
      else
        set.Columns = [ParseName(allowJoinKeywords: true)];
      Expect(TokenKind.Equal);
      set.Value = ParseExpr();
      sets.Add(Node(set, start));
    }
    while (Accept(TokenKind.Comma));
    return sets;
  }

  void SkipIndexedBy()
  {
    if (Is(Keyword.Indexed) && PeekIs(1, Keyword.By))
    {
      position += 2;
      ParseName();
    }
    else if (Is(Keyword.Not) && PeekIs(1, Keyword.Indexed))
    {
      position += 2;
    }
  }

  UpdateStatement ParseUpdate(WithClause with, int start)
  {
    Expect(Keyword.Update);
    var update = new UpdateStatement { With = with };
    if (Accept(Keyword.Or))
      update.OrAction = ParseConflictAction();
    update.Table = ParseObjectName();
    if (Accept(Keyword.As))
      update.Alias = ParseName();
    SkipIndexedBy();
    Expect(Keyword.Set);
    update.Sets = ParseSetList();
    if (Accept(Keyword.From))
      update.From = ParseTableSources();
    if (Accept(Keyword.Where))
      update.Where = ParseExpr();
    if (Accept(Keyword.Returning))
      update.Returning = ParseResultColumns();
    if (Is(Keyword.Order))
      update.OrderBy = ParseOrderBy();
    if (Accept(Keyword.Limit))
    {
      ParseLimit(out var limit, out var offset);
      update.Limit = limit;
      update.Offset = offset;
    }
    return Node(update, start);
  }

  DeleteStatement ParseDelete(WithClause with, int start)
  {
    Expect(Keyword.Delete);
    Expect(Keyword.From);
    var delete = new DeleteStatement { With = with, Table = ParseObjectName() };
    if (Accept(Keyword.As))
      delete.Alias = ParseName();
    SkipIndexedBy();
    if (Accept(Keyword.Where))
      delete.Where = ParseExpr();
    if (Accept(Keyword.Returning))
      delete.Returning = ParseResultColumns();
    if (Is(Keyword.Order))
      delete.OrderBy = ParseOrderBy();
    if (Accept(Keyword.Limit))
    {
      ParseLimit(out var limit, out var offset);
      delete.Limit = limit;
      delete.Offset = offset;
    }
    return Node(delete, start);
  }

  // ───────────────────────────── DDL ─────────────────────────────

  bool ParseIfNotExists()
  {
    if (Is(Keyword.If) && PeekIs(1, Keyword.Not) && PeekIs(2, Keyword.Exists))
    {
      position += 3;
      return true;
    }
    return false;
  }

  bool ParseIfExists()
  {
    if (Is(Keyword.If) && PeekIs(1, Keyword.Exists))
    {
      position += 2;
      return true;
    }
    return false;
  }

  Statement ParseCreate()
  {
    var start = Current.Start;
    Expect(Keyword.Create);
    var temporary = Accept(Keyword.Temp) || Accept(Keyword.Temporary);
    if (!temporary && Accept(Keyword.Unique))
      return ParseCreateIndex(start, true);
    if (!temporary && Is(Keyword.Index))
      return ParseCreateIndex(start, false);
    if (Is(Keyword.Table))
      return ParseCreateTable(start, temporary);
    if (Is(Keyword.View))
      return ParseCreateView(start, temporary);
    if (Is(Keyword.Trigger))
      return ParseCreateTrigger(start, temporary);
    if (!temporary && Is(Keyword.Database))
      return ParseCreateDatabase(start);
    if (!temporary && IsWord("USER"))
      return ParseCreateUser(start);
    throw ErrorNear(Current);
  }

  CreateTableStatement ParseCreateTable(int start, bool temporary)
  {
    Expect(Keyword.Table);
    var create = new CreateTableStatement { Temporary = temporary, IfNotExists = ParseIfNotExists() };
    create.Name = ParseObjectName();
    if (Accept(Keyword.As))
    {
      create.AsSelect = ParseSelectQuery();
      return Node(create, start);
    }
    Expect(TokenKind.LeftParen);
    var constraintsStarted = false;
    while (true)
    {
      if (IsTableConstraintStart())
      {
        constraintsStarted = true;
        create.Constraints.Add(ParseTableConstraint());
      }
      else
      {
        if (constraintsStarted)
          throw ErrorNear(Current);
        create.Columns.Add(ParseColumnDefinition());
      }
      if (Accept(TokenKind.Comma))
        continue;
      if (Current.Kind == TokenKind.RightParen)
        break;
      // SQLite accepts table constraints without separating commas.
      if (constraintsStarted && IsTableConstraintStart())
        continue;
      throw ErrorNear(Current);
    }
    Expect(TokenKind.RightParen);
    if (Is(Keyword.Without) || IsWord("STRICT"))
    {
      do
      {
        if (Accept(Keyword.Without))
        {
          ExpectWord("ROWID");
          create.WithoutRowid = true;
        }
        else if (AcceptWord("STRICT"))
        {
          create.Strict = true;
        }
        else
        {
          throw ErrorNear(Current);
        }
      }
      while (Accept(TokenKind.Comma));
    }
    return Node(create, start);
  }

  bool IsTableConstraintStart() =>
      Is(Keyword.Constraint) || Is(Keyword.Primary) || Is(Keyword.Unique) || Is(Keyword.Check) ||
      Is(Keyword.Foreign);

  ColumnDefinition ParseColumnDefinition()
  {
    var start = Current.Start;
    var column = new ColumnDefinition { Name = ParseName(allowString: true, allowJoinKeywords: true) };
    if (IsTypeNameStart())
      column.Type = ParseTypeName();
    while (TryParseColumnConstraint(out var constraint))
      column.Constraints.Add(constraint);
    return Node(column, start);
  }

  bool IsTypeNameStart() =>
      IsName(Current, allowString: true) && !(Is(Keyword.Generated) && PeekIs(1, Keyword.Always));

  TypeName ParseTypeName()
  {
    var start = Current.Start;
    var first = NameOf(Current);
    ++position;
    string name = first;
    while (IsTypeNameStart())
    {
      name = name + " " + NameOf(Current);
      ++position;
    }
    var type = new TypeName { Name = name };
    if (Accept(TokenKind.LeftParen))
    {
      type.Arguments.Add(ParseSignedNumberText());
      if (Accept(TokenKind.Comma))
        type.Arguments.Add(ParseSignedNumberText());
      Expect(TokenKind.RightParen);
    }
    return Node(type, start);
  }

  string ParseSignedNumberText()
  {
    var sign = "";
    if (Accept(TokenKind.Minus))
      sign = "-";
    else
      Accept(TokenKind.Plus);
    var t = Current;
    if (t.Kind != TokenKind.Integer && t.Kind != TokenKind.Real)
      throw ErrorNear(t);
    ++position;
    return sign + sql.Substring(t.Start, t.Length);
  }

  ConflictAction ParseOnConflictClause()
  {
    if (IsOnConflict())
    {
      position += 2;
      return ParseConflictAction();
    }
    return ConflictAction.Default;
  }

  bool TryParseColumnConstraint(out ColumnConstraint constraint)
  {
    var start = Current.Start;
    string name = null;
    if (Accept(Keyword.Constraint))
      name = ParseName(allowString: true);
    constraint = new ColumnConstraint { Name = name };
    if (Accept(Keyword.Primary))
    {
      Expect(Keyword.Key);
      constraint.Kind = ColumnConstraintKind.PrimaryKey;
      if (Accept(Keyword.Desc))
        constraint.Descending = true;
      else
        Accept(Keyword.Asc);
      constraint.OnConflict = ParseOnConflictClause();
      if (Accept(Keyword.Autoincrement))
        constraint.AutoIncrement = true;
    }
    else if (Is(Keyword.Not) && PeekIs(1, Keyword.Null))
    {
      position += 2;
      constraint.Kind = ColumnConstraintKind.NotNull;
      constraint.OnConflict = ParseOnConflictClause();
    }
    else if (Accept(Keyword.Null))
    {
      constraint.Kind = ColumnConstraintKind.Null;
      constraint.OnConflict = ParseOnConflictClause();
    }
    else if (Accept(Keyword.Unique))
    {
      constraint.Kind = ColumnConstraintKind.Unique;
      constraint.OnConflict = ParseOnConflictClause();
    }
    else if (Accept(Keyword.Check))
    {
      constraint.Kind = ColumnConstraintKind.Check;
      Expect(TokenKind.LeftParen);
      constraint.Expression = ParseExpr();
      Expect(TokenKind.RightParen);
    }
    else if (Accept(Keyword.Default))
    {
      constraint.Kind = ColumnConstraintKind.Default;
      constraint.Expression = ParseDefaultValue();
    }
    else if (Accept(Keyword.Collate))
    {
      constraint.Kind = ColumnConstraintKind.Collate;
      constraint.Collation = ParseName(allowString: true);
    }
    else if (Is(Keyword.References))
    {
      constraint.Kind = ColumnConstraintKind.References;
      constraint.ForeignKey = ParseForeignKeyClause();
    }
    else if (Is(Keyword.Generated) && PeekIs(1, Keyword.Always))
    {
      position += 2;
      Expect(Keyword.As);
      ParseGenerated(constraint);
    }
    else if (Accept(Keyword.As))
    {
      ParseGenerated(constraint);
    }
    else
    {
      if (name != null)
        throw ErrorNear(Current);
      constraint = null;
      return false;
    }
    Node(constraint, start);
    return true;
  }

  void ParseGenerated(ColumnConstraint constraint)
  {
    constraint.Kind = ColumnConstraintKind.Generated;
    Expect(TokenKind.LeftParen);
    constraint.Expression = ParseExpr();
    Expect(TokenKind.RightParen);
    if (AcceptWord("STORED"))
      constraint.Stored = true;
    else
      Accept(Keyword.Virtual);
  }

  Expr ParseDefaultValue()
  {
    var start = Current.Start;
    var t = Current;
    if (Accept(TokenKind.LeftParen))
    {
      var e = ParseExpr();
      Expect(TokenKind.RightParen);
      return e;
    }
    if (t.Kind == TokenKind.Plus || t.Kind == TokenKind.Minus)
    {
      ++position;
      var number = Current;
      if (number.Kind != TokenKind.Integer && number.Kind != TokenKind.Real)
        throw ErrorNear(number);
      var literal = (LiteralExpr)ParseLiteral();
      if (t.Kind == TokenKind.Minus)
        Negate(literal);
      return Node(literal, start);
    }
    switch (t.Kind)
    {
      case TokenKind.Integer:
      case TokenKind.Real:
      case TokenKind.String:
      case TokenKind.Blob:
        return ParseLiteral();
    }
    if (t.Kind == TokenKind.Identifier)
    {
      switch (t.Keyword)
      {
        case Keyword.Null:
          ++position;
          return Node(new LiteralExpr { Kind = LiteralKind.Null }, start);
        case Keyword.CurrentDate:
          ++position;
          return Node(new LiteralExpr { Kind = LiteralKind.CurrentDate }, start);
        case Keyword.CurrentTime:
          ++position;
          return Node(new LiteralExpr { Kind = LiteralKind.CurrentTime }, start);
        case Keyword.CurrentTimestamp:
          ++position;
          return Node(new LiteralExpr { Kind = LiteralKind.CurrentTimestamp }, start);
      }
      if (t.Keyword == Keyword.None)
      {
        if (AcceptWord("TRUE"))
          return Node(new LiteralExpr { Kind = LiteralKind.True }, start);
        if (AcceptWord("FALSE"))
          return Node(new LiteralExpr { Kind = LiteralKind.False }, start);
      }
    }
    if (IsName(t))
    {
      // DEFAULT name: SQLite stores the name as a string.
      ++position;
      return Node(new LiteralExpr { Kind = LiteralKind.String, Text = NameOf(t) }, start);
    }
    throw ErrorNear(t);
  }

  void Negate(LiteralExpr literal)
  {
    if (literal.Kind == LiteralKind.Integer)
    {
      literal.Integer = -literal.Integer;
    }
    else if (literal.Kind == LiteralKind.Real)
    {
      if (literal.Text == MinInt64Magnitude)
      {
        literal.Kind = LiteralKind.Integer;
        literal.Integer = long.MinValue;
      }
      else
      {
        literal.Real = -literal.Real;
      }
    }
    literal.Text = "-" + literal.Text;
  }

  ForeignKeyClause ParseForeignKeyClause()
  {
    var start = Current.Start;
    Expect(Keyword.References);
    var clause = new ForeignKeyClause { Table = ParseName(allowString: true, allowJoinKeywords: true) };
    if (Current.Kind == TokenKind.LeftParen)
      clause.Columns = ParseNameList();
    while (true)
    {
      if (Is(Keyword.On) && (PeekIs(1, Keyword.Delete) || PeekIs(1, Keyword.Update)))
      {
        ++position;
        var isDelete = Accept(Keyword.Delete);
        if (!isDelete)
          Expect(Keyword.Update);
        var action = ParseForeignKeyAction();
        if (isDelete)
          clause.OnDelete = action;
        else
          clause.OnUpdate = action;
      }
      else if (Accept(Keyword.Match))
      {
        ParseName();
      }
      else
      {
        break;
      }
    }
    if (Is(Keyword.Not) && PeekIs(1, Keyword.Deferrable))
    {
      position += 2;
      ParseInitially();
    }
    else if (Accept(Keyword.Deferrable))
    {
      clause.Deferrable = true;
      clause.InitiallyDeferred = ParseInitially();
    }
    return Node(clause, start);
  }

  bool ParseInitially()
  {
    if (!Accept(Keyword.Initially))
      return false;
    if (Accept(Keyword.Deferred))
      return true;
    Expect(Keyword.Immediate);
    return false;
  }

  ForeignKeyAction ParseForeignKeyAction()
  {
    if (Accept(Keyword.Set))
    {
      if (Accept(Keyword.Null))
        return ForeignKeyAction.SetNull;
      Expect(Keyword.Default);
      return ForeignKeyAction.SetDefault;
    }
    if (Accept(Keyword.Cascade))
      return ForeignKeyAction.Cascade;
    if (Accept(Keyword.Restrict))
      return ForeignKeyAction.Restrict;
    Expect(Keyword.No);
    Expect(Keyword.Action);
    return ForeignKeyAction.NoAction;
  }

  TableConstraint ParseTableConstraint()
  {
    var start = Current.Start;
    string name = null;
    if (Accept(Keyword.Constraint))
      name = ParseName(allowString: true);
    var constraint = new TableConstraint { Name = name };
    if (Accept(Keyword.Primary))
    {
      Expect(Keyword.Key);
      constraint.Kind = TableConstraintKind.PrimaryKey;
      constraint.Columns = ParseIndexedColumns(constraint);
      constraint.OnConflict = ParseOnConflictClause();
    }
    else if (Accept(Keyword.Unique))
    {
      constraint.Kind = TableConstraintKind.Unique;
      constraint.Columns = ParseIndexedColumns();
      constraint.OnConflict = ParseOnConflictClause();
    }
    else if (Accept(Keyword.Check))
    {
      constraint.Kind = TableConstraintKind.Check;
      Expect(TokenKind.LeftParen);
      constraint.Check = ParseExpr();
      Expect(TokenKind.RightParen);
      constraint.OnConflict = ParseOnConflictClause();
    }
    else if (Accept(Keyword.Foreign))
    {
      Expect(Keyword.Key);
      constraint.Kind = TableConstraintKind.ForeignKey;
      constraint.ForeignKeyColumns = ParseNameList();
      constraint.ForeignKey = ParseForeignKeyClause();
    }
    else
    {
      throw ErrorNear(Current);
    }
    return Node(constraint, start);
  }

  List<IndexedColumn> ParseIndexedColumns(TableConstraint primaryKey = null)
  {
    Expect(TokenKind.LeftParen);
    var columns = new List<IndexedColumn>();
    do
    {
      var start = Current.Start;
      var expression = ParseExpr();
      var column = new IndexedColumn();
      if (expression is CollateExpr collate)
      {
        column.Expression = collate.Operand;
        column.Collation = collate.Collation;
      }
      else
      {
        column.Expression = expression;
      }
      if (Accept(Keyword.Desc))
        column.Descending = true;
      else
        Accept(Keyword.Asc);
      column.Nulls = ParseNullsOrder();
      columns.Add(Node(column, start));
    }
    while (Accept(TokenKind.Comma));
    if (Accept(Keyword.Autoincrement))
    {
      if (primaryKey != null)
        primaryKey.AutoIncrement = true;
      else
        columns[columns.Count - 1].MisplacedAutoIncrement = true;
    }
    Expect(TokenKind.RightParen);
    return columns;
  }

  CreateIndexStatement ParseCreateIndex(int start, bool unique)
  {
    Expect(Keyword.Index);
    var create = new CreateIndexStatement { Unique = unique, IfNotExists = ParseIfNotExists() };
    create.Name = ParseObjectName();
    Expect(Keyword.On);
    create.Table = ParseName(allowString: true, allowJoinKeywords: true);
    create.Columns = ParseIndexedColumns();
    if (AcceptWord("INCLUDE"))
      create.Include = ParseNameList();
    if (Accept(Keyword.Where))
      create.Where = ParseExpr();
    return Node(create, start);
  }

  CreateViewStatement ParseCreateView(int start, bool temporary)
  {
    Expect(Keyword.View);
    var create = new CreateViewStatement { Temporary = temporary, IfNotExists = ParseIfNotExists() };
    create.Name = ParseObjectName();
    if (Current.Kind == TokenKind.LeftParen)
      create.Columns = ParseNameList();
    Expect(Keyword.As);
    create.Query = ParseSelectQuery();
    return Node(create, start);
  }

  CreateTriggerStatement ParseCreateTrigger(int start, bool temporary)
  {
    Expect(Keyword.Trigger);
    var create = new CreateTriggerStatement { Temporary = temporary, IfNotExists = ParseIfNotExists() };
    create.Name = ParseObjectName();
    if (Accept(Keyword.Before))
    {
      create.Time = TriggerTime.Before;
    }
    else if (Accept(Keyword.After))
    {
      create.Time = TriggerTime.After;
    }
    else if (Accept(Keyword.Instead))
    {
      Expect(Keyword.Of);
      create.Time = TriggerTime.InsteadOf;
    }
    if (Accept(Keyword.Delete))
    {
      create.Event = TriggerEvent.Delete;
    }
    else if (Accept(Keyword.Insert))
    {
      create.Event = TriggerEvent.Insert;
    }
    else if (Accept(Keyword.Update))
    {
      create.Event = TriggerEvent.Update;
      if (Accept(Keyword.Of))
      {
        create.UpdateColumns = [];
        do
          create.UpdateColumns.Add(ParseName(allowJoinKeywords: true));
        while (Accept(TokenKind.Comma));
      }
    }
    else
    {
      throw ErrorNear(Current);
    }
    Expect(Keyword.On);
    create.Table = ParseName(allowString: true, allowJoinKeywords: true);
    if (Accept(Keyword.For))
    {
      Expect(Keyword.Each);
      Expect(Keyword.Row);
      create.ForEachRow = true;
    }
    if (Accept(Keyword.When))
      create.When = ParseExpr();
    Expect(Keyword.Begin);
    do
    {
      var t = Current;
      if (!IsDataStatementStart(0))
        throw ErrorNear(t);
      create.Body.Add(ParseStatement());
      Expect(TokenKind.Semicolon);
    }
    while (!Is(Keyword.End));
    Expect(Keyword.End);
    return Node(create, start);
  }

  Statement ParseDrop()
  {
    var start = Current.Start;
    Expect(Keyword.Drop);
    var drop = new DropStatement();
    if (Accept(Keyword.Table))
      drop.Kind = ObjectKind.Table;
    else if (Accept(Keyword.Index))
      drop.Kind = ObjectKind.Index;
    else if (Accept(Keyword.View))
      drop.Kind = ObjectKind.View;
    else if (Accept(Keyword.Trigger))
      drop.Kind = ObjectKind.Trigger;
    else if (Is(Keyword.Database))
      return ParseDropDatabase(start);
    else if (IsWord("USER"))
      return ParseDropUser(start);
    else
      throw ErrorNear(Current);
    drop.IfExists = ParseIfExists();
    drop.Name = ParseObjectName();
    return Node(drop, start);
  }

  Statement ParseAlter()
  {
    var start = Current.Start;
    Expect(Keyword.Alter);
    if (!Accept(Keyword.Table))
    {
      if (Is(Keyword.Database))
        return ParseAlterDatabase(start);
      if (IsWord("USER"))
        return ParseAlterUser(start);
      throw ErrorNear(Current);
    }
    var alter = new AlterTableStatement { Table = ParseObjectName() };
    if (Accept(Keyword.Rename))
    {
      if (Accept(Keyword.To))
      {
        alter.Action = AlterTableAction.RenameTable;
        alter.NewName = ParseName();
      }
      else
      {
        Accept(Keyword.Column);
        alter.Action = AlterTableAction.RenameColumn;
        alter.ColumnName = ParseName(allowJoinKeywords: true);
        Expect(Keyword.To);
        alter.NewName = ParseName(allowJoinKeywords: true);
      }
    }
    else if (Accept(Keyword.Add))
    {
      Accept(Keyword.Column);
      alter.Action = AlterTableAction.AddColumn;
      alter.AddedColumn = ParseColumnDefinition();
    }
    else if (Accept(Keyword.Drop))
    {
      Accept(Keyword.Column);
      alter.Action = AlterTableAction.DropColumn;
      alter.ColumnName = ParseName(allowJoinKeywords: true);
    }
    else
    {
      throw ErrorNear(Current);
    }
    return Node(alter, start);
  }

  // ───────────────────────────── Transactions and administration ─────────────────────────────

  bool IsTransactionExtension() =>
      (IsWord("READ") && (IsWordAt(1, "ONLY") || IsWordAt(1, "WRITE"))) ||
      (IsWord("ISOLATION") && IsWordAt(1, "LEVEL"));

  void SkipTransactionName()
  {
    if (Accept(Keyword.Transaction) && IsName(Current) && !IsTransactionExtension() && !Is(Keyword.To))
      ++position;
  }

  BeginStatement ParseBegin()
  {
    var start = Current.Start;
    Expect(Keyword.Begin);
    var begin = new BeginStatement();
    if (Accept(Keyword.Deferred))
      begin.Mode = TransactionMode.Deferred;
    else if (Accept(Keyword.Immediate))
      begin.Mode = TransactionMode.Immediate;
    else if (Accept(Keyword.Exclusive))
      begin.Mode = TransactionMode.Exclusive;
    SkipTransactionName();
    while (true)
    {
      if (AcceptWord("READ"))
      {
        if (AcceptWord("ONLY"))
          begin.ReadOnly = true;
        else
          ExpectWord("WRITE");
      }
      else if (AcceptWord("ISOLATION"))
      {
        ExpectWord("LEVEL");
        if (AcceptWord("SNAPSHOT"))
        {
          begin.Snapshot = true;
        }
        else if (AcceptWord("REPEATABLE"))
        {
          ExpectWord("READ");
          begin.Snapshot = true;
        }
        else
        {
          ExpectWord("SERIALIZABLE");
        }
      }
      else
      {
        break;
      }
      Accept(TokenKind.Comma);
    }
    return Node(begin, start);
  }

  CommitStatement ParseCommit()
  {
    var start = Current.Start;
    ++position;
    SkipTransactionName();
    return Node(new CommitStatement(), start);
  }

  RollbackStatement ParseRollback()
  {
    var start = Current.Start;
    Expect(Keyword.Rollback);
    SkipTransactionName();
    var rollback = new RollbackStatement();
    if (Accept(Keyword.To))
    {
      Accept(Keyword.Savepoint);
      rollback.Savepoint = ParseName();
    }
    return Node(rollback, start);
  }

  PragmaStatement ParsePragma()
  {
    var start = Current.Start;
    Expect(Keyword.Pragma);
    var pragma = new PragmaStatement { Name = ParseObjectName() };
    if (Accept(TokenKind.Equal))
    {
      pragma.Value = ParsePragmaValue();
    }
    else if (Accept(TokenKind.LeftParen))
    {
      pragma.Value = ParsePragmaValue();
      Expect(TokenKind.RightParen);
    }
    return Node(pragma, start);
  }

  Expr ParsePragmaValue()
  {
    var start = Current.Start;
    var t = Current;
    if (t.Kind == TokenKind.Plus || t.Kind == TokenKind.Minus)
    {
      ++position;
      var number = Current;
      if (number.Kind != TokenKind.Integer && number.Kind != TokenKind.Real)
        throw ErrorNear(number);
      var literal = (LiteralExpr)ParseLiteral();
      if (t.Kind == TokenKind.Minus)
        Negate(literal);
      return Node(literal, start);
    }
    switch (t.Kind)
    {
      case TokenKind.Integer:
      case TokenKind.Real:
      case TokenKind.String:
        return ParseLiteral();
      case TokenKind.Identifier:
      case TokenKind.QuotedIdentifier:
        ++position;
        return Node(new LiteralExpr { Kind = LiteralKind.String, Text = NameOf(t) }, start);
    }
    throw ErrorNear(t);
  }

  // ───────────────────────────── Administration ─────────────────────────────
  //
  // The statements a server's host runs (docs/differences.md). Each starts with words no SQLite
  // statement starts with, so they are tried only where the parse of SQLite's statements fails. Where
  // one takes a value (PASSWORD, TO, KILL SESSION, WITH TIMEOUT), a parameter may stand in for the
  // literal; its value is checked as the literal is, when the statement runs (AdministrationStatements).

  /// <summary>A parameter, when one comes next, in place of a literal value; null otherwise.</summary>
  ParameterExpr AcceptParameter() => Current.Kind == TokenKind.Parameter ? (ParameterExpr)ParseParameter() : null;

  /// <summary>A database or user name: an identifier, bare or quoted.</summary>
  string ParseAdministrationName() => ParseName(allowString: false);

  /// <summary>A string literal, as a node with its span in the text.</summary>
  LiteralExpr ParseStringLiteral()
  {
    if (Current.Kind != TokenKind.String)
      throw ErrorNear(Current);
    return (LiteralExpr)ParseLiteral();
  }

  Statement ParseCreateDatabase(int start)
  {
    Expect(Keyword.Database);
    var create = new CreateDatabaseStatement { IfNotExists = ParseIfNotExists(), Name = ParseAdministrationName() };
    if (AcceptWord("SINGLE"))
    {
      ExpectWord("FILE");
      create.SingleFile = true;
    }
    return Node(create, start);
  }

  Statement ParseDropDatabase(int start)
  {
    Expect(Keyword.Database);
    var drop = new DropDatabaseStatement { IfExists = ParseIfExists(), Name = ParseAdministrationName() };
    return Node(drop, start);
  }

  Statement ParseAlterDatabase(int start)
  {
    Expect(Keyword.Database);
    var alter = new AlterDatabaseStatement { Name = ParseAdministrationName() };
    Expect(Keyword.Set);
    alter.Offline = AcceptWord("OFFLINE");
    if (!alter.Offline)
      ExpectWord("ONLINE");
    return Node(alter, start);
  }

  Statement ParseBackupDatabase()
  {
    var start = Current.Start;
    ExpectWord("BACKUP");
    Expect(Keyword.Database);
    var backup = new BackupDatabaseStatement { Name = ParseAdministrationName() };
    if (Accept(Keyword.To))
    {
      backup.BackupParameter = AcceptParameter();
      if (backup.BackupParameter == null)
        backup.Backup = ParseStringLiteral().Text;
    }
    if (Accept(Keyword.As))
    {
      if (AcceptWord("SINGLE"))
      {
        ExpectWord("FILE");
        backup.SingleFile = true;
      }
      else
      {
        ExpectWord("DIRECTORY");
        backup.SingleFile = false;
      }
    }
    return Node(backup, start);
  }

  Statement ParseCreateUser(int start)
  {
    ExpectWord("USER");
    var create = new CreateUserStatement { Name = ParseAdministrationName() };
    if (AcceptWord("PASSWORD"))
    {
      create.PasswordParameter = AcceptParameter();
      if (create.PasswordParameter == null)
        create.Password = ParseStringLiteral();
    }
    else
    {
      Expect(Keyword.With);
      ExpectWord("CERTIFICATE");
    }
    create.Admin = AcceptWord("ADMIN");
    return Node(create, start);
  }

  Statement ParseAlterUser(int start)
  {
    ExpectWord("USER");
    var alter = new AlterUserStatement { Name = ParseAdministrationName() };
    if (AcceptWord("PASSWORD"))
    {
      alter.Action = AlterUserAction.Password;
      alter.PasswordParameter = AcceptParameter();
      if (alter.PasswordParameter == null)
        alter.Password = ParseStringLiteral();
    }
    else if (Accept(Keyword.With))
    {
      ExpectWord("CERTIFICATE");
      alter.Action = AlterUserAction.Certificate;
    }
    else if (AcceptWord("ADMIN"))
    {
      alter.Action = AlterUserAction.Admin;
    }
    else if (AcceptWord("NOADMIN"))
    {
      alter.Action = AlterUserAction.NoAdmin;
    }
    else
    {
      throw ErrorNear(Current);
    }
    return Node(alter, start);
  }

  Statement ParseDropUser(int start)
  {
    ExpectWord("USER");
    var drop = new DropUserStatement { IfExists = ParseIfExists(), Name = ParseAdministrationName() };
    return Node(drop, start);
  }

  Statement ParseGrant()
  {
    var start = Current.Start;
    ExpectWord("GRANT");
    var grant = new GrantStatement();
    if (AcceptWord("READ"))
      grant.Role = ZoneTreeSqlDatabaseRole.Read;
    else if (AcceptWord("WRITE"))
      grant.Role = ZoneTreeSqlDatabaseRole.Write;
    else if (AcceptWord("OWNER"))
      grant.Role = ZoneTreeSqlDatabaseRole.Owner;
    else
      throw ErrorNear(Current);
    grant.Database = ParseOnDatabase();
    Expect(Keyword.To);
    grant.User = ParseAdministrationName();
    return Node(grant, start);
  }

  Statement ParseRevoke()
  {
    var start = Current.Start;
    ExpectWord("REVOKE");
    var revoke = new RevokeStatement { Database = ParseOnDatabase() };
    Expect(Keyword.From);
    revoke.User = ParseAdministrationName();
    return Node(revoke, start);
  }

  /// <summary>ON DATABASE name, or ON ALL DATABASES: the name, or null for every database.</summary>
  string ParseOnDatabase()
  {
    Expect(Keyword.On);
    if (Accept(Keyword.All))
    {
      ExpectWord("DATABASES");
      return null;
    }
    Expect(Keyword.Database);
    return ParseAdministrationName();
  }

  /// <summary>KILL [SESSION] id: SESSION may go, as SQL Server's and MySQL's KILL take the id alone.</summary>
  Statement ParseKillSession()
  {
    var start = Current.Start;
    ExpectWord("KILL");
    AcceptWord("SESSION");
    var parameter = AcceptParameter();
    if (parameter != null)
      return Node(new KillSessionStatement { SessionParameter = parameter }, start);
    var t = Current;
    if (t.Kind != TokenKind.Integer)
      throw ErrorNear(t);
    var id = (LiteralExpr)ParseLiteral();
    if (id.Kind != LiteralKind.Integer || id.Integer < 0)
      throw Error("KILL SESSION takes a session's id: an integer from 0", t);
    return Node(new KillSessionStatement { Session = id.Integer }, start);
  }

  Statement ParseShutdown()
  {
    var start = Current.Start;
    ExpectWord("SHUTDOWN");
    var shutdown = new ShutdownStatement();
    if (Accept(Keyword.With))
    {
      ExpectWord("TIMEOUT");
      shutdown.TimeoutParameter = AcceptParameter();
      if (shutdown.TimeoutParameter == null)
      {
        var t = Current;
        if (t.Kind is not (TokenKind.Integer or TokenKind.Real))
          throw ErrorNear(t);
        var literal = (LiteralExpr)ParseLiteral();
        if (!ShutdownTimeout.TryConvert(literal.Kind == LiteralKind.Integer ? literal.Integer : literal.Real, out var timeout))
          throw Error(ShutdownTimeout.Range, t);
        shutdown.Timeout = timeout;
      }
    }
    return Node(shutdown, start);
  }

  // ───────────────────────────── Expressions ─────────────────────────────

  Expr ParseExpr()
  {
    Enter();
    // A delimiter after a single primary rules out operators. Keep parameter
    // numbering, name handling and depth checks on their usual paths.
    Expr e;
    if (Peek(1).Kind is TokenKind.Comma or TokenKind.RightParen or TokenKind.Semicolon or TokenKind.End)
    {
      e = Current.Kind switch
      {
        TokenKind.Integer or TokenKind.Real or TokenKind.String or TokenKind.Blob => ParseLiteral(),
        TokenKind.Parameter => ParseParameter(),
        TokenKind.QuotedIdentifier => ParseIdentifierExpression(),
        TokenKind.Identifier when Current.Keyword is Keyword.None or Keyword.Null => ParsePrimary(),
        _ => ParseOr(),
      };
    }
    else
      e = ParseOr();
    --depth;
    return e;
  }

  Expr ParseOr()
  {
    var start = Current.Start;
    var left = ParseAnd();
    while (Accept(Keyword.Or))
    {
      var right = ParseAnd();
      left = Node(new BinaryExpr { Operator = BinaryOperator.Or, Left = left, Right = right }, start);
    }
    return left;
  }

  Expr ParseAnd()
  {
    var start = Current.Start;
    var left = ParseNot();
    while (Accept(Keyword.And))
    {
      var right = ParseNot();
      left = Node(new BinaryExpr { Operator = BinaryOperator.And, Left = left, Right = right }, start);
    }
    return left;
  }

  Expr ParseNot()
  {
    if (!Is(Keyword.Not))
      return ParseEquality();
    var start = Current.Start;
    ++position;
    Enter();
    var operand = ParseNot();
    --depth;
    return Negation(operand, start);
  }

  Expr Negation(Expr operand, int start)
  {
    if (operand is ExistsExpr exists && exists.Start >= start)
    {
      exists.Not = !exists.Not;
      exists.Start = start;
      return exists;
    }
    return Node(new UnaryExpr { Operator = UnaryOperator.Not, Operand = operand }, start);
  }

  Expr ParseEquality()
  {
    var start = Current.Start;
    var left = ParseComparison();
    while (true)
    {
      var t = Current;
      switch (t.Kind)
      {
        case TokenKind.Equal:
          ++position;
          left = Binary(BinaryOperator.Equal, left, ParseComparison(), start);
          continue;
        case TokenKind.NotEqual:
          ++position;
          left = Binary(BinaryOperator.NotEqual, left, ParseComparison(), start);
          continue;
        case TokenKind.Identifier:
          break;
        default:
          return left;
      }
      switch (t.Keyword)
      {
        case Keyword.Is:
          {
            ++position;
            var not = Accept(Keyword.Not);
            if (Accept(Keyword.Distinct))
            {
              Expect(Keyword.From);
              var right = ParseComparison();
              left = Binary(not ? BinaryOperator.Is : BinaryOperator.IsNot, left, right, start);
            }
            else
            {
              var right = ParseComparison();
              if (right is LiteralExpr { Kind: LiteralKind.Null })
                left = Node(new IsNullExpr { Operand = left, Not = not }, start);
              else
                left = Binary(not ? BinaryOperator.IsNot : BinaryOperator.Is, left, right, start);
            }
            continue;
          }
        case Keyword.Isnull:
          ++position;
          left = Node(new IsNullExpr { Operand = left }, start);
          continue;
        case Keyword.Notnull:
          ++position;
          left = Node(new IsNullExpr { Operand = left, Not = true }, start);
          continue;
        case Keyword.Not:
          {
            var next = Peek(1);
            if (next.Kind != TokenKind.Identifier)
              return left;
            switch (next.Keyword)
            {
              case Keyword.Null:
                position += 2;
                left = Node(new IsNullExpr { Operand = left, Not = true }, start);
                continue;
              case Keyword.In:
                position += 2;
                left = ParseIn(left, true, start);
                continue;
              case Keyword.Like:
              case Keyword.Glob:
              case Keyword.Regexp:
              case Keyword.Match:
                ++position;
                left = ParseLike(left, true, start);
                continue;
              case Keyword.Between:
                position += 2;
                left = ParseBetween(left, true, start);
                continue;
            }
            return left;
          }
        case Keyword.In:
          ++position;
          left = ParseIn(left, false, start);
          continue;
        case Keyword.Like:
        case Keyword.Glob:
        case Keyword.Regexp:
        case Keyword.Match:
          left = ParseLike(left, false, start);
          continue;
        case Keyword.Between:
          ++position;
          left = ParseBetween(left, false, start);
          continue;
      }
      return left;
    }
  }

  BinaryExpr Binary(BinaryOperator op, Expr left, Expr right, int start) =>
      Node(new BinaryExpr { Operator = op, Left = left, Right = right }, start);

  Expr ParseIn(Expr operand, bool not, int start)
  {
    var expr = new InExpr { Operand = operand, Not = not };
    if (AcceptParameter() is { } list)
    {
      list.IsList = true;
      expr.Values = [list];
    }
    else if (Accept(TokenKind.LeftParen))
    {
      if (IsQueryStart(0))
      {
        expr.Subquery = ParseSelectQuery();
      }
      else if (Current.Kind == TokenKind.RightParen)
      {
        expr.Values = [];
      }
      else
      {
        var values = ParseExprList();
        // Redundant parentheses around a lone subquery keep its full row set.
        // In a list or a larger expression it is still a scalar subquery.
        if (values.Count == 1 && values[0] is SubqueryExpr query)
          expr.Subquery = query.Query;
        else
          expr.Values = values;
      }
      Expect(TokenKind.RightParen);
    }
    else
    {
      expr.Table = ParseObjectName();
      if (Current.Kind == TokenKind.LeftParen)
        throw Error("table-valued functions in IN are not supported", Current);
    }
    return Node(expr, start);
  }

  Expr ParseLike(Expr operand, bool not, int start)
  {
    var kind = Current.Keyword switch
    {
      Keyword.Glob => LikeKind.Glob,
      Keyword.Regexp => LikeKind.Regexp,
      Keyword.Match => LikeKind.Match,
      _ => LikeKind.Like,
    };
    ++position;
    var like = new LikeExpr { Kind = kind, Operand = operand, Not = not, Pattern = ParseComparison() };
    if (Accept(Keyword.Escape))
      like.Escape = ParseComparison();
    return Node(like, start);
  }

  Expr ParseBetween(Expr operand, bool not, int start)
  {
    var low = ParseComparison();
    Expect(Keyword.And);
    var high = ParseComparison();
    return Node(new BetweenExpr { Operand = operand, Low = low, High = high, Not = not }, start);
  }

  Expr ParseComparison()
  {
    var start = Current.Start;
    var left = ParseBitwise();
    while (true)
    {
      BinaryOperator op;
      switch (Current.Kind)
      {
        case TokenKind.Less:
          op = BinaryOperator.Less;
          break;
        case TokenKind.LessOrEqual:
          op = BinaryOperator.LessOrEqual;
          break;
        case TokenKind.Greater:
          op = BinaryOperator.Greater;
          break;
        case TokenKind.GreaterOrEqual:
          op = BinaryOperator.GreaterOrEqual;
          break;
        default:
          return left;
      }
      ++position;
      left = Binary(op, left, ParseBitwise(), start);
    }
  }

  Expr ParseBitwise()
  {
    var start = Current.Start;
    var left = ParseAdditive();
    while (true)
    {
      BinaryOperator op;
      switch (Current.Kind)
      {
        case TokenKind.Ampersand:
          op = BinaryOperator.BitwiseAnd;
          break;
        case TokenKind.Pipe:
          op = BinaryOperator.BitwiseOr;
          break;
        case TokenKind.ShiftLeft:
          op = BinaryOperator.ShiftLeft;
          break;
        case TokenKind.ShiftRight:
          op = BinaryOperator.ShiftRight;
          break;
        default:
          return left;
      }
      ++position;
      left = Binary(op, left, ParseAdditive(), start);
    }
  }

  Expr ParseAdditive()
  {
    var start = Current.Start;
    var left = ParseMultiplicative();
    while (true)
    {
      BinaryOperator op;
      switch (Current.Kind)
      {
        case TokenKind.Plus:
          op = BinaryOperator.Add;
          break;
        case TokenKind.Minus:
          op = BinaryOperator.Subtract;
          break;
        default:
          return left;
      }
      ++position;
      left = Binary(op, left, ParseMultiplicative(), start);
    }
  }

  Expr ParseMultiplicative()
  {
    var start = Current.Start;
    var left = ParseConcat();
    while (true)
    {
      BinaryOperator op;
      switch (Current.Kind)
      {
        case TokenKind.Star:
          op = BinaryOperator.Multiply;
          break;
        case TokenKind.Slash:
          op = BinaryOperator.Divide;
          break;
        case TokenKind.Percent:
          op = BinaryOperator.Modulo;
          break;
        default:
          return left;
      }
      ++position;
      left = Binary(op, left, ParseConcat(), start);
    }
  }

  Expr ParseConcat()
  {
    var start = Current.Start;
    var left = ParseCollate();
    while (true)
    {
      BinaryOperator op;
      switch (Current.Kind)
      {
        case TokenKind.Concat:
          op = BinaryOperator.Concat;
          break;
        case TokenKind.Arrow:
          op = BinaryOperator.JsonExtract;
          break;
        case TokenKind.DoubleArrow:
          op = BinaryOperator.JsonExtractText;
          break;
        default:
          return left;
      }
      ++position;
      left = Binary(op, left, ParseCollate(), start);
    }
  }

  Expr ParseCollate()
  {
    var start = Current.Start;
    var operand = ParseUnary();
    while (Accept(Keyword.Collate))
    {
      var collation = ParseName(allowString: true);
      operand = Node(new CollateExpr { Operand = operand, Collation = collation }, start);
    }
    return operand;
  }

  Expr ParseUnary()
  {
    var t = Current;
    UnaryOperator op;
    switch (t.Kind)
    {
      case TokenKind.Minus:
        {
          ++position;
          var next = Current;
          if (next.Kind == TokenKind.Integer &&
              sql.AsSpan(next.Start, next.Length).SequenceEqual(MinInt64Magnitude.AsSpan()))
          {
            ++position;
            return Node(new LiteralExpr
            {
              Kind = LiteralKind.Integer,
              Integer = long.MinValue,
              Text = "-" + MinInt64Magnitude,
            }, t.Start);
          }
          op = UnaryOperator.Negate;
          break;
        }
      case TokenKind.Plus:
        ++position;
        op = UnaryOperator.Plus;
        break;
      case TokenKind.Tilde:
        ++position;
        op = UnaryOperator.BitwiseNot;
        break;
      default:
        return ParsePrimary();
    }
    Enter();
    var operand = ParseUnary();
    --depth;
    return Node(new UnaryExpr { Operator = op, Operand = operand }, t.Start);
  }

  static bool IsFunctionKeyword(Keyword keyword) =>
      keyword is Keyword.Like or Keyword.Glob or Keyword.Regexp or Keyword.Left or Keyword.Right;

  Expr ParsePrimary()
  {
    var t = Current;
    var start = t.Start;
    switch (t.Kind)
    {
      case TokenKind.Integer:
      case TokenKind.Real:
      case TokenKind.String:
      case TokenKind.Blob:
        return ParseLiteral();
      case TokenKind.Parameter:
        return ParseParameter();
      case TokenKind.LeftParen:
        {
          ++position;
          if (IsQueryStart(0))
          {
            var query = ParseSelectQuery();
            Expect(TokenKind.RightParen);
            return Node(new SubqueryExpr { Query = query }, start);
          }
          var first = ParseExpr();
          if (Current.Kind == TokenKind.Comma)
          {
            var row = new RowValueExpr();
            row.Items.Add(first);
            while (Accept(TokenKind.Comma))
              row.Items.Add(ParseExpr());
            Expect(TokenKind.RightParen);
            return Node(row, start);
          }
          Expect(TokenKind.RightParen);
          return first;
        }
      case TokenKind.QuotedIdentifier:
        return ParseIdentifierExpression();
      case TokenKind.Identifier:
        switch (t.Keyword)
        {
          case Keyword.Null:
            ++position;
            return Node(new LiteralExpr { Kind = LiteralKind.Null }, start);
          case Keyword.CurrentDate:
            ++position;
            return Node(new LiteralExpr { Kind = LiteralKind.CurrentDate }, start);
          case Keyword.CurrentTime:
            ++position;
            return Node(new LiteralExpr { Kind = LiteralKind.CurrentTime }, start);
          case Keyword.CurrentTimestamp:
            ++position;
            return Node(new LiteralExpr { Kind = LiteralKind.CurrentTimestamp }, start);
          case Keyword.Case:
            return ParseCase();
          case Keyword.Cast:
            if (Peek(1).Kind == TokenKind.LeftParen)
              return ParseCast();
            break;
          case Keyword.Exists:
            return ParseExists();
          case Keyword.Raise:
            if (Peek(1).Kind == TokenKind.LeftParen)
              return ParseRaise();
            break;
          case Keyword.Not:
            {
              // NOT in operand position, e.g. a = NOT b.
              ++position;
              Enter();
              var operand = ParseEquality();
              --depth;
              return Negation(operand, start);
            }
        }
        if (t.Keyword == Keyword.None && Peek(1).Kind != TokenKind.LeftParen && Peek(1).Kind != TokenKind.Dot)
        {
          if (AcceptWord("TRUE"))
            return Node(new LiteralExpr { Kind = LiteralKind.True }, start);
          if (AcceptWord("FALSE"))
            return Node(new LiteralExpr { Kind = LiteralKind.False }, start);
        }
        if (IsName(t) || (IsFunctionKeyword(t.Keyword) && Peek(1).Kind == TokenKind.LeftParen))
          return ParseIdentifierExpression();
        break;
    }
    throw ErrorNear(t);
  }

  Expr ParseIdentifierExpression()
  {
    var start = Current.Start;
    var t = tokens[position++];
    var name = NameOf(t);
    if (Current.Kind == TokenKind.LeftParen)
      return ParseFunctionCall(name, start);
    if (Accept(TokenKind.Dot))
    {
      var second = ParseName(allowString: true, allowJoinKeywords: true);
      if (Accept(TokenKind.Dot))
      {
        var third = ParseName(allowString: true, allowJoinKeywords: true);
        return Node(new ColumnExpr { Schema = name, Table = second, Column = third }, start);
      }
      return Node(new ColumnExpr { Table = name, Column = second }, start);
    }
    return Node(new ColumnExpr { Column = name }, start);
  }

  Expr ParseFunctionCall(string name, int start)
  {
    Expect(TokenKind.LeftParen);
    var function = new FunctionExpr { Name = name };
    if (Accept(TokenKind.Star))
    {
      function.Star = true;
      Expect(TokenKind.RightParen);
    }
    else if (!Accept(TokenKind.RightParen))
    {
      if (Accept(Keyword.Distinct))
        function.Distinct = true;
      else
        Accept(Keyword.All);
      ParseExprList(function.Arguments);
      if (Is(Keyword.Order))
        function.OrderBy = ParseOrderBy();
      Expect(TokenKind.RightParen);
    }
    if (Is(Keyword.Filter) && Peek(1).Kind == TokenKind.LeftParen)
    {
      position += 2;
      Expect(Keyword.Where);
      function.Filter = ParseExpr();
      Expect(TokenKind.RightParen);
    }
    if (Is(Keyword.Over))
    {
      if (Peek(1).Kind == TokenKind.LeftParen)
      {
        ++position;
        function.Over = ParseWindowSpec();
      }
      else if (IsName(Peek(1)))
      {
        ++position;
        function.OverName = ParseName();
      }
    }
    return Node(function, start);
  }

  Expr ParseCase()
  {
    var start = Current.Start;
    Expect(Keyword.Case);
    var expr = new CaseExpr();
    if (Is(Keyword.End))
      throw ErrorNear(Current);
    if (!Is(Keyword.When))
      expr.Operand = ParseExpr();
    while (Accept(Keyword.When))
    {
      var when = ParseExpr();
      Expect(Keyword.Then);
      var then = ParseExpr();
      expr.Branches.Add((when, then));
    }
    if (expr.Branches.Count == 0)
      throw ErrorNear(Current);
    if (Accept(Keyword.Else))
      expr.Else = ParseExpr();
    Expect(Keyword.End);
    return Node(expr, start);
  }

  Expr ParseCast()
  {
    var start = Current.Start;
    Expect(Keyword.Cast);
    Expect(TokenKind.LeftParen);
    var operand = ParseExpr();
    Expect(Keyword.As);
    if (!IsTypeNameStart())
      throw ErrorNear(Current);
    var type = ParseTypeName();
    Expect(TokenKind.RightParen);
    return Node(new CastExpr { Operand = operand, Type = type }, start);
  }

  Expr ParseExists()
  {
    var start = Current.Start;
    Expect(Keyword.Exists);
    Expect(TokenKind.LeftParen);
    var query = ParseSelectQuery();
    Expect(TokenKind.RightParen);
    return Node(new ExistsExpr { Query = query }, start);
  }

  Expr ParseRaise()
  {
    var start = Current.Start;
    Expect(Keyword.Raise);
    Expect(TokenKind.LeftParen);
    var raise = new RaiseExpr();
    if (Accept(Keyword.Ignore))
    {
      raise.Action = ConflictAction.Ignore;
    }
    else
    {
      if (Accept(Keyword.Rollback))
        raise.Action = ConflictAction.Rollback;
      else if (Accept(Keyword.Abort))
        raise.Action = ConflictAction.Abort;
      else
      {
        Expect(Keyword.Fail);
        raise.Action = ConflictAction.Fail;
      }
      Expect(TokenKind.Comma);
      raise.Message = ParseExpr();
    }
    Expect(TokenKind.RightParen);
    return Node(raise, start);
  }

  Expr ParseLiteral()
  {
    var t = tokens[position++];
    var literal = new LiteralExpr();
    switch (t.Kind)
    {
      case TokenKind.Integer:
        {
          var text = sql.Substring(t.Start, t.Length);
          literal.Text = text;
          if (text.Length > 2 && text[0] == '0' && (text[1] == 'x' || text[1] == 'X'))
          {
            if (text.Length - 2 > 16)
              throw Error($"hex literal too big: {text}", t);
            literal.Kind = LiteralKind.Integer;
#if NETSTANDARD2_0
            literal.Integer = (long)ulong.Parse(text.Substring(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
#else
            literal.Integer = (long)ulong.Parse(text.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
#endif
          }
          else if (long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value))
          {
            literal.Kind = LiteralKind.Integer;
            literal.Integer = value;
          }
          else
          {
            literal.Kind = LiteralKind.Real;
            literal.Text = text;
            literal.Real = double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
          }
          break;
        }
      case TokenKind.Real:
        {
          var text = sql.Substring(t.Start, t.Length);
          literal.Kind = LiteralKind.Real;
          literal.Text = text;
          literal.Real = double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
          break;
        }
      case TokenKind.String:
        literal.Kind = LiteralKind.String;
        literal.Text = Lexer.UnquoteString(sql, t);
        break;
      case TokenKind.Blob:
        literal.Kind = LiteralKind.Blob;
        literal.Blob = Lexer.DecodeBlob(sql, t);
        break;
      default:
        throw ErrorNear(t);
    }
    return Node(literal, t.Start);
  }

  Expr ParseParameter()
  {
    var t = tokens[position++];
    var parameter = new ParameterExpr();
    (parameters ??= []).Add(parameter);
    if (sql[t.Start] == '?')
    {
      if (t.Length == 1)
      {
        parameter.Index = ++largestParameter;
      }
      else
      {
#if NETSTANDARD2_0
        var digits = sql.Substring(t.Start + 1, t.Length - 1);
#else
        var digits = sql.AsSpan(t.Start + 1, t.Length - 1);
#endif
        if (!int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ||
            number < 1 || number > 32766)
          throw Error("variable number must be between ?1 and ?32766", t);
        parameter.Index = number;
        largestParameter = Math.Max(largestParameter, number);
      }
    }
    else
    {
      var name = sql.Substring(t.Start, t.Length);
      parameter.Name = name;
      namedParameters ??= new Dictionary<string, int>(StringComparer.Ordinal);
      if (!namedParameters.TryGetValue(name, out var index))
      {
        index = ++largestParameter;
        namedParameters[name] = index;
      }
      parameter.Index = index;
    }
    // As SQLite: a statement keeps a slot for each number up to its largest, which ? and names count on to.
    if (largestParameter > 32766)
      throw Error("too many SQL variables", t);
    return Node(parameter, t.Start);
  }
}
