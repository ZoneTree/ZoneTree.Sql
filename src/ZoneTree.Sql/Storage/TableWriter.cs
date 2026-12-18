using ZoneTree.Sql.Catalog;
using ZoneTree.Sql.Execution;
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

  /// <summary>The current counter, without allocating an id. After reopening,
  /// initialization accounts for the persisted reservation and existing rows.</summary>
  public long Current(ZoneTreeSqlDatabase database, TableDef table)
  {
    if (!initialized)
      Initialize(database, table);
    return Volatile.Read(ref next);
  }

  public long Allocate(ZoneTreeSqlDatabase database, TableDef table)
  {
    if (!initialized)
      Initialize(database, table);
    long current;
    do
    {
      current = Volatile.Read(ref next);
      if (current == long.MaxValue)
        throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Full, "rowid space exhausted");
    }
    while (Interlocked.CompareExchange(ref next, current + 1, current) != current);
    var id = current + 1;
    if (table.AutoIncrement && id > Volatile.Read(ref reserved))
      Reserve(database, table, id);
    return id;
  }

  /// <summary>AUTOINCREMENT: persists a high-water mark ahead of the ids handed out.</summary>
  void Reserve(ZoneTreeSqlDatabase database, TableDef table, long id, bool ahead = true)
  {
    lock (gate)
    {
      if (id <= reserved)
        return;
      var mark = ahead ? Math.Min(id, long.MaxValue - ReservationBlock) + ReservationBlock : id;
      database.WriteRowidHighWater(table.StorageId, mark);
      Volatile.Write(ref reserved, mark);
    }
  }

  /// <summary>A dump records the last issued id. Preserve a larger local
  /// reservation, but do not reserve another block just for restoring it.</summary>
  public void Restore(ZoneTreeSqlDatabase database, TableDef table, long id)
  {
    if (!initialized)
      Initialize(database, table);
    if (id > Volatile.Read(ref reserved))
      Reserve(database, table, id, ahead: false);
    TryClaim(database, table, id);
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

  static long LastStoredRowid(ZoneTreeSqlDatabase database, TableDef table)
  {
    // A reverse iterator at an empty table can walk every uncommitted row of
    // the preceding tables in a dump looking for its first visible key.
    if (table.CreatedSinceOpen)
      return 0;
    var builder = new KeyBuilder();
    builder.WriteInt64(table.StorageId);
    var prefix = builder.ToArray();
    builder.AppendPrefixEnd();
    using var rt = database.Store.Tree.BeginReadOnlyTransaction();
    using var it = rt.CreateReverseIterator();
    it.Seek(builder.ToKey());
    if (!it.Next())
      return 0;
    var key = it.CurrentKey.ToArray();
    if (!key.AsSpan().StartsWith(prefix))
      return 0;
    var reader = new KeyReader(key, prefix.Length, key.Length - prefix.Length);
    return reader.ReadInt64();
  }

  void Initialize(ZoneTreeSqlDatabase database, TableDef table)
  {
    lock (gate)
    {
      if (initialized)
        return;
      var max = LastStoredRowid(database, table);
      // TEMP ids restart on open. Their counters must never use durable reservations.
      if (table.Temporary)
        reserved = long.MaxValue;
      else if (table.AutoIncrement)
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

  /// <summary>The keys of out-of-row chunks.</summary>
  readonly KeyBuilder chunkKeys = new();

  readonly SqlValue[] existing;

  /// <summary>The longest TEXT or BLOB value a row holds inline (docs/design.md §3.1).</summary>
  readonly int threshold;

  readonly TableRuntime runtime;

  readonly bool replacesKeys;

  public bool HasSimpleIndexes { get; }

  readonly bool groupIndexes;
  readonly uint uniqueIndexes;
  StoreKey[] rowKeys;
  byte[][] rowValues;

  public bool MayReplace(ConflictAction action) =>
      action == ConflictAction.Replace || action == ConflictAction.Default && replacesKeys;

  readonly ColumnDef[] preparedNumbers;

  /// <summary>The columns that declare a maximum length, with it: none for most tables.</summary>
  readonly (ColumnDef Column, int Max)[] limitedColumns;

  public TableWriter(ZoneTreeSqlDatabase database, TableDef table)
  {
    this.database = database;
    Table = table;
    Codec = new TableCodec(table);
    existing = new SqlValue[Codec.RowWidth];
    runtime = database.Runtime(table);
    replacesKeys = table.PrimaryKeyAction == ConflictAction.Replace;
    HasSimpleIndexes = !table.HasVirtualColumns;
    foreach (var index in table.Indexes)
    {
      HasSimpleIndexes &= index.Where == null && !index.HasExpressions;
      if (table.HasVirtualColumns)
        VirtualColumns.RequireCurrentIndex(index, database.Catalog);
      replacesKeys |= index.UniqueAction == ConflictAction.Replace;
    }
    groupIndexes = HasSimpleIndexes && table.Indexes.Count is >= 1 and <= 32;
    if (groupIndexes)
      for (var i = 0; i < table.Indexes.Count; ++i)
        if (table.Indexes[i].Unique)
          uniqueIndexes |= 1u << i;
    preparedNumbers = table.Columns.Where(static c => c.Generated == null &&
        (DecimalScale.Of(c) >= 0 || c.IsPrimaryKey && c.Type is SqlType.Real or SqlType.Decimal)).ToArray();
    limitedColumns = LimitedColumns(table);
    threshold = database.Options.OutOfRowThreshold;
  }

  /// <summary>The columns that declare a maximum length: the shared empty array for most tables.</summary>
  static (ColumnDef Column, int Max)[] LimitedColumns(TableDef table)
  {
    List<(ColumnDef, int)> limited = null;
    foreach (var c in table.Columns)
    {
      if (c.Generated == null && DeclaredLength.Of(c) is >= 0 and var max)
        (limited ??= []).Add((c, max));
    }
    return limited == null ? [] : [.. limited];
  }

  /// <summary>Use the stored representation before evaluating constraints, generated values and indexes.</summary>
  public void PrepareValues(SqlValue[] row)
  {
    foreach (var (column, max) in limitedColumns)
      DeclaredLength.Check(in row[column.Ordinal], column, max, Table.Name);
    foreach (var c in preparedNumbers)
    {
      ref var value = ref row[c.Ordinal];
      if (value.IsNull)
        continue;
      // Primary keys live only in the key codec, which drops the sign of
      // zero and trailing decimal zeros. A declared scale is restored on read.
      if (c.Type == SqlType.Real)
      {
        if (value.Double == 0)
          value = SqlValue.Real(0);
        continue;
      }
      if (c.DecimalPrecision >= 0)
        value = DecimalScale.Assign(value, c);
      else if (value.DecimalValue.Scale != 0)
      {
        // Division by one at maximum scale removes only trailing zeros.
        value = SqlValue.Decimal(value.DecimalValue / 1.0000000000000000000000000000m);
      }
      // Rounding can itself produce negative zero. Keep the assigned scale.
      if (c.IsPrimaryKey && value.DecimalValue == 0m)
        value = SqlValue.Decimal(decimal.Abs(value.DecimalValue));
    }
  }

  public long LastRowid { get; private set; }

  string ColumnList(IEnumerable<int> ordinals) =>
      string.Join(", ", ordinals.Select(o => Table.Name + "." + (o == Codec.RowidSlot ? "rowid" : Table.Columns[o].Name)));

  ZoneTreeSqlException PrimaryKeyViolation(ConflictAction action) =>
      new(ZoneTreeSqlConstraint.PrimaryKey,
          Table.IsRowidTable && Table.RowidColumn < 0
              ? $"UNIQUE constraint failed: {Table.Name}.rowid"
              : $"UNIQUE constraint failed: {ColumnList(Table.Key.Select(k => k.Ordinal))}") { Resolution = action };

  ZoneTreeSqlException UniqueViolation(IndexDef index, ConflictAction action) =>
      new(ZoneTreeSqlConstraint.Unique, index.HasExpressions
          ? $"UNIQUE constraint failed: index '{index.Name}'"
          : $"UNIQUE constraint failed: {ColumnList(index.Columns.Select(c => c.Ordinal))}") { Resolution = action };

  /// <summary>Checks NOT NULL; returns false to skip the row under IGNORE.</summary>
  public bool CheckNotNull(SqlValue[] row, ConflictAction action)
  {
    foreach (var c in Table.NotNullColumns)
      if (row[c.Ordinal].IsNull)
        return NotNullViolation(c, action);
    return true;
  }

  public bool NotNullViolation(ColumnDef column, ConflictAction action)
  {
    if (action == ConflictAction.Default)
      action = column.NotNullAction;
    if (action == ConflictAction.Ignore)
      return false;
    throw new ZoneTreeSqlException(ZoneTreeSqlConstraint.NotNull, $"NOT NULL constraint failed: {Table.Name}.{column.Name}") { Resolution = action };
  }

  /// <summary>Assign the stored key before evaluating dependent expressions.</summary>
  public bool PrepareInsert(Transaction tx, SqlValue[] row)
  {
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
        if (Table.AutoIncrement && tx.Sequences != null)
          runtime.Restore(database, Table, tx.Sequences.Minimum(Table));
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
    PrepareValues(row);
    return fresh;
  }

  /// <summary>
  /// Inserts a row. Returns false when a conflict skipped it under IGNORE.
  /// </summary>
  public bool Insert(Transaction tx, SqlValue[] row, ConflictAction action, bool fresh, Action<SqlValue[], SqlValue[]> replaced = null)
  {
    // A REPLACE deletes stored rows, whose keys an ingest cannot take.
    if (!MayReplace(action))
      tx.RequestIngest();
    var prefix = Codec.WriteRowKey(keys, row);
    var rowKey = keys.ToKey();
    var suffix = keys.Span[prefix..];
    // The first row of an autocommit can write the row and its simple
    // indexes together. Later rows can use the regular write-behind path.
    var group = groupIndexes && !tx.HasWrites && !tx.RecordUndo && !MayReplace(action);
    var lastCheck = LastUniqueCheck(row);
    if (!fresh)
    {
      var present = lastCheck < 0
          ? tx.ExistsForAdd(Table.StorageId, in rowKey, out var current)
          : tx.TryGetForInsert(in rowKey, out current);
      if (present)
      {
        var policy = action == ConflictAction.Default ? Table.PrimaryKeyAction : action;
        switch (policy)
        {
          case ConflictAction.Ignore:
            return false;
          case ConflictAction.Replace:
            if (action == ConflictAction.Default && !CheckBeforeReplace(tx, row, 0))
              return false;
            if (DeleteExisting(tx, in rowKey, current, row, replaced))
              CheckAfterReplace(tx, in rowKey, row, -1, action);
            // The deletion reused the key builder: rebuild the row key's bytes.
            Codec.WriteRowKey(keys, row);
            suffix = keys.Span[prefix..];
            break;
          default:
            throw PrimaryKeyViolation(policy);
        }
      }
    }
    var checkedIndex = -1;
    StoreKey checkedKey = default;
    byte[] checkedValue = null;
    for (var i = 0; i <= lastCheck; ++i)
    {
      var index = Table.Indexes[i];
      if ((i != lastCheck || index.Where != null || index.HasExpressions) && !ChecksUnique(index, row))
        continue;
      StoreKey entryKey;
      bool present;
      byte[] entryValue;
      if (i == lastCheck)
      {
        Codec.IndexEntry(index, row, suffix, out entryKey, out var newEntryValue);
        present = tx.ExistsForAdd(index.StorageId, in entryKey, out entryValue);
        if (!present)
        {
          checkedKey = entryKey;
          checkedValue = newEntryValue;
          checkedIndex = i;
        }
      }
      else
      {
        entryKey = Codec.UniqueLookupKey(index, row);
        present = tx.TryGetForInsert(in entryKey, out entryValue);
      }
      if (!present)
        continue;
      var policy = action == ConflictAction.Default ? index.UniqueAction : action;
      switch (policy)
      {
        case ConflictAction.Ignore:
          return false;
        case ConflictAction.Replace:
          {
            if (action == ConflictAction.Default && !CheckBeforeReplace(tx, row, i + 1))
              return false;
            var otherKey = Codec.RowKeyFromIndexEntry(index, in entryKey, entryValue, keys2);
            if (tx.TryGet(in otherKey, out var otherValue) && DeleteExisting(tx, in otherKey, otherValue, row, replaced))
              CheckAfterReplace(tx, in rowKey, row, i, action);
            Codec.WriteRowKey(keys, row);
            suffix = keys.Span[prefix..];
            break;
          }
        default:
          throw UniqueViolation(index, policy);
      }
    }
    var encoded = Codec.EncodeRow(row, threshold, out var outOfRow);
    if (group)
    {
      InsertIndexedRow(tx, row, suffix, in rowKey, encoded, checkedIndex, in checkedKey, checkedValue);
      if (outOfRow)
        WriteOutOfRow(tx, in rowKey, row);
      return true;
    }
    if (checkedIndex >= 0)
    {
      var index = Table.Indexes[checkedIndex];
      var hint = database.Store.RowCache == null ? 0 : UniqueRowidHints.ForRow(Table, index, row, threshold);
      tx.AddChecked(in checkedKey, checkedValue, hint);
    }
    tx.Put(in rowKey, encoded, null, trackCache: !fresh || tx.RecordUndo || tx.HasWrites);
    // The row is written, and nothing below skips it: its out-of-row values' chunks follow.
    if (outOfRow)
      WriteOutOfRow(tx, in rowKey, row);
    for (var i = 0; i < Table.Indexes.Count; ++i)
    {
      if (i == checkedIndex)
        continue;
      var index = Table.Indexes[i];
      if (index.Unique)
        database.Store.RowCache?.UniqueRowids.Remember(Table, index, row, threshold);
      if (index.Where != null && !index.Partial.PrepareEntry(database, row))
        continue;
      Codec.IndexEntry(index, row, suffix, out var entryKey, out var entryValue);
      tx.Put(in entryKey, entryValue, null);
    }
    return true;
  }

  // Keep the row first and the indexes in catalog order. For an ordinary
  // table this also gives ZoneTree an already sorted set of commit keys.
  void InsertIndexedRow(Transaction tx, SqlValue[] row, ReadOnlySpan<byte> suffix, in StoreKey rowKey,
      byte[] encoded, int checkedIndex, in StoreKey checkedKey, byte[] checkedValue)
  {
    rowKeys ??= new StoreKey[Table.Indexes.Count + 1];
    rowValues ??= new byte[rowKeys.Length][];
    try
    {
      rowKeys[0] = rowKey;
      rowValues[0] = encoded;
      for (var i = 0; i < Table.Indexes.Count; ++i)
      {
        var index = Table.Indexes[i];
        if (i == checkedIndex)
        {
          rowKeys[i + 1] = checkedKey;
          rowValues[i + 1] = checkedValue;
        }
        else
          Codec.IndexEntry(index, row, suffix, out rowKeys[i + 1], out rowValues[i + 1]);
        if (index.Unique)
          database.Store.RowCache?.UniqueRowids.Remember(Table, index, row, threshold);
      }
      tx.InsertRow(rowKeys, rowValues);
    }
    finally
    {
      Array.Clear(rowKeys);
      Array.Clear(rowValues);
    }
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
  public bool ChecksUnique(IndexDef index, SqlValue[] row) =>
      index.Unique && (index.Where == null || index.Partial.PrepareEntry(database, row)) && !Codec.HasNullIn(index, row);

  // A later IGNORE or FAIL must leave this row and its children intact.
  // Explicit OR REPLACE applies to every key and needs no extra probes.
  bool CheckBeforeReplace(Transaction tx, SqlValue[] row, int start, StoreKey? original = null)
  {
    for (var i = start; i < Table.Indexes.Count; ++i)
    {
      var index = Table.Indexes[i];
      if (index.UniqueAction == ConflictAction.Replace || !ChecksUnique(index, row))
        continue;
      var entry = Codec.UniqueLookupKey(index, row);
      if (!tx.TryGetForInsert(in entry, out var value))
        continue;
      if (original is { } ownKey)
      {
        var other = Codec.RowKeyFromIndexEntry(index, in entry, value, keys2);
        if (StoreKey.Compare(in other, in ownKey) == 0)
          continue;
      }
      if (index.UniqueAction == ConflictAction.Ignore)
        return false;
      throw UniqueViolation(index, index.UniqueAction);
    }
    return true;
  }

  // A cascade can fire a trigger that takes a key already checked by the
  // outer statement. Abort that statement rather than overwriting the new row.
  void CheckAfterReplace(Transaction tx, in StoreKey rowKey, SqlValue[] row, int through, ConflictAction action, StoreKey? original = null)
  {
    if ((original is not { } own || StoreKey.Compare(in own, in rowKey) != 0) && tx.TryGetForInsert(in rowKey, out _))
      throw PrimaryKeyViolation(ConflictAction.Abort);
    for (var i = 0; i < Table.Indexes.Count; ++i)
    {
      var index = Table.Indexes[i];
      if (i > through && (action == ConflictAction.Replace || index.UniqueAction == ConflictAction.Replace))
        continue;
      if (!ChecksUnique(index, row))
        continue;
      var entry = Codec.UniqueLookupKey(index, row);
      if (!tx.TryGetForInsert(in entry, out var value))
        continue;
      if (original is { } ownKey)
      {
        var other = Codec.RowKeyFromIndexEntry(index, in entry, value, keys2);
        if (StoreKey.Compare(in other, in ownKey) == 0)
          continue;
      }
      throw UniqueViolation(index, ConflictAction.Abort);
    }
  }

  VirtualColumns replacementColumns;

  bool DeleteExisting(Transaction tx, in StoreKey key, byte[] value, SqlValue[] incoming, Action<SqlValue[], SqlValue[]> replaced)
  {
    Array.Clear(existing);
    // A referencing table can use a value outside the indexes.
    if (Table.HasVirtualColumns)
      replacementColumns ??= VirtualColumns.ForWrite(Table, database.Catalog, Codec.IndexedOrdinals);
    Codec.DecodeRow(in key, value, existing, tx, referenceUnindexed: replaced == null, virtuals: replacementColumns);
    Delete(tx, in key, value, existing);
    if (replaced == null)
      return false;
    var version = tx.WriteVersion;
    replaced(existing, incoming);
    return tx.WriteVersion != version;
  }

  /// <summary>
  /// Writes the chunks of a new row's out-of-row values, under its key. Their keys are absent,
  /// as the row's was.
  /// </summary>
  void WriteOutOfRow(Transaction tx, in StoreKey rowKey, SqlValue[] row)
  {
    var layout = Table.Layout;
    var ordinals = Table.StoredOrdinals;
    for (var p = 0; p < ordinals.Length; ++p)
    {
      if (!layout.IsVariable[p])
        continue;
      ref readonly var v = ref row[ordinals[p]];
      if (v.IsNull)
        continue;
      var bytes = v.Bytes;
      if (!RowLayout.IsOutOfRow(in bytes, threshold))
        continue;
      // A reference names another row's chunks: its value is read and written here.
      if (Overflow.IsReference(in bytes))
        bytes = Codec.Resolve(tx, in bytes);
      var prefix = Codec.BeginOverflowPrefix(chunkKeys, in rowKey, layout.ColumnIds[p]);
      Overflow.Write(tx, chunkKeys, prefix, bytes.Span, -1);
    }
  }

  /// <summary>Deletes every chunk of a stored row's out-of-row values, a dropped column's too.</summary>
  void DeleteOutOfRow(Transaction tx, in StoreKey rowKey, byte[] value)
  {
    var values = Codec.OutOfRowOf(value);
    if (values == null)
      return;
    foreach (var (columnId, length) in values)
    {
      var prefix = Codec.BeginOverflowPrefix(chunkKeys, in rowKey, columnId);
      Overflow.Delete(tx, chunkKeys, prefix, 0, Overflow.ChunkCount(length));
    }
  }

  /// <summary>
  /// Updates the chunks of a row's out-of-row values to those of the new row; returns true when
  /// it wrote or deleted any.
  /// </summary>
  /// <remarks>
  /// An out-of-row value the update leaves as it was keeps its chunks, and its descriptor, which
  /// is only its length: a reference the scan left unread, or a value read and equal to the old
  /// one. A changed value is written over the old chunks, and the chunks past its end are
  /// deleted; a value that moves inline, turns NULL or leaves the layout loses them all. A new key
  /// moves every value. A kept value that the threshold would now keep inline stays out of row:
  /// its staged value becomes a reference, which encodes as its descriptor.
  /// <para>
  /// The old row is read again first: a trigger, a cascade or a REPLACE of this statement may have
  /// changed or deleted it since the scan, and the chunks to keep or replace are the stored row's.
  /// </para>
  /// </remarks>
  bool UpdateOutOfRow(Transaction tx, in StoreKey oldKey, byte[] oldValue, SqlValue[] oldRow, in StoreKey newKey, bool keyChanged, SqlValue[] newRow, Span<SqlValue> staged)
  {
    List<(int ColumnId, int Length)> old = null;
    var sameRow = true;
    if (TableCodec.HasOutOfRow(oldValue))
    {
      if (!tx.TryGet(in oldKey, out var current))
      {
        sameRow = false;
        current = null;
      }
      else if (!current.AsSpan().SequenceEqual(oldValue))
        sameRow = false;
      if (current != null)
        old = Codec.OutOfRowOf(current);
    }
    var layout = Table.Layout;
    var ordinals = Table.StoredOrdinals;
    var changed = false;
    var handled = old == null ? null : new bool[old.Count];
    for (var p = 0; p < ordinals.Length; ++p)
    {
      if (!layout.IsVariable[p])
        continue;
      ref readonly var v = ref newRow[ordinals[p]];
      var columnId = layout.ColumnIds[p];
      var previous = -1;
      if (old != null)
      {
        for (var i = 0; i < old.Count; ++i)
        {
          if (old[i].ColumnId == columnId)
          {
            previous = i;
            break;
          }
        }
      }
      if (v.IsNull)
        continue;
      var bytes = v.Bytes;
      if (previous >= 0 && !keyChanged && sameRow
          && (Overflow.IsReference(in bytes) || SameValue(in oldRow[ordinals[p]], in bytes)))
      {
        // Unchanged: the chunks stay, and so does the descriptor.
        handled[previous] = true;
        if (!Overflow.IsReference(in bytes) && !staged.IsEmpty)
          staged[p] = Kept(v.Type, bytes.Length);
        continue;
      }
      if (!RowLayout.IsOutOfRow(in bytes, threshold))
        continue;
      if (Overflow.IsReference(in bytes))
        bytes = Codec.Resolve(tx, in bytes);
      var prefix = Codec.BeginOverflowPrefix(chunkKeys, in newKey, columnId);
      var replaced = previous >= 0 && !keyChanged ? old[previous].Length : -1;
      Overflow.Write(tx, chunkKeys, prefix, bytes.Span, replaced);
      if (replaced >= 0)
        handled[previous] = true;
      changed = true;
    }
    if (old != null)
    {
      for (var i = 0; i < old.Count; ++i)
      {
        if (handled[i])
          continue;
        var prefix = Codec.BeginOverflowPrefix(chunkKeys, in oldKey, old[i].ColumnId);
        Overflow.Delete(tx, chunkKeys, prefix, 0, Overflow.ChunkCount(old[i].Length));
        changed = true;
      }
    }
    return changed;
  }

  /// <summary>A staged value that encodes as a kept out-of-row value's descriptor: a reference without a prefix.</summary>
  static SqlValue Kept(SqlType type, int length)
  {
    var reference = new BytesRef([], -1, length);
    return type == SqlType.Text ? SqlValue.Text(in reference) : SqlValue.Blob(in reference);
  }

  /// <summary>True when a new value is the old one: the same bytes in the same array, or equal bytes.</summary>
  static bool SameValue(in SqlValue old, in BytesRef value)
  {
    if (old.IsNull)
      return false;
    var x = old.Bytes;
    if (x.Length != value.Length)
      return false;
    if (ReferenceEquals(x.Array, value.Array) && x.Offset == value.Offset)
      return true;
    // A reference read nowhere equals no value read since.
    if (Overflow.IsReference(in x))
      return false;
    return x.Span.SequenceEqual(value.Span);
  }

  /// <summary>A primary-key deletion needs just the columns of the indexes.</summary>
  public void DeletePoint(Transaction tx, in StoreKey key, byte[] value, SqlValue[] row)
  {
    if (Table.Indexes.Count != 0)
      Codec.DecodeRow(in key, value, row, tx, needed: Codec.IndexedOrdinals);
    if (!groupIndexes || tx.RecordUndo || tx.HasWrites)
    {
      Delete(tx, in key, value, row);
      return;
    }
    rowKeys ??= new StoreKey[Table.Indexes.Count + 1];
    try
    {
      rowKeys[0] = key;
      var bytes = Codec.KeyBytes(in key, out var length);
      var cursor = new KeyReader(bytes, 0, length);
      cursor.Skip();
      var suffix = bytes.AsSpan(cursor.Position, length - cursor.Position);
      for (var i = 0; i < Table.Indexes.Count; ++i)
        rowKeys[i + 1] = Codec.IndexKey(Table.Indexes[i], row, suffix, out _);
      tx.DeleteRow(rowKeys, uniqueIndexes);
    }
    finally
    {
      Array.Clear(rowKeys);
    }
    if (TableCodec.HasOutOfRow(value))
      DeleteOutOfRow(tx, in key, value);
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
        if (index.Where != null && !index.Partial.PrepareEntry(database, row))
          continue;
        Codec.IndexEntry(index, row, suffix, out var entryKey, out var entryValue);
        tx.Delete(in entryKey, entryValue);
      }
    }
    tx.Delete(in key, value);
    if (TableCodec.HasOutOfRow(value))
      DeleteOutOfRow(tx, in key, value);
  }

  internal enum UpdateResult { Applied, Skipped, Refresh }

  /// <summary>A cascade can change the target before its new values are written.</summary>
  public UpdateResult Update(Transaction tx, in StoreKey oldKey, byte[] oldValue, SqlValue[] oldRow, SqlValue[] newRow, ConflictAction action, Action<SqlValue[], SqlValue[]> replaced)
  {
    if (Table.IsRowidTable)
    {
      if (newRow[Codec.RowidSlot].IsNull)
        throw new ZoneTreeSqlException(ZoneTreeSqlConstraint.DataType, "datatype mismatch");
      if (newRow[Codec.RowidSlot].Int64 != oldRow[Codec.RowidSlot].Int64)
        runtime.TryClaim(database, Table, newRow[Codec.RowidSlot].Int64);
    }
    var prefix = Codec.WriteRowKey(keys, newRow);
    var newKey = keys.ToKey();
    var refresh = false;
    var keyChanged = StoreKey.Compare(in oldKey, in newKey) != 0;
    // The new key and the new entries are written below, which protects the keys found absent.
    if (keyChanged && tx.TryGetForInsert(in newKey, out var current))
    {
      var policy = action == ConflictAction.Default ? Table.PrimaryKeyAction : action;
      switch (policy)
      {
        case ConflictAction.Ignore:
          return UpdateResult.Skipped;
        case ConflictAction.Replace:
          if (action == ConflictAction.Default && !CheckBeforeReplace(tx, newRow, 0, oldKey))
            return UpdateResult.Skipped;
          if (DeleteExisting(tx, in newKey, current, newRow, replaced))
          {
            if (!tx.TryGet(in oldKey, out _))
              return UpdateResult.Refresh;
            CheckAfterReplace(tx, in newKey, newRow, -1, action, oldKey);
            refresh = true;
          }
          break;
        default:
          throw PrimaryKeyViolation(policy);
      }
    }
    if (Table.Indexes.Count > 0)
    {
      for (var i = 0; i < Table.Indexes.Count; ++i)
      {
        var index = Table.Indexes[i];
        if (!ChecksUnique(index, newRow))
          continue;
        // An entry that stays as it was conflicts with nothing new; one the row newly enters can.
        if (!keyChanged && (index.Where == null || index.Partial.PrepareEntry(database, oldRow))
            && !IndexColumnsChanged(index, oldRow, newRow))
          continue;
        var entryKey = Codec.UniqueLookupKey(index, newRow);
        if (!tx.TryGetForInsert(in entryKey, out var entryValue))
          continue;
        var otherKey = Codec.RowKeyFromIndexEntry(index, in entryKey, entryValue, keys2);
        if (StoreKey.Compare(in otherKey, in oldKey) == 0)
          continue;
        var policy = action == ConflictAction.Default ? index.UniqueAction : action;
        switch (policy)
        {
          case ConflictAction.Ignore:
            return UpdateResult.Skipped;
          case ConflictAction.Replace:
            if (action == ConflictAction.Default && !CheckBeforeReplace(tx, newRow, i + 1, oldKey))
              return UpdateResult.Skipped;
            if (tx.TryGet(in otherKey, out var otherValue) && DeleteExisting(tx, in otherKey, otherValue, newRow, replaced))
            {
              if (!tx.TryGet(in oldKey, out _))
                return UpdateResult.Refresh;
              CheckAfterReplace(tx, in newKey, newRow, i, action, oldKey);
              refresh = true;
            }
            break;
          default:
            throw UniqueViolation(index, policy);
        }
      }
    }
    if (refresh)
      return UpdateResult.Refresh;
    byte[] newValue;
    bool chunksChanged;
    if (TableCodec.HasOutOfRow(oldValue))
    {
      // Decided first: an unchanged out-of-row value keeps its descriptor, whatever the threshold says now.
      var staged = Codec.StageRow(newRow);
      chunksChanged = UpdateOutOfRow(tx, in oldKey, oldValue, oldRow, in newKey, keyChanged, newRow, staged);
      newValue = Codec.EncodeStaged(threshold, out _);
    }
    else
    {
      newValue = Codec.EncodeRow(newRow, threshold, out var outOfRow);
      chunksChanged = outOfRow && UpdateOutOfRow(tx, in oldKey, oldValue, oldRow, in newKey, keyChanged, newRow, default);
    }
    if (keyChanged)
    {
      tx.Delete(in oldKey, oldValue);
      tx.Put(in newKey, newValue, null);
    }
    // Changed chunks always write the row, whose bytes may not change with them: readers and
    // conflict checks then see the row change too.
    else if (chunksChanged || !newValue.AsSpan().SequenceEqual(oldValue))
      tx.Put(in oldKey, newValue, oldValue);
    if (Table.Indexes.Count == 0)
      return UpdateResult.Applied;
    // Both stored keys have the same table prefix. Derive their suffixes
    // after conflict handling, which can reuse either key builder.
    var newSuffix = KeySuffix(in newKey, prefix, stackalloc byte[StoreKey.InlineCapacity]);
    var oldSuffix = keyChanged ? KeySuffix(in oldKey, prefix, stackalloc byte[StoreKey.InlineCapacity]) : newSuffix;
    foreach (var index in Table.Indexes)
    {
      if (!keyChanged && index.Where == null && !IndexColumnsChanged(index, oldRow, newRow))
        continue;
      var oldIn = index.Where == null || index.Partial.PrepareEntry(database, oldRow);
      var newIn = index.Where == null || index.Partial.PrepareEntry(database, newRow);
      StoreKey oldEntryKey = default, newEntryKey = default;
      byte[] oldEntryValue = null, newEntryValue = null;
      if (oldIn)
        Codec.IndexEntry(index, oldRow, oldSuffix, out oldEntryKey, out oldEntryValue);
      if (newIn)
      {
        Codec.IndexEntry(index, newRow, newSuffix, out newEntryKey, out newEntryValue);
        if (index.Unique)
          database.Store.RowCache?.UniqueRowids.Remember(Table, index, newRow, threshold);
      }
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
    return UpdateResult.Applied;
  }

  // Only for a single integer assignment with no dependent checks, triggers
  // or expressions. All affected indexes have this column as their sole key.
  public bool TryUpdateInteger(Transaction tx, in StoreKey key, byte[] stored, int ordinal, in SqlValue value,
      IndexDef[] indexes, SqlValue[] oldRow, SqlValue[] newRow)
  {
    var layout = Table.Layout;
    if (RowLayout.ReadVersion(stored, out var header) != layout.Version)
      return false;
    var slot = Table.LayoutPositionOfOrdinal[ordinal];
    var reader = new RowReader(stored, layout, header);
    if (reader.IsNull(slot))
      return false;
    var old = reader.GetInt64(slot);
    if (old == value.Int64)
      return true;
    tx.Put(in key, reader.WithInteger(slot, value.Int64), stored);
    if (indexes.Length == 0)
      return true;
    oldRow[ordinal] = SqlValue.Integer(old);
    newRow[ordinal] = value;
    var bytes = Codec.KeyBytes(in key, out var length);
    var cursor = new KeyReader(bytes, 0, length);
    cursor.Skip();
    var suffix = bytes.AsSpan(cursor.Position, length - cursor.Position);
    foreach (var index in indexes)
    {
      Codec.IndexEntry(index, oldRow, suffix, out var previous, out var previousValue);
      Codec.IndexEntry(index, newRow, suffix, out var next, out var nextValue);
      // These indexes are nonunique. Reads use an iterator, bypassing the row cache.
      tx.Delete(in previous, previousValue, trackCache: false);
      tx.Put(in next, nextValue, null, trackCache: false);
    }
    return true;
  }

  static ReadOnlySpan<byte> KeySuffix(in StoreKey key, int prefix, Span<byte> scratch) =>
      key.Long != null ? key.Long.AsSpan(prefix) : scratch[prefix..key.CopyTo(scratch)];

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
