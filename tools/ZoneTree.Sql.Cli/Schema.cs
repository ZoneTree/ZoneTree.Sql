namespace ZoneTree.Sql.Cli;

sealed record SchemaColumn(string Name, string Type, bool NotNull, string Default, int PrimaryKey);

/// <summary>A table or view, with its columns.</summary>
sealed record SchemaObject(string Name, string Type, string Sql, bool Temporary, List<SchemaColumn> Columns)
{
  public bool IsView => Type == "view";
}

/// <summary>
/// The tables and views of the open database, read when first needed after a change, for
/// completion, suggestions and the shell's commands.
/// </summary>
sealed class SchemaCache
{
  readonly Func<ZoneTreeSqlSession> session;

  List<SchemaObject> objects;

  public SchemaCache(Func<ZoneTreeSqlSession> session)
  {
    this.session = session;
  }

  public void Invalidate() => objects = null;

  public IReadOnlyList<SchemaObject> Objects => objects ??= Load();

  public SchemaObject Find(string name) =>
      Objects.FirstOrDefault(o => o.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

  List<SchemaObject> Load()
  {
    var list = new List<SchemaObject>();
    try
    {
      var s = session();
      foreach (var (source, temporary) in new[] { ("sqlite_schema", false), ("sqlite_temp_schema", true) })
      {
        foreach (var row in Query(s, $"SELECT type, name, sql FROM {source} WHERE type IN ('table', 'view')"))
          list.Add(new SchemaObject(row[1], row[0], row[2], temporary, []));
      }
      foreach (var o in list)
        o.Columns.AddRange(ReadColumns(s, o));
    }
    catch (Exception e) when (e is ZoneTreeSqlException or Parsing.SqlSyntaxException or InvalidOperationException)
    {
      // Completion and suggestions work with what could be read.
    }
    return list;
  }

  static IEnumerable<SchemaColumn> ReadColumns(ZoneTreeSqlSession session, SchemaObject o)
  {
    var quoted = SqlScanner.QuoteName(o.Name);
    if (!o.IsView)
    {
      return Query(session, $"PRAGMA table_info({quoted})").Select(r =>
          new SchemaColumn(r[1], r[2], r[3] == "1", r[4], int.TryParse(r[5], out var pk) ? pk : 0)).ToList();
    }
    try
    {
      using var statement = session.Prepare($"SELECT * FROM {quoted}");
      var columns = new List<SchemaColumn>();
      for (var c = 0; c < statement.ColumnCount; ++c)
        columns.Add(new SchemaColumn(statement.GetName(c), statement.GetDeclaredType(c), false, null, 0));
      return columns;
    }
    catch (ZoneTreeSqlException)
    {
      return [];
    }
  }

  /// <summary>Runs a query and returns its rows as text, NULL as null.</summary>
  public static List<string[]> Query(ZoneTreeSqlSession session, string sql)
  {
    var rows = new List<string[]>();
    using var statement = session.Prepare(sql);
    while (statement.Step())
    {
      var row = new string[statement.ColumnCount];
      for (var c = 0; c < row.Length; ++c)
        row[c] = statement.IsNull(c) ? null : statement.GetValue(c).ToString();
      rows.Add(row);
    }
    return rows;
  }
}
