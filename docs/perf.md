# ZoneTree.Sql performance

On a 20-core machine, ZoneTree.Sql led SQLite in 32 of 33 comparisons
across O1–O7 using the native, ADO.NET and Dapper APIs. The exception was
the native single-transaction bulk insert. ZoneTree.Sql also completed all ten
analytics queries faster, with matching row counts and checksums. SQLite opened
databases faster and used less peak resident memory during the profile load.

The [TPC-H-derived queries](#tpc-h-derived-a5) took **1_161.4 ms at SF1** and
**12_673.7 ms at SF10** across all 22 queries. Only ZoneTree.Sql ran this part
of the suite. The SQLite figures there are historical.

## Machine

The 2026-12-14 run used an Intel Core Ultra 7 265KF (20 cores), 62 GiB RAM,
an NVMe SSD, Linux x64, .NET 11 Release and ZoneTree 2.2.3. Benchmarks ran
one at a time. [Reproduction commands](#reproducing-the-results) are below.

- **Parallelism.** The benchmark allowed eligible queries to use all 20 processors
  by setting `MaxDegreeOfParallelism` to `Environment.ProcessorCount`. The library
  default caps it at 16. Client counts are separate. O1 and O3 include 20 clients
  alongside the standard 1 and 16. The transaction workloads keep their defined
  client counts.
- **Runtime.** Native AOT with server GC ran native and ADO.NET OLTP, transactions,
  DDL, analytics, TPC-H-derived queries, `breakdown` and `bulk`. Dapper, the L1–L3
  driver and the engine floor used Release JIT with server GC and
  `DOTNET_TieredCompilation=0`. L2 measures fresh JIT and Native AOT processes.
  L3 includes a separate workstation GC measurement.
- **SQLite.** The SQL benchmarks use WAL, `synchronous=NORMAL`, a 1 GiB page
  cache limit, up to 1 GiB of memory mapping and in-memory temporary storage.
  O9 explicitly sets `synchronous=FULL` on both engines.
- **Ratios.** Speedup is ZoneTree.Sql throughput divided by SQLite throughput
  or SQLite time divided by ZoneTree.Sql time. A value above 1 favors ZoneTree.Sql.
  The paired runs calculate speedups before rounding the displayed measurements.

## Engine floor (phase 0)

[ZoneTree.Sql.Floor](../benchmarks/ZoneTree.Sql.Floor) measures the MVCC tree
directly, alongside SQLitePCLRaw and Microsoft.Data.Sqlite. It uses 1M rows with
100-byte values, `(storage id, rowid)` composite keys and ZoneTree's shared WAL
without compression. For concurrent reads, time per operation is elapsed time
divided by the total operations across all threads.

| Operation | ZoneTree MVCC | SQLite raw | Microsoft.Data.Sqlite |
| --- | ---: | ---: | ---: |
| Autocommit insert, no index | 1_573.0 ns | 11_649.9 ns | 14_473.0 ns |
| Autocommit insert, 4 secondary indexes | 5_421.3 ns | 62_678.1 ns | — |
| Bulk insert, one transaction, per row | 284.7 ns | 442.9 ns | — |
| Random point read, 1 thread, memory | 1_173.4 ns | 1_044.4 ns | 2_258.6 ns |
| Random point read, 16 threads, memory | 121.1 ns | 451.2 ns | — |
| Point read, new command per call | — | — | 3_518.0 ns |
| Full scan, per row | 61.8 ns disk / 103.2 ns memory | 72.3 ns (step + column) | — |
| `count(*)`, `sum(length(v))`, per row | — | 26.7 ns | — |

## What the engine measurements show

- **Inline key prefix.** The separate `keys` experiment measured random MVCC
  reads at 789.9 ns with `byte[]` keys and 671.1 ns with inline keys. On the plain
  tree the times were 403.9 and 245.8 ns. `StoreKey` keeps the first 15 bytes
  inline so short keys need no separate array. Reusing one read transaction
  brought the `byte[]` MVCC time to 650.0 ns.
- **Writes.** Direct MVCC autocommit throughput was 7.4× that of raw SQLite
  with no index and 11.6× with four indexes. The lead narrowed for
  one large transaction. O7 below also includes SQL execution and three indexes.
- **Scans.** SQLite's bytecode loop computed the aggregate in 26.7 ns per row.
  ZoneTree's MVCC iterator merges segments and checks visibility. The SQL engine
  splits scans into key ranges so several workers can do that work concurrently.

## ZoneTree changes

The SQL layer uses these storage features in the measured workloads.

| Feature | Use in ZoneTree.Sql |
| --- | --- |
| Batched and bounded transaction iterators | `ITransactionIterator.Read` fills a chunk at a time. Bounds stop a range scan at its last key. |
| Key prefixes and positional disk access | `IKeyPrefixProvider` speeds up searches. Disk positions give row estimates and split points for scans. |
| Batched writes and parallel commit preparation | `UpsertMany` and `DeleteMany` share WAL and leaf locks across keys. Large key lists sort before the commit lock. |
| `TryAdd`, range protection and batched rollback | An insert can make its final uniqueness check without a separate read-set entry. |
| Size-tiered bottom segments | Background merges consolidate segments. The planner accounts for all disk segments. |
| Open and recovery | Unchanged databases avoid durable work at close. Recovery builds the mutable segment's B+tree bottom-up. |
| Large transaction ingestion | Once the transaction reaches the ingestion threshold, subsequent keys can go directly into disk storage at commit. |

`DROP TABLE` returns before the background [storage purger](../src/ZoneTree.Sql/Storage/StoragePurger.cs)
deletes the keys. Savepoints use a before-image undo log.

## SQL layer against the floor (phase 2)

### OLTP results

[ZoneTree.Sql.Benchmarks](../benchmarks/ZoneTree.Sql.Benchmarks) loads 1M profiles
with three secondary indexes in one transaction (O7). It checkpoints the database
and warms the read paths before timing them. O1, O2 and O4–O6 use 100K operations
each. O3 reads up to 50 rows per query over about 10K queries.

The first two numeric columns show native throughput in operations per second
(rows per second for O7). The three speedup columns compare the native API with raw
SQLite, ADO.NET with Microsoft.Data.Sqlite, and Dapper on each engine.

| Workload | ZoneTree.Sql native | SQLite raw | Native speedup | ADO.NET speedup | Dapper speedup |
| --- | ---: | ---: | ---: | ---: | ---: |
| O7 bulk insert, one transaction | 454_089 | 489_659 | 0.93× | 1.21× | 2.31× |
| O1 primary key | 1_283_122 | 958_525 | 1.34× | 1.74× | 2.59× |
| O2 unique index | 659_751 | 601_740 | 1.10× | 1.23× | 1.68× |
| O3 index range, `LIMIT 50` | 179_560 | 74_823 | 2.40× | 3.76× | 3.49× |
| O1, 16 clients | 13_027_958 | 2_365_822 | 5.51× | 6.39× | 2.43× |
| O3, 16 clients | 482_544 | 129_918 | 3.71× | 11.04× | 1.51× |
| O1, 20 clients | 13_354_166 | 2_353_500 | 5.67× | 5.29× | 1.68× |
| O3, 20 clients | 1_135_731 | 132_567 | 8.57× | 10.71× | 1.91× |
| O4 autocommit insert, 3 indexes | 261_199 | 15_710 | 16.63× | 17.13× | 14.13× |
| O5 autocommit update, indexed column | 182_058 | 24_220 | 7.52× | 8.57× | 7.61× |
| O6 autocommit delete by primary key | 265_552 | 20_586 | 12.90× | 10.72× | 10.54× |

O7 includes the commit. The subsequent checkpoint took **2_641 ms** for
ZoneTree.Sql and **10 ms** for SQLite in the native run. Short concurrent read
tests are sensitive to scheduling, especially the 16-client O3 result. A single
pass gives limited evidence about scaling between client counts.

### Where the time goes

The `breakdown` mode measures the O3 statement and individual operations
independently on a 1M-row database. The components overlap, so their times and
allocations do not add up to the statement total. Allocation counts cover the
calling thread.

```sql
SELECT id, name, reputation FROM profiles
WHERE country = ? AND status = ? ORDER BY id LIMIT 50;
```

| Operation | Time | Allocated |
| --- | ---: | ---: |
| O3 statement, per query | 14_881 ns | 532 B |
| Walk 50 index entries | 2_795 ns | 5_928 B |
| Create and dispose an iterator | 182 ns | 984 B |
| Seek and advance 50 times on a reused iterator | 1_372 ns | 120 B |
| Fetch 50 hot rows | 968 ns | 380 B |

The [row cache](../src/ZoneTree.Sql/Storage/RowCache.cs) serves repeated point reads
in read-only transactions. Per-bucket commit timestamps and writer counts protect
snapshot visibility. The cache samples its own hit rate and steps aside below 10%.

The standalone `bulk` test measures three fresh O7 loads. The median was
**590_416 rows/s**, with 1_551 ns per row in statements and 142 ns per row at
commit for that trial. This separate test builds another index after the load.
The index builds took 461–479 ms.

## Transactions, durability, startup and DDL (O8–O11, L1–L4)

The `workloads` run used 1M accounts and a base count of 100K operations.
O8 transfers read and update two accounts. The TPC-C-like mix runs 50K
new-order and payment transactions across 16 warehouses. O9 commits 2_000
inserts with one client and 4_000 with 16 clients. O10 mixes point reads with
autocommit updates. O11 increments ten shared counters. Both ZoneTree.Sql
writer modes use the same SQLite baseline.

The checks for account balances, TPC-C-like consistency, counter totals,
crash recovery and row deletion all passed.

| Workload | Clients | ZoneTree.Sql ops/s | SQLite ops/s | Speedup |
| --- | ---: | ---: | ---: | ---: |
| O8 bank transfer | 1 | 123_984 | 32_526 | 3.81× |
| O8 bank transfer | 16 | 171_073 | 55_875 | 3.06× |
| O8 TPC-C-like | 1 | 20_994 | 5_909 | 3.55× |
| O8 TPC-C-like | 16 | 43_195 | 11_018 | 3.92× |
| O9 durable insert | 1 | 400 | 413 | 0.97× |
| O9 durable insert | 16 | 3_274 | 406 | 8.06× |
| O10 reads/writes, 95/5 | 16 | 5_051_296 | 356_033 | 14.19× |
| O10 reads/writes, 50/50 | 16 | 430_731 | 186_704 | 2.31× |
| O11 counters, serialized | 1 | 483_404 | 85_328 | 5.67× |
| O11 counters, serialized | 16 | 323_278 | 138_178 | 2.34× |
| O11 counters, optimistic | 1 | 322_035 | 85_328 | 3.77× |
| O11 counters, optimistic | 16 | 308_935 | 138_178 | 2.24× |

Two results fell below the [throughput targets](plan.md). The single-client
durable insert reached 0.97× against a 1× target. The 50/50 read/write mix
reached 2.31× against a 3× target. At 16 clients, concurrent durable commits
can share syncs and O9 reached 8.06×.

### Startup, memory and storage

The paired L1–L3 run loaded and settled the accounts database before testing
startup. L1 times the open and first point query, excluding close, and reports
the median of five measurements after a warm-up. Crash recovery has a separate
timer after a child process loads 1M rows and kills itself. L2 reports the median
of three new processes, including exit. Its JIT child uses standard tiering.

| Workload | ZoneTree.Sql | SQLite |
| --- | ---: | ---: |
| L1 open and first query, empty | 1.2 ms | 0.1 ms |
| L1 open and first query, 1M rows | 55.3 ms | 0.1 ms |
| L1 open and first query after a kill, 1M rows | 296.6 ms | 0.5 ms |
| L2 new process, JIT | 379.5 ms | 27.5 ms |
| L2 new process, Native AOT | 70.3 ms | 4.2 ms |
| L3 peak RSS, server GC | 937.2 MiB | 270.5 MiB |
| L3 peak RSS, workstation GC | 1_039.8 MiB | — |
| L3 files after load | 300.5 MiB | 194.2 MiB |
| L3 files after settling | 101.8 MiB | 177.9 MiB |

Workload order matters for startup. When O8 transfers and O10 ran on the
accounts database first, ZoneTree.Sql took 17.1 ms to open and read the first
row, 257.2 ms in a new JIT process and 30.7 ms in a new Native AOT process.
Only ZoneTree.Sql ran this sequence.

L3 loads 1M profiles with three secondary indexes in batches of 10K, in a
separate process for each configuration. Peak RSS is Linux `VmHWM` through
settling. It includes resident process pages and excludes the rest of the OS
file cache. File sizes are the sum of file lengths in the database directory.

### DDL

L4 uses tables with 1M rows each. The timer measures how long the statement
takes to return. Background reclamation can continue after `DROP TABLE`.

| Workload | ZoneTree.Sql | SQLite |
| --- | ---: | ---: |
| L4 `CREATE INDEX` | 421.2 ms | 456.6 ms |
| L4 `DELETE` all rows, 3 indexes | 29.5 ms | 31.0 ms |
| L4 `DROP TABLE`, 4 indexes | 0.1 ms | 28.9 ms |

`CREATE INDEX` scans in parallel, sorts entries and writes ordered batches.
`DELETE` without a `WHERE` clause swaps the table's storage. To calculate
`changes()`, the engine counts entries in the narrowest complete index in
parallel at the swap's snapshot.

## Analytics (A1–A7)

The `analytics` workload loads 2M facts and 100K dimension rows through
prepared inserts, then checkpoints. Load and stabilization took **3.5 s** for
ZoneTree.Sql and **1.0 s** for SQLite. Each query gets one warm-up followed by
three timed executions. The table shows the fastest execution. Row counts and
checksums matched across engines.

| Workload | ZoneTree.Sql | SQLite raw | Speedup |
| --- | ---: | ---: | ---: |
| A1 `count`, `sum`, `avg`, `min`, `max` | 6.7 ms | 101.9 ms | 15.10× |
| A2 `GROUP BY`, 10 groups | 7.2 ms | 621.9 ms | 86.22× |
| A2 `GROUP BY`, up to 200K groups | 52.9 ms | 933.3 ms | 17.64× |
| A3 top 100 by a column | 8.0 ms | 51.2 ms | 6.43× |
| A3 full sort of 1M rows | 136.2 ms | 524.6 ms | 3.85× |
| A4 fact and dimension join, filter, `GROUP BY` | 16.9 ms | 554.7 ms | 32.80× |
| A6 `count(DISTINCT)` | 17.6 ms | 385.5 ms | 21.91× |
| A6 `row_number() OVER (PARTITION BY … ORDER BY …)` | 397.7 ms | 1_518.3 ms | 3.82× |
| A7 `LIKE 'prefix%'` | 11.5 ms | 57.2 ms | 4.97× |
| A7 `LIKE '%infix%'` | 13.1 ms | 73.2 ms | 5.60× |

### How the queries run

- **Scans** populate the block cache so repeated queries can reuse decompressed
  blocks. `ScanCacheBudget` controls how much space scans may use.
- **Parallel aggregates** split disk and memory segments into key ranges.
  Each worker reads the statement's snapshot, builds local groups and merges
  them by hash bucket in range order. This keeps the result independent of
  worker scheduling.
- **Sorts** merge stable, sorted runs, breaking ties by range. Top-N queries
  keep only the leading rows from each range.
- **Hash joins** share a hash table across workers. The planner uses record
  estimates to choose the smaller input for the build.
- **Distinct aggregates** can group by the distinct value and the grouping
  columns together, then count the distinct groups.
- **Window functions** group rows by partition key and can sort and process
  independent partitions in parallel.

## Single-file databases

`ZTSQL_SINGLE_FILE=1` stores a database in one file. Both columns use
ZoneTree.Sql. The table shows selected results from one pass per layout.
A ratio above 1 favors a single file, using higher throughput, lower time or
less space as appropriate.

| Workload | Directory | Single file | Ratio |
| --- | ---: | ---: | ---: |
| O7 bulk insert, one transaction (native) | 454_089 ops/s | 456_557 ops/s | 1.01× |
| O1 primary key (native) | 1_283_122 ops/s | 1_362_225 ops/s | 1.06× |
| O2 unique index (native) | 659_751 ops/s | 697_721 ops/s | 1.06× |
| O3 index range, `LIMIT 50` (native) | 179_560 ops/s | 183_045 ops/s | 1.02× |
| O1, 16 clients (native) | 13_027_958 ops/s | 4_187_675 ops/s | 0.32× |
| O3, 16 clients (native) | 482_544 ops/s | 1_273_301 ops/s | 2.64× |
| O1, 20 clients (native) | 13_354_166 ops/s | 15_370_664 ops/s | 1.15× |
| O3, 20 clients (native) | 1_135_731 ops/s | 1_043_264 ops/s | 0.92× |
| O4 autocommit insert, 3 indexes (native) | 261_199 ops/s | 272_041 ops/s | 1.04× |
| O5 autocommit update, indexed column (native) | 182_058 ops/s | 180_557 ops/s | 0.99× |
| O6 autocommit delete by primary key (native) | 265_552 ops/s | 254_321 ops/s | 0.96× |
| O1, 16 clients (ADO.NET) | 11_685_383 ops/s | 12_070_152 ops/s | 1.03× |
| O8 bank transfer (16 clients) | 171_073 ops/s | 179_516 ops/s | 1.05× |
| O8 TPC-C-like (16 clients) | 43_195 ops/s | 43_190 ops/s | 1.00× |
| O9 durable insert (1 client) | 400 ops/s | 1_084 ops/s | 2.71× |
| O9 durable insert (16 clients) | 3_274 ops/s | 4_730 ops/s | 1.44× |
| O10 reads/writes, 95/5 (16 clients) | 5_051_296 ops/s | 1_343_458 ops/s | 0.27× |
| O10 reads/writes, 50/50 (16 clients) | 430_731 ops/s | 443_804 ops/s | 1.03× |
| L1 open and first query, 1M rows | 55.3 ms | 53.3 ms | 1.04× |
| L1 open and first query after a kill, 1M rows | 296.6 ms | 309.6 ms | 0.96× |
| L3 peak RSS, server GC | 937.2 MiB | 870.0 MiB | 1.08× |
| L3 files after settling | 101.8 MiB | 366.8 MiB | 0.28× |
| L4 `CREATE INDEX` | 421.2 ms | 397.4 ms | 1.06× |
| L4 `DELETE` all rows, 3 indexes | 29.5 ms | 26.2 ms | 1.13× |
| A1 `count`, `sum`, `avg`, `min`, `max` | 6.7 ms | 6.1 ms | 1.10× |
| A2 `GROUP BY`, up to 200K groups | 52.9 ms | 66.1 ms | 0.80× |
| A4 fact and dimension join, filter, `GROUP BY` | 16.9 ms | 17.4 ms | 0.97× |
| A6 `count(DISTINCT)` | 17.6 ms | 36.0 ms | 0.49× |
| A6 `row_number() OVER (PARTITION BY … ORDER BY …)` | 397.7 ms | 339.1 ms | 1.17× |
| TPC-H-derived SF1, 22 queries | 1_161.4 ms | 1_150.6 ms | 1.01× |
| SF1 load and stabilization | 26.2 s | 25.8 s | 1.02× |

All 22 SF1 result counts and checksums matched across layouts. Concurrent
read rates and individual query times varied substantially, so the ratios
describe this pass and should be treated cautiously.

The single file retained **366.8 MiB** after settling the profile database,
compared with **101.8 MiB** for the directory. The container reuses space
freed by merges internally. It truncates a free tail once it reaches 16 MiB.
Punching holes in freed extents is opt-in via `SingleFileOptions.PunchThreshold`.

## TPC-H-derived (A5)

The [generator and queries](../benchmarks/ZoneTree.Sql.Benchmarks/Tpch.cs)
use TPC-H cardinalities, distributions and validation parameters. This is a
derived workload without an official TPC-H score. Money uses `REAL`, dates
use `'YYYY-MM-DD'` text and Q15 uses a CTE. The schema includes primary keys
and indexes on `lineitem (l_partkey, l_suppkey)`, `orders (o_custkey)` and
`partsupp (ps_suppkey)`.

ZoneTree.Sql loaded the data, ran `ANALYZE` and checkpointed before timing
queries. SF1 has about 6M `lineitem` rows and SF10 about 60M. Each total sums
the fastest execution of each query before rounding. Row counts and checksums
agreed across repetitions.

| Scale | Load and stabilization | Executions per query | All 22 queries |
| --- | ---: | ---: | ---: |
| SF1 | 26.2 s | 2 | 1_161.4 ms |
| SF10 | 162.3 s | 3 | 12_673.7 ms |

**The SQLite times in this section come from earlier measurements.** The
ratios compare those times with the current ZoneTree.Sql results. SF10 has no
SQLite time for Q7, so the comparison at that scale covers 21 queries.

| Queries compared | ZoneTree.Sql | SQLite raw (historical) | Ratio |
| --- | ---: | ---: | ---: |
| SF1, all 22 | 1_161.4 ms | 80_848.2 ms | 69.6× |
| SF1, excluding Q7 | 1_118.4 ms | 13_376.4 ms | 12.0× |
| SF10, excluding Q7 | 12_351.3 ms | 1_307_269.9 ms | 105.8× |
| SF10, excluding Q7 and Q8 | 12_209.0 ms | 288_123.1 ms | 23.6× |

Q7 at SF1 and Q8 at SF10 account for most of SQLite's time. The additional
rows show how much those two queries affect the overall ratios.

### Per-query times

All times are in milliseconds. Each ratio divides the historical SQLite
time by the ZoneTree.Sql time for the same query and scale.

| Query | SF1 ZoneTree.Sql | SF1 SQLite (historical) | Ratio | SF10 ZoneTree.Sql | SF10 SQLite (historical) | Ratio |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Q1 | 60.4 | 2_717.5 | 44.99× | 714.3 | 32_954.2 | 46.14× |
| Q2 | 3.4 | 10.4 | 3.09× | 24.4 | 103.0 | 4.23× |
| Q3 | 30.2 | 380.3 | 12.61× | 354.6 | 10_956.0 | 30.89× |
| Q4 | 19.4 | 107.1 | 5.51× | 185.4 | 1_845.0 | 9.95× |
| Q5 | 44.4 | 400.1 | 9.01× | 618.9 | 7_605.4 | 12.29× |
| Q6 | 32.0 | 258.4 | 8.07× | 390.9 | 3_902.5 | 9.98× |
| Q7 | 43.0 | 67_471.8 | 1_568.29× | 322.4 | — | — |
| Q8 | 14.9 | 125.6 | 8.41× | 142.3 | 1_019_146.8 | 7_163.49× |
| Q9 | 111.1 | 1_200.8 | 10.81× | 1_312.4 | 26_577.3 | 20.25× |
| Q10 | 30.1 | 914.0 | 30.35× | 339.4 | 23_923.4 | 70.50× |
| Q11 | 16.9 | 101.2 | 6.00× | 165.2 | 1_306.3 | 7.91× |
| Q12 | 45.6 | 663.0 | 14.55× | 528.2 | 8_720.0 | 16.51× |
| Q13 | 428.3 | 973.3 | 2.27× | 4_299.4 | 22_103.4 | 5.14× |
| Q14 | 35.5 | 3_541.5 | 99.88× | 442.0 | 120_467.8 | 272.53× |
| Q15 | 36.9 | 291.4 | 7.91× | 435.8 | 5_051.0 | 11.59× |
| Q16 | 50.2 | 79.0 | 1.57× | 435.6 | 979.6 | 2.25× |
| Q17 | 6.6 | 40.5 | 6.13× | 45.5 | 478.5 | 10.52× |
| Q18 | 55.9 | 369.1 | 6.61× | 586.3 | 5_222.5 | 8.91× |
| Q19 | 5.5 | 20.6 | 3.73× | 41.0 | 294.2 | 7.17× |
| Q20 | 17.4 | 54.0 | 3.10× | 150.8 | 1_507.9 | 10.00× |
| Q21 | 64.2 | 1_097.8 | 17.09× | 1_091.2 | 13_781.6 | 12.63× |
| Q22 | 9.5 | 30.8 | 3.24× | 47.7 | 343.5 | 7.20× |

These are best-case timings. During SF10 Q13 and Q14, available system
memory fell below 600 MiB. Q14 ranged from 442.0 ms to 6_383.6 ms across
its three executions.

### How the planner handles these queries

- **Statistics and join order.** `ANALYZE` stores row counts, distinct
  estimates (HyperLogLog) and NULL counts. For up to ten relations, the planner
  uses dynamic programming to compare left-deep join orders with hash and
  index joins. Probe costs account for parallel workers.
- **Index joins.** A join on a key prefix can look up matching rows directly.
  Unique lookups can use the row cache.
- **Factoring `OR`.** Extracting the join key shared by Q19's branches lets
  the planner use a hash join.
- **Subqueries.** An uncorrelated subquery runs once per execution. Small `IN`
  results can drive index seeks, and `EXISTS` stops at the first row.
- **Parallel builds.** Workers can read hash join inputs and `IN` subqueries
  in parallel and share the resulting table.
- **Reuse.** The session can reuse a disposed statement's plan for the same
  SQL. A correlated subquery can retain a hash table across outer rows when
  its build input is independent of the outer row and the transaction has
  made no writes.
- **Disk segments.** The planner sums row estimates across all segments and
  takes weighted quantiles of their keys for range splits. At SF10 the active
  disk segment was empty and the data occupied three bottom segments.

## Reproducing the results

Run the following blocks in order in the same Bash session from the repository
root on Linux x64. Install the .NET 11 SDK and Native AOT build prerequisites.
Choose a checkout on the disk you want to measure. The benchmarks generate
their own data and **delete the benchmark data directory recursively**. The
setup creates a unique disposable directory for this purpose.

### Prepare and build

The stock TPC-H-derived runner accepts `ZTSQL_DOP`. To apply the same worker
count to the other workloads and add the extra client count to O1 and O3,
these commands adjust a temporary copy of the benchmark driver. The SQL
engine builds directly from the checkout.

```bash
mkdir -p .tmp/perf-bench
work=$(mktemp -d "$PWD/.tmp/perf-bench/run-XXXXXX")
bench="$work/bench"
mkdir "$bench"
cp benchmarks/ZoneTree.Sql.Benchmarks/*.{cs,csproj} "$bench/"
sed -i 's|Include="../../src/|Include="../../../../src/|' "$bench/ZoneTree.Sql.Benchmarks.csproj"
sed -i '0,/if (!SingleFile)/s//options.MaxDegreeOfParallelism = Environment.ProcessorCount;\n    if (!SingleFile)/' \
  "$bench/BenchStorage.cs"
sed -i '/^    connection.Open();/a\    if (connection is ZoneTreeSqlConnection zt) zt.NativeSession.MaxDegreeOfParallelism = Environment.ProcessorCount;' \
  "$bench/AdoEngines.cs"
sed -i 's/DataDirectory = directory,/DataDirectory = directory, MaxDegreeOfParallelism = Environment.ProcessorCount,/' \
  "$bench/Breakdown.cs"
sed -i 's/new\[\] { 16 }/new[] { 16, Environment.ProcessorCount }.Distinct()/' \
  "$bench/Oltp.cs"

dotnet publish "$bench" -c Release -f net11.0 -r linux-x64 \
  -p:PublishAot=true -p:ServerGarbageCollection=true \
  --artifacts-path "$work/aot-art" -o "$work/aot"
dotnet build "$bench" -c Release -f net11.0 \
  --artifacts-path "$work/jit-art" -o "$work/jit"
dotnet publish benchmarks/ZoneTree.Sql.FirstQuery -c Release -r linux-x64 \
  --artifacts-path "$work/first-art" -o "$work/first"
dotnet build benchmarks/ZoneTree.Sql.Floor -c Release -f net11.0 \
  --artifacts-path "$work/floor-art" -o "$work/floor"

export ZTSQL_BENCH_DATA="$work/data"
export ZTSQL_FIRST_QUERY_AOT="$work/first/ZoneTree.Sql.FirstQuery"
export ZTSQL_DOP="$(nproc)"
export DOTNET_TieredCompilation=0
unset ZTSQL_SINGLE_FILE
aot="$work/aot/ZoneTree.Sql.Benchmarks"
jit="$work/jit/ZoneTree.Sql.Benchmarks.dll"
floor="$work/floor/ZoneTree.Sql.Floor.dll"
```

### Run the directory benchmarks

```bash
"$aot" tpch 1 zonetree-sql-native 2
"$aot" analytics 2000000 zonetree-sql-native,sqlite-raw 3
"$aot" tpch 10 zonetree-sql-native 3
"$aot" 1000000 100000 zonetree-sql-native,sqlite-raw
"$aot" 1000000 100000 zonetree-sql-ado,sqlite-ado
dotnet "$jit" 1000000 100000 zonetree-sql-dapper,sqlite-dapper
"$aot" workloads 1000000 100000 o8,o9,o10,o11,l4 zonetree-sql,sqlite
dotnet "$jit" workloads 1000000 100000 l1,l2,l3 zonetree-sql,sqlite
```

For the published totals, the driver also logged each query execution at full
precision with its row count and checksum. The standard single-engine runner
prints the best time for each query rounded to 0.1 ms, so adding its output
can give a slightly different total.

To time SQLite as well for a `tpch` run, change `zonetree-sql-native` to
`zonetree-sql-native,sqlite-raw`. Allow extra time for Q7 and Q8.

### Run the single-file benchmarks

```bash
(
  export ZTSQL_SINGLE_FILE=1
  "$aot" tpch 1 zonetree-sql-native 2
  "$aot" analytics 2000000 zonetree-sql-native 3
  "$aot" 1000000 100000 zonetree-sql-native
  "$aot" 1000000 100000 zonetree-sql-ado
  "$aot" workloads 1000000 100000 o8,o9,o10,o11,l4 zonetree-sql
  dotnet "$jit" workloads 1000000 100000 l1,l3 zonetree-sql
)
```

### Run the diagnostics and startup after transactions

```bash
"$aot" breakdown 1000000 200
"$aot" bulk 1000000 3
dotnet "$floor" 1000000
dotnet "$floor" 1000000 keys
dotnet "$jit" workloads 1000000 100000 o8,o10,l1,l2,l3 zonetree-sql
```
