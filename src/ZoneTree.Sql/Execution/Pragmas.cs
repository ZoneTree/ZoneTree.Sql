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
    _ => throw ZoneTreeSqlException.Error("unsupported PRAGMA argument"),
  };

  static bool Flag(string value) => value.ToLowerInvariant() switch
  {
    "1" or "on" or "true" or "yes" => true,
    "0" or "off" or "false" or "no" => false,
    _ => throw ZoneTreeSqlException.Error($"invalid boolean: {value}"),
  };

  static string ActionName(ForeignKeyAction action) => action switch
  {
    ForeignKeyAction.Restrict => "RESTRICT",
    ForeignKeyAction.SetNull => "SET NULL",
    ForeignKeyAction.SetDefault => "SET DEFAULT",
    ForeignKeyAction.Cascade => "CASCADE",
    _ => "NO ACTION",
  };

  static string Quote(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";

  /// <summary>
  /// PRAGMA foreign_key_check: the child rows, of one table or all, whose keys have no
  /// parent row; by table, rowid and key id as SQLite lists them. A WITHOUT ROWID table
  /// reports NULL rowids.
  /// </summary>
  static (List<OutputColumn>, ColumnStore) ForeignKeyCheck(ZoneTreeSqlSession session, CatalogSnapshot catalog, string argument)
  {
    var r = new Result(("table", SqlType.Text), ("rowid", SqlType.Integer), ("parent", SqlType.Text), ("fkid", SqlType.Integer));
    IEnumerable<TableDef> tables;
    if (argument != null)
      tables = [catalog.FindTable(argument) ?? throw ZoneTreeSqlException.Error($"no such table: {argument}")];
    else
      tables = catalog.Tables.Values.OrderBy(t => t.ObjectId);
    foreach (var table in tables)
    {
      var found = new List<(long Rowid, bool HasRowid, int Id, string Parent)>();
      for (var id = 0; id < table.ForeignKeys.Count; ++id)
      {
        var fk = table.ForeignKeys[table.ForeignKeys.Count - 1 - id];
        var parent = catalog.FindTable(fk.ParentTable);
        string[] parentColumns;
        if (fk.ParentColumns != null)
          parentColumns = [.. fk.ParentColumns];
        else if (parent == null)
          parentColumns = null;
        else if (parent.IsRowidTable)
          parentColumns = [parent.RowidColumn >= 0 ? parent.Columns[parent.RowidColumn].Name : "rowid"];
        else
          parentColumns = parent.Key.Select(k => parent.Columns[k.Ordinal].Name).ToArray();
        var children = fk.Columns.Select(c => "c." + Quote(table.Columns[c].Name)).ToArray();
        var sql = $"SELECT {(table.IsRowidTable ? "c.rowid" : "NULL")} FROM {Quote(table.Name)} AS c WHERE " +
            string.Join(" AND ", children.Select(c => c + " IS NOT NULL"));
        if (parent != null && parentColumns != null)
        {
          if (parentColumns.Length != children.Length)
            throw ZoneTreeSqlException.Error($"foreign key mismatch - \"{table.Name}\" referencing \"{fk.ParentTable}\"");
          sql += $" AND NOT EXISTS (SELECT 1 FROM {Quote(parent.Name)} AS p WHERE " +
              string.Join(" AND ", parentColumns.Select((p, i) => $"p.{Quote(p)} = {children[i]}")) + ")";
        }
        using var statement = session.Prepare(sql);
        while (statement.Step())
        {
          var v = statement.GetValue(0);
          found.Add((v.IsNull ? 0 : v.Int64, !v.IsNull, id, fk.ParentTable));
        }
      }
      foreach (var (rowid, hasRowid, id, parentName) in found.OrderBy(f => f.Rowid).ThenBy(f => f.Id))
        r.Add(SqlValue.Text(table.Name), hasRowid ? SqlValue.Integer(rowid) : SqlValue.NullOf(SqlType.Integer), SqlValue.Text(parentName), SqlValue.Integer(id));
    }
    return (r.Columns, r.Rows);
  }

  public static (List<OutputColumn>, ColumnStore) Execute(ZoneTreeSqlSession session, PragmaStatement pragma, string sql)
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
      case "foreign_key_list":
        {
          var r = new Result(("id", SqlType.Integer), ("seq", SqlType.Integer), ("table", SqlType.Text), ("from", SqlType.Text),
              ("to", SqlType.Text), ("on_update", SqlType.Text), ("on_delete", SqlType.Text), ("match", SqlType.Text));
          var table = argument == null ? null : catalog.FindTable(argument);
          if (table != null)
          {
            // As SQLite numbers them: the last declared is 0.
            for (var id = 0; id < table.ForeignKeys.Count; ++id)
            {
              var fk = table.ForeignKeys[table.ForeignKeys.Count - 1 - id];
              for (var seq = 0; seq < fk.Columns.Length; ++seq)
              {
                r.Add(SqlValue.Integer(id), SqlValue.Integer(seq), SqlValue.Text(fk.ParentTable), SqlValue.Text(table.Columns[fk.Columns[seq]].Name),
                    fk.ParentColumns == null ? SqlValue.NullOf(SqlType.Text) : SqlValue.Text(fk.ParentColumns[seq]),
                    SqlValue.Text(ActionName(fk.OnUpdate)), SqlValue.Text(ActionName(fk.OnDelete)), SqlValue.Text("NONE"));
              }
            }
          }
          return (r.Columns, r.Rows);
        }
      case "foreign_key_check":
        return ForeignKeyCheck(session, catalog, argument);
      case "write_concurrency":
        {
          if (argument != null)
          {
            session.Database.Options.WriteConcurrency = argument.ToLowerInvariant() switch
            {
              "optimistic" => WriteConcurrency.Optimistic,
              "serialized" => WriteConcurrency.Serialized,
              _ => throw ZoneTreeSqlException.Error($"invalid write_concurrency: {argument}"),
            };
            return ([], null);
          }
          var r = new Result(("write_concurrency", SqlType.Text));
          r.Add(SqlValue.Text(session.Database.Options.WriteConcurrency.ToString().ToLowerInvariant()));
          return (r.Columns, r.Rows);
        }
      case "query_memory_limit":
        {
          // An extension: the session's memory limit per statement, in bytes (0: none).
          if (argument != null)
          {
            if (!long.TryParse(argument, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var limit) || limit < 0)
              throw ZoneTreeSqlException.Error($"invalid query_memory_limit: {argument}");
            session.QueryMemoryLimit = limit;
            return ([], null);
          }
          var r = new Result(("query_memory_limit", SqlType.Integer));
          r.Add(SqlValue.Integer(session.QueryMemoryLimit));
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
              // An expression column: cid -2 and no name, as in SQLite.
              if (c.IsExpression)
              {
                r.Add(SqlValue.Integer(seq++), SqlValue.Integer(-2), SqlValue.NullOf(SqlType.Text));
                continue;
              }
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
              _ => throw ZoneTreeSqlException.Error($"invalid synchronous mode: {argument}"),
            };
            return ([], null);
          }
          var r = new Result(("synchronous", SqlType.Integer));
          r.Add(SqlValue.Integer((int)session.Synchronous));
          return (r.Columns, r.Rows);
        }
      case "foreign_keys":
        return Boolean(session, argument, v => session.ForeignKeys = v, () => session.ForeignKeys, "foreign_keys");
      case "defer_foreign_keys":
        return Boolean(session, argument, v => session.DeferForeignKeys = v, () => session.DeferForeignKeys, "defer_foreign_keys");
      case "query_only":
        return Boolean(session, argument, v => session.ReadOnly = v, () => session.ReadOnly, "query_only");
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
        throw ZoneTreeSqlException.Error($"unknown pragma: {pragma.Name.Name}");
    }
  }

  static (List<OutputColumn>, ColumnStore) Boolean(ZoneTreeSqlSession session, string argument, Action<bool> set, Func<bool> get, string name)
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
