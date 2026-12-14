using System.Text;
using SQLitePCL;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Query;

// One shared ZoneTree database per sample, one session or SQLite connection per reader.
sealed class Connection : IDisposable
{
  readonly ZoneTreeSqlSession session;
  readonly sqlite3 sqlite;

  public Connection(ZoneTreeSqlDatabase database) => session = database.OpenSession();

  public Connection(string path)
  {
    Check(raw.sqlite3_open_v2(path, out sqlite, raw.SQLITE_OPEN_READONLY | raw.SQLITE_OPEN_NOMUTEX, null));
    Check(raw.sqlite3_exec(sqlite, "PRAGMA synchronous=NORMAL; PRAGMA cache_size=-1048576; " +
      "PRAGMA mmap_size=1073741824; PRAGMA temp_store=MEMORY;"));
  }

  public void Check(int status)
  {
    if (status != raw.SQLITE_OK)
      throw new InvalidOperationException(raw.sqlite3_errmsg(sqlite).utf8_to_string());
  }

  public Statement Prepare(string sql)
  {
    if (session != null)
      return new Statement(session.Prepare(sql));
    Check(raw.sqlite3_prepare_v2(sqlite, sql, out var s));
    return new Statement(this, s);
  }

  public void Dispose()
  {
    session?.Dispose();
    if (sqlite != null)
      Check(raw.sqlite3_close_v2(sqlite));
  }
}

readonly struct Statement : IDisposable
{
  readonly ZoneTreeSqlStatement zone;
  readonly Connection connection;
  readonly sqlite3_stmt sqlite;

  public Statement(ZoneTreeSqlStatement statement) => zone = statement;
  public Statement(Connection owner, sqlite3_stmt statement) => (connection, sqlite) = (owner, statement);

  // The verification pass collects all fields. Timed runs read the same columns
  // without formatting, copying strings or building a result collection.
  public long Read(object[] values, List<string> rows = null)
  {
    var row = rows == null ? null : new StringBuilder();
    long sum = 0;
    if (zone != null)
    {
      for (var i = 0; i < values.Length; i++)
      {
        if (values[i] is int n)
          zone.Bind(i + 1, n);
        else
          zone.Bind(i + 1, (string)values[i]);
      }
      // Fetch the width once per execution, after the first row so EXPLAIN
      // and the actual bound plan have their final result columns.
      var count = -1;
      while (zone.Step())
      {
        if (count < 0)
          count = zone.ColumnCount;
        for (var c = 0; c < count; c++)
        {
          var v = zone.GetValue(c);
          if (v.IsNull)
          {
            row?.Append(@"\N|");
            continue;
          }
          switch (v.Type)
          {
            case SqlType.Text:
            case SqlType.Blob:
              sum += Text(v.Span, row);
              break;
            case SqlType.Real:
            case SqlType.Decimal:
              sum += Number(v.ToDouble(), row);
              break;
            case SqlType.Timestamp:
            case SqlType.Date:
              sum += v.Int64;
              row?.Append(v.ToString()).Append('|');
              break;
            default:
              sum += v.Int64;
              row?.Append(v.Int64).Append('|');
              break;
          }
        }
        rows?.Add(row.ToString());
        row?.Clear();
      }
    }
    else
    {
      for (var i = 0; i < values.Length; i++)
        connection.Check(values[i] is int n ? raw.sqlite3_bind_int64(sqlite, i + 1, n)
          : raw.sqlite3_bind_text(sqlite, i + 1, (string)values[i]));
      var count = -1;
      int status;
      while ((status = raw.sqlite3_step(sqlite)) == raw.SQLITE_ROW)
      {
        if (count < 0)
          count = raw.sqlite3_column_count(sqlite);
        for (var c = 0; c < count; c++)
        {
          switch (raw.sqlite3_column_type(sqlite, c))
          {
            case raw.SQLITE_NULL:
              row?.Append(@"\N|");
              break;
            case raw.SQLITE_INTEGER:
              var n = raw.sqlite3_column_int64(sqlite, c);
              sum += n;
              row?.Append(n).Append('|');
              break;
            case raw.SQLITE_FLOAT:
              sum += Number(raw.sqlite3_column_double(sqlite, c), row);
              break;
            default:
              sum += Text(raw.sqlite3_column_blob(sqlite, c), row);
              break;
          }
        }
        rows?.Add(row.ToString());
        row?.Clear();
      }
      if (status != raw.SQLITE_DONE)
        connection.Check(status);
    }
    return sum;
  }

  static long Number(double value, StringBuilder row)
  {
    row?.Append(value.ToString("0.######")).Append('|');
    return BitConverter.DoubleToInt64Bits(value);
  }

  static int Text(ReadOnlySpan<byte> bytes, StringBuilder row)
  {
    if (row != null)
    {
      // SQLite stores the samples' DATE and TIMESTAMP values as ISO strings.
      if (bytes.Length == 23 && bytes[10] == ' ' && bytes.EndsWith(".000"u8))
        bytes = bytes[..19];
      row.Append(Encoding.UTF8.GetString(bytes).Replace(@"\", @"\\").Replace("|", @"\|")).Append('|');
    }
    return bytes.IsEmpty ? 0 : bytes.Length + bytes[0] + bytes[^1];
  }

  public void Reset()
  {
    if (zone != null)
      zone.Reset();
    else
      connection.Check(raw.sqlite3_reset(sqlite));
  }

  public void Dispose()
  {
    if (zone != null)
      zone.Dispose();
    else if (sqlite != null)
      connection.Check(raw.sqlite3_finalize(sqlite));
  }
}

sealed class Execution(Connection connection, Query query, bool prepared) : IDisposable
{
  readonly Statement statement = prepared ? connection.Prepare(query.Sql) : default;

  public long Run(int index, List<string> rows = null)
  {
    if (!prepared)
    {
      using var literal = connection.Prepare(query.Literals[index]);
      return literal.Read([], rows);
    }
    var result = statement.Read(query.Inputs[index], rows);
    statement.Reset();
    return result;
  }

  public void Dispose() => statement.Dispose();
}
