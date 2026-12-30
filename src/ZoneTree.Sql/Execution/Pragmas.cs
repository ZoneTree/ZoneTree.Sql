using ZoneTree.Sql.Catalog;
using ZoneTree.Sql.Parsing;
using ZoneTree.Sql.Planning;
using ZoneTree.Sql.Transactions;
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

  static string Argument(PragmaStatement p) =>
      p.Value == null ? null : ArgumentText(p.Value) ?? throw ZoneTreeSqlException.Error("unsupported PRAGMA argument");

  /// <summary>A pragma's argument as text, or null when it is not one a pragma takes.</summary>
  static string ArgumentText(Expr value) => value switch
  {
    LiteralExpr { Kind: LiteralKind.String } s => s.Text,
    LiteralExpr { Kind: LiteralKind.Integer } i => i.Integer.ToString(System.Globalization.CultureInfo.InvariantCulture),
    LiteralExpr { Kind: LiteralKind.True } => "1",
    LiteralExpr { Kind: LiteralKind.False } => "0",
    ColumnExpr c => c.Column,
    UnaryExpr { Operator: UnaryOperator.Negate, Operand: LiteralExpr { Kind: LiteralKind.Integer } i } => (-i.Integer).ToString(System.Globalization.CultureInfo.InvariantCulture),
    _ => null,
  };

  static bool Flag(string value) =>
      TryFlag(value, out var flag) ? flag : throw ZoneTreeSqlException.Error($"invalid boolean: {value}");

  static bool TryFlag(string value, out bool flag)
  {
    switch (value.ToLowerInvariant())
    {
      case "1" or "on" or "true" or "yes":
        flag = true;
        return true;
      case "0" or "off" or "false" or "no":
        flag = false;
        return true;
      default:
        flag = false;
        return false;
    }
  }

  static bool TryQueryMemoryLimit(string value, out long limit) =>
      long.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out limit) && limit >= 0;

  /// <summary>
  /// PRAGMA threads: SQLite's auxiliary threads, from 0 to 1,023; the degree of parallelism is one more, within
  /// <see cref="ZoneTreeSqlOptions.DegreeOfParallelismLimit"/>.
  /// </summary>
  static bool TryThreads(string value, out int threads) =>
      int.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out threads)
      && threads >= 0 && threads < ZoneTreeSqlOptions.DegreeOfParallelismLimit;

  /// <summary>
  /// Refuses, under a session's restrictions, a pragma that sets what they do not allow: a setting
  /// of the whole database (write_concurrency), a checkpoint of the whole database (wal_checkpoint,
  /// with or without a mode, which would let any session keep the database merging), leaving a
  /// restricted read-only session (query_only = 0), and a memory limit or degree of parallelism past
  /// a cap (query_memory_limit, threads). The other pragmas read, set only the session's own settings (synchronous,
  /// foreign_keys, defer_foreign_keys, case_sensitive_like, number_type, busy_timeout), or are accepted for
  /// compatibility and change nothing (cache_size, journal_mode and the like). None reads or writes
  /// a file. Invalid arguments and writes to read-only metadata fail when the pragma runs.
  /// </summary>
  public static void Authorize(ZoneTreeSqlRestrictions restrictions, PragmaStatement pragma)
  {
    var name = pragma.Name.Name.ToLowerInvariant();
    if (name == "wal_checkpoint" && restrictions.NoDatabaseSettings)
      throw ZoneTreeSqlRestrictions.NotAuthorized("PRAGMA wal_checkpoint moves the whole database's records in memory to disk");
    if (pragma.Value == null || ArgumentText(pragma.Value) is not { } argument)
      return;
    switch (name)
    {
      case "write_concurrency":
        if (restrictions.NoDatabaseSettings)
          throw ZoneTreeSqlRestrictions.NotAuthorized("PRAGMA write_concurrency sets it for the whole database");
        break;
      case "query_only":
        if (restrictions.ReadOnly && TryFlag(argument, out var on) && !on)
          throw ZoneTreeSqlRestrictions.NotAuthorized("the session is read-only");
        break;
      case "query_memory_limit":
        if (TryQueryMemoryLimit(argument, out var limit))
          restrictions.AuthorizeQueryMemoryLimit(limit, "query_memory_limit");
        break;
      case "threads":
        if (TryThreads(argument, out var threads))
          restrictions.AuthorizeDegreeOfParallelism(threads + 1, "threads", 1);
        break;
    }
  }

  static string ActionName(ForeignKeyAction action) => action switch
  {
    ForeignKeyAction.Restrict => "RESTRICT",
    ForeignKeyAction.SetNull => "SET NULL",
    ForeignKeyAction.SetDefault => "SET DEFAULT",
    ForeignKeyAction.Cascade => "CASCADE",
    _ => "NO ACTION",
  };

  internal static readonly (string Name, SqlType Type)[] ForeignKeyCheckColumns =
      [("table", SqlType.Text), ("rowid", SqlType.Integer), ("parent", SqlType.Text), ("fkid", SqlType.Integer)];

  static IEnumerable<TableDef> ForeignKeyCheckTables(CatalogSnapshot catalog, string argument)
  {
    if (argument != null)
      return [catalog.FindTable(argument) ?? throw ZoneTreeSqlException.Error($"no such table: {argument}")];
    return catalog.Tables.Values.OrderBy(t => t.ObjectId);
  }

  /// <summary>The table function can suspend the scan between batches.</summary>
  internal static IEnumerable<(SqlValue Table, SqlValue Rowid, SqlValue Parent, int Id)> ForeignKeyCheckRows(
      CatalogSnapshot catalog, string argument, Transaction tx, Interruption interruption)
  {
    foreach (var table in ForeignKeyCheckTables(catalog, argument))
    {
      interruption.Check();
      if (table.ForeignKeys.Count == 0)
        continue;
      // Encode each name once, even if every child row violates the same key.
      SqlValue? child = null;
      SqlValue?[] parents = null;
      foreach (var (rowid, parent, id) in ForeignKeyEnforcer.Violations(table, table.ForeignKeys, catalog, tx, interruption))
      {
        parents ??= new SqlValue?[table.ForeignKeys.Count];
        yield return (child ??= SqlValue.Text(table.Name), rowid, parents[id] ??= SqlValue.Text(parent), id);
      }
    }
  }

  static (List<OutputColumn>, ColumnStore) ForeignKeyCheck(ZoneTreeSqlSession session, CatalogSnapshot catalog, string argument, Interruption interruption)
  {
    var r = new Result(ForeignKeyCheckColumns);
    var tables = ForeignKeyCheckTables(catalog, argument);
    var explicitTx = session.ExplicitTransaction(write: false);
    var tx = explicitTx ?? session.AcquireReadTransaction();
    try
    {
      // The standalone PRAGMA consumes the scanner directly into its result.
      foreach (var table in tables)
      {
        interruption.Check();
        if (table.ForeignKeys.Count == 0)
          continue;
        SqlValue? child = null;
        SqlValue?[] parents = null;
        foreach (var (rowid, parent, id) in ForeignKeyEnforcer.Violations(table, table.ForeignKeys, catalog, tx, interruption))
        {
          parents ??= new SqlValue?[table.ForeignKeys.Count];
          r.Add(child ??= SqlValue.Text(table.Name), rowid, parents[id] ??= SqlValue.Text(parent), SqlValue.Integer(id));
        }
      }
    }
    finally
    {
      if (explicitTx == null)
        session.ReleaseReadTransaction(tx);
    }
    return (r.Columns, r.Rows);
  }

  static int ViewColumnCount(CatalogSnapshot catalog, ViewDef view, bool caseSensitiveLike)
  {
    if (view.Columns != null)
      return view.Columns.Count;
    try
    {
      // SELECT * follows the current schema. Bind without executing the view.
      var binder = new Binding.Binder(catalog, view.Sql, null, caseSensitiveLike);
      return binder.BindViewQuery(view).Columns.Count(c => !c.Hidden);
    }
    catch (ZoneTreeSqlException)
    {
      // A dropped dependency must not prevent listing the rest of the catalog.
      return 0;
    }
  }

  public static (List<OutputColumn>, ColumnStore) Execute(ZoneTreeSqlSession session, PragmaStatement pragma, string sql, Interruption interruption)
  {
    var name = pragma.Name.Name.ToLowerInvariant();
    var argument = Argument(pragma);
    // The schema listings see an explicit transaction's snapshot of the schema, as sqlite_schema does.
    var sessionCatalog = name is "table_info" or "table_xinfo" or "foreign_key_list" or "index_list" or "index_info"
        or "index_xinfo" or "table_list" ? session.SchemaCatalog : session.Catalog;
    var catalog = sessionCatalog.ForSchema(pragma.Name.Schema);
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
        // An unqualified check uses main, even when TEMP shadows a table.
        return ForeignKeyCheck(session, catalog.Main ?? catalog, argument, interruption);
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
            if (!TryQueryMemoryLimit(argument, out var limit))
              throw ZoneTreeSqlException.Error($"invalid query_memory_limit: {argument}");
            session.QueryMemoryLimit = limit;
            return ([], null);
          }
          var r = new Result(("query_memory_limit", SqlType.Integer));
          r.Add(SqlValue.Integer(session.QueryMemoryLimit));
          return (r.Columns, r.Rows);
        }
      case "threads":
        {
          // SQLite's limit on the auxiliary threads of a statement: the session's degree of
          // parallelism less the statement's own thread, so 0 runs every statement serially. As
          // in SQLite, setting it returns the value.
          if (argument != null)
          {
            if (!TryThreads(argument, out var threads))
              throw ZoneTreeSqlException.Error($"invalid threads: {argument}");
            session.MaxDegreeOfParallelism = threads + 1;
          }
          var r = new Result(("threads", SqlType.Integer));
          r.Add(SqlValue.Integer(session.MaxDegreeOfParallelism - 1));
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
      case "sequence_list":
        {
          if (argument != null)
            throw ZoneTreeSqlException.Error("PRAGMA sequence_list takes no arguments");
          var r = new Result(("name", SqlType.Text), ("seq", SqlType.Integer));
          foreach (var t in (catalog.Main ?? catalog).Tables.Values.Where(t => t.AutoIncrement && !t.Temporary).OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase))
            r.Add(SqlValue.Text(t.Name), SqlValue.Integer(session.SequenceValue(t)));
          return (r.Columns, r.Rows);
        }
      case "table_list":
        {
          var r = new Result(("schema", SqlType.Text), ("name", SqlType.Text), ("type", SqlType.Text), ("ncol", SqlType.Integer), ("wr", SqlType.Integer), ("strict", SqlType.Integer));
          foreach (var t in catalog.AllTables.OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase))
            if (argument == null || t.Name.Equals(argument, StringComparison.OrdinalIgnoreCase))
              r.Add(SqlValue.Text(t.Temporary ? "temp" : "main"), SqlValue.Text(t.Name), SqlValue.Text("table"),
                  SqlValue.Integer(t.Columns.Length), SqlValue.Integer(t.IsRowidTable ? 0 : 1), SqlValue.Integer(1));
          foreach (var v in catalog.AllViews.OrderBy(v => v.Name, StringComparer.OrdinalIgnoreCase))
            if (argument == null || v.Name.Equals(argument, StringComparison.OrdinalIgnoreCase))
              r.Add(SqlValue.Text(v.Temporary ? "temp" : "main"), SqlValue.Text(v.Name), SqlValue.Text("view"),
                  SqlValue.Integer(ViewColumnCount(sessionCatalog, v, session.CaseSensitiveLike)), SqlValue.Integer(0), SqlValue.Integer(0));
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
      case "number_type":
        {
          if (argument != null)
          {
            session.NumberType = argument.ToUpperInvariant() switch
            {
              "INTEGER" => SqlType.Integer,
              "REAL" => SqlType.Real,
              "DECIMAL" => SqlType.Decimal,
              "DEFAULT" => SqlType.Null,
              _ => throw ZoneTreeSqlException.Error("PRAGMA number_type expects INTEGER, REAL, DECIMAL or DEFAULT"),
            };
            return ([], null);
          }
          var r = new Result((name, SqlType.Text));
          r.Add(SqlValue.Text(session.NumberType == SqlType.Null ? "DEFAULT" : session.NumberType.DeclaredName()));
          return (r.Columns, r.Rows);
        }
      case "case_sensitive_like":
        return Boolean(session, argument, v => session.CaseSensitiveLike = v, () => session.CaseSensitiveLike, "case_sensitive_like");
      case "busy_timeout":
        {
          // Milliseconds, as SQLite's: an int, and a negative value is 0.
          if (argument != null)
          {
            if (!long.TryParse(argument, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var milliseconds)
                || milliseconds > int.MaxValue)
              throw ZoneTreeSqlException.Error($"invalid busy_timeout: {argument}");
            session.BusyTimeout = TimeSpan.FromMilliseconds(Math.Max(0, milliseconds));
          }
          var r = new Result(("timeout", SqlType.Integer));
          r.Add(SqlValue.Integer((long)session.BusyTimeout.TotalMilliseconds));
          return (r.Columns, r.Rows);
        }
      case "wal_checkpoint":
        {
          // SQLite's modes: PASSIVE, the default, starts moving the records in memory to disk and returns at once;
          // FULL, RESTART and TRUNCATE move them all and wait for the merges. The row is SQLite's: busy, then the
          // records that were in memory (log) and those that reached disk by the time it returns (checkpointed).
          var mode = argument?.ToUpperInvariant() ?? "PASSIVE";
          if (mode is not ("PASSIVE" or "FULL" or "RESTART" or "TRUNCATE"))
            throw ZoneTreeSqlException.Error($"invalid wal_checkpoint mode: {argument}");
          var database = session.Database;
          database.EnsureWritable();
          var before = database.Store.InMemoryRecordCount;
          if (mode == "PASSIVE")
            database.Store.StartCheckpoint();
          else
            database.Store.Checkpoint();
          var moved = Math.Max(0, before - database.Store.InMemoryRecordCount);
          var r = new Result(("busy", SqlType.Integer), ("log", SqlType.Integer), ("checkpointed", SqlType.Integer));
          r.Add(SqlValue.Integer(0), SqlValue.Integer(before), SqlValue.Integer(moved));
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
          var problems = IntegrityCheck.Run(session, pragma.Name.Schema);
          if (problems.Count == 0)
            r.Add(SqlValue.Text("ok"));
          foreach (var p in problems.Take(100))
            r.Add(SqlValue.Text(p));
          return (r.Columns, r.Rows);
        }
      // sqlite3 wraps the sequence block in these directives. They never
      // change permissions, and a query always reports a protected catalog.
      case "writable_schema" when argument != null:
        if (!Flag(argument))
          session.CloseSequenceRestore();
        else if (!session.InTransaction)
          throw ZoneTreeSqlException.Error("writable_schema is only accepted inside a dump transaction");
        return ([], null);
      case "writable_schema":
      case "user_version":
      case "application_id":
      case "schema_version":
        {
          if (argument != null)
            throw ZoneTreeSqlException.Error($"PRAGMA {name} is read-only. ZoneTree.Sql does not store this metadata.");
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
