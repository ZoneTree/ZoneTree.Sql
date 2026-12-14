# ZoneTree.Sql performance

**ZoneTree.Sql led SQLite in 32 of 33 read and write comparisons** across
the native API, ADO.NET and Dapper. It also finished all ten analytics
queries sooner. On a 20-core machine, the native API served **13.35 million
primary key lookups per second** with 20 clients.

SQLite opened databases faster, used less peak resident memory during
the profile load and led on the native bulk insert.

[Transactions](#concurrent-transactions) · [Analytics](#analytics) · [TPC-H-derived queries](#tpc-h-derived-queries) · [Startup and storage](#startup-and-storage) · [Reproduce the results](#reproducing-the-results)

For tests on Sakila, Northwind and Employees, see [SQL imports](perf-imports.md)
and [query performance](perf-query.md).

## Reads and writes

With three secondary indexes, ZoneTree.Sql committed **261_199 individual
inserts per second** through the native API. SQLite committed 15_710.
With 20 clients reading up to 50 rows per query, ZoneTree.Sql completed
**1_135_731 range queries per second** compared with 132_567 for SQLite.

![ZoneTree.Sql throughput relative to SQLite for 11 workloads across three APIs. Individual inserts were 14.13× to 17.13× faster. SQLite led on the native bulk insert.](images/perf-oltp.svg)

When all one million profiles went into **one transaction**, SQLite loaded 489_659 rows/s
through the native API and ZoneTree.Sql loaded 454_089. ZoneTree.Sql led
on the same bulk load through ADO.NET and Dapper.

<details>
<summary>All 33 comparisons and native throughput</summary>

The first two rates are native operations per second, or rows per second
for the bulk insert. The last three columns compare each API with its
SQLite counterpart. A ratio above 1× favors ZoneTree.Sql.

| Workload | Clients | ZT native/s | SQLite raw/s | Native | ADO.NET | Dapper |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| O1 Primary key lookup | 1 | 1_283_122 | 958_525 | 1.34× | 1.74× | 2.59× |
| O2 Email lookup | 1 | 659_751 | 601_740 | 1.10× | 1.23× | 1.68× |
| O3 Range up to 50 rows | 1 | 179_560 | 74_823 | 2.40× | 3.76× | 3.49× |
| O1 Primary key lookup | 16 | 13_027_958 | 2_365_822 | 5.51× | 6.39× | 2.43× |
| O3 Range up to 50 rows | 16 | 482_544 | 129_918 | 3.71× | 11.04× | 1.51× |
| O1 Primary key lookup | 20 | 13_354_166 | 2_353_500 | 5.67× | 5.29× | 1.68× |
| O3 Range up to 50 rows | 20 | 1_135_731 | 132_567 | 8.57× | 10.71× | 1.91× |
| O4 Insert with 3 indexes | 1 | 261_199 | 15_710 | 16.63× | 17.13× | 14.13× |
| O5 Update indexed value | 1 | 182_058 | 24_220 | 7.52× | 8.57× | 7.61× |
| O6 Delete by key | 1 | 265_552 | 20_586 | 12.90× | 10.72× | 10.54× |
| O7 Bulk insert | 1 | 454_089 | 489_659 | 0.93× | 1.21× | 2.31× |

The [profiles benchmark](../benchmarks/ZoneTree.Sql.Benchmarks/Oltp.cs)
uses 1_000_000 profiles with indexes on email, country and status together,
and reputation. O7 includes commit. The following checkpoint took 2_641 ms
for ZoneTree.Sql and 10 ms for SQLite in the native run. Both engines then
warmed their read paths.

O1, O2 and O4–O6 each use 100_000 operations. O3 runs about 10_000 queries
with `LIMIT 50`. O4–O6 commit each change separately. The short concurrent
tests are sensitive to scheduling, especially O3 at 16 clients.

</details>

## Concurrent transactions

With 16 clients and a mix of 95% reads and 5% updates, ZoneTree.Sql
handled **5_051_296 operations per second**, 14.19× SQLite's throughput.
With half reads and half updates, it handled **430_731 operations per
second**, a 2.31× lead.

![At 16 clients ZoneTree.Sql led in all seven transaction workloads, including 3.06× the bank transfer rate and 8.06× the durable insert rate.](images/perf-transactions.svg)

With `synchronous=FULL`, SQLite had a small lead for one writer at
413 inserts/s versus 400. With 16 writers, ZoneTree.Sql could share
disk syncs across commits and reached **3_274 inserts/s**. SQLite
reached 406.

<details>
<summary>Transaction rates for one and 16 clients</summary>

| Workload | Clients | ZoneTree.Sql ops/s | SQLite ops/s | Speedup |
| --- | ---: | ---: | ---: | ---: |
| O8 Bank transfer | 1 | 123_984 | 32_526 | 3.81× |
| O8 Bank transfer | 16 | 171_073 | 55_875 | 3.06× |
| O8 Orders and payments | 1 | 20_994 | 5_909 | 3.55× |
| O8 Orders and payments | 16 | 43_195 | 11_018 | 3.92× |
| O9 Durable insert | 1 | 400 | 413 | 0.97× |
| O9 Durable insert | 16 | 3_274 | 406 | 8.06× |
| O10 95% reads, 5% writes | 16 | 5_051_296 | 356_033 | 14.19× |
| O10 50% reads, 50% writes | 16 | 430_731 | 186_704 | 2.31× |
| O11 Counters, serialized | 1 | 483_404 | 85_328 | 5.67× |
| O11 Counters, serialized | 16 | 323_278 | 138_178 | 2.34× |
| O11 Counters, optimistic | 1 | 322_035 | 85_328 | 3.77× |
| O11 Counters, optimistic | 16 | 308_935 | 138_178 | 2.24× |

The [transaction tests](../benchmarks/ZoneTree.Sql.Benchmarks/Workloads.cs)
use 1_000_000 accounts and a base count of 100_000 operations. Each transfer
reads and updates two accounts. The TPC-C-like test runs 50_000 new orders
and payments across 16 warehouses. O9 commits 2_000 inserts with one client
and 4_000 with 16. O10 mixes reads with autocommit updates. O11 increments
ten shared counters using two writer modes against the same SQLite baseline.

The balance, order consistency, counter, crash recovery and deletion checks
passed. Two results missed the [project targets](plan.md). The single-client
durable insert reached 0.97× against a 1× target, and the 50/50 mix reached
2.31× against a 3× target.

</details>

## Analytics

Grouping **2 million rows into ten groups** took **7.2 ms** in ZoneTree.Sql
and **621.9 ms** in SQLite, an **86.22× speedup**. A query that joined
two tables, filtered the rows and summed amounts by region took **16.9 ms**
in ZoneTree.Sql and **554.7 ms** in SQLite.

![ZoneTree.Sql finished all ten analytics queries sooner. Speedups ranged from 3.82× for window functions to 86.22× for grouping into ten groups.](images/perf-analytics.svg)

After one warm-up, we timed each query three times. The chart shows
the fastest execution for each engine. Row counts and checksums
matched on every query. Loading and checkpointing the data took
**3.5 seconds** for ZoneTree.Sql and **1.0 second** for SQLite.

<details>
<summary>All ten query times and the SQL workloads</summary>

| Query | ZoneTree.Sql | SQLite raw | Speedup |
| --- | ---: | ---: | ---: |
| A1 Five aggregates | 6.7 ms | 101.9 ms | 15.10× |
| A2 Group into 10 buckets | 7.2 ms | 621.9 ms | 86.22× |
| A2 Up to 200_000 groups | 52.9 ms | 933.3 ms | 17.64× |
| A3 Top 100 by amount | 8.0 ms | 51.2 ms | 6.43× |
| A3 Sort 1 million rows | 136.2 ms | 524.6 ms | 3.85× |
| A4 Join, filter and group | 16.9 ms | 554.7 ms | 32.80× |
| A6 Count distinct values | 17.6 ms | 385.5 ms | 21.91× |
| A6 Number rows by group | 397.7 ms | 1_518.3 ms | 3.82× |
| A7 Prefix search | 11.5 ms | 57.2 ms | 4.97× |
| A7 Substring search | 13.1 ms | 73.2 ms | 5.60× |

The [analytics suite](../benchmarks/ZoneTree.Sql.Benchmarks/Analytics.cs)
loads 2_000_000 fact rows and 100_000 dimension rows with prepared inserts.
A1 computes `count`, `sum`, `avg`, `min` and `max` in one scan. A3 sorts
by amount. A6 uses `count(DISTINCT)` and `row_number() OVER (PARTITION BY … ORDER BY …)`.
A7 compares `LIKE 'qu%'` with `LIKE '%zap%'` in separate queries.

The driver calculates speedups from unrounded times. Dividing the times
shown here can give a slightly different result.

</details>

## TPC-H-derived queries

**ZoneTree.Sql led SQLite on all 22 queries at both scale factors.**
Summing the best time for each query gives an **89.0× speedup at SF1**
(about 6 million line items) and **103.6× at SF10** (about 60 million).

| Queries compared | ZoneTree.Sql | SQLite raw | Speedup |
| --- | ---: | ---: | ---: |
| SF1, all 22 | 908.0 ms | 80_848.2 ms | 89.0× |
| SF10, all 22 | 12_673.7 ms | 1_313_263.7 ms | 103.6× |

![TPC-H-derived query times in milliseconds on a logarithmic scale. ZoneTree.Sql led SQLite on all 22 queries at both SF1 and SF10.](images/perf-tpch.svg)

Q7 accounts for 83% of SQLite's time at SF1 and Q8 for 78% at SF10.
Excluding the slowest SQLite query at each scale leaves a **15.5×**
speedup at SF1 and **23.5×** at SF10.

The [workload](../benchmarks/ZoneTree.Sql.Benchmarks/Tpch.cs) uses TPC-H
data distributions and query parameters. These results have no official
TPC-H score.

<details>
<summary>ZoneTree.Sql load times, repetitions and data setup</summary>

| Scale | Load and stabilization | Executions per query | All 22 queries |
| --- | ---: | ---: | ---: |
| SF1 | 26.2 s | 2 | 908.0 ms |
| SF10 | 162.3 s | 3 | 12_673.7 ms |

The driver runs `ANALYZE` and checkpoints before timing. Each total sums
the fastest execution of each query before rounding. Row counts and
checksums matched across repetitions.

Money uses `REAL` and dates use `YYYY-MM-DD` text. Q15 uses a CTE.
The schema includes primary keys and indexes on `lineitem (l_partkey, l_suppkey)`,
`orders (o_custkey)` and `partsupp (ps_suppkey)`.

Available system memory fell below 600 MiB during Q13 and Q14 at SF10.
Q14 ranged from 442.0 ms to 6_383.6 ms over its three executions.

</details>

<details>
<summary>Per-query times and the impact of Q7 and Q8</summary>

| Reduced query set | ZoneTree.Sql | SQLite raw | Speedup |
| --- | ---: | ---: | ---: |
| SF1, excluding Q7 | 865.0 ms | 13_376.4 ms | 15.5× |
| SF10, excluding Q8 | 12_531.4 ms | 294_116.9 ms | 23.5× |
| SF10, excluding Q7 and Q8 | 12_209.0 ms | 288_123.1 ms | 23.6× |

We measured the engines in separate runs using the same queries.
We timed ZoneTree.Sql SF1 Q13 separately in both storage layouts after
pruning unused columns from the left join. Each execution returned
35 rows with checksum 150_629.
For SF10 Q7, we timed one SQLite execution after loading and checkpointing
the database. Both engines returned four rows with the same checksum.
Times are in milliseconds. Each ratio divides the SQLite time by the
ZoneTree.Sql time at the same scale.

| Query | SF1 ZoneTree.Sql | SF1 SQLite | Ratio | SF10 ZoneTree.Sql | SF10 SQLite | Ratio |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Q1 | 60.4 | 2_717.5 | 44.99× | 714.3 | 32_954.2 | 46.14× |
| Q2 | 3.4 | 10.4 | 3.09× | 24.4 | 103.0 | 4.23× |
| Q3 | 30.2 | 380.3 | 12.61× | 354.6 | 10_956.0 | 30.89× |
| Q4 | 19.4 | 107.1 | 5.51× | 185.4 | 1_845.0 | 9.95× |
| Q5 | 44.4 | 400.1 | 9.01× | 618.9 | 7_605.4 | 12.29× |
| Q6 | 32.0 | 258.4 | 8.07× | 390.9 | 3_902.5 | 9.98× |
| Q7 | 43.0 | 67_471.8 | 1_568.29× | 322.4 | 5_993.8 | 18.59× |
| Q8 | 14.9 | 125.6 | 8.41× | 142.3 | 1_019_146.8 | 7_163.49× |
| Q9 | 111.1 | 1_200.8 | 10.81× | 1_312.4 | 26_577.3 | 20.25× |
| Q10 | 30.1 | 914.0 | 30.35× | 339.4 | 23_923.4 | 70.50× |
| Q11 | 16.9 | 101.2 | 6.00× | 165.2 | 1_306.3 | 7.91× |
| Q12 | 45.6 | 663.0 | 14.55× | 528.2 | 8_720.0 | 16.51× |
| Q13 | 174.9 | 973.3 | 5.56× | 4_299.4 | 22_103.4 | 5.14× |
| Q14 | 35.5 | 3_541.5 | 99.88× | 442.0 | 120_467.8 | 272.53× |
| Q15 | 36.9 | 291.4 | 7.91× | 435.8 | 5_051.0 | 11.59× |
| Q16 | 50.2 | 79.0 | 1.57× | 435.6 | 979.6 | 2.25× |
| Q17 | 6.6 | 40.5 | 6.13× | 45.5 | 478.5 | 10.52× |
| Q18 | 55.9 | 369.1 | 6.61× | 586.3 | 5_222.5 | 8.91× |
| Q19 | 5.5 | 20.6 | 3.73× | 41.0 | 294.2 | 7.17× |
| Q20 | 17.4 | 54.0 | 3.10× | 150.8 | 1_507.9 | 10.00× |
| Q21 | 64.2 | 1_097.8 | 17.09× | 1_091.2 | 13_781.6 | 12.63× |
| Q22 | 9.5 | 30.8 | 3.24× | 47.7 | 343.5 | 7.20× |

</details>

## Startup and storage

SQLite opened the database and returned the first row in **0.1 ms**
after a load of one million accounts. ZoneTree.Sql took **55.3 ms**.
In a separate profile load, ZoneTree.Sql used more peak resident memory
and finished with smaller files once background work completed.

| Profile load | ZoneTree.Sql | SQLite |
| --- | ---: | ---: |
| Peak process memory, server GC | 937.2 MiB | 270.5 MiB |
| Files immediately after load | 300.5 MiB | 194.2 MiB |
| Files after background work | 101.8 MiB | 177.9 MiB |

Peak resident memory excludes much of the operating system's file cache.
The [SQL dump benchmark](perf-imports.md#memory-during-import) measures
total memory including file cache on three different databases.

<details>
<summary>Startup, recovery and memory measurements</summary>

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

L1 times open and the first point query, excluding close, after loading
the accounts database and waiting for background work. It reports the
median of five trials after warm-up. The recovery test kills a child
process after it loads 1_000_000 rows. L2 reports the median of three new
processes including exit. Its JIT child uses standard tiering.

When account transfers and mixed reads and writes ran first, ZoneTree.Sql
took 17.1 ms to open and read the first row, 257.2 ms in a new JIT process
and 30.7 ms in a new Native AOT process. Only ZoneTree.Sql ran this sequence.

L3 loads 1_000_000 profiles with three secondary indexes in batches of
10_000 in a fresh process for each configuration. Linux `VmHWM` measures
peak RSS through settling. File sizes sum file lengths in the database
directory.

</details>

<details>
<summary>Creating an index, deleting rows and dropping a table</summary>

| Workload | ZoneTree.Sql | SQLite |
| --- | ---: | ---: |
| L4 `CREATE INDEX` | 421.2 ms | 456.6 ms |
| L4 `DELETE` all rows, 3 indexes | 29.5 ms | 31.0 ms |
| L4 `DROP TABLE`, 4 indexes | 0.1 ms | 28.9 ms |

Each table held 1_000_000 rows. These times measure how long each
statement took to return. After `DROP TABLE`, a [background worker](../src/ZoneTree.Sql/Storage/StoragePurger.cs)
can continue reclaiming space.

</details>

<details>
<summary>Single file and directory layouts</summary>

Both columns use ZoneTree.Sql. A ratio above 1× favors the single file
for throughput, elapsed time or space. These figures come from one pass
per layout. Concurrent read rates varied substantially.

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
| TPC-H-derived SF1, 22 queries | 908.0 ms | 925.3 ms | 0.98× |
| SF1 load and stabilization | 26.2 s | 25.8 s | 1.02× |

All 22 SF1 result counts and checksums matched between layouts.
The totals include Q13 at 174.9 ms in a directory and 123.4 ms in a single file.
A single file reuses space freed by merges and truncates a free tail
once it reaches 16 MiB. Punching holes in freed extents is opt-in via
`SingleFileOptions.PunchThreshold`.

</details>

## Benchmark details

The reference run on 2026-12-14 used an Intel Core Ultra 7 265KF with
20 cores, 62 GiB RAM, NVMe storage, Linux x64, .NET 11 Release and
ZoneTree 2.2.3. We ran one benchmark at a time. Eligible queries could
use **all 20 processors**. The library default caps parallelism at 16.
Client counts describe simultaneous requests and are independent of
the query worker limit.

<details>
<summary>Runtime settings and comparison rules</summary>

The native and ADO.NET runs, transactions, schema changes, analytics,
TPC-H-derived queries, `breakdown` and `bulk` used Release Native AOT
with server GC. Dapper, the L1–L3 driver and the storage tests used
Release JIT with server GC and `DOTNET_TieredCompilation=0`. L2 measured
new JIT and Native AOT processes. L3 also measured workstation GC.

The SQL tests use WAL and `synchronous=NORMAL` except for the durable
insert test, which sets `synchronous=FULL` on both engines. SQLite uses
a 1 GiB page cache limit, up to 1 GiB of memory mapping and in-memory
temporary storage.

We compared the native API with raw SQLite, ADO.NET with Microsoft.Data.Sqlite
and Dapper on each engine. Ratios divide ZoneTree.Sql throughput by SQLite
throughput, or SQLite time by ZoneTree.Sql time, before rounding.

</details>

<details>
<summary>Range query costs and the standalone bulk load</summary>

The `breakdown` mode measures the O3 statement and individual operations
independently on a million-row database. The components overlap, so their times and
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

</details>

<details>
<summary>Direct storage measurements</summary>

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

- **Inline key prefix.** The separate `keys` experiment measured random MVCC
  reads at 789.9 ns with `byte[]` keys and 671.1 ns with inline keys. On the plain
  tree the times were 403.9 and 245.8 ns. `StoreKey` keeps the first 15 bytes
  inline so short keys need no separate array. Reusing one read transaction
  brought the `byte[]` MVCC time to 650.0 ns.
- **Writes.** Direct MVCC autocommit throughput was 7.4× that of raw SQLite
  with no index and 11.6× with four indexes. The lead narrowed for
  one large transaction. O7 also includes SQL execution and three indexes.
- **Scans.** SQLite's bytecode loop computed the aggregate in 26.7 ns per row.
  ZoneTree's MVCC iterator merges segments and checks visibility. The SQL engine
  splits scans into key ranges so several workers can do that work concurrently.

</details>

<details>
<summary>Storage features used by the SQL engine</summary>

| Feature | Use in ZoneTree.Sql |
| --- | --- |
| Batched and bounded transaction iterators | `ITransactionIterator.Read` fills a chunk at a time. Bounds stop a range scan at its last key. |
| Key prefixes and positional disk access | `IKeyPrefixProvider` speeds up searches. Disk positions give row estimates and split points for scans. |
| Batched writes and parallel commit preparation | `UpsertMany` and `DeleteMany` share WAL and leaf locks across keys. Large key lists sort before the commit lock. |
| `TryAdd`, range protection and batched rollback | An insert can make its final uniqueness check without a separate read-set entry. |
| Size-tiered bottom segments | Background merges consolidate segments. The planner accounts for all disk segments. |
| Open and recovery | Unchanged databases avoid durable work at close. Recovery builds the mutable segment's B+tree bottom-up. |
| Large transaction ingestion | Once the transaction reaches the ingestion threshold, subsequent keys can go directly into disk storage at commit. |

</details>

## Reproducing the results

**Refresh the four SVG charts** from the tables on this page with Python
3.10+ from the repository root. This command only reads the published
numbers and writes the images in `docs/images/`.

```bash
python3 scripts/perf_charts.py
```

<details>
<summary>Build and run the complete benchmark suite on Linux x64</summary>

Run the following blocks in order in the same Bash session from the repository
root on Linux x64. Install the .NET 11 SDK and Native AOT build prerequisites.
Choose a checkout on the disk you want to measure. The benchmarks generate
their own data and **delete the benchmark data directory recursively**. The
setup creates a unique disposable directory for this purpose.

**Prepare and build**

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

**Run the directory benchmarks**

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

To reproduce the separate SF1 Q13 timings, run only query 13 in each layout.

```bash
"$aot" tpch 1 zonetree-sql-native 2 13
ZTSQL_SINGLE_FILE=1 "$aot" tpch 1 zonetree-sql-native 2 13
```

To time SQLite as well for a `tpch` run, change `zonetree-sql-native` to
`zonetree-sql-native,sqlite-raw`. Allow extra time for Q7 and Q8.

**Run the single-file benchmarks**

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

**Run the diagnostics and startup after transactions**

```bash
"$aot" breakdown 1000000 200
"$aot" bulk 1000000 3
dotnet "$floor" 1000000
dotnet "$floor" 1000000 keys
dotnet "$jit" workloads 1000000 100000 o8,o10,l1,l2,l3 zonetree-sql
```

</details>
