using ZoneTree.Sql.Binding;
using ZoneTree.Sql.Parsing;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Cli;

sealed partial class Shell
{
  // Only the session thread executes statements. Workers read literals into separate
  // buffers using the column types of one prepared INSERT.
  sealed class InsertBatch
  {
    public struct Row
    {
      public string Sql;
      public SqlValue[] Parameters;
      public InsertStatement Syntax;
    }

    const int Capacity = 256;
    const int MinimumParallelRows = 32;

    public readonly Row[] Rows = new Row[Capacity];
    readonly SqlValue[][] buffers = new SqlValue[Capacity][];
    readonly List<Token>[] tokens = new List<Token>[Math.Min(4, Environment.ProcessorCount)];
    public int Count;
    int chars;

    public bool Full => Count == Rows.Length || chars >= 256 * 1024;

    public void Add(string sql)
    {
      Rows[Count++].Sql = sql;
      chars += sql.Length;
    }

    public void Clear()
    {
      for (var i = 0; i < Count; ++i)
        if (buffers[i] != null)
          Array.Clear(buffers[i]);
      Array.Clear(Rows, 0, Count);
      Count = chars = 0;
    }

    // Let the parser establish the target, column order and single VALUES row once.
    // Require the identical prefix through '(' and exactly one token per value below.
    public ZoneTreeSqlStatement Prepare(ZoneTreeSqlSession session, out string prefix, out SqlType[] types)
    {
      prefix = null;
      types = null;
      if (Count < MinimumParallelRows)
        return null;
      ZoneTreeSqlStatement statement = null;
      try
      {
        var sql = Rows[0].Sql;
        if (SqlParser.Parse(sql) is not [InsertStatement { IsLiteralRow: true } insert])
          return null;
        var row = insert.Values[0];
        var head = sql.AsSpan(0, row[0].Start).TrimEnd();
        if (!head.EndsWith("("))
          return null;
        var start = head.ToString();
        statement = session.Prepare(start + string.Join(',', Enumerable.Repeat("?", row.Count)) + ")");
        if (statement.Syntax is not InsertStatement { Values: [var parameters] } ||
            statement.ParameterCount != row.Count || !parameters.TrueForAll(static p => p is ParameterExpr))
        {
          statement.Dispose();
          return null;
        }
        types = statement.InsertParameterTypes();
        prefix = start;
        return statement;
      }
      catch (Exception e) when (IsReportable(e))
      {
        statement?.Dispose();
        return null; // Report errors against the original SQL in file order.
      }
    }

    SqlValue[] Buffer(int i, int width)
    {
      if (buffers[i]?.Length != width)
        buffers[i] = new SqlValue[width];
      return buffers[i];
    }

    bool TryReadRow(int index, int offset, List<Token> tokens, SqlType[] types)
    {
      var sql = Rows[index].Sql;
      Lexer.Tokenize(sql, tokens, offset);
      if (types.Length == 0 || tokens.Count != 2 * types.Length + 2 || tokens[^3].Kind != TokenKind.RightParen ||
          tokens[^2].Kind != TokenKind.Semicolon)
        return false;
      var buffer = Buffer(index, types.Length);
      for (var i = 0; i < types.Length; ++i)
      {
        if (i > 0 && tokens[2 * i - 1].Kind != TokenKind.Comma)
          return false;
        if (!Binder.TryBindToken(sql, tokens[2 * i], types[i], out buffer[i]))
          return false;
      }
      return true;
    }

    public void Parse(InsertStatement target, string prefix, SqlType[] types)
    {
      if (Count < MinimumParallelRows)
        return;
      var workers = tokens.Length;
      Parallel.For(0, workers, worker =>
      {
        var scratch = tokens[worker] ??= [];
        var end = Count * (worker + 1) / workers;
        for (var i = Count * worker / workers; i < end; i++)
        {
          ref var row = ref Rows[i];
          try
          {
            if (prefix != null && row.Sql.StartsWith(prefix, StringComparison.Ordinal) &&
                TryReadRow(i, prefix.Length, scratch, types))
            {
              row.Parameters = buffers[i];
              continue;
            }
            if (SqlParser.Parse(row.Sql) is not [InsertStatement { IsLiteralRow: true } insert])
              continue;
            row.Syntax = insert;
            if (target == null || !insert.SameTarget(target) || insert.Values[0].Count != types.Length)
              continue;
            // Same target with different spacing or more complex literals (e.g. DECIMAL).
            var values = Buffer(i, types.Length);
            for (var j = 0; j < types.Length; j++)
              values[j] = Binder.BindConstant((LiteralExpr)insert.Values[0][j], types[j]).Value;
            row.Parameters = values;
          }
          catch (Exception e) when (IsReportable(e))
          {
            // Let the normal statement path report the error in file order, respecting --bail.
          }
        }
      });
    }
  }

  bool RunInserts(InsertBatch batch, ref long statements)
  {
    var local = ((EmbeddedSession)session).Session;
    using var insert = batch.Prepare(local, out var prefix, out var types);
    var shared = insert == null ? null : new EmbeddedStatement(insert);
    batch.Parse((InsertStatement)insert?.Syntax, prefix, types);
    for (var i = 0; i < batch.Count; i++)
    {
      if (stop.IsCancellationRequested)
        return false;
      ref var row = ref batch.Rows[i];
      ++statements;
      if (row.Parameters != null && local.InTransaction)
      {
        for (var j = 0; j < row.Parameters.Length; ++j)
          insert.Bind(j + 1, row.Parameters[j]);
        if (!RunStatement(row.Sql, "INSERT", true, false, shared) && bail)
          return false;
        continue;
      }
      using var prepared = row.Syntax == null ? null :
          new EmbeddedStatement(new ZoneTreeSqlStatement(local, row.Sql, row.Syntax));
      var sql = prepared == null ? row.Sql[..^1].TrimEnd() : row.Sql;
      if (!RunStatement(sql, "INSERT", true, false, prepared) && bail)
        return false;
    }
    batch.Clear();
    return true;
  }
}
