# ZoneTree.Sql design

This is the technical design that [plan.md](plan.md) implements. Each section states what is decided and why.
Where the right value can only come from a measurement, the section says which phase measures it.

## 1. Database, files and lifecycle

A database is a directory, or one file (§2.7):

```text
<dir>/
  LOCK      held open with FileShare.None while the database is open, so no second process opens it
  data/     the transactional tree: rows, index entries, catalog
  system/   the plain tree: rowid reservations, statistics, reaper progress
```

**Opening:**

1. Take the lock: the `LOCK` file, or the database file itself.
2. Open the system tree.
3. Open the transactional tree. ZoneTree recovers its WAL.
4. Read the catalog in one read-only transaction and build the catalog snapshot (§4).
5. Resume the reaper for pending drops (§5.8).
6. Start one ZoneTree maintainer per tree.

Rowid counters are set up lazily, on each table's first insert (§5.7), so opening does no per-table work.

**Sharing:** a process-wide registry keyed by full path makes every open of a path return the same database
object, counted by reference. Sessions (connections) are cheap views over it, so there is no connection pool
to tune. Each path has its own lock, held while its database opens or closes, so a long recovery or merge does
not hold up the others.

**One process at a time:** a second process finds the lock taken (the `LOCK` file, or the container's), and its
open fails with `Busy`; other I/O errors are `CantOpen`. `ZoneTreeSqlDatabase.Open` reports it at once. An ADO.NET
connection tries again for its `Busy Timeout`, after 10 ms and then at growing intervals of up to 100 ms, since no
system reports the release of a file lock. It holds nothing between two tries. `ZoneTreeSqlConnection.ClearPool`
closes one pooled database, so that another process can open it; one in use closes with its last connection.

**`:memory:`:** a private database per connection, on ZoneTree's in-memory file stream provider with WAL mode
`None`. `Data Source=name;Mode=Memory;Cache=Shared` gives a named in-memory database shared within the
process, as in SQLite.

**Closing:** end the sessions, wait for the maintainers, dispose the trees, release the lock. A single-file
database's container syncs once and records a clean close as it releases its lock.

**Defaults:** the mutable segment size, caches and prefetch are chosen in phase 0 from the floor
measurements, for SQL-shaped rows rather than ZoneTree's generic defaults. Server GC is the documented
recommendation.

### 1.1 Online backup

`ZoneTreeSqlDatabase.BackupAsync(destination, singleFile, cancellationToken)`, and `Backup`, which blocks,
copy the database into a new database while sessions go on reading and writing. They are built on ZoneTree's
live backup, so no row is rewritten: the disk segments are copied as files, and only the records of the
memory segments are written out. `VACUUM INTO` stays the way to a compacted copy, by rewriting every row.

**What the copy holds:** the database at one commit. ZoneTree captures the transactional tree at its published
commit snapshot, under its commit lock, when the call is made: every commit that returned before the call is
in the copy, no commit that began after the call returned is, and each transaction is in it whole, DDL
included. A durable commit whose sync has not ended is not yet visible (§5.5), and stays out.

**The system tree** (§2.1) is not transactional, so it is captured on its own, right after the transactional
tree:

- A rowid high-water mark only grows, and is written before the ids it reserves are used (§5.7). Captured
  after the commit, it covers every id its table handed out by then, so the copy never hands one out again.
- A purge deletes a dropped table's mark and statistics once its DROP or TRUNCATE has committed (§5.8). A
  drop that committed after the transactional capture must not take them out of the copy, which still has the
  table. And the copy's id counters are those of the captured commit, so it may give a later table the storage
  id of a table that the source created after the capture, whose mark and statistics must not be in the copy.
  Both need one rule: **no DDL commits between the two captures.** The backup holds the schema lock shared
  across them (§5.6): DDL commits take it exclusive and wait, DML commits take it shared and go on. ZoneTree
  captures a generation when `CreateGenerationAsync` is called, and calls its store before the call returns
  (engine ask E11 would document it); the backup's store goes on asynchronously from that call, so the lock
  covers the two captures and none of the copying.
- Statistics can be recomputed; ones captured a moment later only describe the data a moment later.
- A writable system tree moves its memory segment forward to be captured (ZoneTree's `Snapshot` mode), so
  later writes stay out of the copy. A read-only one cannot change, and moves nothing.

**What the copy leaves behind:**

- **TEMP objects:** the catalog never holds them, so the copy has none. The rows of TEMP tables that the
  copied segments hold are deleted when the copy first opens writable, as after a crash.
- **Dropped tables waiting for the purger:** their keys come along with their pending-drop records, and the
  copy's purger deletes them when it opens (§5.8). `VACUUM INTO` leaves them out.

**Steps:**

1. In a work directory beside the destination (`<destination>.<id>.tmp`), so on its file system, ZoneTree's
   live backup writes a generation of each tree through its local store: the disk segments' files as they are,
   held by the capture until they are copied, and the memory segments' records in a compressed batch.
2. ZoneTree's restore turns each generation into a tree, configured as the source's, in a new directory or a
   new single-file container. A restore opens the tree it made, which replays the batch, and closes it.
3. The copy moves to the destination in one rename, and the directory that holds it is synced: the destination
   holds a whole database or nothing. The work directory is deleted, after a failure or a cancellation too.

**Layouts:** the copy takes the source's layout, or the one `singleFile` names: ZoneTree's restore writes
through any file provider, so a single-file database backs up to a directory and a directory to one file
(§2.7). An in-memory database backs up to disk in either layout, which saves it as SQLite's backup API
does. A read-only database backs up too, and its files do not change (§5.9). The destination must not exist,
or be an empty directory for a directory copy.

**Cost:** the backup reads the database's files once and writes them twice, into the generations and then into
the copy, so the work directory needs up to twice the database's size until the copy moves into place. Engine
ask E9 ([plan.md](plan.md#zonetree-engine-asks)) would write them once. The restore also writes the batch to a
WAL, and replays it when it opens the tree.

**Cancellation:** the token stops the copying into the generations at its next file or block. ZoneTree's
restore takes no token (E10), so the backup checks it between the trees' restores. A cancelled backup leaves
nothing behind, and fails with `Interrupt`, as the async methods of statements do (§9.7).

## 2. Storage layout

### 2.1 Two trees

| Tree | Type | Holds | Why |
| --- | --- | --- | --- |
| Transactional | `ITransactionalZoneTree<byte[], byte[]>`, comparer `BytesLexicographicComparerAscending` | The catalog, rows, index entries | One commit covers every table, index and catalog change, so DML and DDL are atomic together |
| System | `IZoneTree<byte[], byte[]>` | Rowid reservations, statistics, reaper progress | These change in nearly every transaction. Inside the transactional tree they would be hot conflict keys. Every value here is monotonic or can be recomputed, so it needs no atomicity with user transactions. |

The transactional tree keeps every version under `VersionedKey<byte[]>`, so the SQL layer never stores a
version of its own.

### 2.2 Key spaces and storage ids

Every key starts with a **storage id**, an integer element:

- `0` is the catalog: `(0, 1, objectId)` object records, `(0, 2, storageId)` pending drops, and `(0, 3)` the
  database record (format version, id counters).
- `1` and above are storage objects. Each table and each index has its own id, each table one more for its
  out-of-row values (§3.1), and `TRUNCATE` gives a table new ones.

Ids are never reused, so keys a dropped object leaves behind can never reach a new object. That is what makes
a deferred purge after `DROP` safe (§5.8). The DDL gate serializes schema changes (§5.6), so the id counters in the
database record never become hot keys.

### 2.3 Key codec

Keys use ZoneTree's documented `CompositeKey` byte format: elements in order, each a tag and a payload that
sort as their values. The SQL layer writes this format directly into spans, because ZoneTree's own writer is
internal. Tests check that every key round-trips through `CompositeKey.Decode` and passes
`CompositeKey.IsValid`, so `CompositeKey.Format` prints any key for diagnostics.

| Column | Element |
| --- | --- |
| `INTEGER` | Integer (minimal big-endian; small values take 2 bytes) |
| `REAL` | Floating. `-0.0` equals `0.0`; NaN is never stored (§6). |
| `TEXT`, collation `BINARY` | String: UTF-8, so code-point order, which is SQLite's `BINARY` order |
| `TEXT`, collation `NOCASE` | String of the ASCII-case-folded text, which is what SQLite's `NOCASE` folds |
| `TEXT`, collation `RTRIM` | String without trailing spaces |
| `TEXT`, culture collation (extension) | Bytes of `CompareInfo.GetSortKey`. The original text is not recoverable from the key, so the index does not cover the column. |
| `BLOB` | Bytes |
| `BOOLEAN` | False or true |
| `DECIMAL` | Decimal. The element normalizes the scale; the column's declared scale restores it. |
| `DATE`, `TIME`, `TIMESTAMP`, `UUID` | DateOnly, TimeOnly, DateTime, Guid |
| `DESC` column | The descending form of the element (its bytes complemented) |
| `NULL` | Null, tag `0x01`, which sorts first. NULLs therefore come first in ascending order and last in descending order, as in SQLite. |

Strict typing guarantees one element type per column, so the order between types never matters.

**Bounds**, over encoded bytes. No element starts with `0x00` or `0xFF`:

| Predicate on the next column `c` after prefix `p` | Bound |
| --- | --- |
| `c = v` | from `p,v` through `p,v + 0xFF` |
| `c >= v`, `c > v` | from `p,v`; from `p,v + 0xFF` |
| `c <= v`, `c < v` | up to and including `p,v + 0xFF`; up to but excluding `p,v` |
| Prefix only | from `p` through `p + 0xFF` |
| `c LIKE 'abc%'` (`BINARY`, or `NOCASE` on a `NOCASE` index) | the string-prefix range, as `CompositeKey.BeginsWith` computes it |

On a `DESC` column the encoded order is reversed, so value comparisons swap sides: `c > v` becomes an upper
bound on the bytes. Until engine ask E2 lands, the scan checks its upper bound with one `memcmp` per row.

### 2.4 Table keys

- **Rowid table** (no primary key, or an `INTEGER PRIMARY KEY` alias): key `(storageId, rowid)`.
- **Table with another primary key:** key `(storageId, pk1, ..., pkn)` in the key's column order and
  directions.
- **Value:** the row (§3) without the key columns, which the key already holds.
- Every table is clustered by its key. With `WITHOUT ROWID`, an `INTEGER PRIMARY KEY` is an explicit
  non-null key. Inserts leave `last_insert_rowid()` unchanged.

### 2.5 Index keys

| Index | Key | Value |
| --- | --- | --- |
| Non-unique | `(indexId, c1..cn, pk1..pkm)` | Empty |
| Unique, no NULL among `c1..cn` | `(indexId, c1..cn)` | The byte `1`, then the primary-key elements |
| Unique, some `ci` NULL | `(indexId, c1..cn, pk1..pkm)`: NULLs are distinct, as in SQLite | Empty, as non-unique |

- **Empty values** cost no allocation: ZoneTree reads a zero-length value from disk as the shared empty
  array. A value longer than one byte holds the row key.
- **`INCLUDE` columns** are recorded in the catalog. Entries do not store their values yet.

- **Lookups:** equality on every column of a unique index is one `TryGet`, with no iterator. Everything else
  scans a prefix range.
- **Partial indexes** hold only the rows that match their predicate.
- **Expression indexes** hold expression values. Only deterministic functions are allowed.
- **Large values in keys** stay inline: an index entry holds a TEXT or BLOB key column's whole value, however
  long, while the table's row may keep it out of row (§3.1). Moving long key values out of the index is not
  done.
- **Uniqueness:** before writing, read the unique key with `TryGetForUpdate`. ZoneTree protects keys read for
  update like written keys, under both isolation levels, so two transactions that insert the same value
  cannot both commit. Engine ask E3 makes the check and the write a single seek.
- **On `UPDATE`:** compute the old and the new entry. If both the key and the payload are unchanged, write
  nothing. If only the payload changed, upsert. If the key changed, delete the old entry, then check and
  insert the new one.

`REINDEX` rebuilds secondary indexes from table rows, including automatic unique indexes.
Name an index or a table to limit the rebuild. Qualify the name with `main.` or `temp.` to
choose a schema. Bare `REINDEX` covers both schemas. An unqualified collation name selects
indexes using that collation. Each replacement gets fresh storage. The statement rechecks
partial predicates and uniqueness, and a failure leaves all previous indexes in place.
The table's clustered key stays in place. Registered collations must keep their original order.

### 2.6 The storage seam

`Storage/` and `Transactions/` hold the code that drives ZoneTree. Two other places touch its types: the
table scans and index joins in `Execution/` hold ZoneTree's transaction iterators directly, and
`ZoneTreeSqlOptions` passes some ZoneTree settings through (`SingleFileOptions`, `Logger`). Everything else
speaks to a narrow key-value seam: get, get for update, put, delete, a bounded scan in either direction, commit and roll back. In
1.0 it is a sealed implementation over the one MVCC tree. After 1.0 a second implementation can sit on a
ZoneTree.Cluster domain: per-table trees committed atomically, which scale writes in parallel and drop a
table by dropping its column. The seam is a module boundary rather than an interface in hot paths. An
interface is introduced when the second backend arrives.

### 2.7 Single-file databases

`ZoneTreeSqlOptions.SingleFile`, or `Single File=True` in the connection string
(`Data Source=app.ztdb;Single File=True`), keeps the whole database in one file: a ZoneTree single-file
container (`SingleFileStreamProvider`). Both trees open on the container, with `data/` and `system/` as name
prefixes inside it, so nothing else in the SQL layer changes. An existing database file opens as one without
the option. The container holds an exclusive lock (`FileShare.None`: `flock` on Linux and macOS, a share mode
on Windows), which takes the place of the `LOCK` file.

**The container:**

```text
[0, 4K)     header slot 0      generation, snapshot and journal locations, checksum
[4K, 8K)    header slot 1      a checkpoint writes the slot that is not current
[8K, ...)   4 KiB blocks       the journal region (1 MiB), the snapshot, and the files' extents
```

- **Files** are lists of extents, block ranges that double with the file's size up to 4 MiB and grow in place
  when the space after them is free. Data goes straight to its extents and is never written twice.
- **Metadata** (create, delete, rename, replace, directories, extents, lengths) is a journal of checksummed
  records, one per operation, so each operation survives a crash completely or not at all. A record reaches
  the operating system before the operation returns, as a file system's metadata does: a crash of the process
  loses no completed operation, which is what `synchronous=NORMAL` promises (§5.5).
- **Lengths:** a length record states bytes that were durable when it was written; an extension record claims
  appended bytes with their hash, and recovery extends a file over them only while they match. A power loss
  therefore never exposes the stale bytes of a deleted file, and `Flush(true)` makes a file's data and length
  durable in one step.
- **Syncs:** a WAL sync is one `fdatasync` of the container when other files have little unsynced data, and
  otherwise a range sync of the WAL's bytes (`msync` over a mapping of the range, which Linux serves as an
  `fdatasync` of that range alone, the mapped tail included) together with a durable write (`RWF_DSYNC`) of the
  journal group when the file has new records, so a commit under `synchronous=FULL` does not wait for megabytes
  a merge has in the page cache. The container keeps
  space allocated ahead of its used end (`fallocate`, an eighth of its size up to 256 MiB), so appends change no
  file size and allocate no blocks, and ext4 has no ordered data to write back before such a sync.
- **The WAL tail** is memory-mapped, as on a local disk: an append under `synchronous=NORMAL` is a store into
  the page cache, not a system call. The container maps the tail file's own extent, after moving the file into
  one extent and making it durable.
- **Free space:** extents of deleted or truncated files become free once the record that frees them is
  durable, and the file shrinks when its free tail reaches 16 MiB. `SingleFileOptions.PunchThreshold` (off by
  default) also punches freed extents out of the file, so its disk use follows its live data. There is no
  relocation of live extents: `VACUUM INTO` a new file compacts.
- **Recovery** replays the journal over the snapshot, verifies the claims, syncs once, and checkpoints. A
  clean close leaves nothing to recover, so the next open reads no file data and writes nothing.
- **Read-only** (`ZoneTreeSqlOptions.ReadOnly`, §5.9) opens the container read-only, with a shared lock instead
  of the exclusive one: read-only opens, from any number of processes, share the file, and a writer and they
  exclude each other. The container then writes nothing, not even recovery: after a crash it recovers the
  files in memory, as a writable open would, and leaves the durable recovery to the next writable open. The
  trees open on a copy-on-write view of the container (`CopyOnWriteFileStreamProvider`), because loading a
  tree that a crash left behind writes its operation index and may rewrite its logs; those writes stay in
  memory and are dropped at close. A directory's read-only open writes them to its files.

`VACUUM INTO` writes a copy in the source's layout. A target of SQLite's URI form `file:path?single_file=1` (or
`0`) chooses the layout. An online backup (§1.1) does the same, with its `singleFile` argument.

## 3. Row format

```text
byte    header: bits 0–3 format version; bits 4–5 offset width code (1, 2 or 4 bytes);
        bit 6 set when some value is out of row (§3.1); bit 7 reserved
varint  schema version of the table layout that wrote the row
bytes   null bitmap: one bit per non-key column of that layout
bytes   out-of-row bitmap: one bit per non-key column of that layout, only when bit 6 is set
bytes   fixed section: every fixed-width column in layout order, at an offset known from the layout
bytes   end offsets of the variable-width columns, in the offset width
bytes   variable-width data: inline values, and the descriptors of out-of-row values
```

- **Fixed widths:** `INTEGER` 8, `REAL` 8, `BOOLEAN` 1, `DATE` 4, `TIME` 8, `TIMESTAMP` 8, `DECIMAL` 16,
  `UUID` 16. A fixed slot exists even when the column is NULL. Reading a fixed column is then one offset from
  the layout, with no prefix sums. Compression on disk recovers the space of NULL slots.
- **Variable width:** `TEXT` (UTF-8), `BLOB`, `JSON`.
- **Byte order:** little-endian, read unaligned with `BinaryPrimitives`.
- **A row is never empty:** the header is always present.
- **Generated columns** default to `VIRTUAL`. Reads compute the requested expressions in dependency
  order. A base row contains only the `STORED` results. A covering index can supply an indexed virtual
  value directly. Writes compute values needed for stored expressions, indexes and constraints.
  Partial indexes test their predicate before computing virtual values needed only for the entry.
  The same rule applies when creating or rebuilding an index and when checking its integrity.
  Upserts and triggers request additional values from each row as their conditions and actions
  run. `RETURNING` computes its values only for rows that the statement actually changes.
- A key column with a binary collation lives in the key alone. Other collations also keep the
  original value in the row.
- **Schema versions:**
  - `ADD COLUMN` with a constant default creates a new layout version, and older rows read the default.
  - `DROP COLUMN` creates a layout without the column, and older rows skip it.
  - An updated row is written in the newest layout.
  - The catalog keeps every layout that a stored row may use. `VACUUM` rewrites old rows so their layouts
    can be removed.
- **Column ids** are stable within a table and never reused, so layouts map slots to columns across renames
  and drops.
- **Large values** longer than a threshold are stored out of row (§3.1).

### 3.1 Large values out of row

A row is one ZoneTree value, so a large TEXT or BLOB inside it would ride along with every read of the row:
scans and point reads of other columns would read and decompress it, the row cache and the memory segments
would hold it, and every update of the row would write it again. A value longer than
`ZoneTreeSqlOptions.OutOfRowThreshold` therefore goes out of row, into chunks.

- **Threshold:** 4_096 bytes by default (connection-string key `Out Of Row Threshold`), about where SQLite
  moves a value to overflow pages with its default 4 KB page. `int.MaxValue` keeps every value inline. Each
  stored value records where it is, so the threshold can change between opens with no migration: it applies
  to the values written from then on, while a value an `UPDATE` leaves unchanged stays where it is.
- **Chunks** are keys of the same transactional tree: `(overflowStorageId, rowKey, columnId, chunk)`, where
  `rowKey` is the row key after the table's storage id (the rowid, or the primary key of a `WITHOUT ROWID`
  table), the column id is the stable one (§3), and chunks count from 0. Every chunk but a value's last holds
  64 KiB, below the 85_000 bytes from which .NET puts an array on the large-object heap. MVCC, transactions,
  undo (§5.2), snapshot reads and crash recovery cover the chunks as they cover rows, and a row's chunks sort
  together, in the row's order. The overflow storage id is the table's own, kept in its catalog record next to
  the table's and its indexes' ids (catalog record format 2); every table has one, so a column added later
  needs no storage DDL.
- **Row format:** a row without an out-of-row value keeps exactly the bytes it had before out-of-row storage
  existed, and costs nothing more to write or read: the encoder compares each variable-width length with the
  threshold, and the decoder tests bit 6 once per row. A row with one sets bit 6, adds the out-of-row bitmap,
  and holds a descriptor in the value's slot: its length, 4 bytes little-endian.
- **Maximum length:** SQLite's default `SQLITE_MAX_LENGTH`, 1_000_000_000 bytes, since a value is one .NET
  array and arrays end near 2 GB. A longer value fails with `TooBig` (`string or blob too big`), at the write
  and in `zeroblob` and `randomblob`.
- **Reads:** decoding a row reads an out-of-row value only for a column it decodes, and projection pruning
  (§8.1) decides those. It reads the chunks with the statement's transaction, at the row's snapshot, past the
  row cache, into one array that a vector's `BytesRef` references. A column whose value nothing reads may stay
  a *reference*: a `BytesRef` whose array is the chunks' key prefix, whose offset is -1 and whose length is the
  value's. A span over a reference throws, so code that must not meet one fails loudly.
- **References in DML:** the scan of an `UPDATE` or `DELETE` leaves as references the values of the columns
  nothing in the statement reads: not the filters and limits, `SET` expressions, `RETURNING`, `CHECK`,
  generated columns, indexes (key, `INCLUDE`, expression and partial-index columns), this table's foreign keys
  or other tables' references to it. A trigger on the event, a sort, or an `UPDATE` that collects its rows
  first (§8.5) turns them off. The executor reads references itself before a trigger or foreign-key action it
  meets at run time.
- **References in results:** a query whose columns reach the results through projections, filters, limits and
  the trim of hidden columns over one scan leaves those columns' values as references, in a read-only
  transaction, which writes nothing while the rows are read. The native API's getters read such a value
  whole when asked for it; its `GetLength` gives the value's length in bytes (TEXT as UTF-8, -1 for NULL)
  from the descriptor, and `ReadBytes(column, offset, destination)` copies bytes from an offset, reading only
  the chunks the call needs and keeping the last one, so sequential calls read each chunk once: a server
  streams a large value without holding it whole. ADO.NET's `GetBytes`, `GetChars` and `GetStream` read
  only the chunks a part needs, as Microsoft.Data.Sqlite's blob streaming reads only the pages it needs:
  `GetChars` decodes the UTF-8 in blocks and goes on from its last position, so sequential calls decode the
  text once. These part reads use the statement's transaction and need the row to be current; a stream
  still open when the reader leaves the row reads the rest of the value first, since the statement's
  transaction may end. In a read-write transaction the scan reads every value.
- **Writes:**
  - `INSERT`, `REPLACE` and upsert write the chunks after the row.
  - `UPDATE` keeps the chunks and descriptor of a value it leaves unchanged: a reference, or a value read and
    equal to the old one (the same array, or the same bytes). A changed value is written over the old chunks,
    and the chunks past its new end are deleted; a value that moves inline or becomes NULL loses them all; a new
    key moves every value. Changed chunks always write the row, so readers and conflict checks see it change.
    The writer reads the stored row again first, since a trigger, cascade or `REPLACE` of the same statement
    may have changed it since the scan, and decides by its descriptors.
  - `DELETE` deletes the chunks by the stored row's descriptors, in the row's own layout, so a dropped
    column's chunks go too; an `UPDATE` of an old row deletes them as well.
  - The truncate optimization gives the overflow storage id a new id with the table's (§5.8); `DROP TABLE`
    leaves it to the purger.
  - In an explicit transaction, each chunk written over or deleted is read for its before-image (§5.2), so a
    statement that rewrites or deletes large values holds them in memory until it ends, or until the savepoint
    that keeps its undo log is released.
  - Chunk writes skip the row cache's bookkeeping, since it never holds chunks: a transaction that writes a
    large value does not mark the whole cache stale.
- **`PRAGMA integrity_check`** checks that every descriptor's chunks exist with the sizes its length implies,
  and that the keys under each overflow storage id are no more than the values' chunks: no chunk is orphaned.
- **Read whole:** a value in an index key (§2.5) is always inline; a value a sort, join, aggregate,
  `INSERT ... SELECT` or `CREATE TABLE ... AS` reads is read into memory whole, as before.

## 4. Catalog

- **Records:** one per object (table, index, view, trigger), stored as a `CompositeValue`:
  `(kind, name, tableName, sql, storageIds, extra)`.
  - `sql` is the canonical `CREATE` statement, as SQLite keeps it in `sqlite_schema`.
  - `extra` holds what SQL does not express: column ids, the layout history, the creation commit timestamp
    and the index state.
  - `ALTER TABLE` rewrites `sql`, as SQLite does.
- **Opening:** read every record, parse its `sql`, and build immutable descriptors. They form a
  `CatalogSnapshot`: `FrozenDictionary` maps keyed case-insensitively by name. Parsing a few hundred
  statements should take well under a millisecond; budget L1 checks it.
- **Inside a transaction:** DDL lives in the session's catalog overlay. The binder looks there first, so a
  transaction sees its own uncommitted objects. At commit, the database publishes a new snapshot with one
  volatile write before releasing the schema lock (§5.6).
- **Descriptor versions:** each descriptor records the commit timestamp of its last DDL and has an `IsCurrent`
  flag, cleared when it is replaced. A cached plan holds the descriptors it was built from, and stays valid
  while each is current: one volatile read per descriptor.
- **`sqlite_schema` view (tier 2):** `type`, `name`, `tbl_name`, `rootpage` (the storage id) and `sql`, for
  tools that read it.

## 5. Transactions

### 5.1 Mapping SQL transactions to ZoneTree

| SQL | ZoneTree |
| --- | --- |
| Autocommit `SELECT` | `BeginReadOnlyTransaction()` for the statement. It joins a shared snapshot bucket without a lock, keeps no read set and never conflicts. |
| Autocommit DML | `BeginTransaction(Serializable)`, committed at the end of the statement, retried on conflict (§5.4) |
| Autocommit DML whose reads are exactly its writes (single-row `INSERT`, `UPDATE` and `DELETE` by key) | `Snapshot`, with every constraint read through `TryGetForUpdate`. This gives the same guarantee without a read set. |
| `BEGIN` / `BEGIN DEFERRED` | Starts lazily at the first statement: read-write, `Serializable` |
| `BEGIN ... READ ONLY` (extension) | A read-only transaction |
| `BEGIN IMMEDIATE` / `EXCLUSIVE` | In serialized-writer mode, take the writer gate first, then begin. In optimistic mode, the same as `BEGIN`. |
| `BEGIN ... ISOLATION LEVEL SNAPSHOT` (extension) | `Snapshot` |
| `COMMIT` / `END` | `TryCommit`, or `TryCommitDurableAsync` under `synchronous=FULL` (§5.5) |
| `ROLLBACK` | `Rollback` |

`Serializable` is the default, as in SQLite, where one writer at a time makes every schedule serializable.

A query of an explicit transaction may still be in its rows when the transaction ends, as when a server's client
leaves a cursor open and commits. A read-only transaction (`BEGIN ... READ ONLY`, or any of a read-only session,
§5.9) has nothing to commit, so `COMMIT` and `ROLLBACK` leave its snapshot to the statements still reading in it,
each holding it as an autocommit query holds its own: they read on to their end, out-of-row values included, as
SQLite's queries do, and the last of them ends it. A query of a read-write transaction reads through the ZoneTree
transaction itself, which cannot be read once it commits or rolls back. After `COMMIT` the query keeps the rows it
holds, whose values its scans read whole (§3.1), and fails with `Misuse` when it needs to read the transaction
again. After `ROLLBACK` it fails with `Misuse` at its next step: the rows it holds were read in the transaction, and
no committed state ever had them.

### 5.2 Statement atomicity and the undo log

ZoneTree stores a transaction's writes as it makes them and has no partial rollback. SQL needs both: a
failing statement must undo only its own changes (SQLite's default, `ABORT`), and `ROLLBACK TO` must undo back
to a savepoint.

- **Recording:** in an explicit transaction, every write appends an undo entry `(key, before-image)`. The
  before-image is the value this transaction saw before the write, including its own earlier writes, or
  *absent*. The data is already at hand: `UPDATE` and `DELETE` read the row, index entries derive from it,
  and `INSERT` has checked that the key is absent.
- **Undoing** writes the before-images back in reverse order, in the same ZoneTree transaction: `Upsert` for
  a value, `Delete` for *absent*.
- **Memory:** before-images are references to stored arrays, which are immutable by ZoneTree's ownership
  rules, so recording copies nothing. The log is cleared at the end of each statement unless a savepoint
  holds it.
- **Autocommit statements keep no log:** a failure rolls the ZoneTree transaction back.
- **Limit:** an undone key stays in ZoneTree's write set, so it can still conflict with another transaction.
  This is rare. Engine ask E5 removes it.
- **A conflict cannot be undone.** After `HasConflict`, ZoneTree stores no more writes and the commit must
  fail. The SQL transaction becomes *failed*: every statement except `ROLLBACK` reports that the transaction
  was aborted by a conflict.

### 5.3 Savepoints and conflict clauses

- `SAVEPOINT` pushes a mark at the current undo position, and starts a transaction if none is active.
- `ROLLBACK TO` undoes back to the mark and keeps the savepoint.
- `RELEASE` pops the mark. Releasing the outermost savepoint that started the transaction commits it.

These are SQLite's semantics.

| Clause | Effect |
| --- | --- |
| `ABORT` (default) | Undo the statement; the transaction continues |
| `FAIL` | Keep the rows the statement changed before the violation |
| `IGNORE` | Skip the violating row |
| `REPLACE` | Delete the conflicting rows (with index maintenance, foreign-key and trigger rules), then write |
| `ROLLBACK` | Roll back the transaction |

Each row is checked for `NOT NULL`, `CHECK`, `PRIMARY KEY` and `UNIQUE` constraints, then foreign keys.
Immediate foreign keys allow a later row or trigger in the same statement to supply the parent or
remove the reference. Only unresolved keys need a second check. The check runs before `RETURNING`
exposes rows and also covers any prefix that `FAIL` would keep. A remaining violation rolls back
the statement. Deferred keys are checked against the final rows at commit.
`RESTRICT` acts immediately even on a `DEFERRABLE INITIALLY DEFERRED` constraint.
`PRAGMA defer_foreign_keys = ON` also defers `RESTRICT` until commit. Cascades, `SET NULL`
and `SET DEFAULT` still run during the modifying statement.

### 5.4 Conflicts, retry and serialized-writer mode

- **Detection:** ZoneTree reports a conflict when the commit fails, or earlier, on a write, through
  `HasConflict`. The SQL layer checks `HasConflict` after every DML statement, so a conflict fails the
  statement that caused it.
- **Error:** `ZoneTreeSqlException` with code `Busy` and extended code `BusySnapshot`, and
  `DbException.IsTransient` set to true.
- **Autocommit retry:** an autocommit statement retries with a new snapshot until `busy_timeout` passes
  (default 5 seconds), with jittered backoff from the third attempt. The retry is invisible: DML with
  `RETURNING` buffers its rows until the commit succeeds, and `SELECT` never conflicts. The async methods
  (§10.1) await the backoff's waits instead of blocking a thread: the retries stop at a wait, and the method
  runs the statement again after it, keeping the attempt count and deadline. Each attempt has a fresh
  execution ID so subqueries and materialized CTEs read the new snapshot. The same applies to
  `EXPLAIN ANALYZE` of an autocommit statement.
- **Explicit transactions** do not retry by themselves, because the application owns their side effects. The
  native API offers `session.Execute(tx => ..., maxAttempts)`, shaped like ZoneTree's `Execute`.
- **Serialized-writer mode** (`PRAGMA write_concurrency = serialized`, or the connection string) uses one
  database-wide writer gate, a semaphore that serves sync and async callers.
  - A writer takes the gate before its snapshot: at `BEGIN IMMEDIATE`, and in autocommit DML.
  - A deferred transaction takes it at its first write.
  - Waiting honors `busy_timeout`.
  - A transaction keeps the gate until its commit is visible, also while an async method awaits the
    commit's sync (§5.5), so the next writer's snapshot holds the commit.
  - The async methods (§10.1) await the gate before executing DML, including `EXPLAIN ANALYZE` of DML,
    and again after a retry delay. DDL in an explicit transaction acquires the writer gate synchronously
    before the schema gate, following the same order as a transaction that has already written rows.
    Autocommit `DELETE` without `WHERE` can use the truncate path (§5.8) and skip the writer gate.
    It takes the gate synchronously when it deletes rows individually. An immediate autocommit retry
    after a schema change also takes the gate synchronously.

  Immediate transactions and autocommit DML then never conflict. A deferred transaction can still get `Busy`
  if a commit after its snapshot touched what it read or writes, as SQLite reports `SQLITE_BUSY_SNAPSHOT`.
  This mode is for applications that expect SQLite's single-writer behavior, and for hot-row workloads (O11).

### 5.5 Durability

| `synchronous` | ZoneTree WAL mode | Commit | Survives |
| --- | --- | --- | --- |
| `OFF` | `AsyncShared` | `TryCommit` | A process crash can lose queued commits, always as a suffix |
| `NORMAL` (default) | `Shared` | `TryCommit` | A process crash: every returned commit. A power loss: a prefix of commits, including every commit covered by a sync. |
| `FULL`, `EXTRA` | `Shared` | `TryCommitDurableAsync` | A power loss: every returned commit. Concurrent commits share syncs. |

- ZoneTree records the shared WAL mode in the journal when the database opens, so `OFF` is an open-time
  option. `NORMAL` and `FULL` can change per session at any time.
- `ZoneTreeSqlOptions.AutoSyncInterval` sets ZoneTree's `AutoSyncInterval`, which bounds the power-loss window
  under `NORMAL`.
- **ZoneTree's settings** keep ZoneTree's names, types and defaults, so ZoneTree's documentation describes
  them: `ZoneTreeSqlOptions.MutableSegmentMaxItemCount`, `DiskSegmentMaxItemCount` and `DiskSegmentOptions`
  (ZoneTree's own type) set the data tree, and `MaintainerOptions` sets both trees' maintainers with
  `IMaintainer`'s settings. Two defaults differ: `DiskSegmentOptions.DefaultSparseArrayStepSize` is 64, not
  1024, and periodic compaction is on. `ZoneTreeSqlDatabase.Maintenance` runs the maintainer's operations.
- **Checkpoints:** the memory segment moves to disk at `MutableSegmentMaxItemCount` records, so a database that
  writes little would keep its records in memory, and in the WAL an open replays, until it closes.
  `MaintainerOptions.EnablePeriodicCompaction` (on, every `PeriodicCompactionInterval`, 60 minutes by default)
  turns on ZoneTree's periodic compaction on both trees' maintainers, which calls `EvictToDisk` on a timer: the
  memory segment moves forward, an empty one stays, and a merge takes it to disk. Only a writable database on
  disk runs it. `PRAGMA wal_checkpoint` evicts at once: `PASSIVE`, the
  default, without waiting; `FULL`, `RESTART` and `TRUNCATE` wait for the merges, as `Checkpoint()` does. Its
  row is SQLite's (`busy`, `log`, `checkpointed`), counting records: those in memory when it ran, and those on
  disk by the time it returned.
- **Async methods** (§10.1, §10.2) await a durable commit's sync instead of blocking a thread on it.
  ZoneTree decides a commit, its conflicts included, before the sync starts: a commit whose sync has not
  ended stands, and becomes visible when the sync ends. The statement therefore finishes as for a commit
  that returned (the transaction ends, the session moves on, the schema lock is left) and hands the sync
  to the async method. The method awaits it, then finishes the commit: the row cache learns it, and in
  serialized-writer mode the writer gate is released. It returns once the commit is durable and visible,
  as the synchronous method does, so the next statement reads it.
  - This covers every DML commit: autocommit statements, `COMMIT` and `END`, `CommitAsync` and the retrying
    `ExecuteAsync`'s commit, and the `RELEASE` that ends a transaction. DDL commits under the schema lock held
    exclusive, which a thread owns, and keeps blocking until its sync: it is rare. So do TEMP DDL and `VACUUM
    INTO`'s copy.
  - The method that awaits a sync takes it from the session first, so the sync ends once even when another
    call overlaps the method on the session, which is misuse.
  - A truncate (§5.8) counts rows under the schema lock held exclusive. It first waits until the commits
    that left the lock before their sync are visible, as if they had held the lock until then.
  - Under `NORMAL` and `OFF` nothing waits for a sync, and the async methods complete synchronously unless
    they wait for the writer gate or between conflict retries (§5.4). ZoneTree publishes commits in order, so
    a commit that follows a durable one still waits, synchronously, until that one is visible, as it does in
    the synchronous methods.
  - A sync that fails fails the async method. The commit is then in doubt, and the database refuses
    commits until it reopens, as after a blocking commit's failed sync.
- **Benchmark pairs:** SQLite WAL with `NORMAL` against `NORMAL`, and SQLite WAL with `FULL` against `FULL`.

### 5.6 Schema changes and commit validation

- The database serializes DDL transactions. Waiting for the DDL gate past `busy_timeout` raises `Locked`.
  DML commits share the schema lock. A DDL commit holds it exclusively through catalog publication.
- A transaction cannot use a table or view definition newer than its snapshot. A writer also checks at commit
  that the definitions it used for writes and foreign key checks are still current. Under `Serializable`,
  this includes the tables and views it read, even when it wrote a different table. A concurrent change to one of
  these definitions can abort an explicit transaction with `Schema`. Autocommit DML can replan and retry.
  Writes through a view also depend on its `INSTEAD OF` triggers under both isolation levels.
- A foreign key check can probe a parent key or check for children through a secondary index.
  `REINDEX` moves the index to a new storage range. Validating both definitions prevents a writer
  from relying on a check of the retired range after another session has modified the replacement.
- **DDL runs in a ZoneTree transaction:** the session's explicit transaction, or one of its own. DDL is
  transactional: `CREATE TABLE` inside a rolled-back transaction leaves nothing behind.
- **`CREATE INDEX`** fills the index inside the DDL transaction. Other sessions can use it after commit.
- **`ADD COLUMN`** creates a layout version. An unconstrained virtual column needs no backfill.
  New constraints can require checking existing rows. Adding a stored generated column writes its
  computed value to those rows.
- **`CREATE TRIGGER`** checks every name in `UPDATE OF` against the target table or view. This catches
  misspellings that would silently prevent the trigger from firing.
- **`DROP COLUMN`** fails while an index, constraint, view or trigger uses the column, including an
  `UPDATE OF` list. Otherwise it changes only the catalog.

### 5.7 Rowids and `AUTOINCREMENT`

- **Allocation:** a rowid table takes ids from an in-memory counter per table (`Interlocked.Increment`). No
  insert reads a shared key to allocate, so concurrent inserts never conflict over ids.
- **Start value:** after open, the counter starts at the largest existing rowid plus one, found with one
  reverse seek on the table's first insert. `AUTOINCREMENT` tables also take the maximum with a high-water
  mark in the system tree. The mark is reserved in blocks of 1_024 ids, written outside user transactions. It
  only grows, so it never reuses an id, even after a crash.
- **Explicit ids:** an explicit rowid above the counter moves the counter past it, with an atomic maximum.
- **Blind writes:** an `INSERT` with an allocated rowid skips the existence check, because the id is new.
  This is the fastest insert path.
- **Gaps:** rollbacks and crashes leave gaps. SQLite does not promise dense rowids either.
- **Per session:** `last_insert_rowid()`, `changes()` and `total_changes()`.

### 5.8 Dropping and truncating

- **Dropping a referenced parent** applies foreign key actions before removing the table when enforcement
  is enabled. This requires a scan. `ON DELETE CASCADE` deletes matching child rows and can fire their
  triggers. The parent's own `DELETE` triggers do not run. Rolling back the transaction restores both
  the parent table and the affected child rows.
- **`DROP TABLE` and `DROP INDEX`** delete the catalog record and add a pending-drop record for each storage
  id (a table's overflow storage id too, §3.1), all inside the DDL transaction. After the commit, nothing can reach those ids.
- **The reaper** is a background task. It deletes a dropped id's keys in transactions of 16K keys, under
  `Snapshot` isolation: nobody else can reach those keys, so no conflict occurs. Then it removes the
  pending-drop record. After a restart it resumes from the catalog. Without a foreign key scan, the time
  to return from `DROP` is independent of the number of stored rows (L4).
- **`TRUNCATE` optimization:** an autocommit `DELETE FROM t` with no `WHERE`, `RETURNING`, `ORDER BY` or
  `LIMIT`, on a stored table without `DELETE` triggers and not named by an enforced foreign key, gives the
  table, its indexes and its out-of-row values new storage ids, and drops the old ones as above.
  - The swap commits under the schema write lock, so no other write commits with it. A writer of the old
    definition fails at commit and runs again against the new one (autocommit statements do so by
    themselves).
  - `changes()` counts the old storage's narrowest complete index, by the widths of its column types, in
    a snapshot taken under the same lock: exactly the rows the swap removed. A large index is counted as
    a parallel scan reads: split into a key range per worker at disk-segment positions, each range read
    in batches on its own thread through a read-only transaction that began under the lock too, so at
    the same snapshot.
  - An `AUTOINCREMENT` table continues after the largest id it handed out, as SQLite does; other rowid
    tables start again at 1, as in SQLite.
  - It applies only from 1_024 rows, where a DDL transaction and a re-plan cost less than the deletes (by
    the disk segments' record count, which reads nothing, or else by counting the first keys), and
    only while no session holds an explicit transaction open: a transaction that already read the table
    would fail with `SchemaChanged` after the swap, where SQLite's reader keeps its snapshot. Otherwise
    the rows are deleted one by one.
- **Engine ask E4** replaces the reaper's tombstones with a prefix drop during merges.

### 5.9 Read-only databases and sessions

- **A read-only database** (`ZoneTreeSqlOptions.ReadOnly`) opens an existing database and changes no file. A
  missing directory, or one without a database, fails with `CantOpen` and is left as it was: no directory,
  lock file or tree is created. Both ZoneTree trees are set read-only, and the transaction wrapper refuses
  a writing transaction first, with SQLite's `attempt to write a readonly database` (`ReadOnly`). Dropped
  storage is not purged and TEMP rows a crash left are not deleted; a later writable open does both.
  `Checkpoint` and `VACUUM` fail; `VACUUM INTO` and an online backup (§1.1) write their copies. A single-file
  database opens its container read-only, which other read-only processes may share (§2.7); a directory's
  `LOCK` file is exclusive.
- **A read-only session** (`ZoneTreeSqlSession.ReadOnly`, `PRAGMA query_only`) is SQLite's per-connection
  switch: DML, DDL (TEMP objects too, which are stored in the database's tree), `ANALYZE` and `VACUUM`
  fail with `ReadOnly`, while other sessions of the database write. Queries, `EXPLAIN`, pragmas that read,
  transactions and savepoints run: an explicit transaction of a read-only session reads, and `BEGIN
  IMMEDIATE` takes no writer gate. Every session of a read-only database is read-only.
- **ADO.NET's `Mode=ReadOnly`** makes the connection's session read-only. Connections to a path share one
  database, which a read-only connection therefore does not open read-only: a writing connection may share
  it, as in SQLite. The database must exist.

### 5.10 Resetting a session

`ZoneTreeSqlSession.Reset()` returns a session to the state of one the database just opened, so a pool (such
as ZoneTree.Sql.Server's) hands it to its next user without closing it:

- **Statements:** each statement of the session in the middle of an execution is reset as its own `Reset`
  does: its operators close, its read transaction ends, its spill files go. A statement joins the session's
  list of running statements, an intrusive list through two links of its own, when an execution starts with
  rows to come, and leaves it when the execution ends: a few field writes, no allocation. The statements
  stay prepared, with their bindings, and their next `Step` runs them again.
- **The transaction** rolls back, savepoints included, after the statements, whose iterators may read in it.
  Then the cached read snapshot (§5.1) ends: nothing of the session pins a version.
- **TEMP objects:** they belong to the session (the database's catalog never holds them), so it drops every
  one, as when it closes: tables with their indexes and triggers, views, and TEMP triggers on main tables.
  Other sessions' TEMP objects are not touched. Dropping a TEMP table deletes its rows, in time proportional
  to them; this is the one part of a reset that is not cheap.
- **Settings** go back to what a new session gets from the database's options: `Synchronous`,
  `CaseSensitiveLike`, `ForeignKeys`, `DeferForeignKeys`, `BusyTimeout`, `QueryMemoryLimit`, the session's own
  `ReadOnly` (`PRAGMA query_only`) and `MaxDegreeOfParallelism` (which follows the database's option again);
  `LastInsertRowid`, `Changes` and `TotalChanges` go to 0.
- **Kept:** the prepared statements, the session's statement and plan caches, and the host's restrictions
  (§5.11). The cached statements hold no bindings, so a call passes only its own values, and a cached plan
  whose `LIKE` was bound for the other `case_sensitive_like` binds again (§8.6). An interrupt that came while
  no statement ran stops nothing, before or after.

### 5.11 Session restrictions

A host that runs other users' SQL, such as ZoneTree.Sql.Server, sets `ZoneTreeSqlSession.Restrictions`: an
immutable `ZoneTreeSqlRestrictions`, so one instance serves every session of a role, and the session's SQL
cannot change it. A refused statement fails with `Auth` (`not authorized: ...`).

| Restriction | Refuses |
| --- | --- |
| `NoFileAccess` | `VACUUM INTO`, which writes a file wherever the process may. No other statement or pragma reads or writes a file outside the database: spill files go to the database's temp directory, which only the options set, and SQLite's other ways to reach a file (`ATTACH`, `PRAGMA temp_store_directory`) do not exist here. `VACUUM` stays allowed. |
| `NoDatabaseSettings` | `PRAGMA write_concurrency = ...`, the one pragma that sets an option of the whole database (reading it runs), and `PRAGMA wal_checkpoint`, which moves the whole database's records in memory to disk. |
| `ReadOnly` | Keeps the session read-only (§5.9): `ReadOnly` reads true and `PRAGMA query_only = 0` fails. |
| `MaxQueryMemoryLimit` | A memory limit past the cap, by `PRAGMA query_memory_limit` or the property. 0, no limit, is past every cap, and a session without a limit runs under the cap. |
| `MaxDegreeOfParallelism` | A degree past the cap, by `PRAGMA threads` or the property (§9.6). |

- **Errors, not clamps:** a request past a cap fails, so a client learns that it did not get what it asked
  for. The value the session reads is still capped, so a cap set later, or a database default above it,
  applies at once.
- **Every other pragma** reads, sets the session's own settings (`synchronous`, `foreign_keys`,
  `defer_foreign_keys`, `case_sensitive_like`, `busy_timeout`, `query_only = 1`), or is accepted for
  compatibility and changes nothing (`cache_size`, `journal_mode` and the like). The metadata pragmas
  `user_version`, `application_id` and `schema_version` return zero and reject writes in every session.
- **When:** a refused statement fails at `Prepare`, and again when it runs, so a statement prepared before
  the restrictions were set, or kept in the session's cache, is refused too. Only `PRAGMA` and `VACUUM` are
  checked, so an unrestricted session, and every other statement, pays no more than a null check.

### 5.12 Administration statements and host table functions

A server administers itself through SQL with statements SQLite does not have: `CREATE DATABASE`, `ALTER
DATABASE`, `DROP DATABASE`, `BACKUP DATABASE`, `CREATE USER`, `ALTER USER`, `DROP USER`, `GRANT`, `REVOKE`,
`KILL [SESSION]` and `SHUTDOWN` (the grammar is in differences.md and the server's README). ZoneTree.Sql knows nothing of databases
beyond its own, of users or of sessions: it parses the statements, and a statement of kind `Administration`
calls the method of `IZoneTreeSqlAdministration` for it with typed arguments. The host sets one on each session
it opens (`session.Administration`), so it knows which session asks: it authorizes it, refuses what would wait
for that session, and does the work. Without a host, or for a method the host leaves out, the statement fails as
not supported.

- **Outside transactions:** nothing can undo what the host did, so in an explicit transaction, and in the one
  `Execute(body)` runs, the statement fails before the host is called.
- **Async:** the methods return `ValueTask`. `StepAsync` and `ExecuteAsync` await the host before the start, and
  the start takes its result; `Step` waits for it. The token is the statement's: `Interrupt`, the statement's
  timeout and the async method's token cancel it, and the statement fails with `Interrupt`.
- **Results:** `BACKUP DATABASE` returns one row, `location`, and `SHUTDOWN` one, `interrupted`, buffered as a
  `PRAGMA`'s are.
- **Parameters:** where a statement takes a value (`PASSWORD`, `TO`, `KILL`, `WITH TIMEOUT`), a parameter
  may stand in for the literal, so a verifier need not be in the statement's text. Its bound value must be what
  the literal would be (TEXT, an INTEGER from 0, seconds) and is checked before the host is called; a message
  about a `PASSWORD` value names its type, never the value. Names stay identifiers.
- **Parsing costs nothing new:** the statements start with words no SQLite statement starts with (`GRANT`,
  `KILL`, ...), or follow `CREATE`, `DROP` and `ALTER` where those find no table, index, view or trigger, so they
  are tried only where SQLite's grammar fails.

A host's state reaches queries through table-valued functions it registers on the database
(`CreateTableFunction(name, arguments, columns, function)`), as ZoneTree.Sql.Server registers `zt_sessions()`:

- **Columns** are declared when the function is registered; binding needs nothing else, so a query plans as
  over `json_each`, and registering a name again makes statements bind again.
- **Rows** come from the callback when the operator opens: it gets the session that runs the query, the argument
  values, and a `ZoneTreeSqlTableRows` to add rows to, each value converted to its column's type as a scalar
  function's result is. The operator keeps its row buffers between executions, and returns the rows a chunk at a
  time. Without arguments the callback runs once per execution, however often the plan opens the operator (a
  nested loop's inner side, a correlated subquery), so every read sees the same rows; with arguments that read
  the FROM items before it, it runs once per row of them, as a lateral `json_each` does.
- **Binding** looks registered table functions up only for a name that is not built in, and the scalar-function
  lookups skip the registry while only table functions are registered, so neither costs ordinary statements.

## 6. Types and semantics

| SQL type names | Type | .NET | Row slot |
| --- | --- | --- | --- |
| `INTEGER`, `INT`, `BIGINT`, `SMALLINT`, `TINYINT`, `MEDIUMINT`, `INT2`, `INT8` | `INTEGER` (64-bit) | `long` | fixed 8 |
| `REAL`, `DOUBLE`, `DOUBLE PRECISION`, `FLOAT` | `REAL` | `double` | fixed 8 |
| `TEXT`, `VARCHAR(n)`, `CHAR(n)`, `CHARACTER(n)`, `NCHAR(n)`, `NVARCHAR(n)`, `CLOB` | `TEXT` (UTF-8 inside) | `string` | variable |
| `BLOB` | `BLOB` | `byte[]` | variable |
| `BOOLEAN`, `BOOL` | `BOOLEAN` | `bool` | fixed 1 |
| `NUMERIC`, `DECIMAL(p,s)` | `DECIMAL` | `decimal` | fixed 16 |
| `DATE` | `DATE` | `DateOnly` | fixed 4 |
| `TIME` | `TIME` | `TimeOnly` | fixed 8 |
| `DATETIME`, `TIMESTAMP` | `TIMESTAMP` | `DateTime` | fixed 8 |
| `UUID`, `GUID` | `UUID` | `Guid` | fixed 16 |
| `JSON` | `JSON` (validated text) | `string` | variable |

An unknown type name is an error. A declared length, as in `VARCHAR(n)`, `CHAR(n)` or `VARBINARY(n)`, is enforced on write,
as in PostgreSQL and SQL Server: a longer value fails. Text counts characters and a blob bytes; `CHAR(n)` is not padded.
An explicit `CAST(x AS VARCHAR(n))` or `CAST(x AS VARBINARY(n))` cuts a longer value to n, as both engines do.
`DECIMAL(p,s)` enforces its precision and scale. `DECIMAL` holds .NET's 28 to 29 significant digits.

**Dialect policy.** For equivalent operations on comparable types, follow PostgreSQL, SQL Server and
SQLite `STRICT` when all three agree on results, writes, constraint enforcement or transaction outcomes.
Check the relevant settings, including foreign key enforcement. SQLite `STRICT` applies to storage and
leaves expression semantics unchanged. Add a focused regression test for each violation we fix.

Accept [aliases and compatible syntax](compatibility.md) when they have one clear meaning and preserve
the same values, validation and guarantees as the equivalent ZoneTree.Sql statement. Never ignore a
modifier that could change the result or silently choose between ambiguous writes. When the engines
disagree, prioritize data integrity, strict types, predictable results and stable column metadata.
Record intentional [differences from SQLite](differences.md). Error wording and execution plans may vary.

- **Untyped literals and parameters adapt** to the type their context needs, so `WHERE id = '5'` works. The
  conversion must be lossless or it fails, as a `STRICT` table raises `SQLITE_CONSTRAINT_DATATYPE`. A
  parameter that no context types, such as `SELECT ?1`, takes the type of the value bound to it, as in
  SQLite; an unbound one is NULL.
- **A parameter has one type in a statement,** which its value is converted to before the statement runs. Each
  occurrence binds as it would alone: its context types it, or it takes the type of its value, as `-?1` and
  `abs(?1)` do. An occurrence without a context, a result column or a `VALUES` column, takes the type a context
  gives another occurrence: in `SELECT ?1 ... HAVING sum(total) >= ?1` the result column is `REAL`, as
  `sum(total)` is. When contexts give a parameter different types, as `name = ?1 AND r > ?1` does, it keeps the
  type of its value, and each occurrence converts the value to its context's type as it would convert alone:
  with 5, `name` is compared with `'5'` and `r` with `5.0`. When an occurrence took another type than the one
  the parameter ends with, the statement binds again with the parameter's type fixed.
  Comparing an integer parameter with a `REAL` keeps the integer exact when conversion would round it.
  Reusing a plan for that comparison checks whether the new integer is exactly representable.
- **Typed values of different types do not compare silently.** `text_column = integer_column` is an error
  that suggests a `CAST`. Numeric types widen: `INTEGER` to `DECIMAL` to `REAL`.
- **Integer arithmetic:** overflow is an error. Integer division truncates toward zero. `x / 0` and `x % 0`
  are errors, as in PostgreSQL and SQL Server, for every numeric type.
- **Arithmetic on text,** as in SQL Server, follows the types: `+` on two TEXT values concatenates, as `||` does,
  and `-`, `*`, `/` and `%` on them are errors. A text literal beside a number converts to it (`'1' + 1` is 2). A
  text column beside a number needs a `CAST`, so no row is parsed implicitly.
- **Conditional results:** `CASE`, `COALESCE`, `IFNULL` and `IIF` results that mix numbers with text literals reading
  as numbers take the number type, as in PostgreSQL, SQL Server and strict SQLite (`CASE ... THEN n ELSE '7' END` is
  an integer). Any other text among the results, a label or a text column, makes them text.
- **Aggregate queries:** a column must be grouped or aggregated. The exceptions name the row a value comes from:
  with a single `min()` or `max()`, the other columns come from the row it picks, as in SQLite; and a `GROUP BY`
  that holds a table's primary key allows that table's other columns, as in PostgreSQL.
- **`ORDER BY` literals** can name a select-list position by integer. A string such as `'name'` is an error.
  Use `name` or `"name"` for a column. Limited `UPDATE` and `DELETE` reject literal sort keys, including
  integers, because they select target rows before evaluating `RETURNING`.
- **`sum`** of `INTEGER` is `INTEGER`, and raises an error on overflow. **`avg` and `total`** are `REAL`.
- **NaN becomes NULL,** as in SQLite.
- **Text:** functions count code points, as SQLite counts characters. `||` concatenates and propagates NULL.
- **Pattern matching:** `LIKE` is ASCII case-insensitive by default (`PRAGMA case_sensitive_like`). `GLOB` is
  case-sensitive. `REGEXP` uses .NET `Regex` with `RegexOptions.NonBacktracking`, which is AOT-safe and safe
  against catastrophic backtracking.
- **Collation of a comparison** follows SQLite: an explicit `COLLATE`, then the column's collation, then
  `BINARY`.
- **Ordering:** NULLs first in ascending order and last in descending order. `NULLS FIRST` and `NULLS LAST`
  override it.
- **Booleans:** comparisons produce `BOOLEAN`. A boolean reads as `1` or `0` through integer accessors and in
  the SLT runner, and as `bool` through `GetBoolean` and `GetValue`.
- **Compound queries** require compatible columns in `UNION`, `UNION ALL`, `INTERSECT`, `EXCEPT`,
  standalone `VALUES` and the two parts of a recursive CTE. Numbers widen, `DATE` and `TIMESTAMP`
  meet in `TIMESTAMP`, and untyped NULL takes the other type. Use an explicit `CAST` for incompatible
  types such as `INTEGER` and `TEXT`. A recursive CTE binds again while its column types widen.
  Conditional results can still format a value as text. Binary values require an explicit conversion.
- **Truth values** in conditions, `NOT`, `AND` and `OR` use the leading number of `TEXT` and `BLOB` values.
  Numbers and the 64-bit form of a `BOOLEAN`, `DATE`, `TIME` or `TIMESTAMP` are true when nonzero.
  A `UUID` has no truth value and raises `Mismatch`.
- **`CAST(x AS BOOLEAN)`** follows the same rules except for `TEXT`. Like a `BOOLEAN` column, it accepts
  `'true'`, `'false'`, `'1'` and `'0'`, ignoring case and surrounding whitespace. Other text raises
  `Mismatch`. For imported text flags, `WHERE CAST(flag AS BOOLEAN)` selects both `'true'` and `'1'`.
- **Date and time functions:** `date`, `time`, `datetime`, `julianday`, `unixepoch`, `strftime` and
  `timediff`, with SQLite's modifiers. They accept SQLite's text, integer and real forms as well as native
  `DATE`, `TIME` and `TIMESTAMP` values. Validate calendar dates before applying modifiers. Invalid date
  input returns NULL. `CAST` converts ISO-8601 text to the
  native types. Beside a `DATE`, `TIME` or `TIMESTAMP` value, the text of `date()`, `time()` and `datetime()`,
  and of `CURRENT_DATE`, `CURRENT_TIME` and `CURRENT_TIMESTAMP`, takes the type it spells, as an untyped literal
  adapts: in a column default, an `INSERT`, a comparison, `BETWEEN`, `IN`, `CASE` and `COALESCE`. So
  `created_at TIMESTAMP DEFAULT CURRENT_TIMESTAMP` and `WHERE day >= date('now', '-7 days')` need no `CAST`.
- **`typeof()`** returns the lower-case type name: `integer`, `real`, `text`, `blob`, `null`, `boolean`,
  `decimal`, `date`, `time`, `timestamp`, `uuid` or `json`.

Every behavior that differs from SQLite goes into `docs/differences.md`, starting in phase 3, with a test for
each entry.

## 7. Front end

- **Lexer:** reads a `ReadOnlySpan<char>` and allocates nothing for tokens. It recognizes:
  - identifiers: bare, `"..."`, `[...]` and `` `...` ``;
  - string literals, blob literals `X'..'`, and numbers;
  - every SQLite parameter form: `?`, `?NNN`, `:a`, `@a`, `$a`;
  - both comment forms.
  Keywords are found by a length switch over SQLite's keyword list.
- **Parser:** hand-written recursive descent, with precedence climbing over SQLite's operator precedence.
  - **Keywords as names:** most keywords can be identifiers, by SQLite's fallback rules, which existing
    schemas depend on.
  - **Errors** are SQLite-shaped (`near "FROM": syntax error`), with the line, the column and the expected
    tokens.
  - **Command texts** may hold several statements. They run in order, and `NextResult` moves between their
    results.
- **AST:** sealed node classes with source spans. A printer turns any AST back into SQL, which the round-trip
  tests and the stored catalog SQL use.
- **Binder:** resolves names through a scope chain: CTEs, derived tables, correlated outer scopes. It follows
  SQLite's resolution rules: output aliases in `ORDER BY` and `GROUP BY`, ambiguity errors. It infers and
  coerces types (§6), applies collations, resolves function overloads by arity and argument types, expands
  views, and types each parameter from its context. Its output is a logical plan.
- **Depth:** no SQL text can overflow the stack of the thread that parses, binds, plans or runs it. The parser
  counts each nested expression, query and parenthesized join, and each compound term and join after the
  first; the binder counts each expression level, and each query, view and join as two, since binding one
  takes about twice the stack; a CTE counts as deep wherever it is read as it was where it was bound. Past
  400 levels (`SqlDepth.Max`) a statement fails with SQLite's `Expression tree is too large (maximum depth
  400)`, and a chain of triggers or foreign key actions past 400 with `too many levels of trigger recursion`.
  - **Measured on x64:** a level takes up to about 2.4 KB of stack, a nested call parsed through some 16
    frames, and a join or a view about 3.9 KB, counted as two. A thread pool's 1.5 MB stack holds 578 nested
    calls, so 400 leave about 30% to spare.
  - **A smaller stack:** every function that recurses on a statement's shape also checks the stack
    (`RuntimeHelpers.TryEnsureSufficientExecutionStack`) and fails with the same error: at each level while
    parsing, binding and planning; while running, at every 16th level of a plan and of a deep expression, and
    where a subquery's or a CTE's plan starts inside another. A shallow plan runs no check.
  - **LIKE** matches without recursion: a mismatch goes back to the last `%` only.
- **Function registry:** built-in and user functions (scalar, aggregate, window), each with a determinism
  flag. Only deterministic functions may appear in indexes and in constant folding.

## 8. Planner and optimizer

### 8.1 Rewrites, in order

1. Constant folding and predicate normalization.
2. View expansion and shared materialization of common table expressions.
3. Subquery planning. An uncorrelated subquery can reuse its result for the execution.
   A correlated subquery reads the current outer row.
4. Outer-join simplification when a predicate rejects NULLs.
5. Predicate pushdown, including through joins and into scans.
6. Projection pruning, down to the columns the row decoder reads.
7. `LIMIT` pushdown, and early termination through order-preserving operators.

### 8.2 Cardinality and cost

- **Statistics** live in the system tree.
  - Row counts per table are kept in memory, updated at commit by the committed insert and delete counts, and
    persisted every few seconds and at close.
  - `ANALYZE` computes exact counts, average rows per index prefix (as SQLite's `sqlite_stat1`), distinct
    counts with HyperLogLog, most common values, equi-depth histograms and null fractions.
  - Automatic analysis runs in the background, on a read-only snapshot, after 10% of a table's rows plus
    1_000 have changed.
- **Without statistics,** SQLite-like defaults apply: one row for equality on a unique index, a fixed
  fraction for ranges. When estimating join costs, the planner keeps the scan's row count for equality
  on an unindexed column with no table statistics. A common value can match most of the scan. Use
  `ANALYZE` to give the planner distinct counts for selective filters.
- For a join on a single-column foreign key, the estimated number of distinct child keys is capped by
  the parent table's row count. The executor still checks the join condition.
- **Cost units:** a seek, a row scanned from memory, a row scanned from disk, and per-operator CPU per row.
  Phase 5 calibrates them from the benchmark suite.

### 8.3 Access paths

In order of preference, when the cost model agrees:

1. `PointGet`: equality on the whole primary key.
2. Unique index point: equality on every column of a unique index.
3. Index range: equalities on a prefix and a range on the next column. `IN` lists on the prefix become
   several seeks.
4. Full scan.

**Covering indexes** can supply a query directly when their entries reproduce every required value.
Primary keys use the normalized values in the key itself, including when evaluating generated columns
and expression indexes. A secondary key can lose information that the base row retains. For example,
`1` and `1.00` have the same decimal key but can give different results for `CAST(k AS TEXT)`.
The planner reads the row for a secondary `DECIMAL` column with no declared scale. For a stored
`REAL` column, a covering scan or join can read nonzero values directly and fetch the row for a zero
to recover its sign. An index whose order satisfies `ORDER BY` removes the sort.
Index union for `OR` and skip-scan come in phase 5.

### 8.4 Joins

- For an inner join on `a.x = b.y`, the planner can also apply a range on `a.x` to an indexed
  `b.y` before choosing the join order. The columns must have the same type and the comparisons
  must use the same collation. Only literal and parameter bounds are copied. The original predicates stay.
- **Order:** dynamic programming over left-deep orders up to 10 relations whose sizes are known, greedy
  otherwise. An order within 1% of the best cost keeps the FROM clause's order: the model sees such orders
  as equal, though they are not, for one in the order of their rows. A cross join of small tables whose
  FROM order makes the inserted keys ascend writes about 40% faster than one that interleaves them.
- **Algorithms:**
  - index nested loop when the inner side has an index on the join key and the outer side is small (most
    OLTP joins). A covering index supplies the inner columns directly when it covers every key,
    filter and result column needed from that table. For a plain `COUNT(*)`, the final index join
    can count visible primary key or covering index entries without building joined rows. The plan
    shows `COUNT ONLY` when no remaining predicate or expression needs those rows.
    For a single integer lookup column, consecutive probes in index order share one bounded scan
    within a batch. A gap, duplicate or null ends the run, so repeated keys retain their multiplicity.
  - hash join otherwise, building the smaller side. The in-memory join reuses two arrays of row
    positions for matching pairs. When an input is a table or index scan, the join gathers
    only the columns the scan was asked to read.
  - merge join when both inputs arrive ordered on the key, which ordered LSM scans make cheap.
  - nested loop for joins without an equality.

### 8.5 Halloween protection

An `UPDATE` can move a key ahead of its own scan. A replacement can also delete a later target or
fire a cascade that inserts a new matching row. With `LIMIT`, losing a target mid-scan could pull an
extra row into the update.

The engine collects the targets before the first write when an `UPDATE` can change a primary or
secondary key, has a matching trigger, uses `FROM`, or has a subquery in its source or assignments.
For `UPDATE OR REPLACE`, the planner also tracks the predicate and virtual key inputs of partial
unique indexes. A row can enter the index even when its key stays the same. A stored generated key
can change when recomputed with a newly registered function, even if its input columns are unchanged.

If a trigger, cascade or replacement can affect a queued row, the writer reads it again and skips
missing targets. `DELETE` also collects its targets first, and `INSERT ... SELECT` reads its entire
source before inserting. These buffers count toward the query memory limit (§9.5).

### 8.6 Plan cache

- **Per session:** a statement keeps its plan, and a disposed one leaves it to its session, keyed by SQL text,
  for the next statement of the same SQL. The session's own methods and the ADO.NET provider take their
  statements from a cache of the session, which keeps no bindings. The session keeps up to 256 idle
  statements and 64 reusable plans. When either cache fills, a new entry replaces the one that has
  been idle the longest. Statements in use stay outside the caches.
- **An entry** holds the physical plan, the descriptors it used, and the parameter types it assumed. Each
  execution takes a state object, pooled per statement.
- **Effect:** Dapper creates a new command for every call, so the cache matters most there. From the second
  call on, a statement is neither parsed, bound nor planned.
- **Large plans:** a plan's operators keep their batches between executions, so a statement that runs again
  allocates nothing for them. A plan whose batches take more than `PlanBufferLimit` (16 MiB by default, an
  estimate of 2_048 values of each column's type for each operator) goes when an execution ends, and the next
  execution plans again: only joins of dozens of tables come near the limit (SQLite's `select5.test`, whose
  64-table joins took tens of MB each), and the session's caches, or a server that keeps a session's
  statements, would otherwise hold that for every one. Zero keeps every plan.
- **Re-planning** happens when a descriptor changes, when a referenced table's row count has moved 10× since
  planning, and after `ANALYZE`. When a parameter takes its type from a bound value, changing that
  type or binding an untyped NULL makes the statement bind again. A plan with a `LIKE`
  binds again when `PRAGMA case_sensitive_like` changed since it was bound, as the programs of triggers do.
- **Parsing:** the database keeps the syntax trees of the texts its sessions parse, which they share, so a text
  is parsed once. It keeps up to 16_384 texts and 64 MiB, a text counting the bytes parsing it allocated, in two
  generations: a text parsed, or taken from the older generation, goes to the newer, and when the newer is full
  the older is dropped and the newer takes its place. So a text stays while it is used once a generation, and a
  lookup of a text in the newer costs what one lookup does. A text that would take more than an eighth of a
  generation is parsed and not kept.

## 9. Execution engine

### 9.1 Two modes, one set of kernels

1. **Direct paths** run single-row statements without a pipeline:
   - `PointGet`, `BatchPointGet` (`IN` lists of keys) and `IndexPointGet`;
   - `INSERT` of one row;
   - `UPDATE` and `DELETE` by key.

   The statement object runs them directly. They allocate only what the results need. The OLTP benchmarks
   O1–O6 run here.
2. **Vectorized pipelines** run everything else. They push data chunks from sources through operators into
   sinks, which are pipeline breakers: hash build, sort, aggregate, materialize. The root sink feeds the API,
   which pulls one chunk at a time, so results stream with bounded memory.

### 9.2 Data chunks and vectors

- **A chunk** holds up to 2_048 rows. The size is tunable; tests also run with 1 and 7 to expose edge cases.
  It has one vector per column and an optional selection vector.
- **Vectors** are typed arrays from pools, each with a validity bitmap: `long`, `double`, `decimal`, `int`
  (days), `Guid` and `bool`. Text and blobs are `StringRef` values, `(byte[] array, int offset, int length)`,
  that point into the stored row arrays. Those arrays are immutable and kept alive by the GC, so text is
  never copied inside the engine. A .NET `string` is created only when the API is asked for one.

### 9.3 Expression kernels

- **Generic kernels:** written once over struct operators with static abstract members, such as
  `IBinaryOperator<TLeft, TRight, TResult>`. The JIT and NativeAOT specialize them for each value type, and
  every closed type is known at compile time, so AOT needs no runtime code generation.
- **Variants:** for constant operands, inputs without NULLs, and inputs with a selection vector.
- **Scalar mode:** the direct paths run the same kernels over one row.

### 9.3.1 SIMD kernels

`Expressions/Kernels.cs` holds the SIMD kernels. They are written over `System.Numerics.Vector<T>`, which the
JIT and NativeAOT compile to the widest vectors the hardware runs well: 256 bits with AVX2, 128 with SSE or
AdvSimd. One body serves every machine and nothing is generated at run time; `Vector128` and `Vector256`
appear only where a kernel needs bit masks or a fixed lane count. System.Numerics.Tensors is a separate
package and is not used.

- **The scalar loop is the reference.** Every kernel has one: tails shorter than a vector take it, and so
  does hardware without SIMD. `Kernels.ForceScalar` makes every kernel take it, so tests compare the two
  paths on the same machine, and the sqllogictest runner sets it for `ZTSQL_SIMD=0`.
- **Results are the scalar loop's.** Integers are bit for bit the same, overflow errors included; double
  comparisons and arithmetic are the same IEEE operations; double sums are the one exception, below.
- **NULLs stay out of the kernels.** Kernels compute every row, NULL or not, and the expression sets the
  NULLs apart: a row-wise operator's NULLs are the OR of its inputs' NULL bytes. Values under a NULL are
  stale, so a kernel never raises an error from them; it hands the chunk to the row-by-row loop instead.
  Only the NULL bytes of a vector with `HasNulls` set are read: a vector without NULLs may hold stale bytes
  past rows it once had.
- **Constants** are a kernel operand kind (`ConstantOperand`, broadcast once), so a column against a
  constant, in either order, needs no flattened copy.

| Kernel | Used by | How results stay the scalar loop's |
| --- | --- | --- |
| Comparisons | `VInt64Compare` (integers, booleans, dates, times, timestamps); `VGenericCompare` for reals, and for integers under `IS` | A NaN sends the rows to the scalar loop: `double.CompareTo` orders it below every number, IEEE compares do not. `-0.0` and `0.0` are equal in both. |
| Ranges | `VRange`: the compiler's form of `x BETWEEN a AND b`, and of the range written out (either bound strict, the terms in either order), over one column of integers, dates, times, timestamps or reals with constant bounds of its type | One pass instead of two comparisons and an `AND`. A NULL bound evaluates the `AND` it replaces, whose three-valued logic then matters. |
| Logic | `VAnd`, `VOr`, `VNot`, `VIsNull`, `VTruth` | Three-valued over NULL bytes, a vector of bytes (32 rows with AVX2) at a time: the Int64 truth values are compared and narrowed to bytes, and the results widened back. |
| Selections | `FilterOp` | Eight rows to a bit mask, then two four-row stores of indexes from a 16-entry table of patterns. The scalar loop is branch-free: every row writes its index, and only selected rows advance the count. |
| Integer arithmetic | `VInt64Binary`: `+`, `-`, `*` (operands within 32 bits, where a product cannot overflow), `&`, `|` | A lane that overflows, or a wider product operand, sends the chunk to the row-by-row loop, which raises the overflow error for rows that are not NULL. Division, modulo and shifts stay scalar. |
| Real arithmetic | `VDoubleBinary`: `+`, `-`, `*`, `/` | A NaN result or a zero divisor, which make NULLs, sends the chunk to the row-by-row loop. |
| Integers to reals | `VCast`'s widening, which `avg` and `total` of integers, and integers compared with reals, make on every row | Rounded to nearest, as the scalar conversion is: without AVX-512 the JIT adds the value's two 32-bit halves, each exact as a double, which rounds once. |
| `IN` lists | `VInList` over a constant list of integers | The list is built once per execution, not once per chunk. Up to 16 values, a SIMD compare per value; longer lists, a hash set. |
| Aggregates without `GROUP BY` | `AggregateState.UpdateUngrouped`: `count`, `sum`, `total`, `avg`, `min`, `max` over integers and reals, serial or per parallel partition | Integer sums use wrapping lanes only when no prefix of the chunk can overflow (at most 2^14 rows, values within 2^48, the sum within 2^62), so the result is the checked sum's; otherwise row by row. A real `min` or `max` of zero, or a NaN, goes row by row: the scalar loop keeps the first of `+0.0` and `-0.0`. |
| `LIKE` | `LikeMatcher`'s simple patterns, case-insensitive | Case-sensitive patterns, and literals without ASCII letters (which fold to themselves), use the base library's vectorized span searches. Otherwise vectors of text are folded; `%infix%` tests a vector of start positions by the infix's first and last bytes and compares the whole infix only where both match. |

**Double sums** (`sum`, `total`, `avg` of reals) run four Kahan-Babuska-Neumaier lanes: row *i* of a chunk
adds to lane *i* mod 4, and the lanes then merge into the running sum in lane order, as parallel partials
merge. The lanes are four on every machine, scalar or not (one `Vector256`, two `Vector128`s, or four
doubles), with the same IEEE operations in the same order, so a result depends on the data and its chunks
only, never on hardware or thread scheduling, and its error is the compensated sum's. It may differ from a
row-by-row sum in the last bits, as a parallel sum does. NULL rows add `+0.0`, which leaves a finite lane
unchanged. Chunks under 16 rows sum row by row, and so does a chunk whose values could overflow a sum
(`|sum| + rows × max |x|` at least 10^300), so a sum that overflows does so as it always did.

**Not SIMD.** Grouped aggregate updates scatter to a group per row: AVX2 has no scatter, rows of one group
conflict within a vector, and per-group masking pays only for a handful of groups, where assigning the
groups costs more than updating them. Hashing an integer key is a multiply per key; the hash tables'
probes, not the hash, decide the cost of grouping and joining, so the hash stays scalar.

### 9.4 Operators

| Operator | Notes |
| --- | --- |
| `TableScan`, `IndexScan`, `IndexOnlyScan` | Bounds and direction. Decodes only the referenced columns, and filters on key bytes and early columns before decoding the rest (late materialization). Uses `DiskSegmentPrefetchSize`. Large scans do not contribute to the block cache; OLTP reads do. |
| `PointGet`, `BatchPointGet`, `IndexPointGet` | Direct paths (§9.1) |
| `Filter`, `Project` | Selection vectors; no copying |
| `HashAggregate`, `ParallelAggregate` | Group by adjacent keys when the scan supplies the required order, or by hash. Ungrouped aggregates share one group. |
| `Sort`, `TopN` | Compare typed sort keys with the requested direction, NULL placement and collation. A bounded heap keeps the best rows for small limits. |
| `HashJoin` | Inner, left, right, full, semi, anti and mark joins; Bloom filter pushdown |
| `IndexNestedLoopJoin` | Batched seeks per chunk |
| `MergeJoin`, `NestedLoopJoin` | §8.4 |
| `Union`, `Intersect`, `Except`, `Distinct` | Hash-based |
| `Window` | Partition and sort, with peer groups and binary search for numeric `RANGE` bounds |
| `Limit`, `Offset` | Termination propagates upstream and stops the scans |
| `Spool`, `Materialize`, `RecursiveCte` | CTE reuse, Halloween protection (§8.5), the working table of a recursive CTE |
| `Insert`, `Update`, `Delete` sinks | Constraints (§5.3), index maintenance (§2.5), the undo log (§5.2), `RETURNING` |

**Ordered aggregates** such as `group_concat(name ORDER BY id DESC)` sort their inputs independently.
After `FILTER`, `DISTINCT` keeps the first occurrence of each argument tuple in its group.
The sort respects each key's collation, direction and NULL placement. Ties keep their input order.
The aggregate processes rows in that order within each group. Window functions use `ORDER BY` in
the `OVER` clause. Aggregate windows accept `FILTER`. The binder rejects `DISTINCT` in
window calls and `FILTER` on scalar, ranking and other non-aggregate functions.

**EXISTS** discards unused result expressions and ordering after binding.
`LIMIT` and `OFFSET` still determine whether any rows remain. The engine
retains the comparison keys for set operations and for `DISTINCT` when
an offset can skip rows.

**Correlated subqueries** in the select list, `HAVING` and `ORDER BY` of a grouped query
read the grouped row. A common table expression that reads an outer row shares its
materialized result across references for that row. The next outer row gets a fresh result.

**Table scans** resolve the positions of requested fixed-width fields once and read those fields
directly into result vectors. For example, a scan of customer IDs and decimal payment amounts
can skip the payment key and all other fields. If the query also needs the leading integer key
of a primary key on `(emp_id, from_date)`, the scan reads `emp_id` and skips `from_date`.
Older row layouts, variable-length projections and writes use the full row decoder.

When a scan needs just one stored `INTEGER`, `TIME` or `TIMESTAMP`, it can copy values
from the same byte offset across a batch. This requires a single-byte schema version,
no early filter or sort cutoff, and a disabled or unlimited scan cache budget. The
regular loop resumes at the first null, layout change or extra bitmap for out-of-row
values. Both paths feed the same typed vector to the next operator.

When a scan needs the key, `WITH EARLY FILTER` in the plan means the scan first checks simple
comparisons on stored integer, boolean or temporal columns. Each comparison uses a literal or
parameter of the same type after binding. The scan reads parameter values on every execution.
Only rows that pass need their keys decoded. The regular filter remains in the plan because rows
written under older layouts go through the full decoder. The scan's row count in `EXPLAIN ANALYZE`
counts rows passed to the next operator.

**Join output** keeps column positions stable across a chain of index lookups.
Each index join combines the outer input's required columns with the inner
table's, including columns used by later filters and join keys. A following
index or hash join can skip copying unused columns. If the input supplies no
column mask, the join keeps every column from that input.

Index joins and in-memory hash joins allocate output batches for at least 64
rows or the number needed by the probe, whichever is larger. They reuse these
batches and grow them on demand up to 2_048 rows. Larger results span batches.

**Ordered aggregation** applies when a forward table scan feeds a single grouping column
that leads the primary key and uses 64-bit integer storage. The operator compares each key
with the previous one, including across chunk boundaries. It retains one result per group
until the scan finishes. Parallel workers scan consecutive key ranges, so only the last
group of one range and the first group of the next can need merging. With a query memory
limit, the operator uses hash grouping to support spilling (§9.5).

**Hash aggregation** indexes a single 64-bit integer key by storing group IDs in a
linear probing table. Each probe checks the key in the group's existing column.
NULL has a separate group. Consecutive equal keys in a batch without nulls share a
lookup. For a parallel merge, each partition counts the groups in each bucket and
allocates exactly that many IDs. The merge reads the first batch directly from
those IDs and reuses a temporary buffer for any later batches.

**Aggregate buffer reuse** keeps a row-to-group mapping per worker. Each partition
has its own keys and totals because a worker can process several partitions before
the merge. When the result closes, the operator clears and retains the partition
buffers for the same partition count if there is no grouping key or a single key
with 64-bit integer storage, and every aggregate can reset its numeric state.
The operator discards the set if the retained arrays exceed
`PlanBufferLimit` (zero disables this check). Executions with a query memory limit
use fresh partials so the normal memory accounting and spill rules apply.

### 9.5 Memory and spilling

Memory is not a limit by default: a statement holds what its rows need. A limit is an option, for
applications that must bound a statement's memory.

- **The limit:** `ZoneTreeSqlOptions.QueryMemoryLimit` (bytes; default 0, no limit), the connection string
  key `Query Memory Limit`, `ZoneTreeSqlSession.QueryMemoryLimit`, and `PRAGMA query_memory_limit` (an
  extension, per session; reading it returns the current value). A host may cap it (§5.11). Without a limit
  nothing is counted: a statement runs as it did before accounting existed, at the cost of a null check per
  chunk.
- **The budget:** under a limit, each execution of a statement gets one budget, shared by all its operators
  and parallel workers, with thread-safe reservations. Operators charge it per chunk or per growth step,
  never per row, by estimates: fixed widths, the bytes of text and blobs, and a share of the hash table
  around them.
  - Sorts, hash aggregates, hash joins, DISTINCT and set operations try to reserve as they grow, and spill
    to disk when the budget refuses.
  - Everything else that holds rows reserves outright, and past the limit fails the statement with `NoMem`
    (7, SQLite's `SQLITE_NOMEM`). The error includes `query memory limit exceeded` and the configured
    limit in bytes, for example 268_435_456. This applies to the shared input of several window
    functions in one query, a single window function's partition, materialized CTEs
    and recursive working tables, IN-subquery sets, nested-loop joins' right side, the rows that
    `INSERT ... SELECT`, `DELETE` and a spooling `UPDATE` (§8.5) read before they write, and `RETURNING`
    rows. Ordered aggregate buffers, DISTINCT aggregate sets, group_concat and the JSON aggregates
    grow inside groups that stay in memory: their growth counts against the budget, and when it does not
    fit new groups spill, but when those states alone pass the limit the statement fails. A top-N sort
    (`LIMIT` plus `OFFSET` up to 100_000 rows) keeps its heap in memory and reserves it.
  - A statement that fails this way fails as any failed statement does (§5.2).
  - The statement's own execution takes the limit, and so do the query of `CREATE TABLE ... AS SELECT`,
    which spills as a query does, and the entries `CREATE INDEX` sorts (below). Queries the engine runs for
    itself (foreign-key checks, `ANALYZE`) run without it.
- **Sort:** rows go into the sort buffer while the budget allows. Past it, the buffer is sorted stably (ties
  by input position) and written as a run, and filling goes on. The runs, the last one still in memory,
  merge through a tournament tree. Each node picks the earlier run on ties, preserving stable order.
  Advancing a run updates only its path to the root, with at most one comparison per level.
  For in-memory runs sorted on one non-null integer or real key, the merge caches each run's current key.
  With more runs than one merge reads at once (a block buffer each, within a quarter of the
  budget), consecutive runs merge into longer ones first. A parallel sort merges every partition's runs the
  same way, partitions in key order. `OFFSET` and `LIMIT` apply to the merged rows.
- **Top-N** compares incoming sort keys directly against the worst row in the full heap. It copies only
  rows that enter the heap. Earlier rows win exact ties. For a table scan with only direct column
  projections and sort keys, the heap can also give the scan a cutoff on the first key when that key
  is a stored integer, boolean, date, time or timestamp. The scan inspects every visible record and
  skips decoding the remaining columns only for strictly worse values. Ties, NULLs and older row layouts
  follow the normal sort path. Each parallel partition starts with an empty heap and its own cutoff.
- **Index build:** `CREATE INDEX` gathers the new index's entries, on several threads for a large table,
  and charges them to the budget. Past it, a thread's entries are sorted and written as a run, and gathering
  goes on; then the runs merge k ways in key order into the batches the in-memory build writes, equal
  neighbours of a unique index failing it as in memory.
- **Hash aggregate, DISTINCT and UNION:** the groups that fit stay in the table and keep taking their rows.
  The rows of any other group go to 16 partitions by a 64-bit hash of the key, with their aggregate
  arguments and filters evaluated and their sequence number in the input. After the input, the table's
  groups come out, then each partition is aggregated on its own; a partition still too large splits by the
  next 4 bits of the hash, up to 15 levels, past which it is aggregated as it is. All of a group's rows are
  aggregated in one place and in input order, so group_concat sees them as in memory, and each spilled
  group carries the sequence number of its first row: merged by it, the groups come out in the in-memory
  order. Under a small budget the table grows a slice of rows at a time, so it stops near the limit.
- **Parallel aggregate:** each scan partition's aggregate spills as above. The merge's buckets are the spill
  partitions: a bucket first puts every group the partials hold in its table, then combines each scan
  partition's states and spilled rows in scan order, so a group's states and spilled rows meet, in the
  order of the scan, and keep the key it was first seen with. Groups a full bucket cannot hold spill again.
- **Window function:** a query with one window function sorts its input as a sort does, in runs on disk
  past the budget, by partition keys, order keys and input position. The merged rows come off a
  partition at a time, each computed in memory, so the output is the in-memory window's, in its order.
- **INTERSECT and EXCEPT:** the right side is read into a set. When it does not fit, it goes to partitions,
  the left rows follow with their sequence numbers, and each partition reads its right rows into a set and
  keeps its distinct left rows that pass; they merge back in first-seen order.
- **Hash join:** the build side is read while it fits. Past the budget, it and then the probe side go to
  partitions, a grace hash join: each partition joins on its own, and one still too large splits by the
  next bits of the hash. A partition that cannot split, a key whose rows exceed the budget, joins block by
  block: as many build rows as fit, each block against all the partition's probe rows, whose matches a
  bitmap keeps for outer joins. Probing makes a chunk of pairs at a time, so a key with millions of matches
  streams. Every join kind, NULL keys (which match nothing, and come out unmatched for outer joins) and
  residual conditions behave as in memory. While the build side fits, the output order is the in-memory
  one; after a spill it follows the partitions. Parallel probes share one table; when the budget has no
  room for it, the query runs serially and its join spills.
- **Spill files:** a compact binary block format, column by column: null flags, then fixed-width values, or
  lengths and bytes; no compression. A block read back decodes into a new chunk whose text and blobs point
  into a new array, so they stay valid however long an operator keeps them. Files go to
  `ZoneTreeSqlOptions.TempDirectory` (key `Temp Directory`): by default a directory database's `temp`
  directory, on the same disk, created on the first spill and emptied of leftover `*.spill` files when the
  database opens; the system's temporary directory for single-file, in-memory and read-only databases.
  They are created with `FileOptions.DeleteOnClose` and deleted when their statement ends, is reset or
  disposed, fails, or is interrupted. A full disk fails the statement with `Full`, other I/O errors with
  `IoErr`.
- **Tests:** the internal option `ForceQueryMemoryLimit` gives spilling operators a tiny limit while
  holders that cannot spill keep the real one; the sqllogictest runner sets it from
  `ZTSQL_QUERY_MEMORY_LIMIT=<bytes>`, so the corpus checks spilled plans against the same expected results.

### 9.6 Parallel query (phase 7)

Parallel scans divide a table into key ranges. Each worker reads the statement's snapshot. If a
worker cannot acquire that snapshot, the statement uses its original transaction and runs serially.
Scans in read-write transactions also run serially.

Partition workers evaluate subqueries in conditional branches only when a row
needs the branch. Workers share the result of an uncorrelated subquery for
that execution. A subquery that reads a CTE stays outside partition workers
because its materialization operator and row cache belong to the statement.

- **Split points and row estimates** come from ZoneTree's `GetSplitKeys` and `CountRecords`, over every segment:
  the disk segments from their sparse arrays, and the mutable and read-only segments in memory from a walk of
  their leaves without locks. A table just loaded, whose rows are not merged to disk yet, is estimated and
  scanned in parallel as one on disk would be. The counts are estimates: a row in several segments, and every
  version a snapshot still needs, counts once in each.
- **Selective filters** can use `GATHER` to return plain columns from a full table scan in key order.
  The scan must be able to test all comparisons before decoding the key. The planner expects at most
  25% of the rows to qualify. The default threshold is 8_192 records for these scans and 100_000 for
  other parallel scans. Setting `ParallelScanThreshold` overrides both defaults.
  - Workers buffer matching rows before the first row reaches the caller. If the estimated size of those
    rows exceeds 1 MiB or the statement's remaining memory budget, the engine discards the buffered rows
    and streams the scan serially. `EXPLAIN ANALYZE` reports `GATHER (serial)` for a serial execution.
  - An index seek, a `LIMIT`, a computed result or a subquery in the filter keeps its existing plan.
    This avoids evaluating user functions twice on a restart and lets a limited scan stop early.
- **Degree of parallelism:** `ZoneTreeSqlOptions.MaxDegreeOfParallelism` (default the processor count, up to
  16) is the threads one statement execution may run on, the calling thread included; 1 runs everything
  serially. Each session has its own, `ZoneTreeSqlSession.MaxDegreeOfParallelism`, which follows the option
  until set, and which a host may cap (§5.11). `PRAGMA threads` reads and sets it with SQLite's meaning,
  the auxiliary threads a statement may start: the degree less one, so `PRAGMA threads = 0` turns parallel
  query off for the session, and, as in SQLite, it returns the value it sets. A degree is from 1 to 1_024,
  more threads than a machine has processors, as PostgreSQL bounds its parallel workers: the session's
  property and `PRAGMA threads` (0 to 1_023) refuse a value outside, and the option reads as the nearest
  bound.
  - The session's degree is read when a statement runs, where the parallel operators split their scans
    (`ParallelScan.Partitions`) and start their workers, and by the window functions, `CREATE INDEX`'s
    backfill and sort, `ANALYZE` and the truncate's count (§5.8). A plan never holds it, so a prepared
    statement follows a change at its next execution.
  - A hash join's build side over a table large enough to split is planned to be gathered in parallel, and
    each execution gathers it with the session's degree, serially at 1, as the other parallel operators do.
  - Planning reads the database's option for the join order's costs alone (§8.4): a plan's shape may follow
    the option, its parallelism follows the session.

### 9.7 Cancellation and timeouts

`ZoneTreeSqlSession.Interrupt()`, SQLite's `sqlite3_interrupt`, may be called from any thread. Each statement
execution takes the session's cancellation token when it starts; an interrupt cancels it, and a statement
that starts after an interrupt no statement took gets a new one, so an interrupt while idle stops nothing. The
waits between an autocommit statement's conflict retries (§5.4) belong to its execution: an interrupt in one
stops the statement, and an async method's wait ends at once.

`ZoneTreeSqlStatement.Timeout` limits each step of a statement's work: its start, which runs DML, its conflict
retries and their waits included, and DDL and opens a query, and each fetch of a chunk of rows. The deadline
restarts at each step, so time the caller spends between rows does not count, and a result read slowly is never
cut off; it is checked at the same places as the interrupt, parallel workers sharing it. Work past it fails with
`Interrupt` (`timed out: ...`). It costs a clock read per step and per check, and nothing without a timeout, the
native API's default.

- **Checks** come between chunks of rows, where a loop could otherwise run unbounded: table and index scans
  (after full chunks), the pairs of nested-loop and hash joins (a chunk of the left side can make millions),
  CTE and working-table scans, each step of a recursive CTE, `generate_series`, and every 4_096 rows of
  `CREATE INDEX`'s backfill, `CREATE TABLE ... AS`, `ANALYZE` and `VACUUM INTO`; and before each attempt of a
  DML statement, so an autocommit statement's conflict retries stop. Parallel workers check the same token.
- **An interrupted statement** fails with `Interrupt` (`interrupted`) and is undone as any failed statement
  is (§5.2): in an explicit transaction its own writes are undone and the transaction stays open.
- **Async methods** (§10.1): a token cancelled before a statement starts fails it with `Interrupt` and runs
  nothing; cancelled while the statement waits for the writer gate, waits between its conflict retries (§5.4)
  or works, it interrupts the statement as `Interrupt()` does. The checks read the token of the async method
  running the statement at each check, next to the session's interrupt and the deadline, so a later
  `StepAsync` with its own token stops the fetch it runs, and nothing is registered on the token: a
  cancellable token, such as a server's new one per request, allocates nothing. The waits for the writer gate
  and between retries take the token themselves, and a wait between retries takes the session's interrupt. A
  commit that started is not abandoned: its sync is awaited to the end. `CommitAsync` takes the token only
  before it starts.
- **ADO.NET:** `ZoneTreeSqlCommand.Cancel` and `ZoneTreeSqlBatch.Cancel` interrupt the connection's session, from
  any thread. Unlike `DbCommand`'s, the async methods do not call them: they hand their token to the native
  async methods, so a token cancelled while the command runs fails it with `Interrupt`. A token cancelled
  before the call cancels the task; the reader's `ReadAsync` and `NextResultAsync` and the transaction's
  `CommitAsync` take it only then, as `DbDataReader`'s and `DbTransaction`'s do.
  `CommandTimeout` and `DbBatch.Timeout` set the statements' timeout: 30 seconds by default, as other
  providers, and 0 for none. A statement back in the session's cache drops it. (`Default Timeout` in the
  connection string stays Microsoft.Data.Sqlite's alias of `Busy Timeout`.)

## 10. APIs

### 10.1 Native API

```csharp
using ZoneTree.Sql;

using var db = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { DataDirectory = "data/app" });
using var session = db.OpenSession();

session.Execute("CREATE TABLE users (id INTEGER PRIMARY KEY, email TEXT NOT NULL UNIQUE, score REAL)");

using var insert = session.Prepare("INSERT INTO users (email, score) VALUES (?1, ?2)");
insert.Bind(1, "ada@example.com");
insert.Bind(2, 9.5);
insert.Execute();

using var query = session.Prepare("SELECT email, score FROM users WHERE id = ?1");
query.Bind(1, 1L);
while (query.Step())
{
    ReadOnlySpan<byte> email = query.GetUtf8(0);  // No string is created.
    double score = query.GetDouble(1);
}
query.Reset();
```

- **Binding and reading:** typed `Bind` overloads and typed getters, so execution does not box. `SqlValue`'s
  `ToInt64`, `ToDouble` and `ToDecimal` convert a value as `GetInt64`, `GetDouble` and `GetDecimal` do. A
  statement's `Kind` (`ZoneTreeSqlStatementKind`) tells what it is: a query, an `INSERT`, `UPDATE` or `DELETE`,
  which change rows, DDL, transaction control, `PRAGMA`, `EXPLAIN`, `ANALYZE`, `VACUUM` or `REINDEX`. Its
  syntax tree stays internal: the parse cache shares it among sessions.
- **Retrying transactions:** `session.Execute(tx => ..., maxAttempts)` runs a transaction body and retries it
  on conflict.
- **Parts of large values:** `GetLength(column)` and `ReadBytes(column, offset, destination)` read a value's
  length and its bytes from an offset, an out-of-row value only in the chunks a call needs (§3.1).
- **Reading a chunk at a time:** rows come in chunks (§9.2), and after a step `ChunkRows` is the number of rows
  of the current chunk from the current row on. `GetChunkColumn(column)` is a `ZoneTreeSqlChunkColumn`, a
  `ref struct` over a column of those rows, read in place: its type, whether it is constant (one value for every
  row), a byte per row for its NULLs, and spans of its physical values: `Int64s` for `INTEGER`, `BOOLEAN`,
  `DATE`, `TIME` and `TIMESTAMP`, `Doubles`, `Decimals`, `Guids`, and `Bytes` (`BytesRef`s) for `TEXT` and
  `BLOB`. They are what the getters read row by row. The type is the column's in every chunk, as the binder
  gives each result column one type (§6). A value stored out of row may still be a reference (§3.1), whose
  `Length` is the value's and whose bytes `GetBytes` reads as the getters do. A `REAL` NaN reads through
  `GetValue` as NULL; the engine makes NULL of every NaN it computes (§6). `Advance(rows)` moves over rows of
  the chunk as as many steps would, for part reads too; only a step moves past the chunk's last row, so
  interrupts and the timeout are checked per chunk as before. A server encodes a result by copying a column's
  span where the getters cost a call per value.
- **Backups:** `db.BackupAsync(destination)` and `db.Backup(destination)` copy the database at one commit
  while sessions read and write, without rewriting rows (§1.1).
- **Pools and hosts:** `session.Reset()` returns a session to a new one's state (§5.10);
  `session.Restrictions` limits what its SQL may do (§5.11); `session.MaxDegreeOfParallelism` sets its
  degree of parallelism (§9.6); `session.Administration` runs its administration statements (§5.12).
- **Async methods:** a statement's `StepAsync` and `ExecuteAsync`, and the session's `ExecuteAsync(sql, ...)`,
  `CommitAsync` and `ExecuteAsync(tx => ..., maxAttempts)`, run as the synchronous methods do and await only
  what would block a thread: a durable commit's sync (§5.5), the writer gate (§5.4) and the waits between an
  autocommit statement's conflict retries (§5.4). They return once the commit is durable and visible. When
  nothing waits, as for queries, and under `synchronous=NORMAL` and `OFF` unless the gate or a retry waits,
  the `ValueTask` they return is already complete and no task is allocated. They still block a thread in DDL
  and its commit, in TEMP DDL, `VACUUM INTO` and the truncate (§5.8), and where §5.4 lists that they take the
  writer gate synchronously.
  - The retrying `ExecuteAsync` runs a synchronous body as `Execute` does, and awaits an asynchronous one, an
    async lambda or any body that returns a `Task`, `Task<T>`, `ValueTask` or `ValueTask<T>`, in the
    transaction: it commits once the body's task completes, and runs the whole body again on a conflict. A
    task as the result of `Execute` or a nested task as the result of `ExecuteAsync` is rejected before the
    body runs, since work could otherwise outlive the commit. In serialized-writer mode each attempt awaits
    the gate and begins as `BEGIN IMMEDIATE` does,
    where `Execute` takes the gate at the body's first write.
- **User code:** scalar and aggregate functions are registered on the database
  (`CreateFunction`, `CreateAggregate`); an aggregate also serves as a window function, and runs in
  parallel when it can merge states. Table-valued functions are registered there too (`CreateTableFunction`,
  §5.12). Collations are registered for the process
  (`ZoneTreeSqlDatabase.RegisterCollation`, from a sort-key function or a `CompareInfo`): comparisons and
  index keys use them where no database is known. The catalog stores a registered collation by name, and a
  database that uses one needs it registered, with the same order, before its statements run.

### 10.2 ADO.NET provider

**Types:** `ZoneTreeSqlConnection`, `ZoneTreeSqlCommand`, `ZoneTreeSqlParameter`, `ZoneTreeSqlDataReader`,
`ZoneTreeSqlTransaction`, `ZoneTreeSqlFactory` (a `DbProviderFactory`), `ZoneTreeSqlDataSource` (a `DbDataSource`) and
`ZoneTreeSqlBatch` (a `DbBatch`, tier 2), plus `GetSchema` collections (tier 2).

**Connection string keys:**

| Key | Values |
| --- | --- |
| `Data Source` | A directory path, a file path with `Single File`, or `:memory:` |
| `Single File` | `true` keeps the database in one file (§2.7); default `false` |
| `Mode` | `ReadWriteCreate`, `ReadWrite`, `ReadOnly` (a read-only session, §5.9), `Memory` |
| `Cache` | `Private` or `Shared` (in-memory databases) |
| `Synchronous` | `Off`, `Normal`, `Full` |
| `Write Concurrency` | `Optimistic`, `Serialized` |
| `Busy Timeout` | Seconds a statement waits for locks, and an open for another process to close the database (§1.1); default 5 |
| `Foreign Keys` | Default `true` |
| `Out Of Row Threshold` | Bytes; default 4_096 (§3.1) |
| `Pooling` | Keeps a file database open after its last connection closes, so the next open is free, until `ClearPool` or `ClearAllPools`; default `true` |
| `Query Memory Limit` | Bytes per statement execution, past which statements spill (§9.5); default 0 (none) |
| `Temp Directory` | Where statements spill to disk (§9.5) |

**Behavior:**

- **Statements in flight:** a connection allows several statements at once. Each has its own iterator in the
  same transaction, as SQLite allows.
- **`OpenAsync`** waits for another process to close the database without blocking a thread, and its token ends
  the wait. Opening itself is synchronous work.
- **Async methods** run through the native async methods (§10.1): `ExecuteNonQueryAsync`,
  `ExecuteScalarAsync` and `ExecuteReaderAsync`, the reader's `NextResultAsync`, `CloseAsync` and
  `DisposeAsync`, `DbTransaction.CommitAsync`, and `DbBatch`'s. They await a durable commit's sync, the
  writer gate and the waits between conflict retries instead of blocking a thread, and return completed tasks
  when nothing waits, as under `synchronous=NORMAL` without contention. `ReadAsync` never waits: a statement
  commits before its first row, which the reader steps to when it reaches the statement.
- **A failed statement ends the command,** as SQLite stops at an error: the statements after it in the
  command's text do not run, neither on the way to the next result set nor when the reader closes. The
  statements before it stand, committed in autocommit mode, or in the open transaction.
- **Transaction lifetime.** A command or batch with a transaction assigned must use that transaction on
  its original connection. An automatic rollback ends the handle, so a later `Commit()` or `CommitAsync()`
  fails. A deferred foreign-key violation leaves the transaction open for correction or rollback.
- **Multiple results.** If the caller changes transactions, rolls back to a savepoint enclosing the result,
  resets the session or reopens the connection while reading a result,
  `NextResult()` returns false and closing the reader discards the remaining statements. Transaction control
  within the SQL script itself still runs in order. The async methods follow the same rules.
- **Parameters** support names with the `@`, `:` and `$` prefixes and positional `?`. Name binding ignores
  case. Binding `id` supplies all three prefixes. An explicit prefix selects the matching name when present.
  With both named and unnamed parameters, unnamed values fill the slots left unbound by name in numerical
  order across the script. A fully positional collection binds every slot by number. In `SELECT @id; SELECT ?1`,
  both statements use the same value. The SQL type is inferred from the .NET value or taken from `DbType`
  when set. Each execution binds the current parameter collection.
  An omitted scalar parameter has the value `NULL` even if an earlier execution supplied a value.
  A reader binds all its statements before executing the first one. Reusing the same command closes the
  previous reader before the next execution binds its parameters.

**Reading values:**

| SQL type | `GetValue` returns | Also readable as |
| --- | --- | --- |
| `INTEGER` | `long` | `int`, `short`, `byte`, `bool`, `decimal`, `double`, with lossless checks |
| `REAL` | `double` | `float`, `decimal` |
| `TEXT` | `string` | `ReadOnlyMemory<byte>` (UTF-8, no copy), `GetChars`, `GetTextReader` |
| `BLOB` | `byte[]` | `GetBytes`, `GetStream` (of an out-of-row value, reading only the chunks it needs, §3.1) |
| `BOOLEAN` | `bool` | `long` (1 or 0) |
| `DECIMAL` | `decimal` | `double` |
| `DATE` | `DateOnly` | `DateTime` |
| `TIME` | `TimeOnly` | `TimeSpan` |
| `TIMESTAMP` | `DateTime` | `DateTimeOffset` |
| `UUID` | `Guid` | `string` |
| `JSON` | `string` | `ReadOnlyMemory<byte>` |
| NULL | `DBNull.Value` | |

### 10.3 Errors

`ZoneTreeSqlException` derives from `DbException`. It carries an error code shaped like SQLite's, so error
handling ports easily:

- `Error`, `Internal`, `Misuse`, `Range`, `TooBig`, `Mismatch`;
- `Busy` (`BusySnapshot`, `BusyTimeout`), `Locked`, `Schema` (`SchemaChanged`);
- `ReadOnly`, `Interrupt`, `IoErr`, `Corrupt`, `Full`, `CantOpen`, `NoMem` (a statement over its memory
  limit, §9.5);
- `Constraint`, with `PrimaryKey`, `Unique`, `NotNull`, `Check`, `ForeignKey` and `DataType`;
- for a database served over the network: `Perm` (the server refused the credentials, or the user has no
  access to the database), `Protocol` (an unsupported protocol version or a malformed message) and
  `Connection` (1000, which no SQLite code, primary or extended, can be: the connection could not be made or
  was lost, and a statement in flight may or may not have taken effect), which ZoneTree.Sql.Client raises,
  and `Auth` (the user's role or the session's restrictions do not allow the statement), which
  ZoneTree.Sql.Server raises, and a session raises under the restrictions its host set (§5.11).

A syntax error is a `SqlSyntaxException`, a `ZoneTreeSqlException` with the code `Error` that also carries the
error's position, line and column, and its message without them (`Reason`): a client that receives the four
rebuilds the same exception. `IsTransient` is true for `Busy`, `Locked`, `Schema` and `Connection`. Messages
identify the affected object or constraint where possible. Applications should use error codes, constraint
kinds and source locations for program logic. Diagnostic wording may change.

### 10.4 CLI shell

`ztsql <dir>`: a read-eval loop, dot commands (`.tables`, `.schema`, `.indexes`, `.timer`, `.mode`,
`.import` for CSV, `.dump`), and `EXPLAIN` output. It is the everyday tool for working on the engine.

The same shell runs on a database of a ZoneTree.Sql.Server: `ztsql zt://[user@]host[:port]/database` (port
9663 by default), `ztsql "zt+unix:///path/to/socket?database=name"`, or `ztsql --server "<connection string>"`. A
query on an address sets the client's connection string keys (`?tls=VerifyFull&tlsrootcertificate=ca.pem`); a
user's password comes from `ZTSQL_PASSWORD` or is asked for without echo, and never from the address. ztsql talks
to the engine through a small seam, an embedded session or the client's session, so statements, scripts, output
modes, the schema commands (which are SQL: `sqlite_schema` and the `PRAGMA`s), transactions, `.import` and `.dump`
work on both. Remotely, statements run and rows stream through the client's async API, which ztsql waits on;
Ctrl+C cancels the request, and the server interrupts the statement. `.import` sends its rows in batches of
inserts, a round trip each, in one transaction; a batch that fails names its lines. `.checkpoint` is the
server's own business, and works only on a database ztsql opened. `.backup TARGET` copies a database ztsql
opened online, into a new database at the path TARGET; on a server, an administrator's `.backup [NAME]` asks the
server for a backup of the shell's database, which the server places and names (ztsqld: `backups/` under its
data root).

Administrators get the server's administration as dot commands, listed under "Server" by `.help` on a server:
`.databases`, `.create-database NAME [--single-file]`, `.drop-database NAME`, `.users`,
`.set-user NAME [--admin] [--role DB=read|write|owner ...] [--keep-password | --certificate]` (asks for the new
password twice; the client derives the SCRAM credential, so the password never reaches the server; `--certificate`
makes a user who logs in with a client certificate that names it, on a server that binds users to certificates), `.remove-user NAME`,
`.sessions`, `.kill ID` and `.drain [SECONDS]`; `.use [DATABASE]` moves the shell to another database. Lists
print as results, in the output mode. Anyone else gets the server's `Auth` error. Connected without a database,
to a server that has no default one, the shell runs the server's commands until `.use` opens one.

Only ztsql and its tests reference ZoneTree.Sql.Client (and the tests ZoneTree.Sql.Server): from source when the
server's repository is cloned next to this one, as a package otherwise. The library keeps its one dependency.

## 11. Observability

- **Plans:** `EXPLAIN` shows the physical plan. `EXPLAIN QUERY PLAN` shows SQLite-shaped plan lines.
- **`EXPLAIN ANALYZE`** runs the statement, a DML statement's changes included, and shows its plan as
  `EXPLAIN` does, each operator with `(rows=N loops=N time=N ms)`: the rows it returned, how often it opened,
  and its time with its inputs'. An operator that never opened shows `(never executed)`, such as the scan of a
  `DELETE` that swapped the table's storage. Two top-level rows follow: the planning time and the execution
  time, with the rows returned or changed. Under a parallel operator the workers' copies of the pipeline add
  up into the plan shown, so their times can exceed the statement's. The plan is built for that run alone and
  never cached, and outside `EXPLAIN ANALYZE` the measuring costs one check per chunk.
- **Logging:** passes through ZoneTree's `IZoneTreeLogger`.

## 12. Code layout

```text
ZoneTree.Sql.slnx
Directory.Build.props  Directory.Packages.props  .editorconfig
src/ZoneTree.Sql/
  Api/            Database, Session, Statement, options, restrictions, function registration
  Data/           the ADO.NET provider
  Parsing/        lexer, parser, syntax tree (public)
  Binding/        binder, scopes, type inference, function resolution
  Planning/       logical plan, rewrites, cost model, physical planning, plan cache
  Execution/      direct paths, pipelines, operators, chunks
  Expressions/    kernels (scalar, vectorized), the function library
  Types/          SQL types, values, conversions, collations
  Catalog/        descriptors, snapshots, persistence
  Transactions/   transactions, undo log, write dependencies
  Storage/        key codec, row codec, table and index access, the seam over ZoneTree
  Statistics/     counters, ANALYZE, sketches
tools/ZoneTree.Sql.Cli/                ztsql, the shell (§10.4), a native .NET tool
tools/ZoneTree.Sql.Slt/                the sqllogictest runner
tests/ZoneTree.Sql.UnitTests/          NUnit
tests/ZoneTree.Sql.Cli.Tests/          ztsql's tests
tests/corpus/                          SQLite's sqllogictest corpus, fetched by scripts/fetch-slt-corpus.py
benchmarks/ZoneTree.Sql.Benchmarks/    the scenario harness and reports against SQLite
benchmarks/ZoneTree.Sql.FirstQuery/    a new process's open and first query (L2)
benchmarks/ZoneTree.Sql.Floor/         the engine floor (phase 0)
docs/                                  plan.md, design.md, perf.md, differences.md
```

ZoneTree's types stay in `Storage/`, `Transactions/`, the scans of `Execution/` and the options (§2.6). Only the
test and benchmark projects reference Microsoft.Data.Sqlite.
