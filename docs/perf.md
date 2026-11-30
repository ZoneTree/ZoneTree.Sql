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
| Prefix drop in MVCC merges | Constant-time space reclaim for `DROP TABLE` | `DROP` returns at once and a background reaper tombstones the keys in batches (`Storage/StoragePurger.cs`) |
| Savepoints in MVCC transactions | No undo log | Before-image undo log |
| One WAL append per transaction batch, not per write | A transaction's writes serialize on `SharedWalStore.Append`'s lock at about 1 µs each, so one transaction tops out near 1M writes/s however many threads feed it: the bulk-load ceiling (O7) | Done in the engine's perf/bulk branch, not yet measured: `ITransaction.UpsertMany` and `DeleteMany` append a batch under one WAL lock acquisition and write a leaf's keys under one leaf lock. The write-behind workers apply their batches through them, sorted by key |
| A compact sparse-array search (first key bytes in a `ulong[]`, Eytzinger order) | A cold point read costs about 1 µs, a hot one about 500 ns, mostly the binary search over sparse-array entries and the in-block search: O1 and O2 | Row cache for hot keys; sparse step 64 |
| Value spans instead of a new `byte[]` per iterator `Next` | `BytesSerializer.Deserialize` is half of an index range's allocations | None |
| Cheaper commit of large write sets | Sorting the read and written keys costs about 730 ns per bulk-loaded row at commit | Done in the engine's perf/bulk branch, not yet measured: a large key list sorts on several threads, before the commit lock |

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
| O7 bulk insert, one transaction | 0.51x | 0.69x | 1.38x |
| O1 point select by primary key | 0.86x | 1.06x | 1.99x |
| O2 point select by unique index | 0.65x | 0.79x | 1.20x |
| O3 index range, `LIMIT 50` | 1.05x | 1.63x | 2.14x |
| O1, 16 threads | 3.58x | 3.18x | 2.26x |
| O3, 16 threads | 4.81x | 1.98x | 1.80x |
| O4 autocommit insert, 3 indexes | 21.4x | 21.0x | 20.0x |
| O5 autocommit update of an indexed column | 11.7x | 11.6x | 11.5x |
| O6 autocommit delete by primary key | 20.5x | 19.1x | 18.0x |

Rerun, one pair of engines per process:

```bash
DOTNET_TieredCompilation=0 dotnet bin/Release/net10.0/ZoneTree.Sql.Benchmarks.dll 1000000 100000 zonetree-sql-native,sqlite-raw
DOTNET_TieredCompilation=0 dotnet bin/Release/net10.0/ZoneTree.Sql.Benchmarks.dll 1000000 100000 zonetree-sql-ado,sqlite-ado
DOTNET_TieredCompilation=0 dotnet bin/Release/net10.0/ZoneTree.Sql.Benchmarks.dll 1000000 100000 zonetree-sql-dapper,sqlite-dapper
```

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

## TPC-H-derived (A5)

`benchmarks/ZoneTree.Sql.Benchmarks tpch [scale]`: an in-house generator that follows the
TPC-H specification's cardinalities and value distributions, and the 22 queries with
their validation parameters. Results are TPC-H-derived, not TPC-H. Both engines run the
same SQL: money is `REAL`, dates are `'YYYY-MM-DD'` text, Q15's view is a CTE, and both
get primary keys and indexes on `lineitem (l_partkey, l_suppkey)`, `orders (o_custkey)`
and `partsupp (ps_suppkey)`. Each engine loads, checkpoints (ZoneTree.Sql runs `ANALYZE`
first), then runs each query twice and keeps the faster run. Checksums are equal across
engines. Rerun:

```bash
cd benchmarks/ZoneTree.Sql.Benchmarks
dotnet build -c Release
DOTNET_TieredCompilation=0 dotnet bin/Release/net10.0/ZoneTree.Sql.Benchmarks.dll tpch 1 zonetree-sql-native,sqlite-raw 2
```

Scale factor 1 (6M `lineitem` rows):

| Query | ZoneTree.Sql | SQLite raw | Speedup |
| --- | ---: | ---: | ---: |
| Q1 | 82.7 ms | 2,874.3 ms | 35x |
| Q2 | 4.4 ms | 10.1 ms | 2.3x |
| Q3 | 57.0 ms | 414.8 ms | 7.3x |
| Q4 | 26.7 ms | 110.8 ms | 4.1x |
| Q5 | 96.7 ms | 417.3 ms | 4.3x |
| Q6 | 56.9 ms | 261.3 ms | 4.6x |
| Q7 | 120.7 ms | 69,580.7 ms | 577x |
| Q8 | 23.7 ms | 128.0 ms | 5.4x |
| Q9 | 197.3 ms | 1,229.5 ms | 6.2x |
| Q10 | 48.8 ms | 938.1 ms | 19x |
| Q11 | 27.0 ms | 104.5 ms | 3.9x |
| Q12 | 65.9 ms | 676.7 ms | 10x |
| Q13 | 358.7 ms | 1,005.7 ms | 2.8x |
| Q14 | 105.4 ms | 3,737.0 ms | 35x |
| Q15 | 49.9 ms | 303.8 ms | 6.1x |
| Q16 | 64.2 ms | 81.0 ms | 1.3x |
| Q17 | 10.5 ms | 41.7 ms | 4.0x |
| Q18 | 87.2 ms | 373.9 ms | 4.3x |
| Q19 | 8.4 ms | 21.6 ms | 2.6x |
| Q20 | 28.2 ms | 56.3 ms | 2.0x |
| Q21 | 123.3 ms | 1,127.4 ms | 9.1x |
| Q22 | 12.9 ms | 31.7 ms | 2.5x |
| Total | 1,656.4 ms | 83,526.3 ms | 50x; 9.1x without Q7 |

Scale factor 10 (60M `lineitem` rows). SQLite's Q7 did not run: its nested loops took 70 s
at SF 1. SQLite's times come from a run of the same build of the benchmark before the
bottom-segment fix below; its side did not change.

| Query | ZoneTree.Sql | SQLite raw | Speedup |
| --- | ---: | ---: | ---: |
| Q1 | 952.0 ms | 32,954.2 ms | 35x |
| Q2 | 29.8 ms | 103.0 ms | 3.5x |
| Q3 | 665.6 ms | 10,956.0 ms | 16x |
| Q4 | 258.7 ms | 1,845.0 ms | 7.1x |
| Q5 | 1,290.6 ms | 7,605.4 ms | 5.9x |
| Q6 | 574.5 ms | 3,902.5 ms | 6.8x |
| Q7 | 975.0 ms | not run | |
| Q8 | 251.2 ms | 1,019,146.8 ms | 4,057x |
| Q9 | 2,325.1 ms | 26,577.3 ms | 11x |
| Q10 | 476.6 ms | 23,923.4 ms | 50x |
| Q11 | 331.7 ms | 1,306.3 ms | 3.9x |
| Q12 | 714.3 ms | 8,720.0 ms | 12x |
| Q13 | 5,098.1 ms | 22,103.4 ms | 4.3x |
| Q14 | 879.6 ms | 120,467.8 ms | 137x |
| Q15 | 568.9 ms | 5,051.0 ms | 8.9x |
| Q16 | 602.1 ms | 979.6 ms | 1.6x |
| Q17 | 168.7 ms | 478.5 ms | 2.8x |
| Q18 | 970.5 ms | 5,222.5 ms | 5.4x |
| Q19 | 68.6 ms | 294.2 ms | 4.3x |
| Q20 | 280.9 ms | 1,507.9 ms | 5.4x |
| Q21 | 1,729.2 ms | 13,781.6 ms | 8.0x |
| Q22 | 77.7 ms | 343.5 ms | 4.4x |
| Total without Q7 | 18,314.4 ms | 1,307,269.9 ms | 71x; 16x without Q8 too |

Loading takes 420.9 s against SQLite's 256.2 s, and 43.7 s against 21.0 s at SF 1: ZoneTree's WAL append lock serializes
bulk writes (see the engine proposals above). SQLite's Q7 joins `nation` twice under an
`OR` and runs as nested loops over `lineitem`.

What got there, each step measured on these queries:

- **Statistics and join order.** `ANALYZE` stores row counts and per-column distinct
  counts (HyperLogLog) and NULL counts. Joins of up to 10 relations are ordered by a
  dynamic program over left-deep orders, with each step a hash join or an index join,
  and costs that count probe work divided among the workers.
- **Index joins.** A join on a key prefix of the inner table looks rows up by key, through
  the row cache for unique keys, instead of building a hash table over the whole table.
- **`OR` factoring.** Q19's join key sits inside each branch of an `OR`; factoring the
  common terms out made it a hash join (61 s to 9.5 ms at scale factor 0.01).
- **Subqueries once.** An uncorrelated subquery runs once per execution, before the
  workers, and an `IN` subquery with few rows seeks the table by its values. `EXISTS`
  stops at the first row.
- **Parallel builds.** Hash join build sides and `IN` subqueries read their rows in
  parallel, in order, and the workers share the built table.
- **Plans outlive statements.** A disposed statement leaves its plan to the session; the
  next statement of the same SQL takes it. Q2's allocation profile showed 12 GB/s of new
  operator buffers, most of the time spent in garbage collection: preparing a new
  statement for each run rebuilt every operator and its 1,024-row batches. Reusing the
  plan took Q2 from 27.0 ms to 4.4 ms.
- **Every disk segment counts.** ZoneTree moves a disk segment past 20M records into its
  bottom layer and leaves the active segment empty. At SF 10 every table lived there:
  range splits and row estimates read only the active segment, so scans ran serially and
  the planner guessed join orders. Q1 took 11.3 s, Q5 19.1 s, and 15 of 21 queries trailed
  SQLite. Splits now take weighted quantiles of keys from every segment, row estimates
  sum them, and the bottom layer merges size-tiered in the background (`VACUUM` merges it
  into one segment).
- **Invariant hash builds.** A hash join re-opened for each outer row of a correlated
  subquery keeps its table while its side reads no outer row and the transaction
  writes nothing.
