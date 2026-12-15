# ZoneTree.Sql performance

**ZoneTree.Sql led SQLite in 32 of 33 read and write comparisons** across
the native API, ADO.NET and Dapper. It also finished all ten analytics
queries sooner. On a 20-core machine, the native API served **14.04 million
primary key lookups per second** with 20 clients.

SQLite opened databases faster, used less peak resident memory during
the profile load and led on the native bulk insert.

[Transactions](#concurrent-transactions) · [Analytics](#analytics) · [TPC-H-derived queries](#tpc-h-derived-queries) · [Startup and storage](#startup-and-storage) · [Reproduce the results](#reproducing-the-results)

For tests on Sakila, Northwind and Employees, see [SQL imports](perf-imports.md)
and [query performance](perf-query.md).

## Reads and writes

With three secondary indexes, ZoneTree.Sql committed **272_487 individual
inserts per second** through the native API. SQLite committed 15_779.
With 20 clients reading up to 50 rows per query, ZoneTree.Sql completed
**1_295_740 range queries per second** compared with 126_848 for SQLite.

![ZoneTree.Sql throughput relative to SQLite for 11 workloads across three APIs. Individual inserts were 14.50× to 17.27× faster. SQLite led on the native bulk insert.](images/perf-oltp.svg)

When all one million profiles went into **one transaction**, SQLite loaded 501_384 rows/s
through the native API and ZoneTree.Sql loaded 486_250. ZoneTree.Sql led
on the same bulk load through ADO.NET and Dapper.

<details>
<summary>All 33 comparisons and native throughput</summary>

The first two rates are native operations per second, or rows per second
for the bulk insert. The last three columns compare each API with its
SQLite counterpart. A ratio above 1× favors ZoneTree.Sql.

| Workload | Clients | ZT native/s | SQLite raw/s | Native | ADO.NET | Dapper |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| O1 Primary key lookup | 1 | 1_363_983 | 977_859 | 1.39× | 1.67× | 2.63× |
| O2 Email lookup | 1 | 663_243 | 620_778 | 1.07× | 1.16× | 1.67× |
| O3 Range up to 50 rows | 1 | 186_213 | 74_860 | 2.49× | 3.55× | 3.44× |
| O1 Primary key lookup | 16 | 13_472_731 | 2_355_296 | 5.72× | 4.94× | 2.18× |
| O3 Range up to 50 rows | 16 | 1_317_402 | 123_980 | 10.63× | 9.15× | 2.26× |
| O1 Primary key lookup | 20 | 14_039_028 | 2_396_541 | 5.86× | 4.37× | 1.97× |
| O3 Range up to 50 rows | 20 | 1_295_740 | 126_848 | 10.21× | 10.50× | 2.47× |
| O4 Insert with 3 indexes | 1 | 272_487 | 15_779 | 17.27× | 16.72× | 14.50× |
| O5 Update indexed value | 1 | 185_046 | 24_024 | 7.70× | 9.16× | 7.90× |
| O6 Delete by key | 1 | 280_491 | 20_810 | 13.48× | 12.13× | 10.52× |
| O7 Bulk insert | 1 | 486_250 | 501_384 | 0.97× | 1.34× | 2.33× |

The [profiles benchmark](../benchmarks/ZoneTree.Sql.Benchmarks/Oltp.cs)
uses 1_000_000 profiles with indexes on email, country and status together,
and reputation. O7 includes commit. The following checkpoint took 2_783 ms
for ZoneTree.Sql and 10 ms for SQLite in the native run. Both engines then
warmed their read paths.

O1, O2 and O4–O6 each use 100_000 operations. O3 runs about 10_000 queries
with `LIMIT 50`. O4–O6 commit each change separately. The short concurrent
tests are sensitive to scheduling, especially O3 at 16 clients.

</details>

## Concurrent transactions

With 16 clients and a mix of 95% reads and 5% updates, ZoneTree.Sql
handled **4_069_938 operations per second**, 11.43× SQLite's throughput.
With half reads and half updates, it handled **518_191 operations per
second**, a 2.98× lead.

![At 16 clients ZoneTree.Sql led in all seven transaction workloads, including 2.58× the bank transfer rate and 8.28× the durable insert rate.](images/perf-transactions.svg)

With `synchronous=FULL`, one writer committed 398 inserts/s in
ZoneTree.Sql and 414 in SQLite. With 16 writers, ZoneTree.Sql could share
disk syncs across commits and reached **3_242 inserts/s**. SQLite
reached 391.

<details>
<summary>Transaction rates for one and 16 clients</summary>

| Workload | Clients | ZoneTree.Sql ops/s | SQLite ops/s | Speedup |
| --- | ---: | ---: | ---: | ---: |
| O8 Bank transfer | 1 | 119_464 | 32_055 | 3.73× |
| O8 Bank transfer | 16 | 154_159 | 59_695 | 2.58× |
| O8 Orders and payments | 1 | 20_775 | 5_678 | 3.66× |
| O8 Orders and payments | 16 | 43_321 | 10_019 | 4.32× |
| O9 Durable insert | 1 | 398 | 414 | 0.96× |
| O9 Durable insert | 16 | 3_242 | 391 | 8.28× |
| O10 95% reads, 5% writes | 16 | 4_069_938 | 355_929 | 11.43× |
| O10 50% reads, 50% writes | 16 | 518_191 | 173_792 | 2.98× |
| O11 Counters, serialized | 1 | 478_327 | 79_416 | 6.02× |
| O11 Counters, serialized | 16 | 316_850 | 114_189 | 2.77× |
| O11 Counters, optimistic | 1 | 429_176 | 79_416 | 5.40× |
| O11 Counters, optimistic | 16 | 330_067 | 114_189 | 2.89× |

The [transaction tests](../benchmarks/ZoneTree.Sql.Benchmarks/Workloads.cs)
use 1_000_000 accounts and a base count of 100_000 operations. Each transfer
reads and updates two accounts. The TPC-C-like test runs 50_000 new orders
and payments across 16 warehouses. O9 commits 2_000 inserts with one client
and 4_000 with 16. O10 mixes reads with autocommit updates. O11 increments
ten shared counters using two writer modes against the same SQLite baseline.

The balance, order consistency, counter, crash recovery and deletion checks
passed. See the [project targets](plan.md) for each workload and client count.

</details>

## Analytics

Grouping **2 million rows into ten groups** took **6.7 ms** in ZoneTree.Sql
and **608.7 ms** in SQLite, a **90.92× speedup**. A query that joined
two tables, filtered the rows and summed amounts by region took **15.2 ms**
in ZoneTree.Sql and **558.2 ms** in SQLite.

![ZoneTree.Sql finished all ten analytics queries sooner. Speedups ranged from 3.76× for window functions to 90.92× for grouping into ten groups.](images/perf-analytics.svg)

After one warm-up, we timed each query three times. The chart shows
the fastest execution for each engine. Row counts and checksums
matched on every query. Loading and checkpointing the data took
**3.5 seconds** for ZoneTree.Sql and **1.0 second** for SQLite.

<details>
<summary>All ten query times and the SQL workloads</summary>

| Query | ZoneTree.Sql | SQLite raw | Speedup |
| --- | ---: | ---: | ---: |
| A1 Five aggregates | 6.4 ms | 102.4 ms | 15.88× |
| A2 Group into 10 buckets | 6.7 ms | 608.7 ms | 90.92× |
| A2 Up to 200_000 groups | 47.6 ms | 928.6 ms | 19.51× |
| A3 Top 100 by amount | 7.1 ms | 51.3 ms | 7.21× |
| A3 Sort 1 million rows | 119.6 ms | 523.6 ms | 4.38× |
| A4 Join, filter and group | 15.2 ms | 558.2 ms | 36.82× |
| A6 Count distinct values | 13.0 ms | 384.3 ms | 29.59× |
| A6 Number rows by group | 402.7 ms | 1_512.0 ms | 3.76× |
| A7 Prefix search | 10.2 ms | 57.5 ms | 5.64× |
| A7 Substring search | 12.4 ms | 73.6 ms | 5.94× |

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
Summing the best time for each query gives a **90.1× speedup at SF1**
(about 6 million line items) and **142.4× at SF10** (about 60 million).

| Queries compared | ZoneTree.Sql | SQLite raw | Speedup |
| --- | ---: | ---: | ---: |
| SF1, all 22 | 897.0 ms | 80_848.2 ms | 90.1× |
| SF10, all 22 | 9_225.0 ms | 1_313_263.7 ms | 142.4× |

![TPC-H-derived query times in milliseconds on a logarithmic scale. ZoneTree.Sql led SQLite on all 22 queries at both SF1 and SF10.](images/perf-tpch.svg)

Q7 accounts for 83% of SQLite's time at SF1 and Q8 for 78% at SF10.
Excluding the slowest SQLite query at each scale leaves a **15.6×**
speedup at SF1 and **32.3×** at SF10.

The [workload](../benchmarks/ZoneTree.Sql.Benchmarks/Tpch.cs) uses TPC-H
data distributions and query parameters. These results have no official
TPC-H score.

<details>
<summary>ZoneTree.Sql load times, repetitions and data setup</summary>

| Scale | Load and stabilization | Executions per query | All 22 queries |
| --- | ---: | ---: | ---: |
| SF1 | 26.2 s | 2 | 897.0 ms |
| SF10 | 167.1 s | 3 | 9_225.0 ms |

The driver runs `ANALYZE` and checkpoints before timing. Each total sums
the fastest execution of each query before rounding. Row counts and
checksums matched across repetitions.

Money uses `REAL` and dates use `YYYY-MM-DD` text. Q15 uses a CTE.
The schema includes primary keys and indexes on `lineitem (l_partkey, l_suppkey)`,
`orders (o_custkey)` and `partsupp (ps_suppkey)`.

At SF10, Q14 ranged from 403.0 ms to 426.0 ms across its three executions.

</details>

<details>
<summary>Per-query times and the impact of Q7 and Q8</summary>

| Reduced query set | ZoneTree.Sql | SQLite raw | Speedup |
| --- | ---: | ---: | ---: |
| SF1, excluding Q7 | 857.8 ms | 13_376.4 ms | 15.6× |
| SF10, excluding Q8 | 9_091.8 ms | 294_116.9 ms | 32.3× |
| SF10, excluding Q7 and Q8 | 8_779.1 ms | 288_123.1 ms | 32.8× |

We measured the engines in separate runs using the same queries.
For SF1 Q13, both ZoneTree.Sql totals use the faster of two executions
on a freshly loaded database in each layout. Each execution returned
35 rows with checksum 150_629.
For SF10 Q7, we timed one SQLite execution after loading and checkpointing
the database. Both engines returned four rows with the same checksum.
Times are in milliseconds. Each ratio divides the SQLite time by the
ZoneTree.Sql time at the same scale.

| Query | SF1 ZoneTree.Sql | SF1 SQLite | Ratio | SF10 ZoneTree.Sql | SF10 SQLite | Ratio |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Q1 | 58.5 | 2_717.5 | 46.48× | 681.3 | 32_954.2 | 48.37× |
| Q2 | 3.8 | 10.4 | 2.75× | 21.7 | 103.0 | 4.75× |
| Q3 | 26.8 | 380.3 | 14.19× | 362.0 | 10_956.0 | 30.27× |
| Q4 | 19.1 | 107.1 | 5.60× | 181.7 | 1_845.0 | 10.16× |
| Q5 | 39.6 | 400.1 | 10.11× | 577.8 | 7_605.4 | 13.16× |
| Q6 | 28.2 | 258.4 | 9.16× | 343.8 | 3_902.5 | 11.35× |
| Q7 | 39.2 | 67_471.8 | 1_720.96× | 312.7 | 5_993.8 | 19.17× |
| Q8 | 13.2 | 125.6 | 9.54× | 133.2 | 1_019_146.8 | 7_649.69× |
| Q9 | 110.7 | 1_200.8 | 10.85× | 1_196.4 | 26_577.3 | 22.21× |
| Q10 | 35.4 | 914.0 | 25.79× | 290.0 | 23_923.4 | 82.50× |
| Q11 | 21.4 | 101.2 | 4.74× | 147.1 | 1_306.3 | 8.88× |
| Q12 | 39.0 | 663.0 | 17.01× | 509.3 | 8_720.0 | 17.12× |
| Q13 | 205.8 | 973.3 | 4.73× | 1_458.9 | 22_103.4 | 15.15× |
| Q14 | 31.1 | 3_541.5 | 113.97× | 403.0 | 120_467.8 | 298.91× |
| Q15 | 30.9 | 291.4 | 9.44× | 367.5 | 5_051.0 | 13.74× |
| Q16 | 44.8 | 79.0 | 1.76× | 401.6 | 979.6 | 2.44× |
| Q17 | 6.8 | 40.5 | 5.94× | 49.1 | 478.5 | 9.75× |
| Q18 | 51.8 | 369.1 | 7.12× | 553.2 | 5_222.5 | 9.44× |
| Q19 | 4.9 | 20.6 | 4.20× | 40.5 | 294.2 | 7.26× |
| Q20 | 16.1 | 54.0 | 3.36× | 148.7 | 1_507.9 | 10.14× |
| Q21 | 60.3 | 1_097.8 | 18.21× | 1_001.0 | 13_781.6 | 13.77× |
| Q22 | 9.7 | 30.8 | 3.16× | 44.5 | 343.5 | 7.72× |

</details>

## Startup and storage

SQLite opened the database and returned the first row in **0.1 ms**
after a load of one million accounts. ZoneTree.Sql took **56.1 ms**.
In a separate profile load, ZoneTree.Sql used more peak resident memory
and finished with smaller files once background work completed.

| Profile load | ZoneTree.Sql | SQLite |
| --- | ---: | ---: |
| Peak process memory, server GC | 878.2 MiB | 270.5 MiB |
| Files immediately after load | 299.7 MiB | 194.2 MiB |
| Files after background work | 101.8 MiB | 177.9 MiB |

Peak resident memory excludes much of the operating system's file cache.
The [SQL dump benchmark](perf-imports.md#memory-during-import) measures
total memory including file cache on three different databases.

<details>
<summary>Startup, recovery and memory measurements</summary>

| Workload | ZoneTree.Sql | SQLite |
| --- | ---: | ---: |
| L1 open and first query, empty | 1.0 ms | 0.1 ms |
| L1 open and first query, 1M rows | 56.1 ms | 0.1 ms |
| L1 open and first query after a kill, 1M rows | 295.3 ms | 0.5 ms |
| L2 new process, JIT | 375.4 ms | 28.0 ms |
| L2 new process, Native AOT | 68.3 ms | 4.0 ms |
| L3 peak RSS, server GC | 878.2 MiB | 270.5 MiB |
| L3 peak RSS, workstation GC | 850.4 MiB | — |
| L3 files after load | 299.7 MiB | 194.2 MiB |
| L3 files after settling | 101.8 MiB | 177.9 MiB |

L1 times open and the first point query, excluding close, after loading
the accounts database and waiting for background work. It reports the
median of five trials after warm-up. The recovery test kills a child
process after it loads 1_000_000 rows. L2 reports the median of three new
processes including exit. Its JIT child uses standard tiering.

When account transfers and mixed reads and writes ran first, ZoneTree.Sql
took 17.2 ms to open and read the first row, 252.9 ms in a new JIT process
and 30.5 ms in a new Native AOT process. Only ZoneTree.Sql ran this sequence.

L3 loads 1_000_000 profiles with three secondary indexes in batches of
10_000 in a fresh process for each configuration. Linux `VmHWM` measures
peak RSS through settling. File sizes sum file lengths in the database
directory.

</details>

<details>
<summary>Creating an index, deleting rows and dropping a table</summary>

| Workload | ZoneTree.Sql | SQLite |
| --- | ---: | ---: |
| L4 `CREATE INDEX` | 379.2 ms | 460.7 ms |
| L4 `DELETE` all rows, 3 indexes | 51.1 ms | 29.8 ms |
| L4 `DROP TABLE`, 4 indexes | 0.1 ms | 28.6 ms |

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
| O7 bulk insert, one transaction (native) | 486_250 ops/s | 481_543 ops/s | 0.99× |
| O1 primary key (native) | 1_363_983 ops/s | 1_378_493 ops/s | 1.01× |
| O2 unique index (native) | 663_243 ops/s | 526_655 ops/s | 0.79× |
| O3 index range, `LIMIT 50` (native) | 186_213 ops/s | 190_076 ops/s | 1.02× |
| O1, 16 clients (native) | 13_472_731 ops/s | 13_603_406 ops/s | 1.01× |
| O3, 16 clients (native) | 1_317_402 ops/s | 1_307_908 ops/s | 0.99× |
| O1, 20 clients (native) | 14_039_028 ops/s | 12_302_998 ops/s | 0.88× |
| O3, 20 clients (native) | 1_295_740 ops/s | 1_173_929 ops/s | 0.91× |
| O4 autocommit insert, 3 indexes (native) | 272_487 ops/s | 253_337 ops/s | 0.93× |
| O5 autocommit update, indexed column (native) | 185_046 ops/s | 200_401 ops/s | 1.08× |
| O6 autocommit delete by primary key (native) | 280_491 ops/s | 231_476 ops/s | 0.83× |
| O1, 16 clients (ADO.NET) | 10_973_937 ops/s | 11_862_396 ops/s | 1.08× |
| O8 bank transfer (16 clients) | 154_159 ops/s | 188_607 ops/s | 1.22× |
| O8 TPC-C-like (16 clients) | 43_321 ops/s | 46_131 ops/s | 1.06× |
| O9 durable insert (1 client) | 398 ops/s | 1_078 ops/s | 2.71× |
| O9 durable insert (16 clients) | 3_242 ops/s | 4_680 ops/s | 1.44× |
| O10 reads/writes, 95/5 (16 clients) | 4_069_938 ops/s | 3_229_327 ops/s | 0.79× |
| O10 reads/writes, 50/50 (16 clients) | 518_191 ops/s | 471_075 ops/s | 0.91× |
| L1 open and first query, 1M rows | 56.1 ms | 55.7 ms | 1.01× |
| L1 open and first query after a kill, 1M rows | 295.3 ms | 279.9 ms | 1.06× |
| L3 peak RSS, server GC | 878.2 MiB | 821.2 MiB | 1.07× |
| L3 files after settling | 101.8 MiB | 378.7 MiB | 0.27× |
| L4 `CREATE INDEX` | 379.2 ms | 430.5 ms | 0.88× |
| L4 `DELETE` all rows, 3 indexes | 51.1 ms | 36.7 ms | 1.39× |
| A1 `count`, `sum`, `avg`, `min`, `max` | 6.4 ms | 6.5 ms | 0.98× |
| A2 `GROUP BY`, up to 200K groups | 47.6 ms | 41.9 ms | 1.14× |
| A4 fact and dimension join, filter, `GROUP BY` | 15.2 ms | 14.3 ms | 1.06× |
| A6 `count(DISTINCT)` | 13.0 ms | 19.7 ms | 0.66× |
| A6 `row_number() OVER (PARTITION BY … ORDER BY …)` | 402.7 ms | 370.6 ms | 1.09× |
| TPC-H-derived SF1, 22 queries | 897.0 ms | 877.8 ms | 1.02× |
| SF1 load and stabilization | 26.2 s | 25.3 s | 1.04× |

All 22 SF1 result counts and checksums matched between layouts.
The totals include Q13 at 205.8 ms in a directory and 173.4 ms in a single file.
With Q13 timed in sequence alongside the other 21 queries, the SF1 totals
were 798.2 ms in a directory and 842.9 ms in a single file.

A single file reuses space freed by merges and truncates a free tail
once it reaches 16 MiB. Punching holes in freed extents is opt-in via
`SingleFileOptions.PunchThreshold`.

</details>

## Benchmark details

The reference run on 2026-12-15 used an Intel Core Ultra 7 265KF with
20 cores, 62 GiB RAM, NVMe storage, Linux x64, .NET 11 Release and
ZoneTree 2.2.4. We ran one benchmark at a time. Eligible queries could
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
| O3 statement, per query | 5_018 ns | 476 B |
| Walk 50 index entries | 1_936 ns | 5_872 B |
| Create and dispose an iterator | 180 ns | 984 B |
| Seek and advance 50 times on a reused iterator | 1_303 ns | 64 B |
| Fetch 50 hot rows | 933 ns | 380 B |

The [row cache](../src/ZoneTree.Sql/Storage/RowCache.cs) serves repeated point reads
in read-only transactions. Per-bucket commit timestamps and writer counts protect
snapshot visibility. The cache samples its own hit rate and steps aside below 10%.

The standalone `bulk` test measures three fresh O7 loads. The median was
**587_051 rows/s**, with 1_558 ns per row in statements and 145 ns per row at
commit for that trial. This separate test builds another index after the load.
The index builds took 396–439 ms.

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
| Autocommit insert, no index | 1_554.4 ns | 11_741.2 ns | 14_525.6 ns |
| Autocommit insert, 4 secondary indexes | 5_344.0 ns | 63_214.5 ns | — |
| Bulk insert, one transaction, per row | 295.6 ns | 431.7 ns | — |
| Random point read, 1 thread, memory | 1_227.0 ns | 1_016.5 ns | 1_570.4 ns |
| Random point read, 16 threads, memory | 121.8 ns | 444.2 ns | — |
| Point read, new command per call | — | — | 2_813.0 ns |
| Full scan, per row | 56.1 ns disk / 98.1 ns memory | 67.4 ns (step + column) | — |
| `count(*)`, `sum(length(v))`, per row | — | 25.9 ns | — |

- **Inline key prefix.** The separate `keys` experiment measured random MVCC
  reads at 816.6 ns with `byte[]` keys and 661.4 ns with inline keys. On the plain
  tree the times were 403.0 and 245.6 ns. `StoreKey` keeps the first 15 bytes
  inline so short keys need no separate array. Reusing one read transaction
  brought the `byte[]` MVCC time to 672.3 ns.
- **Writes.** Direct MVCC autocommit throughput was 7.6× that of raw SQLite
  with no index and 11.8× with four indexes. The lead narrowed for
  one large transaction. O7 also includes SQL execution and three indexes.
- **Scans.** SQLite's bytecode loop computed the aggregate in 25.9 ns per row.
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
