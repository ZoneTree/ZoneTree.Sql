using ZoneTree.Sql.Execution;

namespace ZoneTree.Sql.Cli;

sealed partial class Shell
{
  // Keep the response path for statements that could produce rows.
  static bool CanStreamInsert(string line) =>
      !line.Contains("RETURNING", StringComparison.OrdinalIgnoreCase);

  sealed class InsertRun(StreamReader file, string first)
  {
    public string Lookahead { get; private set; }

    public string Next()
    {
      if (first != null)
      {
        var line = first;
        first = null;
        return line;
      }
      var next = file.ReadLine();
      if (next != null && CanStreamInsert(next) && SqlScanner.IsInsertLine(next))
        return next;
      Lookahead = next;
      return null;
    }

    public string Reposition(long lineNumber)
    {
      file.DiscardBufferedData();
      file.BaseStream.Seek(0, SeekOrigin.Begin);
      for (long i = 1; i < lineNumber; ++i)
        if (file.ReadLine() == null)
          throw new EndOfStreamException();
      return file.ReadLine();
    }
  }

  bool RunInserts(InsertBatch batch, ref long statements)
  {
    var local = ((EmbeddedSession)session).Session;
    using var insert = batch.Prepare(local);
    var shared = insert == null ? null : new EmbeddedStatement(insert);
    for (var i = 0; i < batch.Count; i++)
    {
      if (stop.IsCancellationRequested)
        return false;
      ref var row = ref batch.Rows[i];
      ++statements;
      if (local.InTransaction && batch.TryBind(i, insert))
      {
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
