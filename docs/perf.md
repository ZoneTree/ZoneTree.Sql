# ZoneTree.Sql performance

Measurements and the facts that shaped the design. Every number names its benchmark,
so it can be rerun.

## Machine

Intel Core Ultra 7 265KF (20 cores), 62 GB RAM, NVMe SSD, Linux, .NET 10, server GC,
`DOTNET_TieredCompilation=0`. The numbers below were measured on .NET 10; the benchmark
projects now target .NET 11, so later runs use it.

The OLTP, workload, analytics and TPC-H scale factor 1 tables below come from one pass on an
idle machine on 2026-11-30, against ZoneTree's perf-backlog branch (e722215) and
ZoneTree.Sql 069d135, with benchmark data on the NVMe disk. The CPU boosts and throttles
(intel_pstate, performance governor, turbo on; P-cores up to 5.4 GHz, E-cores up to 4.6 GHz),
so a query that takes tens of milliseconds can swing with the clocks of the cores it lands
on; tables report the best of several runs.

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
tree; `-p:ZoneTreeSource=package` once a ZoneTree release has them).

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
| O7 bulk insert, one transaction | 0.98x | 1.27x | 2.21x |
| O1 point select by primary key | 1.43x | 1.86x | 2.78x |
| O2 point select by unique index | 1.13x | 1.32x | 1.56x |
| O3 index range, `LIMIT 50` | 2.24x | 3.26x | 3.18x |
| O1, 16 threads | 4.94x | 4.75x | 3.23x |
| O3, 16 threads | 8.32x | 5.97x | 2.56x |
| O4 autocommit insert, 3 indexes | 21.38x | 22.37x | 19.72x |
| O5 autocommit update of an indexed column | 12.99x | 13.32x | 12.33x |
| O6 autocommit delete by primary key | 20.24x | 18.65x | 19.02x |

On the final build (ingest in place, which a 1M-row load does not reach), O7 natively
measured 0.94x (400K against 427K rows/s) and the checkpoint after it 2.36 s.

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
every row. All checks passed. The table is from the first idle pass; the L1 row after a kill
and the L4 rows are from later runs on the code with bottom-up recovery and ingest, the
DELETE row from a run on the parallel count.

| Workload | ZoneTree.Sql | SQLite | ZoneTree.Sql better by |
| --- | ---: | ---: | ---: |
| O8 bank transfer (read 2, update 2), 1 thread | 113,968 ops/s | 19,935 ops/s | 5.72x |
| O8 bank transfer (read 2, update 2), 16 threads | 211,982 ops/s | 44,651 ops/s | 4.75x |
| O10 mixed 95/5 reads/writes, 16 threads | 2,869,004 ops/s | 341,260 ops/s | 8.41x |
| O10 mixed 50/50 reads/writes, 16 threads | 494,815 ops/s | 157,869 ops/s | 3.13x |
| L1 open and first point query, empty | 0.7 ms | 0.1 ms | 0.08x |
| L1 open and first point query, 1,000,000 rows | 27.2 ms | 0.1 ms | 0.00x |
| L2 new process: open, one point query, exit (JIT) | 280.9 ms | 29.0 ms | 0.10x |
| L2 new process: open, one point query, exit (NativeAOT) | 33.0 ms | 4.0 ms | 0.12x |
| O8 TPC-C-like new-order/payment, 1 thread | 19,988 ops/s | 3,678 ops/s | 5.43x |
| O8 TPC-C-like new-order/payment, 16 threads | 57,522 ops/s | 9,924 ops/s | 5.80x |
| O9 durable autocommit insert (synchronous=FULL), 1 thread | 282 ops/s | 272 ops/s | 1.04x |
| O9 durable autocommit insert (synchronous=FULL), 16 threads | 2,304 ops/s | 269 ops/s | 8.58x |
| O11 hot-row counters (10 rows), 1 thread | 485,296 ops/s | 50,863 ops/s | 9.54x |
| O11 hot-row counters (10 rows), 16 threads | 302,424 ops/s | 97,238 ops/s | 3.11x |
| O11 hot-row counters (10 rows), 1 thread, optimistic | 429,285 ops/s | 50,863 ops/s | 8.44x |
| O11 hot-row counters (10 rows), 16 threads, optimistic | 317,364 ops/s | 97,238 ops/s | 3.26x |
| L1 open and first point query after a kill, 1,000,000 rows | 409.7 ms | 0.5 ms | 0.00x |
| L3 peak memory, load of 1,000,000 profiles | 909.2 MB | 266.5 MB | 0.29x |
| L3 disk after load of 1,000,000 profiles | 283.4 MB | 194.2 MB | 0.69x |
| L3 disk after settling | 101.8 MB | 177.9 MB | 1.75x |
| L3 peak memory, load of 1,000,000 profiles, workstation GC | 851.5 MB | - |  |
| L4 CREATE INDEX on 1,000,000 rows | 400.5 ms | 511.2 ms | 1.28x |
| L4 DELETE of all 1,000,000 rows, 3 indexes | 53.5 ms | 34.1 ms | 0.64x |
| L4 DROP TABLE of 1,000,000 rows, 4 indexes | 2.9 ms | 32.6 ms | 11.25x |

- **Every throughput target of the plan is met**: O8 ≥ 3x at 16 threads and ≥ 1.2x at 1,
  O9 ≥ 1x at 1 thread (it waits for one sync, as SQLite does) and ≥ 3x at 16 (concurrent
  commits share syncs), O10 ≥ 3x, O11 ≥ 1x.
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
| A1 `count`, `sum`, `avg`, `min`, `max` | 9.7 ms | 104.6 ms | 10.8x |
| A2 `GROUP BY`, 10 groups | 10.1 ms | 684.8 ms | 68.1x |
| A2 `GROUP BY`, 200K groups | 47.9 ms | 953.0 ms | 19.9x |
| A3 top 100 by a column | 11.4 ms | 51.2 ms | 4.5x |
| A3 full sort of 1M rows | 142.1 ms | 542.7 ms | 3.8x |
| A4 fact ⋈ dimension, filter, `GROUP BY` | 26.6 ms | 576.9 ms | 21.7x |
| A6 `count(DISTINCT)` | 22.1 ms | 384.9 ms | 17.4x |
| A6 `row_number() OVER (PARTITION BY ... ORDER BY ...)` | 402.9 ms | 1,538.5 ms | 3.8x |
| A7 `LIKE 'prefix%'` | 15.4 ms | 57.9 ms | 3.8x |
| A7 `LIKE '%infix%'` | 16.9 ms | 73.2 ms | 4.3x |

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
| Q1 | 76.1 ms | 2,922.4 ms | 38.4x |
| Q2 | 4.6 ms | 10.1 ms | 2.20x |
| Q3 | 65.4 ms | 394.7 ms | 6.04x |
| Q4 | 22.4 ms | 108.9 ms | 4.86x |
| Q5 | 103.2 ms | 425.8 ms | 4.13x |
| Q6 | 45.5 ms | 268.2 ms | 5.89x |
| Q7 | 68.9 ms | 71,117.6 ms | 1,032x |
| Q8 | 16.1 ms | 131.1 ms | 8.14x |
| Q9 | 175.8 ms | 1,246.3 ms | 7.09x |
| Q10 | 31.9 ms | 952.3 ms | 29.9x |
| Q11 | 23.8 ms | 105.4 ms | 4.43x |
| Q12 | 54.4 ms | 679.6 ms | 12.5x |
| Q13 | 383.8 ms | 1,026.2 ms | 2.67x |
| Q14 | 64.8 ms | 3,714.0 ms | 57.3x |
| Q15 | 44.6 ms | 303.5 ms | 6.80x |
| Q16 | 66.5 ms | 83.1 ms | 1.25x |
| Q17 | 7.3 ms | 41.7 ms | 5.71x |
| Q18 | 84.3 ms | 374.7 ms | 4.44x |
| Q19 | 6.2 ms | 22.6 ms | 3.65x |
| Q20 | 19.1 ms | 55.9 ms | 2.93x |
| Q21 | 132.9 ms | 1,127.0 ms | 8.48x |
| Q22 | 9.8 ms | 32.1 ms | 3.28x |
| Total | 1,507.4 ms | 85,143.2 ms | 56x; 9.8x without Q7 |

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

Loading takes 217.0 s against SQLite's 270.0 s, and 32.7 s against 21.6 s at SF 1 (it was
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
