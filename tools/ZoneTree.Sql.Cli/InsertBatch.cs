using ZoneTree.Sql.Execution;

namespace ZoneTree.Sql.Cli;

sealed partial class Shell
{
  sealed class InsertRun(ScriptFile file, ReadOnlyMemory<char> first)
  {
    public ReadOnlyMemory<char>? Lookahead { get; private set; }

    public ReadOnlyMemory<char>? Next()
    {
      if (!first.IsEmpty)
      {
        var line = first;
        first = default;
        return line;
      }
      var next = file.ReadLine();
      if (next.HasValue && SqlScanner.IsInsertLine(next.Value.Span, out var returning) && !returning)
        return next;
      Lookahead = next;
      return null;
    }
  }

  bool RunInserts(InsertBatch batch, ref long statements)
  {
    var local = ((EmbeddedSession)session).Session;
    var insert = batch.PrepareStreamBatch(local);
    var shared = insert == null ? null : new EmbeddedStatement(insert);
    for (var i = 0; i < batch.Count; i++)
    {
      if (stop.IsCancellationRequested)
        return false;
      ref var row = ref batch.Rows[i];
      ++statements;
      if (local.InTransaction && batch.TryBind(i, insert))
      {
        if (!RunStatement(row.Text, "INSERT", true, false, shared) && bail)
          return false;
        continue;
      }
      using var prepared = row.Syntax == null ? null :
          new EmbeddedStatement(new ZoneTreeSqlStatement(local, row.Sql, row.Syntax));
      var sql = prepared == null ? row.Text[..^1].TrimEnd() : row.Text;
      if (!RunStatement(sql, "INSERT", true, false, prepared) && bail)
        return false;
    }
    batch.Clear();
    return true;
  }
}
