using System.Text;
using ZoneTree.Sql.Parsing;

namespace ZoneTree.Sql.Execution;

/// <summary>
/// Rewrites stored SQL when ALTER TABLE RENAME COLUMN renames a column, as SQLite does:
/// the column's references in the table's CREATE statement, its CHECK and generated
/// expressions, its indexes, and the REFERENCES clauses that name it.
/// </summary>
internal static class ColumnRenamer
{
  static bool Is(string name, string column) => string.Equals(name, column, StringComparison.OrdinalIgnoreCase);

  /// <summary>A column name as SQL: bare when that reads back the same, else quoted.</summary>
  public static string Quote(string name) =>
      name.Length > 0 && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') && !char.IsAsciiDigit(name[0]) && KeywordTable.Find(name) == Keyword.None
          ? name
          : "\"" + name.Replace("\"", "\"\"") + "\"";

  // Row expressions have a single table in scope. Preserve the schema
  // qualifier and change only the part of the name that was renamed.
  static IEnumerable<(int Start, int End, string Text)> References(Expr expr, string old, string newName, bool renameTable = false)
  {
    foreach (var node in SqlNodes.Descendants(expr))
    {
      if (node is not ColumnExpr c || !Is(renameTable ? c.Table : c.Column, old))
        continue;
      var schema = c.Schema == null ? "" : Quote(c.Schema) + ".";
      var table = c.Table == null ? "" : (renameTable ? QuoteTable(newName) : Quote(c.Table)) + ".";
      yield return (c.Start, c.End, schema + table + Quote(renameTable ? c.Column : newName));
    }
  }

  /// <summary>The identifiers equal to a column's name between a token and the next ')'.</summary>
  static IEnumerable<(int Start, int End, string Text)> ListNames(string sql, List<Token> tokens, int from, string column, string newName)
  {
    for (var i = from; i < tokens.Count && tokens[i].Kind != TokenKind.RightParen; ++i)
    {
      if (Name(sql, tokens[i]) is { } name && Is(name, column))
        yield return (tokens[i].Start, tokens[i].End, Quote(newName));
    }
  }

  static string Name(string sql, in Token token) => token.Kind switch
  {
    TokenKind.Identifier => sql[token.Start..token.End],
    TokenKind.QuotedIdentifier => Lexer.UnquoteIdentifier(sql, token),
    _ => null,
  };

  /// <summary>The index of the first token at or after a position.</summary>
  static int TokenAt(List<Token> tokens, int position)
  {
    var i = 0;
    while (i < tokens.Count && tokens[i].Start < position)
      ++i;
    return i;
  }

  /// <summary>The first '(' at or after a token, and the token after it.</summary>
  static int AfterParen(List<Token> tokens, int from, int end)
  {
    for (var i = from; i < tokens.Count && tokens[i].Start < end; ++i)
    {
      if (tokens[i].Kind == TokenKind.LeftParen)
        return i + 1;
    }
    return -1;
  }

  /// <summary>A table name as SQLite writes it after ALTER TABLE RENAME TO: always quoted.</summary>
  public static string QuoteTable(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";

  /// <summary>The name after the first ON keyword, if it is the table: CREATE INDEX and CREATE TRIGGER headers.</summary>
  public static IEnumerable<(int Start, int End, string Text)> TableAfterOn(string sql, string table, string newName)
  {
    var tokens = Lexer.Tokenize(sql);
    var on = tokens.FindIndex(t => t.Keyword == Keyword.On);
    if (on < 0)
      yield break;
    var i = on + 1;
    // A schema qualifier: main.t.
    if (i + 2 < tokens.Count && tokens[i + 1].Kind == TokenKind.Dot)
      i += 2;
    if (i < tokens.Count && Name(sql, tokens[i]) is { } name && Is(name, table))
      yield return (tokens[i].Start, tokens[i].End, QuoteTable(newName));
  }

  /// <summary>A CREATE TABLE statement whose REFERENCES clauses name a renamed table, rewritten.</summary>
  public static string ReferencedTable(string sql, string table, string newName)
  {
    if (sql == null)
      return null;
    var s = (CreateTableStatement)SqlParser.ParseOne(sql);
    var tokens = Lexer.Tokenize(sql);
    var edits = new List<(int Start, int End, string Text)>();
    IEnumerable<ForeignKeyClause> clauses = s.Columns.SelectMany(c => c.Constraints).Select(c => c.ForeignKey)
        .Concat(s.Constraints.Select(c => c.ForeignKey)).Where(fk => fk != null && Is(fk.Table, table));
    foreach (var fk in clauses)
    {
      // REFERENCES name: the first name of the clause.
      for (var i = TokenAt(tokens, fk.Start); i < tokens.Count && tokens[i].Start < fk.End; ++i)
      {
        if (Name(sql, tokens[i]) is { } name && Is(name, table))
        {
          edits.Add((tokens[i].Start, tokens[i].End, QuoteTable(newName)));
          break;
        }
      }
    }
    return Apply(sql, edits);
  }

  /// <summary>Column references found by binding, renamed: their qualifiers stay.</summary>
  public static IEnumerable<(int Start, int End, string Text)> Renamed(IEnumerable<ColumnExpr> references, string newName) =>
      references.Select(c => (c.Start, c.End,
          (c.Schema != null ? Quote(c.Schema) + "." : "") + (c.Table != null ? Quote(c.Table) + "." : "") + Quote(newName)));

  /// <summary>
  /// A trigger's statement with the column renamed: the references binding found, and the
  /// column lists naming the renamed table's column: UPDATE OF, INSERT INTO t (...), and
  /// UPDATE t SET targets.
  /// </summary>
  public static string Trigger(string sql, IEnumerable<ColumnExpr> references, bool onTarget,
      HashSet<SqlNode> tableReferences, string column, string newName)
  {
    var s = (CreateTriggerStatement)SqlParser.ParseOne(sql);
    var tokens = Lexer.Tokenize(sql);
    var edits = Renamed(references, newName).ToList();
    if (s.UpdateColumns != null && onTarget)
    {
      // UPDATE OF a, b ON t: the names after OF.
      var of = tokens.FindIndex(t => t.Keyword == Keyword.Of);
      for (var i = of + 1; of >= 0 && i < tokens.Count && tokens[i].Keyword != Keyword.On; ++i)
      {
        if (Name(sql, tokens[i]) is { } name && Is(name, column))
          edits.Add((tokens[i].Start, tokens[i].End, Quote(newName)));
      }
    }
    foreach (var step in s.Body)
    {
      switch (step)
      {
        case InsertStatement insert when Targets(insert.Table):
          if (insert.Columns != null)
          {
            var open = AfterParen(tokens, TokenAt(tokens, insert.Table.End), sql.Length);
            if (open > 0)
              edits.AddRange(ListNames(sql, tokens, open, column, newName));
          }
          foreach (var upsert in insert.Upserts)
            if (upsert.Sets != null)
              RenameSets(upsert.Sets);
          break;
        case UpdateStatement update when Targets(update.Table):
          RenameSets(update.Sets);
          break;
      }
    }
    return Apply(sql, edits);

    // The trigger was reparsed, so compare positions of bound target names.
    bool Targets(ObjectName name) => tableReferences.Any(n => n is ObjectName && n.Start == name.Start);

    void RenameSets(List<SetClause> sets)
    {
      foreach (var set in sets)
      {
        for (var i = TokenAt(tokens, set.Start); i < tokens.Count && tokens[i].Start < set.Value.Start && tokens[i].Kind != TokenKind.Equal; ++i)
        {
          if (Name(sql, tokens[i]) is { } name && Is(name, column))
            edits.Add((tokens[i].Start, tokens[i].End, Quote(newName)));
        }
      }
    }
  }

  public static string Apply(string sql, IEnumerable<(int Start, int End, string Text)> edits)
  {
    var sb = new StringBuilder(sql);
    foreach (var (start, end, text) in edits.DistinctBy(e => e.Start).OrderByDescending(e => e.Start))
      sb.Remove(start, end - start).Insert(start, text);
    return sb.ToString();
  }

  /// <summary>
  /// The constraints written on a column's definition, which ALTER TABLE DROP COLUMN drops
  /// with it: the texts of its CHECK expressions and the tables its REFERENCES name.
  /// </summary>
  public static (List<(string Name, string Sql)> Checks, List<string> References) ColumnConstraints(string sql, string column)
  {
    var checks = new List<(string Name, string Sql)>();
    var references = new List<string>();
    if (sql == null)
      return (checks, references);
    var s = (CreateTableStatement)SqlParser.ParseOne(sql);
    var definition = s.Columns.FirstOrDefault(d => Is(d.Name, column));
    foreach (var c in definition?.Constraints ?? [])
    {
      if (c.Kind == ColumnConstraintKind.Check && c.Expression != null)
        checks.Add((c.Name, sql[c.Expression.Start..c.Expression.End]));
      if (c.ForeignKey != null)
        references.Add(c.ForeignKey.Table);
    }
    return (checks, references);
  }

  /// <summary>A CREATE TABLE statement without a column's definition.</summary>
  public static string DropColumn(string sql, string column)
  {
    if (sql == null)
      return null;
    var s = (CreateTableStatement)SqlParser.ParseOne(sql);
    var i = s.Columns.FindIndex(d => Is(d.Name, column));
    if (i < 0)
      return sql;
    var definition = s.Columns[i];
    // From the end of the definition before, or, for the first, up to the next one.
    if (i > 0)
      return sql[..s.Columns[i - 1].End] + sql[definition.End..];
    var next = i + 1 < s.Columns.Count ? s.Columns[i + 1].Start : s.Constraints.Count > 0 ? s.Constraints[0].Start : definition.End;
    return sql[..definition.Start] + sql[next..];
  }

  /// <summary>The CREATE TABLE name and qualifiers of its row expressions.</summary>
  public static string RenameTable(string sql, string old, string newName)
  {
    if (sql == null)
      return null;
    var s = (CreateTableStatement)SqlParser.ParseOne(sql);
    var schema = s.Name.Schema == null ? "" : Quote(s.Name.Schema) + ".";
    var edits = new List<(int, int, string)> { (s.Name.Start, s.Name.End, schema + QuoteTable(newName)) };
    foreach (var column in s.Columns)
      foreach (var constraint in column.Constraints)
        edits.AddRange(References(constraint.Expression, old, newName, renameTable: true));
    foreach (var constraint in s.Constraints)
    {
      edits.AddRange(References(constraint.Check, old, newName, renameTable: true));
      foreach (var key in constraint.Columns ?? [])
        edits.AddRange(References(key.Expression, old, newName, renameTable: true));
    }
    return Apply(sql, edits);
  }

  /// <summary>A CHECK or generated column expression with its references renamed.</summary>
  public static string Expression(string sql, string old, string newName, bool renameTable)
  {
    if (sql == null)
      return null;
    const string Prefix = "SELECT ";
    var text = Prefix + sql;
    var statement = (SelectStatement)SqlParser.ParseOne(text);
    var expr = ((SelectCore)statement.Query.Body).Columns[0].Expression;
    return Apply(text, References(expr, old, newName, renameTable))[Prefix.Length..];
  }

  /// <summary>A CREATE INDEX statement on the renamed column's table, rewritten.</summary>
  public static string Index(string sql, string old, string newName, bool renameTable)
  {
    if (sql == null)
      return null;
    var s = (CreateIndexStatement)SqlParser.ParseOne(sql);
    var edits = s.Columns.SelectMany(c => References(c.Expression, old, newName, renameTable))
        .Concat(References(s.Where, old, newName, renameTable)).ToList();
    if (renameTable)
      edits.AddRange(TableAfterOn(sql, old, newName));
    else if (s.Include != null)
    {
      var tokens = Lexer.Tokenize(sql);
      var after = TokenAt(tokens, s.Columns[^1].End);
      // INCLUDE (columns) follows the key's ')'.
      for (var i = after; i < tokens.Count; ++i)
      {
        if (tokens[i].Kind == TokenKind.Identifier && Is(sql[tokens[i].Start..tokens[i].End], "INCLUDE"))
        {
          var open = AfterParen(tokens, i, sql.Length);
          if (open > 0)
            edits.AddRange(ListNames(sql, tokens, open, old, newName));
          break;
        }
      }
    }
    return Apply(sql, edits);
  }

  /// <summary>
  /// A CREATE TABLE statement rewritten. When the table is the renamed column's, its
  /// definition and references are renamed; parent names references to it in REFERENCES
  /// clauses, of this table or another.
  /// </summary>
  public static string Table(string sql, bool own, string parent, string column, string newName)
  {
    if (sql == null)
      return null;
    var s = (CreateTableStatement)SqlParser.ParseOne(sql);
    var tokens = Lexer.Tokenize(sql);
    var edits = new List<(int Start, int End, string Text)>();
    void References(ForeignKeyClause fk)
    {
      if (fk?.Columns == null || !Is(fk.Table, parent))
        return;
      var open = AfterParen(tokens, TokenAt(tokens, fk.Start), fk.End);
      if (open > 0)
        edits.AddRange(ListNames(sql, tokens, open, column, newName));
    }
    foreach (var d in s.Columns)
    {
      if (own && Is(d.Name, column))
      {
        var t = tokens[TokenAt(tokens, d.Start)];
        edits.Add((t.Start, t.End, Quote(newName)));
      }
      foreach (var c in d.Constraints)
      {
        if (own)
          edits.AddRange(ColumnRenamer.References(c.Expression, column, newName));
        References(c.ForeignKey);
      }
    }
    foreach (var c in s.Constraints)
    {
      if (own)
      {
        foreach (var ic in c.Columns ?? [])
          edits.AddRange(ColumnRenamer.References(ic.Expression, column, newName));
        edits.AddRange(ColumnRenamer.References(c.Check, column, newName));
        if (c.ForeignKeyColumns != null)
        {
          var open = AfterParen(tokens, TokenAt(tokens, c.Start), c.End);
          if (open > 0)
            edits.AddRange(ListNames(sql, tokens, open, column, newName));
        }
      }
      References(c.ForeignKey);
    }
    return Apply(sql, edits);
  }
}
