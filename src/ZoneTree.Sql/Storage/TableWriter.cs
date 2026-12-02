using ZoneTree.Sql.Catalog;
using ZoneTree.Sql.Parsing;
using ZoneTree.Sql.Transactions;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Storage;

/// <summary>
/// The rowid counter of a table: shared by every session.
/// </summary>
/// <remarks>
/// Inserts take ids from an in-memory counter, so concurrent inserts never read a
/// shared key and never conflict over ids. The counter starts after the largest rowid
/// found by one reverse seek on the table's first insert (docs/design.md §5.7).
/// </remarks>
internal sealed class TableRuntime
{
  long next;

  volatile bool initialized;

  readonly object gate = new();

  long reserved;

  const long ReservationBlock = 1024;

  /// <summary>
  /// DELETE as a truncate: the new storage of an AUTOINCREMENT table continues the old
  /// counter, as SQLite continues after the largest id it handed out. Ids up to the old
  /// mark stay reserved.
  /// </summary>
  public void ContinueFrom(TableRuntime old, long mark)
  {
    long last;
    lock (old.gate)
      last = old.initialized ? Volatile.Read(ref old.next) : mark;
    lock (gate)
    {
      Volatile.Write(ref next, last);
      reserved = mark;
      initialized = true;
    }
  }

  public long Allocate(ZoneTreeSqlDatabase database, TableDef table)
  {
    if (!initialized)
      Initialize(database, table);
    var id = Interlocked.Increment(ref next);
    if (table.AutoIncrement && id > Volatile.Read(ref reserved))
      Reserve(database, table, id);
    return id;
  }

  /// <summary>AUTOINCREMENT: persists a high-water mark ahead of the ids handed out.</summary>
  void Reserve(ZoneTreeSqlDatabase database, TableDef table, long id)
  {
    lock (gate)
    {
      if (id <= reserved)
        return;
      var mark = id + ReservationBlock;
      database.WriteRowidHighWater(table.StorageId, mark);
      Volatile.Write(ref reserved, mark);
    }
  }

  /// <summary>
  /// Moves the counter to an explicit rowid above every rowid issued or seen. Returns
  /// true when it did: then no row can have this rowid, and the insert needs no
  /// existence check. Another inserter of the same rowid sees false and checks.
  /// </summary>
  public bool TryClaim(ZoneTreeSqlDatabase database, TableDef table, long rowid)
  {
    if (!initialized)
      Initialize(database, table);
    var current = Volatile.Read(ref next);
    while (rowid > current)
    {
      var seen = Interlocked.CompareExchange(ref next, rowid, current);
      if (seen == current)
      {
        if (table.AutoIncrement && rowid > Volatile.Read(ref reserved))
          Reserve(database, table, rowid);
        return true;
      }
      current = seen;
    }
    return false;
  }

  /// <summary>An explicit rowid moves the counter past it.</summary>
  public void Observe(ZoneTreeSqlDatabase database, TableDef table, long rowid)
  {
    if (!initialized)
      Initialize(database, table);
    var current = Volatile.Read(ref next);
    while (rowid > current)
    {
      var seen = Interlocked.CompareExchange(ref next, rowid, current);
      if (seen == current)
        return;
      current = seen;
    }
  }

  void Initialize(ZoneTreeSqlDatabase database, TableDef table)
  {
    lock (gate)
    {
      if (initialized)
        return;
      var builder = new KeyBuilder();
      builder.WriteInt64(table.StorageId);
      var prefixLength = builder.Length;
      var prefix = builder.ToArray();
      builder.AppendPrefixEnd();
      var upper = builder.ToKey();
      long max = 0;
      using (var rt = database.Store.Tree.BeginReadOnlyTransaction())
      using (var it = rt.CreateReverseIterator())
      {
        it.Seek(upper);
        if (it.Next())
        {
          var key = it.CurrentKey.ToArray();
          if (key.AsSpan().StartsWith(prefix))
          {
            var reader = new KeyReader(key, prefixLength, key.Length - prefixLength);
            max = reader.ReadInt64();
          }
        }
      }
      if (table.AutoIncrement)
      {
        // Ids up to the persisted mark may have been handed out before a restart.
        var mark = database.ReadRowidHighWater(table.StorageId);
        max = Math.Max(max, mark);
        reserved = mark;
      }
      Volatile.Write(ref next, max);
      initialized = true;
    }
  }
}

/// <summary>
/// Writes rows of one table with their index entries, enforcing PRIMARY KEY, UNIQUE
/// and NOT NULL. Not thread-safe: each executor owns one.
/// </summary>
internal sealed class TableWriter
{
  readonly ZoneTreeSqlDatabase database;

  public readonly TableDef Table;

  public readonly TableCodec Codec;

  readonly KeyBuilder keys = new();

  readonly KeyBuilder keys2 = new();

  readonly SqlValue[] existing;

  readonly TableRuntime runtime;

  /// <summary>The DECIMAL(p, s) columns, whose values are rounded and checked on write.</summary>
  readonly ColumnDef[] scaledDecimals;

  public TableWriter(ZoneTreeSqlDatabase database, TableDef table)
  {
    this.database = database;
    Table = table;
    Codec = new TableCodec(table);
    existing = new SqlValue[Codec.RowWidth];
    runtime = database.Runtime(table);
    scaledDecimals = table.Columns.Where(c => DecimalScale.Of(c) >= 0).ToArray();
  }

  /// <summary>Rounds the values of DECIMAL(p, s) columns to their scale and checks their precision.</summary>
  void ScaleDecimals(SqlValue[] row)
  {
    foreach (var c in scaledDecimals)
      row[c.Ordinal] = DecimalScale.Assign(in row[c.Ordinal], c);
  }

  public long LastRowid { get; private set; }

  string ColumnList(IEnumerable<int> ordinals) =>
      string.Join(", ", ordinals.Select(o => Table.Name + "." + (o == Codec.RowidSlot ? "rowid" : Table.Columns[o].Name)));

  ZoneTreeSqlException PrimaryKeyViolation() =>
      new(Table.IsRowidTable ? ZoneTreeSqlConstraint.PrimaryKey : ZoneTreeSqlConstraint.PrimaryKey,
          Table.IsRowidTable && Table.RowidColumn < 0
              ? $"UNIQUE constraint failed: {Table.Name}.rowid"
              : $"UNIQUE constraint failed: {ColumnList(Table.Key.Select(k => k.Ordinal))}");

  ZoneTreeSqlException UniqueViolation(IndexDef index) =>
      new(ZoneTreeSqlConstraint.Unique, index.HasExpressions
          ? $"UNIQUE constraint failed: index '{index.Name}'"
          : $"UNIQUE constraint failed: {ColumnList(index.Columns.Select(c => c.Ordinal))}");

  /// <summary>Checks NOT NULL; returns false to skip the row under IGNORE.</summary>
  bool CheckNotNull(SqlValue[] row, ConflictAction action)
  {
    foreach (var c in Table.Columns)
    {
      if (!c.NotNull || !row[c.Ordinal].IsNull)
        continue;
      if (c.Ordinal == Table.RowidColumn)
        continue;
      if (action == ConflictAction.Ignore)
        return false;
      if (action == ConflictAction.Replace && c.Default != null)
      {
        row[c.Ordinal] = Codec.MissingValue(c);
        if (!row[c.Ordinal].IsNull)
          continue;
      }
      throw new ZoneTreeSqlException(ZoneTreeSqlConstraint.NotNull, $"NOT NULL constraint failed: {Table.Name}.{c.Name}");
    }
    return true;
  }

  /// <summary>
  /// Inserts a row. Returns false when a conflict skipped it under IGNORE.
  /// </summary>
  public bool Insert(Transaction tx, SqlValue[] row, ConflictAction action)
  {
    // A REPLACE deletes stored rows, whose keys an ingest cannot take.
    if (action != ConflictAction.Replace)
      tx.RequestIngest();
    var fresh = false;
    if (Table.IsRowidTable)
    {
      var slot = Table.RowidColumn >= 0 ? Table.RowidColumn : Codec.RowidSlot;
      var given = row[slot];
      if (Table.RowidColumn >= 0 && row[Codec.RowidSlot].IsNull == false && given.IsNull)
        given = row[Codec.RowidSlot];
      long rowid;
      if (given.IsNull)
      {
        rowid = runtime.Allocate(database, Table);
        fresh = true;
      }
      else
      {
        rowid = given.Int64;
        fresh = runtime.TryClaim(database, Table, rowid);
      }
      row[Codec.RowidSlot] = SqlValue.Integer(rowid);
      if (Table.RowidColumn >= 0)
        row[Table.RowidColumn] = row[Codec.RowidSlot];
      LastRowid = rowid;
    }
    if (scaledDecimals.Length > 0)
      ScaleDecimals(row);
    if (!CheckNotNull(row, action))
      return false;
    var prefix = Codec.WriteRowKey(keys, row);
    var rowKey = keys.ToKey();
    var suffix = keys.Span[prefix..];
    // The last uniqueness check adds its key when absent, in one call: no check after it can
    // skip or fail the row. The checks before it leave an absent key to the writes below.
    var lastCheck = LastUniqueCheck(row);
    byte[] encoded = null;
    var rowAdded = false;
    if (!fresh)
    {
      bool present;
      byte[] current;
      if (lastCheck < 0)
      {
        encoded = Codec.EncodeRow(row);
        present = !tx.TryAdd(in rowKey, encoded, out current);
        rowAdded = !present;
      }
      else
        present = tx.TryGetForInsert(in rowKey, out current);
      if (present)
      {
        switch (action)
        {
          case ConflictAction.Ignore:
            return false;
          case ConflictAction.Replace:
            DeleteExisting(tx, in rowKey, current);
            // The deletion reused the key builder: rebuild the row key's bytes.
            Codec.WriteRowKey(keys, row);
            suffix = keys.Span[prefix..];
            break;
          default:
            throw PrimaryKeyViolation();
        }
      }
    }
    var entryAdded = -1;
    for (var i = 0; i <= lastCheck; ++i)
    {
      var index = Table.Indexes[i];
      if (!ChecksUnique(index, row))
        continue;
      Codec.IndexEntry(index, row, suffix, out var entryKey, out var newEntryValue);
      bool present;
      byte[] entryValue;
      if (i == lastCheck)
      {
        present = !tx.TryAdd(in entryKey, newEntryValue, out entryValue);
        if (!present)
          entryAdded = i;
      }
      else
        present = tx.TryGetForInsert(in entryKey, out entryValue);
      if (!present)
        continue;
      switch (action)
      {
        case ConflictAction.Ignore:
          return false;
        case ConflictAction.Replace:
          {
            var otherKey = Codec.RowKeyFromIndexEntry(index, in entryKey, entryValue, keys2);
            if (tx.TryGet(in otherKey, out var otherValue))
              DeleteExisting(tx, in otherKey, otherValue);
            Codec.WriteRowKey(keys, row);
            suffix = keys.Span[prefix..];
            break;
          }
        default:
          throw UniqueViolation(index);
      }
    }
    if (!rowAdded)
      tx.Put(in rowKey, encoded ?? Codec.EncodeRow(row), null);
    for (var i = 0; i < Table.Indexes.Count; ++i)
    {
      if (i == entryAdded)
        continue;
      var index = Table.Indexes[i];
      if (index.Where != null && !database.PartialIndexMatches(index, row))
        continue;
      Codec.IndexEntry(index, row, suffix, out var entryKey, out var entryValue);
      tx.Put(in entryKey, entryValue, null);
    }
    return true;
  }

  /// <summary>
  /// The position of the last unique index that checks the row (see <see cref="ChecksUnique"/>); -1 when none does.
  /// </summary>
  int LastUniqueCheck(SqlValue[] row)
  {
    for (var i = Table.Indexes.Count - 1; i >= 0; --i)
    {
      if (ChecksUnique(Table.Indexes[i], row))
        return i;
    }
    return -1;
  }

  /// <summary>
  /// True when a unique index constrains the row: no NULL in its key, and for a partial index, a row its
  /// condition matches. A row outside a partial index's condition takes no entry, so it conflicts with none, as in SQLite.
  /// </summary>
  bool ChecksUnique(IndexDef index, SqlValue[] row) =>
      index.Unique && !Codec.HasNullIn(index, row) && (index.Where == null || database.PartialIndexMatches(index, row));

  void DeleteExisting(Transaction tx, in StoreKey key, byte[] value)
  {
    Array.Clear(existing);
    Codec.DecodeRow(in key, value, existing);
    Delete(tx, in key, value, existing);
  }

  /// <summary>Deletes a row and its index entries. row holds its values by ordinal.</summary>
  public void Delete(Transaction tx, in StoreKey key, byte[] value, SqlValue[] row)
  {
    if (Table.Indexes.Count > 0)
    {
      var prefix = Codec.WriteRowKey(keys, row);
      var suffix = keys.Span[prefix..];
      foreach (var index in Table.Indexes)
      {
        if (index.Where != null && !database.PartialIndexMatches(index, row))
          continue;
        Codec.IndexEntry(index, row, suffix, out var entryKey, out var entryValue);
        tx.Delete(in entryKey, entryValue);
      }
    }
    tx.Delete(in key, value);
  }

  /// <summary>
  /// Updates a row. Returns false when a conflict skipped it under IGNORE.
  /// </summary>
  public bool Update(Transaction tx, in StoreKey oldKey, byte[] oldValue, SqlValue[] oldRow, SqlValue[] newRow, ConflictAction action)
  {
    if (Table.IsRowidTable)
    {
      if (Table.RowidColumn >= 0)
      {
        if (newRow[Table.RowidColumn].IsNull)
          throw new ZoneTreeSqlException(ZoneTreeSqlConstraint.DataType, "datatype mismatch");
        newRow[Codec.RowidSlot] = newRow[Table.RowidColumn];
      }
      else if (newRow[Codec.RowidSlot].IsNull)
        throw new ZoneTreeSqlException(ZoneTreeSqlConstraint.DataType, "datatype mismatch");
      if (newRow[Codec.RowidSlot].Int64 != oldRow[Codec.RowidSlot].Int64)
        runtime.Observe(database, Table, newRow[Codec.RowidSlot].Int64);
    }
    if (scaledDecimals.Length > 0)
      ScaleDecimals(newRow);
    if (!CheckNotNull(newRow, action))
      return false;
    var prefix = Codec.WriteRowKey(keys, newRow);
    var newKey = keys.ToKey();
    var newSuffix = keys.Span[prefix..].ToArray();
    var keyChanged = StoreKey.Compare(in oldKey, in newKey) != 0;
    // The new key and the new entries are written below, which protects the keys found absent.
    if (keyChanged && tx.TryGetForInsert(in newKey, out var current))
    {
      switch (action)
      {
        case ConflictAction.Ignore:
          return false;
        case ConflictAction.Replace:
          DeleteExisting(tx, in newKey, current);
          break;
        default:
          throw PrimaryKeyViolation();
      }
    }
    byte[] oldSuffix = null;
    if (Table.Indexes.Count > 0)
    {
      var oldPrefix = Codec.WriteRowKey(keys2, oldRow);
      oldSuffix = keys2.Span[oldPrefix..].ToArray();
      foreach (var index in Table.Indexes)
      {
        if (!ChecksUnique(index, newRow))
          continue;
        // An entry that stays as it was conflicts with nothing new; one the row newly enters can.
        if (!keyChanged && !IndexColumnsChanged(index, oldRow, newRow)
            && (index.Where == null || database.PartialIndexMatches(index, oldRow)))
          continue;
        Codec.IndexEntry(index, newRow, newSuffix, out var entryKey, out _);
        if (!tx.TryGetForInsert(in entryKey, out var entryValue))
          continue;
        var otherKey = Codec.RowKeyFromIndexEntry(index, in entryKey, entryValue, keys2);
        if (StoreKey.Compare(in otherKey, in oldKey) == 0)
          continue;
        switch (action)
        {
          case ConflictAction.Ignore:
            return false;
          case ConflictAction.Replace:
            if (tx.TryGet(in otherKey, out var otherValue))
              DeleteExisting(tx, in otherKey, otherValue);
            break;
          default:
            throw UniqueViolation(index);
        }
      }
    }
    var newValue = Codec.EncodeRow(newRow);
    if (keyChanged)
    {
      tx.Delete(in oldKey, oldValue);
      tx.Put(in newKey, newValue, null);
    }
    else if (!newValue.AsSpan().SequenceEqual(oldValue))
      tx.Put(in oldKey, newValue, oldValue);
    foreach (var index in Table.Indexes)
    {
      if (!keyChanged && !IndexColumnsChanged(index, oldRow, newRow) && index.Where == null)
        continue;
      var oldIn = index.Where == null || database.PartialIndexMatches(index, oldRow);
      var newIn = index.Where == null || database.PartialIndexMatches(index, newRow);
      StoreKey oldEntryKey = default, newEntryKey = default;
      byte[] oldEntryValue = null, newEntryValue = null;
      if (oldIn)
        Codec.IndexEntry(index, oldRow, oldSuffix, out oldEntryKey, out oldEntryValue);
      if (newIn)
        Codec.IndexEntry(index, newRow, newSuffix, out newEntryKey, out newEntryValue);
      if (oldIn && newIn && StoreKey.Compare(in oldEntryKey, in newEntryKey) == 0)
      {
        if (!oldEntryValue.AsSpan().SequenceEqual(newEntryValue))
          tx.Put(in newEntryKey, newEntryValue, oldEntryValue);
        continue;
      }
      if (oldIn)
        tx.Delete(in oldEntryKey, oldEntryValue);
      if (newIn)
        tx.Put(in newEntryKey, newEntryValue, null);
    }
    return true;
  }

  static bool IndexColumnsChanged(IndexDef index, SqlValue[] oldRow, SqlValue[] newRow)
  {
    var columns = index.Columns;
    for (var i = 0; i < columns.Length; ++i)
    {
      var c = columns[i];
      if (c.IsExpression)
      {
        var expressions = index.KeyExpressions;
        var x = expressions.Evaluate(i, oldRow);
        var y = expressions.Evaluate(i, newRow);
        if (x.IsNull != y.IsNull || !x.IsNull && Expressions.Comparison.Compare(in x, in y, Collation.Binary) != 0)
          return true;
        continue;
      }
      ref readonly var a = ref oldRow[c.Ordinal];
      ref readonly var b = ref newRow[c.Ordinal];
      if (a.IsNull != b.IsNull)
        return true;
      if (a.IsNull)
        continue;
      if (Expressions.Comparison.Compare(in a, in b, Collation.Binary) != 0)
        return true;
    }
    return false;
  }
}
