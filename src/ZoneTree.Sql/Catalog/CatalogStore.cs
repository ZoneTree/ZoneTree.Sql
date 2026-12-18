using System.Text;
using ZoneTree.Sql.Parsing;
using ZoneTree.Sql.Storage;
using ZoneTree.Sql.Transactions;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Catalog;

/// <summary>
/// Persists the catalog in the transactional tree, under storage id 0:
/// (0, 1, objectId) object descriptors and (0, 3) the database record.
/// </summary>
/// <remarks>
/// Descriptors are a versioned binary format. Expressions (DEFAULT, CHECK, partial
/// index WHERE, views) are kept as SQL text and parsed when the database opens.
/// </remarks>
internal static class CatalogStore
{
  /// <summary>
  /// The format of a descriptor. 2: a table's record holds its overflow storage id (docs/design.md
  /// §3.1). 1.0 ships format 2, and a later format must read it or upgrade it (docs/plan.md, Formats).
  /// A database of an unknown format fails to open, with this number in the message, rather than
  /// misreading its records.
  /// </summary>
  const byte FormatVersion = 2;

  const byte TableKind = 1;

  const byte IndexKind = 2;

  const byte ViewKind = 3;

  const byte TriggerKind = 4;

  public const int FirstStorageId = 16;

  public sealed class DatabaseRecord
  {
    public int Format = 1;
    public int NextObjectId = 1;
    public int NextStorageId = FirstStorageId;
  }

  static StoreKey ObjectKey(int objectId)
  {
    var b = new KeyBuilder();
    b.WriteInt64(0);
    b.WriteInt64(1);
    b.WriteInt64(objectId);
    return b.ToKey();
  }

  static StoreKey ObjectPrefix(out StoreKey upper)
  {
    var b = new KeyBuilder();
    b.WriteInt64(0);
    b.WriteInt64(1);
    var lower = b.ToKey();
    b.AppendPrefixEnd();
    upper = b.ToKey();
    return lower;
  }

  /// <summary>A dropped table's or index's storage id whose keys are still to be deleted: (0, 4, id).</summary>
  static StoreKey PendingDropKey(int storageId)
  {
    var b = new KeyBuilder();
    b.WriteInt64(0);
    b.WriteInt64(4);
    b.WriteInt64(storageId);
    return b.ToKey();
  }

  public static void WritePendingDrop(Transaction tx, int storageId)
  {
    var key = PendingDropKey(storageId);
    tx.TryGet(key, out var before);
    tx.Put(key, [], before);
  }

  public static void DeletePendingDrop(Transaction tx, int storageId)
  {
    var key = PendingDropKey(storageId);
    if (tx.TryGet(key, out var before))
      tx.Delete(key, before);
  }

  /// <summary>The storage ids whose keys are still to be deleted, ascending.</summary>
  public static List<int> ReadPendingDrops(Transaction tx)
  {
    var b = new KeyBuilder();
    b.WriteInt64(0);
    b.WriteInt64(4);
    var lower = b.ToKey();
    b.AppendPrefixEnd();
    var upper = b.ToKey();
    var ids = new List<int>();
    using var it = tx.CreateIterator(false, 0, false);
    it.Seek(in lower, in upper, false);
    while (it.Next())
    {
      var key = it.CurrentKey;
      if (StoreKey.Compare(in key, in upper) >= 0)
        break;
      var bytes = key.ToArray();
      var reader = new KeyReader(bytes, 0, bytes.Length);
      reader.ReadInt64();
      reader.ReadInt64();
      ids.Add((int)reader.ReadInt64());
    }
    return ids;
  }

  static readonly StoreKey DatabaseKey = MakeDatabaseKey();

  static StoreKey MakeDatabaseKey()
  {
    var b = new KeyBuilder();
    b.WriteInt64(0);
    b.WriteInt64(3);
    return b.ToKey();
  }

  public static DatabaseRecord ReadDatabaseRecord(Transaction tx, bool forUpdate)
  {
    var found = forUpdate ? tx.TryGetForUpdate(DatabaseKey, out var value) : tx.TryGet(DatabaseKey, out value);
    var record = new DatabaseRecord();
    if (!found)
      return record;
    using var reader = new BinaryReader(new MemoryStream(value));
    record.Format = reader.ReadInt32();
    record.NextObjectId = reader.ReadInt32();
    record.NextStorageId = reader.ReadInt32();
    return record;
  }

  public static void WriteDatabaseRecord(Transaction tx, DatabaseRecord record)
  {
    tx.TryGet(DatabaseKey, out var before);
    var ms = new MemoryStream();
    using (var w = new BinaryWriter(ms))
    {
      w.Write(record.Format);
      w.Write(record.NextObjectId);
      w.Write(record.NextStorageId);
    }
    tx.Put(DatabaseKey, ms.ToArray(), before);
  }

  public static void Delete(Transaction tx, int objectId)
  {
    var key = ObjectKey(objectId);
    if (tx.TryGet(key, out var before))
      tx.Delete(key, before);
  }

  public static void WriteTable(Transaction tx, TableDef table)
  {
    var ms = new MemoryStream();
    using (var w = new BinaryWriter(ms, Encoding.UTF8))
    {
      w.Write(FormatVersion);
      w.Write(TableKind);
      w.Write(table.Name);
      w.Write(table.ObjectId);
      w.Write(table.StorageId);
      w.Write(table.OverflowStorageId);
      w.Write(table.Sql ?? "");
      w.Write(table.IsRowidTable);
      w.Write(table.RowidColumn);
      w.Write(table.AutoIncrement);
      w.Write(table.NextColumnId);
      w.Write(table.Version);
      w.Write(table.Columns.Length);
      foreach (var c in table.Columns)
      {
        w.Write(c.Name);
        w.Write(c.ColumnId);
        w.Write((byte)c.Type);
        w.Write(c.DeclaredType ?? "");
        w.Write(c.NotNull);
        WriteCollation(w, c.Collation);
        WriteExpr(w, c.Default, c.DefaultSql);
        w.Write(c.PrimaryKeyPosition);
        w.Write(c.DecimalPrecision);
        w.Write(c.DecimalScale);
        WriteExpr(w, c.Generated, c.GeneratedSql);
        w.Write(c.GeneratedStored);
      }
      w.Write(table.Key.Length);
      foreach (var k in table.Key)
      {
        w.Write(k.Ordinal);
        w.Write(k.Descending);
        WriteCollation(w, k.Collation);
      }
      w.Write(table.Checks.Count);
      foreach (var c in table.Checks)
      {
        w.Write(c.Name ?? "");
        w.Write(c.Sql);
      }
      w.Write(table.ForeignKeys.Count);
      foreach (var f in table.ForeignKeys)
      {
        w.Write(f.Name ?? "");
        w.Write(f.Columns.Length);
        foreach (var c in f.Columns)
          w.Write(c);
        w.Write(f.ParentTable);
        w.Write(f.ParentColumns?.Count ?? -1);
        if (f.ParentColumns != null)
        {
          foreach (var c in f.ParentColumns)
            w.Write(c);
        }
        w.Write((byte)f.OnDelete);
        w.Write((byte)f.OnUpdate);
        w.Write(f.Deferred);
      }
      w.Write(table.Layouts.Count);
      foreach (var layout in table.Layouts.Values.OrderBy(l => l.Version))
      {
        w.Write(layout.Version);
        w.Write(layout.ColumnIds.Length);
        for (var i = 0; i < layout.ColumnIds.Length; ++i)
        {
          w.Write(layout.ColumnIds[i]);
          w.Write((byte)layout.Types[i]);
        }
      }
      w.Write(table.Layout.Version);
      // Optional suffix. Existing records and ordinary tables end at the layout version.
      if (table.PrimaryKeyAction != ConflictAction.Default || table.Columns.Any(c => c.NotNullAction != ConflictAction.Default))
      {
        w.Write((byte)table.PrimaryKeyAction);
        foreach (var column in table.Columns)
          w.Write((byte)column.NotNullAction);
      }
    }
    Put(tx, table.ObjectId, ms.ToArray());
  }

  static void Put(Transaction tx, int objectId, byte[] value)
  {
    var key = ObjectKey(objectId);
    tx.TryGet(key, out var before);
    tx.Put(key, value, before);
  }

  static void WriteExpr(BinaryWriter w, Expr e, string sql)
  {
    w.Write(e != null);
    if (e != null)
      w.Write(sql);
  }

  static Expr ReadExpr(BinaryReader r, out string sql)
  {
    sql = null;
    if (!r.ReadBoolean())
      return null;
    sql = r.ReadString();
    return ParseExpression(sql);
  }

  public static Expr ParseExpression(string sql)
  {
    var statement = (SelectStatement)SqlParser.ParseOne("SELECT " + sql);
    var core = (SelectCore)statement.Query.Body;
    return core.Columns[0].Expression;
  }

  /// <summary>A collation: its number, and for a registered one its name, which a later process numbers again.</summary>
  static void WriteCollation(BinaryWriter w, Collation collation)
  {
    w.Write((byte)collation);
    if (Collations.IsRegistered(collation))
      w.Write(collation.Name());
  }

  static Collation ReadCollation(BinaryReader r)
  {
    var b = r.ReadByte();
    return b < Collations.FirstRegistered ? (Collation)b : Collations.Resolve(r.ReadString());
  }

  public static void WriteIndex(Transaction tx, IndexDef index)
  {
    var ms = new MemoryStream();
    using (var w = new BinaryWriter(ms, Encoding.UTF8))
    {
      w.Write(FormatVersion);
      w.Write(IndexKind);
      w.Write(index.Name);
      w.Write(index.ObjectId);
      w.Write(index.StorageId);
      w.Write(index.Table.Name);
      w.Write(index.Sql ?? "");
      w.Write(index.Unique);
      w.Write(index.IsAutoIndex);
      w.Write(index.Columns.Length);
      foreach (var c in index.Columns)
      {
        w.Write(c.Ordinal);
        w.Write(c.Descending);
        WriteCollation(w, c.Collation);
      }
      WriteExpr(w, index.Where, index.WhereSql);
      w.Write(index.Include.Length);
      foreach (var i in index.Include)
        w.Write(i);
      if (index.UniqueAction != ConflictAction.Default)
        w.Write((byte)index.UniqueAction);
    }
    Put(tx, index.ObjectId, ms.ToArray());
  }

  public static void WriteView(Transaction tx, ViewDef view)
  {
    var ms = new MemoryStream();
    using (var w = new BinaryWriter(ms, Encoding.UTF8))
    {
      w.Write(FormatVersion);
      w.Write(ViewKind);
      w.Write(view.Name);
      w.Write(view.ObjectId);
      w.Write(view.Sql);
    }
    Put(tx, view.ObjectId, ms.ToArray());
  }

  public static void WriteTrigger(Transaction tx, TriggerDef trigger)
  {
    var ms = new MemoryStream();
    using (var w = new BinaryWriter(ms, Encoding.UTF8))
    {
      w.Write(FormatVersion);
      w.Write(TriggerKind);
      w.Write(trigger.Name);
      w.Write(trigger.ObjectId);
      w.Write(trigger.Sql);
    }
    Put(tx, trigger.ObjectId, ms.ToArray());
  }

  public static TriggerDef TriggerFromSql(string name, int objectId, string sql)
  {
    var statement = (CreateTriggerStatement)SqlParser.ParseOne(sql);
    return new TriggerDef
    {
      Name = name,
      ObjectId = objectId,
      Table = statement.Table,
      Time = statement.Time,
      Event = statement.Event,
      UpdateColumns = statement.UpdateColumns,
      When = statement.When,
      Body = statement.Body,
      Sql = sql,
    };
  }

  /// <summary>Reads every descriptor and builds the catalog snapshot.</summary>
  public static CatalogSnapshot Load(Transaction tx, Expressions.FunctionRegistry functions = null)
  {
    var tables = new Dictionary<string, TableDef>(StringComparer.OrdinalIgnoreCase);
    var indexes = new Dictionary<string, IndexDef>(StringComparer.OrdinalIgnoreCase);
    var views = new Dictionary<string, ViewDef>(StringComparer.OrdinalIgnoreCase);
    var triggers = new Dictionary<string, TriggerDef>(StringComparer.OrdinalIgnoreCase);
    var pendingIndexes = new List<(IndexDef Index, string Table)>();
    var lower = ObjectPrefix(out var upper);
    using var it = tx.CreateIterator(false, 0, true);
    it.Seek(in lower, in upper, false);
    while (it.Next())
    {
      var key = it.CurrentKey;
      if (StoreKey.Compare(in key, in upper) >= 0)
        break;
      using var r = new BinaryReader(new MemoryStream(it.CurrentValue), Encoding.UTF8);
      var format = r.ReadByte();
      if (format != FormatVersion)
        throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Corrupt, $"unsupported catalog format {format}");
      switch (r.ReadByte())
      {
        case TableKind:
          {
            var t = ReadTable(r);
            tables[t.Name] = t;
            break;
          }
        case IndexKind:
          {
            var index = new IndexDef
            {
              Functions = functions,
              Name = r.ReadString(),
              ObjectId = r.ReadInt32(),
              StorageId = r.ReadInt32(),
            };
            var tableName = r.ReadString();
            index.Sql = NullIfEmpty(r.ReadString());
            index.Unique = r.ReadBoolean();
            index.IsAutoIndex = r.ReadBoolean();
            var n = r.ReadInt32();
            index.Columns = new KeyColumn[n];
            for (var i = 0; i < n; ++i)
              index.Columns[i] = new KeyColumn(r.ReadInt32(), r.ReadBoolean(), ReadCollation(r));
            index.Where = ReadExpr(r, out var whereSql);
            index.WhereSql = whereSql;
            var includes = r.ReadInt32();
            index.Include = new int[includes];
            for (var i = 0; i < includes; ++i)
              index.Include[i] = r.ReadInt32();
            if (r.BaseStream.Position < r.BaseStream.Length)
              index.UniqueAction = (ConflictAction)r.ReadByte();
            // Expression columns keep their expressions in the CREATE INDEX statement.
            if (index.Columns.Any(c => c.IsExpression))
            {
              var statement = (CreateIndexStatement)SqlParser.ParseOne(index.Sql);
              index.Expressions = statement.Columns.Select((c, i) => index.Columns[i].IsExpression ? c.Expression : null).ToArray();
            }
            pendingIndexes.Add((index, tableName));
            break;
          }
        case ViewKind:
          {
            var view = new ViewDef { Name = r.ReadString(), ObjectId = r.ReadInt32(), Sql = r.ReadString() };
            var statement = (CreateViewStatement)SqlParser.ParseOne(view.Sql);
            view.Query = statement.Query;
            view.Columns = statement.Columns;
            views[view.Name] = view;
            break;
          }
        case TriggerKind:
          {
            var name = r.ReadString();
            var id = r.ReadInt32();
            var trigger = TriggerFromSql(name, id, r.ReadString());
            triggers[trigger.Name] = trigger;
            break;
          }
      }
    }
    foreach (var (index, tableName) in pendingIndexes)
    {
      if (!tables.TryGetValue(tableName, out var table))
        continue;
      index.Table = table;
      table.Indexes.Add(index);
      if (indexes.TryAdd(index.Name, index))
        continue;
      // Older renames could leave the same generated name on two tables.
      // Preserve explicit names and resolve the collision without writing on open.
      var previous = indexes[index.Name];
      var generated = previous.IsAutoIndex ? previous : index;
      if (!generated.IsAutoIndex)
        throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Corrupt, $"duplicate index name: {index.Name}");
      if (previous.IsAutoIndex)
        indexes[index.Name] = index;
      var number = 0;
      do
        generated.Name = IndexDef.AutoName(generated.Table.Name, ++number);
      while (tables.ContainsKey(generated.Name) || views.ContainsKey(generated.Name) || !indexes.TryAdd(generated.Name, generated));
    }
    foreach (var t in tables.Values)
      t.Indexes.Sort((a, b) => a.ObjectId.CompareTo(b.ObjectId));
    return new CatalogSnapshot(tables, indexes, views, 1, triggers) { Functions = functions };
  }

  static string NullIfEmpty(string s) => s.Length == 0 ? null : s;

  static TableDef ReadTable(BinaryReader r)
  {
    var t = new TableDef
    {
      Name = r.ReadString(),
      ObjectId = r.ReadInt32(),
      StorageId = r.ReadInt32(),
      OverflowStorageId = r.ReadInt32(),
    };
    t.Sql = NullIfEmpty(r.ReadString());
    t.IsRowidTable = r.ReadBoolean();
    t.RowidColumn = r.ReadInt32();
    t.AutoIncrement = r.ReadBoolean();
    t.NextColumnId = r.ReadInt32();
    t.Version = r.ReadInt64();
    var columns = new ColumnDef[r.ReadInt32()];
    for (var i = 0; i < columns.Length; ++i)
    {
      var c = new ColumnDef
      {
        Name = r.ReadString(),
        Ordinal = i,
        ColumnId = r.ReadInt32(),
        Type = (SqlType)r.ReadByte(),
      };
      c.DeclaredType = NullIfEmpty(r.ReadString());
      c.NotNull = r.ReadBoolean();
      c.Collation = ReadCollation(r);
      c.Default = ReadExpr(r, out var defaultSql);
      c.DefaultSql = defaultSql;
      c.PrimaryKeyPosition = r.ReadInt32();
      c.DecimalPrecision = r.ReadInt32();
      c.DecimalScale = r.ReadInt32();
      c.Generated = ReadExpr(r, out var generatedSql);
      c.GeneratedSql = generatedSql;
      c.GeneratedStored = r.ReadBoolean();
      columns[i] = c;
    }
    t.Columns = columns;
    t.Key = new KeyColumn[r.ReadInt32()];
    for (var i = 0; i < t.Key.Length; ++i)
      t.Key[i] = new KeyColumn(r.ReadInt32(), r.ReadBoolean(), ReadCollation(r));
    var checks = r.ReadInt32();
    for (var i = 0; i < checks; ++i)
    {
      var name = NullIfEmpty(r.ReadString());
      var sql = r.ReadString();
      t.Checks.Add(new CheckDef { Name = name, Sql = sql, Expression = ParseExpression(sql) });
    }
    var fks = r.ReadInt32();
    for (var i = 0; i < fks; ++i)
    {
      var f = new ForeignKeyDef { Name = NullIfEmpty(r.ReadString()) };
      f.Columns = new int[r.ReadInt32()];
      for (var c = 0; c < f.Columns.Length; ++c)
        f.Columns[c] = r.ReadInt32();
      f.ParentTable = r.ReadString();
      var parentCount = r.ReadInt32();
      if (parentCount >= 0)
      {
        f.ParentColumns = [];
        for (var c = 0; c < parentCount; ++c)
          f.ParentColumns.Add(r.ReadString());
      }
      f.OnDelete = (ForeignKeyAction)r.ReadByte();
      f.OnUpdate = (ForeignKeyAction)r.ReadByte();
      f.Deferred = r.ReadBoolean();
      t.ForeignKeys.Add(f);
    }
    var layouts = r.ReadInt32();
    for (var i = 0; i < layouts; ++i)
    {
      var version = r.ReadInt32();
      var n = r.ReadInt32();
      var ids = new int[n];
      var types = new SqlType[n];
      for (var c = 0; c < n; ++c)
      {
        ids[c] = r.ReadInt32();
        types[c] = (SqlType)r.ReadByte();
      }
      t.Layouts[version] = new RowLayout(version, ids, types);
    }
    var current = r.ReadInt32();
    if (r.BaseStream.Position < r.BaseStream.Length)
    {
      t.PrimaryKeyAction = (ConflictAction)r.ReadByte();
      foreach (var column in t.Columns)
        column.NotNullAction = (ConflictAction)r.ReadByte();
    }
    t.BuildDerived(current);
    // Older layouts included virtual values. Keep those layouts for decoding
    // existing rows and derive the same compact layout on every reopen.
    if (t.HasVirtualColumns && t.Columns.Any(c => c.IsVirtual && t.LayoutPositionOfOrdinal[c.Ordinal] >= 0))
      t.BuildLayout(t.Layouts.Keys.Max() + 1);
    return t;
  }
}
