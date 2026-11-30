using ZoneTree.Sql.Catalog;
using ZoneTree.Sql.Parsing;
using ZoneTree.Sql.Planning;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Execution;

/// <summary>
/// SQLite's PRAGMAs that apply to ZoneTree.Sql.
/// </summary>
internal static class Pragmas
{
  sealed class Result
  {
    public readonly List<OutputColumn> Columns = [];
    public ColumnStore Rows;
    DataChunk one;

    public Result(params (string Name, SqlType Type)[] columns)
    {
      foreach (var (name, type) in columns)
        Columns.Add(new OutputColumn(name, type));
      Rows = new ColumnStore(columns.Select(c => c.Type).ToArray());
    }

    public void Add(params SqlValue[] values)
    {
      one ??= new DataChunk(Columns.Select(c => c.Type).ToArray(), 1);
      for (var i = 0; i < values.Length; ++i)
        one.Columns[i].Set(0, in values[i]);
      one.Count = 1;
      Rows.AppendRow(one, 0);
    }
  }

  static string Argument(PragmaStatement p) => p.Value switch
  {
    null => null,
    LiteralExpr { Kind: LiteralKind.String } s => s.Text,
    LiteralExpr { Kind: LiteralKind.Integer } i => i.Integer.ToString(System.Globalization.CultureInfo.InvariantCulture),
    LiteralExpr { Kind: LiteralKind.True } => "1",
    LiteralExpr { Kind: LiteralKind.False } => "0",
    ColumnExpr c => c.Column,
    UnaryExpr { Operator: UnaryOperator.Negate, Operand: LiteralExpr { Kind: LiteralKind.Integer } i } => (-i.Integer).ToString(System.Globalization.CultureInfo.InvariantCulture),
    _ => throw ZoneSqlException.Error("unsupported PRAGMA argument"),
  };

  static bool Flag(string value) => value.ToLowerInvariant() switch
  {
    "1" or "on" or "true" or "yes" => true,
    "0" or "off" or "false" or "no" => false,
    _ => throw ZoneSqlException.Error($"invalid boolean: {value}"),
  };

  public static (List<OutputColumn>, ColumnStore) Execute(ZoneSqlSession session, PragmaStatement pragma, string sql)
  {
    var name = pragma.Name.Name.ToLowerInvariant();
    var argument = Argument(pragma);
    var catalog = session.Catalog;
    switch (name)
    {
      case "table_info":
      case "table_xinfo":
        {
          var r = new Result(("cid", SqlType.Integer), ("name", SqlType.Text), ("type", SqlType.Text), ("notnull", SqlType.Integer), ("dflt_value", SqlType.Text), ("pk", SqlType.Integer));
          var table = argument == null ? null : catalog.FindTable(argument);
          if (table != null)
          {
            foreach (var c in table.Columns)
            {
              r.Add(SqlValue.Integer(c.Ordinal), SqlValue.Text(c.Name), SqlValue.Text(c.DeclaredType ?? c.Type.DeclaredName()),
                  SqlValue.Integer(c.NotNull ? 1 : 0), c.DefaultSql == null ? SqlValue.NullOf(SqlType.Text) : SqlValue.Text(c.DefaultSql),
                  SqlValue.Integer(c.PrimaryKeyPosition + 1));
            }
          }
          return (r.Columns, r.Rows);
        }
      case "index_list":
        {
          var r = new Result(("seq", SqlType.Integer), ("name", SqlType.Text), ("unique", SqlType.Integer), ("origin", SqlType.Text), ("partial", SqlType.Integer));
          var table = argument == null ? null : catalog.FindTable(argument);
          if (table != null)
          {
            var seq = 0;
            foreach (var index in table.Indexes)
            {
              r.Add(SqlValue.Integer(seq++), SqlValue.Text(index.Name), SqlValue.Integer(index.Unique ? 1 : 0),
                  SqlValue.Text(index.IsAutoIndex ? "u" : "c"), SqlValue.Integer(index.Where != null ? 1 : 0));
            }
          }
          return (r.Columns, r.Rows);
        }
      case "index_info":
      case "index_xinfo":
        {
          var r = new Result(("seqno", SqlType.Integer), ("cid", SqlType.Integer), ("name", SqlType.Text));
          var index = argument == null ? null : catalog.FindIndex(argument);
          if (index != null)
          {
            var seq = 0;
            foreach (var c in index.Columns)
            {
              var columnName = c.Ordinal < index.Table.Columns.Length ? index.Table.Columns[c.Ordinal].Name : "rowid";
              r.Add(SqlValue.Integer(seq++), SqlValue.Integer(c.Ordinal < index.Table.Columns.Length ? c.Ordinal : -1), SqlValue.Text(columnName));
            }
          }
          return (r.Columns, r.Rows);
        }
      case "table_list":
        {
          var r = new Result(("schema", SqlType.Text), ("name", SqlType.Text), ("type", SqlType.Text), ("ncol", SqlType.Integer), ("wr", SqlType.Integer), ("strict", SqlType.Integer));
          foreach (var t in catalog.Tables.Values.OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase))
            r.Add(SqlValue.Text("main"), SqlValue.Text(t.Name), SqlValue.Text("table"), SqlValue.Integer(t.Columns.Length), SqlValue.Integer(t.IsRowidTable ? 0 : 1), SqlValue.Integer(1));
          foreach (var v in catalog.Views.Values.OrderBy(v => v.Name, StringComparer.OrdinalIgnoreCase))
            r.Add(SqlValue.Text("main"), SqlValue.Text(v.Name), SqlValue.Text("view"), SqlValue.Integer(0), SqlValue.Integer(0), SqlValue.Integer(0));
          return (r.Columns, r.Rows);
        }
      case "synchronous":
        {
          if (argument != null)
          {
            session.Synchronous = argument.ToLowerInvariant() switch
            {
              "0" or "off" => SynchronousMode.Off,
              "1" or "normal" => SynchronousMode.Normal,
              "2" or "3" or "full" or "extra" => SynchronousMode.Full,
              _ => throw ZoneSqlException.Error($"invalid synchronous mode: {argument}"),
            };
            return ([], null);
          }
          var r = new Result(("synchronous", SqlType.Integer));
          r.Add(SqlValue.Integer((int)session.Synchronous));
          return (r.Columns, r.Rows);
        }
      case "foreign_keys":
        return Boolean(session, argument, v => session.ForeignKeys = v, () => session.ForeignKeys, "foreign_keys");
      case "case_sensitive_like":
        return Boolean(session, argument, v => session.CaseSensitiveLike = v, () => session.CaseSensitiveLike, "case_sensitive_like");
      case "busy_timeout":
        {
          if (argument != null)
            session.BusyTimeout = TimeSpan.FromMilliseconds(long.Parse(argument, System.Globalization.CultureInfo.InvariantCulture));
          var r = new Result(("timeout", SqlType.Integer));
          r.Add(SqlValue.Integer((long)session.BusyTimeout.TotalMilliseconds));
          return (r.Columns, r.Rows);
        }
      case "journal_mode":
        {
          var r = new Result(("journal_mode", SqlType.Text));
          r.Add(SqlValue.Text("wal"));
          return (r.Columns, r.Rows);
        }
      case "encoding":
        {
          var r = new Result(("encoding", SqlType.Text));
          r.Add(SqlValue.Text("UTF-8"));
          return (r.Columns, r.Rows);
        }
      case "integrity_check":
      case "quick_check":
        {
          var r = new Result((name, SqlType.Text));
          var problems = IntegrityCheck.Run(session.Database, catalog);
          if (problems.Count == 0)
            r.Add(SqlValue.Text("ok"));
          foreach (var p in problems.Take(100))
            r.Add(SqlValue.Text(p));
          return (r.Columns, r.Rows);
        }
      case "user_version":
      case "application_id":
      case "schema_version":
        {
          if (argument != null)
            return ([], null);
          var r = new Result((name, SqlType.Integer));
          r.Add(SqlValue.Integer(0));
          return (r.Columns, r.Rows);
        }
      case "cache_size":
      case "page_size":
      case "mmap_size":
      case "temp_store":
      case "locking_mode":
      case "wal_autocheckpoint":
      case "optimize":
      case "automatic_index":
      case "recursive_triggers":
        // Accepted for compatibility; ZoneTree manages its own caches and files.
        return ([], null);
      default:
        throw ZoneSqlException.Error($"unknown pragma: {pragma.Name.Name}");
    }
  }

  static (List<OutputColumn>, ColumnStore) Boolean(ZoneSqlSession session, string argument, Action<bool> set, Func<bool> get, string name)
  {
    if (argument != null)
    {
      set(Flag(argument));
      return ([], null);
    }
    var r = new Result((name, SqlType.Integer));
    r.Add(SqlValue.Integer(get() ? 1 : 0));
    return (r.Columns, r.Rows);
  }
}
