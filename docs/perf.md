# ZoneTree.Sql performance

Measurements and the facts that shaped the design. Every number names its benchmark,
so it can be rerun.

## Machine

Intel Core Ultra 7 265KF (20 cores), 62 GB RAM, NVMe SSD, Linux, .NET 10, server GC,
`DOTNET_TieredCompilation=0`.

## Engine floor (phase 0)

`benchmarks/ZoneTree.Sql.Floor`: ZoneTree 2.2.0's MVCC tree used directly, with the
key-value lowering an ideal SQL planner would produce, against SQLite 3.50 through raw
SQLitePCLRaw calls and through Microsoft.Data.Sqlite 10. 1M rows of 100-byte values, keys
`(storage id, rowid)` in ZoneTree's `CompositeKey` format. ZoneTree uses the `Shared` WAL
without WAL compression; SQLite uses WAL with `synchronous=NORMAL`, a 1 GB page cache and
mmap. Rerun:

```bash
cd benchmarks/ZoneTree.Sql.Floor
dotnet build -c Release
DOTNET_TieredCompilation=0 dotnet bin/Release/net10.0/ZoneTree.Sql.Floor.dll 1000000
DOTNET_TieredCompilation=0 dotnet bin/Release/net10.0/ZoneTree.Sql.Floor.dll 1000000 keys
```

| Operation | ZoneTree MVCC | SQLite raw | Microsoft.Data.Sqlite |
| --- | ---: | ---: | ---: |
| Autocommit insert, no index | 1.42 µs | 19.0 µs | 21.0 µs |
| Autocommit insert, 4 secondary indexes | 5.43 µs | 110 µs | |
| Bulk insert, one transaction, per row | 281 ns | 555 ns | |
| Random point read, 1 thread, memory | 1,234 ns (`byte[]` keys) | 1,061 ns | 1,628 ns |
| Random point read, 16 threads, per op | 132 ns | 433 ns | |
| Point read, new command per call (Dapper-like) | | | 2,942 ns |
| Full scan, per row, read-only transaction | 63–102 ns | 68 ns (step + column) | |
| `count(*)`, `sum(length(v))`, per row | | 23.6 ns | |

## What the numbers decided

- **Inline key prefix.** ZoneTree's B+tree leaves store keys in arrays. With `byte[]`
  keys every comparison dereferences a heap object, and random reads miss the cache. A
  struct key with its first 15 bytes inline (`StoreKey`) made random MVCC point reads
  26% faster (849 → 627 ns) and plain-tree reads 45% faster (498 → 274 ns) in the same
  run. Keys of up to 15 bytes, such as `(storage id, rowid)`, allocate nothing.
- **Writes are the large win.** Autocommit inserts are 13× faster than SQLite with no
  index and 20× faster with four. The SQL layer must not give this back.
- **Point reads have little headroom.** The MVCC floor with inline keys is about 1.7×
  under raw SQLite. About 150 ns of each read is beginning and ending a read-only
  transaction; one shared transaction read in 700 ns against 849.
- **Single-threaded scans cannot beat SQLite's VM.** The MVCC iterator costs 63–102 ns
  per row against SQLite's 24 ns inside its bytecode loop: ZoneTree's iterator merges
  segments and checks visibility per record. Analytics therefore wins through parallel
  scans over key ranges. The disk segment exposes positional key access
  (`GetFirstGreaterOrEqualPosition`, `GetKey(index)`), which gives exact split points
  and row-count estimates through public API.

## ZoneTree changes that would raise the ceiling

Work in this repository may not change ZoneTree, so these are proposals for the engine's
author, each with the SQL-layer workaround in use:

| Change | Gain | Workaround in use |
| --- | --- | --- |
| Batch `Next` on transaction iterators | Removes the per-row operation counter and read-range update; the 63–102 ns per row floor is the analytics ceiling | One `Next` per row |
| Bounded transaction iterators | Exact read ranges, no read past the bound | Range checks per row on encoded keys |
| `TryAdd` in transactions | One seek per insert with a caller-given key | `TryGetForUpdate` then `Upsert` |
| Prefix drop in MVCC merges | Constant-time space reclaim for `DROP TABLE` | Tombstone per key |
| Savepoints in MVCC transactions | No undo log | Before-image undo log |
| One WAL append per transaction batch, not per write | A transaction's writes serialize on `SharedWalStore.Append`'s lock at about 1 µs each, so one transaction tops out near 1M writes/s however many threads feed it: the bulk-load ceiling (O7) | Write-behind workers; they overlap the statement work but cannot pass the lock |
| A compact sparse-array search (first key bytes in a `ulong[]`, Eytzinger order) | A cold point read costs about 1 µs, a hot one about 500 ns, mostly the binary search over sparse-array entries and the in-block search: O1 and O2 | Row cache for hot keys; sparse step 64 |
| Value spans instead of a new `byte[]` per iterator `Next` | `BytesSerializer.Deserialize` is half of an index range's allocations | None |
| Cheaper commit of large write sets | Sorting the read and written keys costs about 730 ns per bulk-loaded row at commit | None |

## SQL layer against the floor (phase 2)

`benchmarks/ZoneTree.Sql.Benchmarks` runs workloads O1–O7 over a profile table (1M rows,
three secondary indexes) through prepared statements: ZoneTree.Sql's native API against
raw SQLite. Measured after the bulk load and a checkpoint, on the data set above:

| Measurement | Time |
| --- | ---: |
| Raw MVCC point read, sparse step 1024 | 1,290 ns |
| Raw MVCC point read, sparse step 64 | 1,040 ns |
| Raw MVCC point read, sparse step 16 | 960 ns |
| Statement point select, sparse step 64 | 1,120 ns |
| Raw MVCC bulk load: one read and four writes per row | 4,040 ns |
| Statement bulk load per row (same work) | 5,100 ns |
| SQLite bulk load per row | 2,400 ns |

- **The statement layer adds 80–170 ns to a point read.** Point reads are bounded by the
  engine's disk-segment search (sparse-array binary search, then a search inside the block).
- **The sparse step is the read knob.** 64 is the default: 20% faster reads than ZoneTree's
  1024, with a quarter of the sparse-array memory of 16. Disk compression costs nothing
  measurable once blocks are cached.
- **Large single-transaction loads are bounded by the engine's write cost** (about 900 ns
  per write into a 4M-record tree with random keys). A larger memory segment helps 10%; the
  async WAL does not help. Statement-level parallel writes inside one transaction are the
  planned way past it.

### OLTP results

1M rows, 100k operations per phase, after the load, a checkpoint and one warm-up pass per
engine. Ratio is ZoneTree.Sql over SQLite; above 1 is faster.

| Workload | Native vs raw SQLite | ADO.NET vs Microsoft.Data.Sqlite | Dapper vs Dapper |
| --- | ---: | ---: | ---: |
| O7 bulk insert, one transaction | 0.48x | 0.69x | 1.40x |
| O1 point select by primary key | 0.85x | 1.48x | 2.10x |
| O2 point select by unique index | 0.63x | 1.33x | 1.07x |
| O3 index range, `LIMIT 50` | 0.33x | 0.69x | 0.79x |
| O1, 16 threads | 3.47x | 3.10x | 1.68x |
| O3, 16 threads | 1.89x | 1.94x | 0.70x |
| O4 autocommit insert, 3 indexes | 25.0x | 23.5x | 18.6x |
| O5 autocommit update of an indexed column | 12.1x | 13.0x | 11.3x |
| O6 autocommit delete by primary key | 21.3x | 20.6x | 19.2x |

- **Writes that commit win by an order of magnitude**: ZoneTree's WAL appends, where SQLite
  syncs a journal per transaction (both at their default durability).
- **Concurrent reads scale**; SQLite serializes on its connection-level locks.
- **Single-threaded index reads trail**: each secondary-index hit is a second tree lookup
  (index entry, then row), about 1 µs each in a cold-ish 1M-row tree.

### Where the time goes

`benchmarks/ZoneTree.Sql.Benchmarks` has a `breakdown` mode that splits workloads into
their engine and SQL parts on the same keys (1M rows):

```bash
DOTNET_TieredCompilation=0 dotnet bin/Release/net10.0/ZoneTree.Sql.Benchmarks.dll breakdown 1000000 200
```

O3, `SELECT id, name, reputation ... WHERE country = ? AND status = ? ORDER BY id LIMIT 50`:

| Part | Before | After |
| --- | ---: | ---: |
| Statement, per query | 39.0 µs | 12.8 µs |
| 50 row fetches | 25.9 µs (519 ns each) | 1.3 µs (26 ns each, row cache) |
| Iterator create and dispose | 222 ns | reused |
| Seek and 50 index entries (engine) | 8.1 µs | 8.1 µs |
| SQL layer: ranges, decode, operators | 4.8 µs, 1.8 KB | 3.4 µs, 0 B |

- **The row cache** serves repeated point reads of read-only transactions from a
  lock-free 2-way table, MVCC-correct through per-bucket commit timestamps and writer
  counts (`Storage/RowCache.cs`). A concurrent transfer test checks it: without the
  writer counts, about 1 in 10,000 snapshots saw half a transfer. It samples its own hit
  rate and steps aside below 10%, so cold random reads (O1, O2) cost what they cost
  without it.
- **A cold point read is about 1 µs in the engine** for every disk segment option tried:
  single or multi-part segments, compression on or off, 1 or 4 MB blocks, key, value and
  materialized-entry caches on or off, search hints on or off. Only a sparse step of 16
  helps (7–10%), for four times the sparse-array memory.
- **The bulk load is bound by the engine's WAL lock.** Of 4.55 µs per row, 3.8 µs is
  statements and 0.73 µs commit. The statement thread mostly waits on backpressure: the
  write-behind workers spend their time in `SharedWalStore.Append`'s lock and B+tree
  leaf locks, and 1, 2, 4 or 8 workers, routed by key hash or by table, all load at the
  same rate. The unique-email check costs 700 ns of the 3.8 µs.

## Analytics (A1–A7)

`benchmarks/ZoneTree.Sql.Benchmarks analytics [rows]`: a fact table (`facts`: integer
key, a dimension reference, a 10-value group, a rows/10-value group, a real amount, an
integer quantity, a short text label) and a 100K-row dimension (`dims`), loaded through
prepared inserts in one transaction, then checkpointed. Best of 3 after one warm-up run,
checksums equal across engines. 2M fact rows:

| Workload | ZoneTree.Sql | SQLite raw | Speedup |
| --- | ---: | ---: | ---: |
| A1 `count`, `sum`, `avg`, `min`, `max` | 13.7 ms | 103.3 ms | 7.5x |
| A2 `GROUP BY`, 10 groups | 12.9 ms | 654.9 ms | 51x |
| A2 `GROUP BY`, 200K groups | 46.6 ms | 977.7 ms | 21x |
| A3 top 100 by a column | 13.9 ms | 51.6 ms | 3.7x |
| A3 full sort of 1M rows | 175.5 ms | 541.1 ms | 3.1x |
| A4 fact ⋈ dimension, filter, `GROUP BY` | 30.9 ms | 573.7 ms | 19x |
| A6 `count(DISTINCT)` | 22.1 ms | 387.5 ms | 18x |
| A6 `row_number() OVER (PARTITION BY ... ORDER BY ...)` | 430.2 ms | 1,541.5 ms | 3.6x |
| A7 `LIKE 'prefix%'` | 16.6 ms | 57.6 ms | 3.5x |
| A7 `LIKE '%infix%'` | 19.6 ms | 73.0 ms | 3.7x |

What got there, each step measured on the same data:

- **Scans fill the block cache.** A scan that did not add the blocks it read
  decompressed every block again on every query: 205 ns per row against 55 ns once the
  blocks were cached. A1 went from 449 to 151 ms on one thread. `ScanCacheBudget` caps
  it; the default has no cap.
- **Parallel aggregates.** An aggregate over filters, projections and hash-join probes
  of one table splits the scan into key ranges at evenly spaced disk-segment positions.
  Each range aggregates into its own groups; the groups merge by hash bucket in
  parallel, in range order, so results do not depend on scheduling. Every aggregate
  state merges exactly (compensated sums, DISTINCT sets) except `group_concat`.
- **One transaction per worker.** Sharing the statement's transaction made 16 threads
  no faster than one: ZoneTree counts every iterator step on one field of the
  transaction, and the threads fought over its cache line. Each worker reads through
  its own read-only transaction at the statement's snapshot timestamp, which sees the
  same versions; if a commit lands in between, the query runs serially.
- **Parallel sorts.** Each range sorts its rows, or keeps its first rows for a top-N,
  and the sorted runs merge with ties broken by range. The ranges are in key order and
  the sorts are stable, so the result is the serial one, ties included.
- **Hash joins build on the smaller side.** The planner counts a table's stored records
  by disk-segment position; A4 had been building its hash table over the 2M facts.
  Parallel probes share one table built at the statement's snapshot.
- **DISTINCT aggregates become groups.** `count(DISTINCT x) ... GROUP BY g` runs as
  `count(x)` over `GROUP BY g, x`: a hash table of groups instead of a set of encoded
  values, and parallel.
- **Window partitions in parallel.** Rows are grouped by partition key, the partitions
  put in key order, and each sorted and computed on its own thread.

The sqllogictest corpus runs with every eligible scan forced into partitions
(`ZTSQL_FORCE_PARALLEL=3`) with the same results as serially. Tests compare forced
parallel aggregates, sorts, windows and joins with serial runs row by row.
