# ZoneTree.Sql performance

Measurements and the facts that shaped the design. Every number names its benchmark,
so it can be rerun.

## Machine

Intel Core Ultra 7 265KF (20 cores), 62 GB RAM, NVMe SSD, Linux, .NET 11, server GC,
`DOTNET_TieredCompilation=0`.

The OLTP, workload, analytics and TPC-H scale factor 1 tables below come from one pass on an
idle machine on 2026-12-03, against ZoneTree's perf-backlog branch (dea6b9a) and
ZoneTree.Sql aa64b28, on .NET 11, with benchmark data on the NVMe disk; the previous pass
(2026-11-30, ZoneTree e722215, ZoneTree.Sql 069d135, .NET 10) is quoted where they differ.
Earlier sections (floor, breakdown) keep the numbers they were measured with. The CPU
boosts and throttles (intel_pstate, performance governor, turbo on; P-cores up to 5.4 GHz,
E-cores up to 4.6 GHz), so a query that takes tens of milliseconds can swing with the clocks
of the cores it lands on; tables report the best of several runs.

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
DOTNET_TieredCompilation=0 dotnet bin/Release/net11.0/ZoneTree.Sql.Floor.dll 1000000
DOTNET_TieredCompilation=0 dotnet bin/Release/net11.0/ZoneTree.Sql.Floor.dll 1000000 keys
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

## ZoneTree changes

These began as proposals for the engine; the user, who maintains ZoneTree, opened its
perf-backlog branch for them, and ZoneTree.Sql builds against that branch (the sibling source
tree, which the build takes when it is there; ZoneTree 2.2.1 releases them as a package).

| Change | What it did | Status |
| --- | --- | --- |
| Batched reads on transaction iterators (`ITransactionIterator.Read`), and runs read straight from a single disk segment's prefetch buffer | One call flag and stop check per batch instead of per row; table and index scans fill a chunk per call | On perf-backlog |
| Bounded transaction iterators; per-iterator call flags instead of a per-row operation counter; read ranges published per seek | Exact read ranges with no read past the bound; no contended counter and no bookkeeping lock per row | On perf-backlog |
| Key prefixes for disk-segment searches (`IKeyPrefixProvider`), and one record read per point read | O1 point select 0.86x to 1.43x SQLite, O2 0.65x to 1.13x | On perf-backlog |
| Batched transaction writes (`UpsertMany`, `DeleteMany`): one WAL lock per batch, one leaf lock per run of keys | O7 bulk insert 0.51x to 0.98x SQLite (1.27x through ADO.NET) | On perf-backlog |
| Large commit key lists sorted on several threads, before the commit lock | Commit cost per bulk-loaded row 730 to 160 ns | On perf-backlog |
| Insert-if-absent (`TryAdd`), range protection, batched rollback | The last unique check of an insert is one call and no read-set entry; CREATE INDEX 0.47x to 1.29x SQLite with sorted batched writes | On perf-backlog |
| Bottom segments merged size-tiered by the maintainer; disk record counts and split keys over every disk segment; a crash-safe order for a bottom merge's meta records | The policy this repository ran itself; a power loss during a bottom merge no longer revives deleted keys | On perf-backlog |
| Open and close without durable work when nothing changed | L1 open of an empty database 15 ms to 0.7 ms | On perf-backlog |
| A recovered mutable segment's B+tree built bottom-up, and WAL blocks hashed once on recovery | L1 open after a kill with 1M rows loaded: 521 to 410 ms | On perf-backlog |
| Ingest: a large transaction's writes skip the WAL and the memory segments, and merge into the disk segment at its commit, reusing the parts they do not overlap, with no new segment layer | TPC-H SF 10 load 275 to 217 s (SQLite 270 s). It loses on a 1M-row load with three indexes, so ZoneTree.Sql switches a transaction only after it wrote 16 memory segments of keys | On perf-backlog |
| Prefix drop in MVCC merges | Constant-time space reclaim for `DROP TABLE` | Proposal; `DROP` returns at once and a background reaper deletes the keys (`Storage/StoragePurger.cs`) |
| Savepoints in MVCC transactions | No undo log | Proposal; a before-image undo log |
| Value spans instead of a new `byte[]` per row | Fewer allocations in scans | Proposal; single-record reads take values from the cache |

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
| O7 bulk insert, one transaction | 1.03x | 1.23x | 2.09x |
| O1 point select by primary key | 1.49x | 1.51x | 2.73x |
| O2 point select by unique index | 1.16x | 1.24x | 1.55x |
| O3 index range, `LIMIT 50` | 2.51x | 3.66x | 3.38x |
| O1, 16 threads | 4.70x | 4.79x | 2.89x |
| O3, 16 threads | 9.01x | 9.47x | 2.41x |
| O4 autocommit insert, 3 indexes | 21.37x | 18.98x | 16.83x |
| O5 autocommit update of an indexed column | 17.89x | 16.45x | 15.28x |
| O6 autocommit delete by primary key | 33.86x | 32.05x | 30.66x |

O7 natively loads 444K rows/s against SQLite's 431K; the settling after it (memory segments
merged to disk) takes 2.6 s against SQLite's 10 ms, which O7 reports apart. Against the
2026-11-30 pass, autocommit updates and deletes gained most (O5 13x to 18x, O6 20x to 34x
natively). Through ADO.NET, O1 measured 1.51x and 1.76x in two runs (1.86x on 2026-11-30).
O4 through ADO.NET and Dapper repeated at 19.1x and 16.9x, below 2026-11-30's 22.4x and
19.7x, while ZoneTree.Sql's own rate held: 188K to 191K ops/s through ADO.NET, 5% under the
native API's 201K; SQLite's side moves between passes (see the workloads below).

Rerun, one pair of engines per process:

```bash
DOTNET_TieredCompilation=0 dotnet bin/Release/net11.0/ZoneTree.Sql.Benchmarks.dll 1000000 100000 zonetree-sql-native,sqlite-raw
DOTNET_TieredCompilation=0 dotnet bin/Release/net11.0/ZoneTree.Sql.Benchmarks.dll 1000000 100000 zonetree-sql-ado,sqlite-ado
DOTNET_TieredCompilation=0 dotnet bin/Release/net11.0/ZoneTree.Sql.Benchmarks.dll 1000000 100000 zonetree-sql-dapper,sqlite-dapper
```

- **Writes that commit win by an order of magnitude**: ZoneTree's WAL appends, where SQLite
  syncs a journal per transaction (both at their default durability).
- **Reads scale with threads**; SQLite serializes on its connection-level locks.
- **Single-threaded reads lead too**, since key-prefix searches and batched iterator reads:
  an index hit is still two tree lookups (entry, then row), each cheaper.

### Where the time goes

`benchmarks/ZoneTree.Sql.Benchmarks` has a `breakdown` mode that splits workloads into
their engine and SQL parts on the same keys (1M rows):

```bash
DOTNET_TieredCompilation=0 dotnet bin/Release/net11.0/ZoneTree.Sql.Benchmarks.dll breakdown 1000000 200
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
- **A cold point read was about 1 µs in the engine** before key prefixes, for every disk segment option tried:
  single or multi-part segments, compression on or off, 1 or 4 MB blocks, key, value and
  materialized-entry caches on or off, search hints on or off. Only a sparse step of 16
  helps (7–10%), for four times the sparse-array memory.
- **The bulk load.** The `bulk` mode loads the O7 table alone on a fresh database, three
  times: a median 487K rows/s, 1.9 µs per row in statements and 160 ns at commit (it was 3.8 µs
  and 730 ns before batched transaction writes). SQLite loads 416K rows/s. ZoneTree's load
  leaves its rows in memory segments: the checkpoint after it takes 2.4 s against SQLite's
  10 ms, which O7 reports apart.

## Transactions, durability, startup and DDL (O8–O11, L1–L4)

`benchmarks/ZoneTree.Sql.Benchmarks workloads [rows] [ops]`, 1M rows and 100K operations:

- **O8:** bank transfers that read two accounts and write both, and a TPC-C-like
  new-order/payment mix on 16 warehouses (each of 16 threads has a home warehouse).
- **O9:** autocommit inserts with `synchronous=FULL` on both engines.
- **O10:** point reads mixed with autocommit updates.
- **O11:** increments of 10 counter rows, in serialized-writer and optimistic modes.
- **L1:** opening a database and running its first point query, and the same after a
  process kill.
- **L2:** a new process that opens a database, runs one point query and exits, under JIT
  and NativeAOT (`benchmarks/ZoneTree.Sql.FirstQuery`).
- **L3:** peak memory and disk size, each engine in its own process.
- **L4:** CREATE INDEX, DELETE of every row, and DROP TABLE.

SQLite runs in WAL mode with `synchronous=NORMAL` and writers take `BEGIN IMMEDIATE`.
Every write workload checks itself after it runs: transfers conserve money, TPC-C's
consistency conditions hold, counters count every increment, and a killed load recovers
every row. All checks passed. The table is from the 2026-12-03 pass, except the NativeAOT
row, which that pass did not run (2026-11-30).

| Workload | ZoneTree.Sql | SQLite | ZoneTree.Sql better by |
| --- | ---: | ---: | ---: |
| O8 bank transfer (read 2, update 2), 1 thread | 117,698 ops/s | 23,995 ops/s | 4.91x |
| O8 bank transfer (read 2, update 2), 16 threads | 177,601 ops/s | 61,875 ops/s | 2.87x |
| O10 mixed 95/5 reads/writes, 16 threads | 2,143,591 ops/s | 326,584 ops/s | 6.56x |
| O10 mixed 50/50 reads/writes, 16 threads | 467,624 ops/s | 176,635 ops/s | 2.65x |
| L1 open and first point query, empty | 0.8 ms | 0.1 ms | 0.07x |
| L1 open and first point query, 1,000,000 rows | 17.4 ms | 0.0 ms | 0.00x |
| L2 new process: open, one point query, exit (JIT) | 252.6 ms | 22.9 ms | 0.09x |
| L2 new process: open, one point query, exit (NativeAOT, 2026-11-30) | 33.0 ms | 4.0 ms | 0.12x |
| O8 TPC-C-like new-order/payment, 1 thread | 20,091 ops/s | 2,463 ops/s | 8.16x |
| O8 TPC-C-like new-order/payment, 16 threads | 41,419 ops/s | 11,444 ops/s | 3.62x |
| O9 durable autocommit insert (synchronous=FULL), 1 thread | 293 ops/s | 126 ops/s | 2.32x |
| O9 durable autocommit insert (synchronous=FULL), 16 threads | 2,145 ops/s | 123 ops/s | 17.39x |
| O11 hot-row counters (10 rows), 1 thread | 455,088 ops/s | 30,278 ops/s | 15.03x |
| O11 hot-row counters (10 rows), 16 threads | 284,490 ops/s | 82,915 ops/s | 3.43x |
| O11 hot-row counters (10 rows), 1 thread, optimistic | 412,396 ops/s | 30,278 ops/s | 13.62x |
| O11 hot-row counters (10 rows), 16 threads, optimistic | 306,077 ops/s | 82,915 ops/s | 3.69x |
| L1 open and first point query after a kill, 1,000,000 rows | 250.0 ms | 0.4 ms | 0.00x |
| L3 peak memory, load of 1,000,000 profiles | 810.1 MB | 268.9 MB | 0.33x |
| L3 disk after load of 1,000,000 profiles | 305.6 MB | 194.2 MB | 0.64x |
| L3 disk after settling | 101.8 MB | 177.9 MB | 1.75x |
| L3 peak memory, load of 1,000,000 profiles, workstation GC | 848.4 MB | - |  |
| L4 CREATE INDEX on 1,000,000 rows | 337.0 ms | 508.5 ms | 1.51x |
| L4 DELETE of all 1,000,000 rows, 3 indexes | 49.5 ms | 35.1 ms | 0.71x |
| L4 DROP TABLE of 1,000,000 rows, 4 indexes | 3.0 ms | 28.6 ms | 9.46x |

- **Two throughput targets fall short in this pass**: O8's bank transfer at 16 threads
  (2.87x, target 3x) and O10's 50/50 mix (2.65x, target 3x), where SQLite measured faster
  than on 2026-11-30 (61.9K against 44.7K, 177K against 158K). The other targets hold: O8
  TPC-C-like at 16 threads, O8 at 1 thread, O9 at 1 thread (it waits for one sync, as SQLite
  does) and at 16 (concurrent commits share syncs), O10's 95/5 mix, O11.
- **The 16-thread transaction workloads are noisy, not slower.** They measured below the
  2026-11-30 pass (bank transfer 212K to 178K ops/s, O10's 95/5 mix 2.87M to 2.14M, TPC-C-like
  57.5K to 41.4K), so the exact 2026-11-30 build (ZoneTree.Sql 069d135, ZoneTree e722215,
  .NET 10) ran again beside today's code on .NET 10 and on .NET 11, twice each. All three fell
  in the same ranges: bank transfer 154K to 197K, O10's 95/5 mix 2.49M to 3.05M, TPC-C-like
  39K to 46K; the old build did not reach its own published numbers. The same binary swings
  about 15% from run to run at 16 threads, so a single pass cannot show a smaller change.
- **Improved**: opening a loaded database (27 to 17 ms), recovery after a kill (410 to
  250 ms), peak memory (909 to 810 MB) and CREATE INDEX (1.28x to 1.51x).
- **L4:** CREATE INDEX scans in parallel, sorts the entries and writes them in ordered batches.
  DELETE without a WHERE swaps the table's storage, as SQLite's truncate optimization
  does, and counts the deleted rows for `changes()` from the narrowest complete index, in
  parallel key ranges at the swap's snapshot. It was 176.6 ms counting on one thread. The
  count still reads every key, about 200 ns each on one thread with cold blocks: 1M keys take
  20 to 50 ms on 16 threads, and the whole DELETE measured 36.5 to 62.3 ms. SQLite adds up
  each page's cell count as it frees the pages. The first DELETE in a process also spends
  about 11 ms compiling its code (`DOTNET_TieredCompilation=0`).
- **One-time costs trail:** opening a loaded database, recovery after a kill (WAL replay
  into the memory segment) and process start. Peak memory is the memory segment, which
  holds 1M records by default (`MutableSegmentMaxItemCount`); after settling, the disk
  footprint is smaller than SQLite's.

## Analytics (A1–A7)

`benchmarks/ZoneTree.Sql.Benchmarks analytics [rows]`: a fact table (`facts`: integer
key, a dimension reference, a 10-value group, a rows/10-value group, a real amount, an
integer quantity, a short text label) and a 100K-row dimension (`dims`), loaded through
prepared inserts in one transaction, then checkpointed. Best of 3 after one warm-up run,
checksums equal across engines. 2M fact rows:

| Workload | ZoneTree.Sql | SQLite raw | Speedup |
| --- | ---: | ---: | ---: |
| A1 `count`, `sum`, `avg`, `min`, `max` | 9.0 ms | 103.6 ms | 11.6x |
| A2 `GROUP BY`, 10 groups | 9.6 ms | 666.3 ms | 69.4x |
| A2 `GROUP BY`, 200K groups | 42.9 ms | 950.1 ms | 22.2x |
| A3 top 100 by a column | 10.1 ms | 51.2 ms | 5.1x |
| A3 full sort of 1M rows | 141.8 ms | 533.1 ms | 3.8x |
| A4 fact ⋈ dimension, filter, `GROUP BY` | 25.2 ms | 558.3 ms | 22.2x |
| A6 `count(DISTINCT)` | 19.3 ms | 382.8 ms | 19.8x |
| A6 `row_number() OVER (PARTITION BY ... ORDER BY ...)` | 399.6 ms | 1,514.2 ms | 3.8x |
| A7 `LIKE 'prefix%'` | 13.4 ms | 57.1 ms | 4.3x |
| A7 `LIKE '%infix%'` | 15.9 ms | 72.8 ms | 4.6x |

The aggregates, top-N, DISTINCT and LIKE gained 5% to 15% on the 2026-11-30 pass, with the
SIMD kernels (docs/design.md §9.3.1); the full sort and the window function held. Loading the
2M rows takes 3.6 s against SQLite's 1.1 s.

What got there, each step measured on the same data:

- **Scans fill the block cache.** A scan that did not add the blocks it read
  decompressed every block again on every query: 205 ns per row against 55 ns once the
  blocks were cached. A1 went from 449 to 151 ms on one thread. `ScanCacheBudget` caps
  it; the default has no cap.
- **Parallel aggregates.** An aggregate over filters, projections and hash-join probes
  of one table splits the scan into key ranges at evenly spaced positions of its records,
  on disk and, for rows not merged yet, in the memory segments.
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

## Single-file databases

`ZTSQL_SINGLE_FILE=1` runs every benchmark on a single-file database (docs/design.md §2.7)
instead of a directory. ZoneTree.Sql alone, right after the directory pass of 2026-12-03 on
the same build; SQLite's side does not change with it. Ratio is single file over directory,
above 1 faster; one run each.

| Workload | Directory | Single file | Ratio |
| --- | ---: | ---: | ---: |
| O9 durable autocommit insert, 1 thread | 293 ops/s | 704 ops/s | 2.40 |
| O9 durable autocommit insert, 16 threads | 2,145 ops/s | 3,275 ops/s | 1.53 |
| O1–O3 native point and range reads, 1 thread | | | 0.93–0.96 |
| O4–O6 native autocommit writes | | | 0.96–1.02 |
| O1, 16 threads, native / ADO.NET | 11.5M / 10.7M ops/s | 12.7M / 7.2M ops/s | 1.10 / 0.68 |
| O8 bank transfer, 16 threads | 177,601 ops/s | 144,758 ops/s | 0.82 |
| O10 mixed 95/5, 16 threads | 2,143,591 ops/s | 2,602,215 ops/s | 1.21 |
| O8 TPC-C-like, 16 threads | 41,419 ops/s | 40,370 ops/s | 0.97 |
| L1 open and first point query, 1,000,000 rows | 17.4 ms | 18.1 ms | 0.96 |
| L1 the same after a kill | 250.0 ms | 254.6 ms | 0.98 |
| L3 peak memory, load of 1,000,000 profiles | 810.1 MB | 861.3 MB | 0.94 |
| L3 disk after settling | 101.8 MB | 375.2 MB | 0.27 |
| L4 DELETE of all 1,000,000 rows | 49.5 ms | 35.9 ms | 1.38 |
| A1–A7 analytics, 2M rows | | | 0.83–1.08 |
| TPC-H SF 1, 22 queries | 1,397.4 ms | 1,329.0 ms | 1.05 |
| TPC-H SF 1 load | 30.2 s | 26.4 s | 1.14 |

- **Durable commits are faster:** a sync writes the journal group durably in place and syncs
  the file's own range, where a directory syncs each file it wrote.
- **Disk space is the cost:** the container keeps the space that merges free inside the file
  and gives it back only when its free tail reaches 16 MiB; punching freed extents out of the
  file is opt-in (`SingleFileOptions.PunchThreshold`).
- **The rest is level** within the 10% to 20% that single runs swing: the O1 row through
  ADO.NET at 16 threads measured 9.7M ops/s in a second run (0.91).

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
DOTNET_TieredCompilation=0 dotnet bin/Release/net11.0/ZoneTree.Sql.Benchmarks.dll tpch 1 zonetree-sql-native,sqlite-raw 2
```

Scale factor 1 (6M `lineitem` rows):

| Query | ZoneTree.Sql | SQLite raw | Speedup |
| --- | ---: | ---: | ---: |
| Q1 | 72.8 ms | 2,717.5 ms | 37.3x |
| Q2 | 3.9 ms | 10.4 ms | 2.64x |
| Q3 | 63.4 ms | 380.3 ms | 6.00x |
| Q4 | 23.1 ms | 107.1 ms | 4.64x |
| Q5 | 60.3 ms | 400.1 ms | 6.63x |
| Q6 | 36.3 ms | 258.4 ms | 7.12x |
| Q7 | 69.6 ms | 67,471.8 ms | 970x |
| Q8 | 15.9 ms | 125.6 ms | 7.90x |
| Q9 | 153.5 ms | 1,200.8 ms | 7.82x |
| Q10 | 32.7 ms | 914.0 ms | 28.0x |
| Q11 | 25.0 ms | 101.2 ms | 4.05x |
| Q12 | 55.8 ms | 663.0 ms | 11.9x |
| Q13 | 378.8 ms | 973.3 ms | 2.57x |
| Q14 | 61.9 ms | 3,541.5 ms | 57.3x |
| Q15 | 39.7 ms | 291.4 ms | 7.34x |
| Q16 | 47.7 ms | 79.0 ms | 1.66x |
| Q17 | 7.1 ms | 40.5 ms | 5.71x |
| Q18 | 76.1 ms | 369.1 ms | 4.85x |
| Q19 | 5.1 ms | 20.6 ms | 4.06x |
| Q20 | 20.0 ms | 54.0 ms | 2.70x |
| Q21 | 138.9 ms | 1,097.8 ms | 7.91x |
| Q22 | 10.0 ms | 30.8 ms | 3.07x |
| Total | 1,397.4 ms | 80,848.2 ms | 58x; 10.1x without Q7 |

Against the 2026-11-30 pass the total fell 7% (1,507 to 1,397 ms), led by Q5 (103 to 60 ms),
Q16 (67 to 48 ms), Q6, Q9 and Q18.

Scale factor 10 (60M `lineitem` rows). ZoneTree.Sql's times are the best of 3 runs on the
idle machine. SQLite's come from an earlier run of the same benchmark (its side did not change,
and its Q7 did not run: its nested loops took 70 s at SF 1). A query that takes tens of
milliseconds swings with the cores' clocks: Q2 measured 26 to 34 ms in four runs and 113 to
159 ms in two others, with the same code.

| Query | ZoneTree.Sql | SQLite raw | Speedup |
| --- | ---: | ---: | ---: |
| Q1 | 859.2 ms | 32,954.2 ms | 38.4x |
| Q2 | 32.9 ms | 103.0 ms | 3.1x |
| Q3 | 469.6 ms | 10,956.0 ms | 23.3x |
| Q4 | 223.0 ms | 1,845.0 ms | 8.3x |
| Q5 | 863.5 ms | 7,605.4 ms | 8.8x |
| Q6 | 589.9 ms | 3,902.5 ms | 6.6x |
| Q7 | 587.3 ms | not run | |
| Q8 | 151.5 ms | 1,019,146.8 ms | 6,727x |
| Q9 | 1,470.9 ms | 26,577.3 ms | 18.1x |
| Q10 | 367.9 ms | 23,923.4 ms | 65.0x |
| Q11 | 159.8 ms | 1,306.3 ms | 8.2x |
| Q12 | 682.1 ms | 8,720.0 ms | 12.8x |
| Q13 | 4,691.7 ms | 22,103.4 ms | 4.7x |
| Q14 | 1,051.8 ms | 120,467.8 ms | 115x |
| Q15 | 562.0 ms | 5,051.0 ms | 9.0x |
| Q16 | 528.3 ms | 979.6 ms | 1.9x |
| Q17 | 64.7 ms | 478.5 ms | 7.4x |
| Q18 | 980.7 ms | 5,222.5 ms | 5.3x |
| Q19 | 50.1 ms | 294.2 ms | 5.9x |
| Q20 | 205.4 ms | 1,507.9 ms | 7.3x |
| Q21 | 1,457.2 ms | 13,781.6 ms | 9.5x |
| Q22 | 57.6 ms | 343.5 ms | 6.0x |
| Total without Q7 | 15,519.8 ms | 1,307,269.9 ms | 84x; 19x without Q8 too |

Loading takes 217.0 s against SQLite's 270.0 s, and 30.2 s against 20.1 s at SF 1 (it was
420.9 s and 43.7 s before batched transaction writes, and 275.0 s at SF 10 before tables
this large ingested into the disk segment). SQLite's Q7 joins `nation` twice under an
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
