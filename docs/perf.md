# ZoneTree.Sql performance

**ZoneTree.Sql led SQLite in 33 of 33 read and write comparisons** across
the native API, ADO.NET and Dapper. It also finished all ten analytics
queries sooner. On a 20-core machine, the native API served **24.09 million
primary key lookups per second** with 20 clients.

SQLite opened databases faster and used less peak resident memory during
the profile load.

[Transactions](#concurrent-transactions) · [Analytics](#analytics) · [TPC-H-derived queries](#tpc-h-derived-queries) · [Startup and storage](#startup-and-storage) · [Reproduce the results](#reproducing-the-results)

For tests on Sakila, Northwind and Employees, see [SQL imports](perf-imports.md)
and [query performance](perf-query.md).

## Reads and writes

With three secondary indexes, ZoneTree.Sql committed **314_238 individual
inserts per second** through the native API. SQLite committed 15_194.
With 20 clients reading up to 50 rows per query, ZoneTree.Sql completed
**27_395_797 range queries per second** compared with 132_101 for SQLite.

![ZoneTree.Sql throughput relative to SQLite for 11 workloads across three APIs. Individual inserts were 14.77× to 21.08× faster.](images/perf-oltp.svg)

When all one million profiles went into **one transaction**, SQLite loaded 479_934 rows/s
through the native API and ZoneTree.Sql loaded 738_184. ZoneTree.Sql led
on the same bulk load through ADO.NET and Dapper.

<details>
<summary>All 33 comparisons and native throughput</summary>

The first two rates are native operations per second, or rows per second
for the bulk insert. The last three columns compare each API with its
SQLite counterpart. A ratio above 1× favors ZoneTree.Sql.

| Workload | Clients | ZT native/s | SQLite raw/s | Native | ADO.NET | Dapper |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| O1 Primary key lookup | 1 | 2_313_187 | 978_649 | 2.36× | 2.71× | 3.71× |
| O2 Email lookup | 1 | 1_957_851 | 621_999 | 3.15× | 2.70× | 2.95× |
| O3 Range up to 50 rows | 1 | 2_794_217 | 75_217 | 37.15× | 32.13× | 7.85× |
| O1 Primary key lookup | 16 | 19_365_255 | 2_343_545 | 8.26× | 6.73× | 2.68× |
| O3 Range up to 50 rows | 16 | 23_503_800 | 127_047 | 185.00× | 124.85× | 5.38× |
| O1 Primary key lookup | 20 | 24_094_121 | 2_371_641 | 10.16× | 5.18× | 2.19× |
| O3 Range up to 50 rows | 20 | 27_395_797 | 132_101 | 207.39× | 146.53× | 5.30× |
| O4 Insert with 3 indexes | 1 | 314_238 | 15_194 | 20.68× | 21.08× | 14.77× |
| O5 Update indexed value | 1 | 252_278 | 24_461 | 10.31× | 12.08× | 9.37× |
| O6 Delete by key | 1 | 272_514 | 20_855 | 13.07× | 15.51× | 11.83× |
| O7 Bulk insert | 1 | 738_184 | 479_934 | 1.54× | 2.03× | 3.31× |

The [profiles benchmark](../benchmarks/ZoneTree.Sql.Benchmarks/Oltp.cs)
uses 1_000_000 profiles with indexes on email, country and status together,
and reputation. O7 includes commit. The following checkpoint took 1_636 ms
for ZoneTree.Sql and 9 ms for SQLite in the native run. Both engines then
warmed their read paths.

O1, O2 and O4–O6 each use 100_000 operations, and O3 runs 100_000 queries
with `LIMIT 50`. With 16 and 20 clients, each client runs all 100_000 point
reads or queries. O4–O6 commit each change separately.

</details>

## Concurrent transactions

With 16 clients and a mix of 95% reads and 5% updates, ZoneTree.Sql
handled **3_121_127 operations per second**, 8.56× SQLite's throughput.
With half reads and half updates, it handled **557_087 operations per
second**, a 3.43× lead.

![At 16 clients ZoneTree.Sql led in all seven transaction workloads, including 1.95× the bank transfer rate and 8.05× the durable insert rate.](images/perf-transactions.svg)

With `synchronous=FULL`, one writer committed 384 inserts/s in
ZoneTree.Sql and 417 in SQLite. With 16 writers, ZoneTree.Sql could share
disk syncs across commits and reached **3_237 inserts/s**. SQLite
reached 402.

<details>
<summary>Transaction rates for one and 16 clients</summary>

| Workload | Clients | ZoneTree.Sql ops/s | SQLite ops/s | Speedup |
| --- | ---: | ---: | ---: | ---: |
| O8 Bank transfer | 1 | 144_934 | 36_504 | 3.97× |
| O8 Bank transfer | 16 | 115_605 | 59_211 | 1.95× |
| O8 Orders and payments | 1 | 21_943 | 6_124 | 3.58× |
| O8 Orders and payments | 16 | 30_155 | 11_033 | 2.73× |
| O9 Durable insert | 1 | 384 | 417 | 0.92× |
| O9 Durable insert | 16 | 3_237 | 402 | 8.05× |
| O10 95% reads, 5% writes | 16 | 3_121_127 | 364_467 | 8.56× |
| O10 50% reads, 50% writes | 16 | 557_087 | 162_279 | 3.43× |
| O11 Counters, serialized | 1 | 513_186 | 85_826 | 5.98× |
| O11 Counters, serialized | 16 | 330_481 | 137_863 | 2.40× |
| O11 Counters, optimistic | 1 | 474_010 | 85_826 | 5.52× |
| O11 Counters, optimistic | 16 | 278_500 | 137_863 | 2.02× |

The [transaction tests](../benchmarks/ZoneTree.Sql.Benchmarks/Workloads.cs)
use 1_000_000 accounts and a base count of 100_000 operations. Each transfer
reads and updates two accounts. The TPC-C-like test runs 50_000 new orders
and payments across 16 warehouses. O9 commits 2_000 inserts with one client
and 4_000 with 16. O10 mixes reads with autocommit updates, 100_000 per
client. O11 increments ten shared counters using two writer modes against
the same SQLite baseline.

The balance, order consistency, counter, crash recovery and deletion checks
passed. See the [project targets](plan.md) for each workload and client count.

</details>

## Analytics

Grouping **2 million rows into ten groups** took **6.8 ms** in ZoneTree.Sql
and **629.9 ms** in SQLite, an **93.17× speedup**. A query that joined
two tables, filtered the rows and summed amounts by region took **15.0 ms**
in ZoneTree.Sql and **564.7 ms** in SQLite.

![ZoneTree.Sql finished all ten analytics queries sooner. Speedups ranged from 3.90× for window functions to 93.17× for grouping into ten groups.](images/perf-analytics.svg)

After one warm-up, we timed each query three times. The chart shows
the fastest execution for each engine. Row counts and checksums matched
between the two ZoneTree.Sql layouts. Loading and checkpointing the data took
**3.3 seconds** for ZoneTree.Sql and **1.0 second** for SQLite.

<details>
<summary>All ten query times and the SQL workloads</summary>

| Query | ZoneTree.Sql | SQLite raw | Speedup |
| --- | ---: | ---: | ---: |
| A1 Five aggregates | 6.1 ms | 102.6 ms | 16.88× |
| A2 Group into 10 buckets | 6.8 ms | 629.9 ms | 93.17× |
| A2 Up to 200_000 groups | 32.9 ms | 947.7 ms | 28.82× |
| A3 Top 100 by amount | 6.9 ms | 51.2 ms | 7.42× |
| A3 Sort 1 million rows | 100.0 ms | 522.4 ms | 5.22× |
| A4 Join, filter and group | 15.0 ms | 564.7 ms | 37.71× |
| A6 Count distinct values | 10.8 ms | 384.6 ms | 35.45× |
| A6 Number rows by group | 394.5 ms | 1_538.4 ms | 3.90× |
| A7 Prefix search | 7.2 ms | 57.7 ms | 8.02× |
| A7 Substring search | 9.5 ms | 73.5 ms | 7.72× |

The [analytics suite](../benchmarks/ZoneTree.Sql.Benchmarks/Analytics.cs)
loads 2_000_000 fact rows and 100_000 dimension rows with prepared inserts.
A1 computes `count`, `sum`, `avg`, `min` and `max` in one scan. A3 sorts
by amount. A6 uses `count(DISTINCT)` and `row_number() OVER (PARTITION BY … ORDER BY …)`.
A7 compares `LIKE 'qu%'` with `LIKE '%zap%'` in separate queries.

The table rounds times to one decimal place. Dividing the times shown here
can give a slightly different result.

</details>

## TPC-H-derived queries

**ZoneTree.Sql led SQLite on all 22 queries at both scale factors.**
Summing the best time for each query gives a **115.1× speedup at SF1**
(about 6 million line items) and **208.0× at SF10** (about 60 million).

| Queries compared | ZoneTree.Sql | SQLite raw | Speedup |
| --- | ---: | ---: | ---: |
| SF1, all 22 | 709.7 ms | 81_667.3 ms | 115.1× |
| SF10, all 22 | 6_313.8 ms | 1_313_263.7 ms | 208.0× |

![TPC-H-derived query times in milliseconds on a logarithmic scale. ZoneTree.Sql led SQLite on all 22 queries at both SF1 and SF10.](images/perf-tpch.svg)

Q7 accounts for 83% of SQLite's time at SF1 and Q8 for 78% at SF10.
Excluding the slowest SQLite query at each scale leaves an **20.2×**
speedup at SF1 and **47.5×** at SF10.

The [workload](../benchmarks/ZoneTree.Sql.Benchmarks/Tpch.cs) uses TPC-H
data distributions and query parameters. These results have no official
TPC-H score.

<details>
<summary>ZoneTree.Sql load times, repetitions and data setup</summary>

| Scale | Load and stabilization | Executions per query | All 22 queries |
| --- | ---: | ---: | ---: |
| SF1 | 25.8 s | 2 | 709.7 ms |
| SF10 | 141.9 s | 3 | 6_313.8 ms |

The driver runs `ANALYZE` and checkpoints before timing. Each total sums
the fastest execution of each query before rounding. Row counts and
checksums matched across repetitions.

Money uses `REAL` and dates use `YYYY-MM-DD` text. Q15 uses a CTE.
The schema includes primary keys and indexes on `lineitem (l_partkey, l_suppkey)`,
`orders (o_custkey)` and `partsupp (ps_suppkey)`.

At SF10, Q14 ranged from 305.3 ms to 313.5 ms across its three executions.

</details>

<details>
<summary>Per-query times and the impact of Q7 and Q8</summary>

| Reduced query set | ZoneTree.Sql | SQLite raw | Speedup |
| --- | ---: | ---: | ---: |
| SF1, excluding Q7 | 670.5 ms | 13_567.4 ms | 20.2× |
| SF10, excluding Q8 | 6_188.8 ms | 294_116.9 ms | 47.5× |
| SF10, excluding Q7 and Q8 | 5_912.5 ms | 288_123.1 ms | 48.7× |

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
| Q1 | 52.8 | 2_794.1 | 52.88× | 479.5 | 32_954.2 | 68.72× |
| Q2 | 2.9 | 10.1 | 3.49× | 13.4 | 103.0 | 7.71× |
| Q3 | 25.6 | 384.8 | 15.03× | 249.5 | 10_956.0 | 43.91× |
| Q4 | 13.4 | 109.0 | 8.16× | 118.2 | 1_845.0 | 15.61× |
| Q5 | 67.6 | 404.0 | 5.98× | 488.1 | 7_605.4 | 15.58× |
| Q6 | 28.6 | 265.2 | 9.26× | 261.5 | 3_902.5 | 14.92× |
| Q7 | 39.2 | 68_099.9 | 1_737.54× | 276.3 | 5_993.8 | 21.69× |
| Q8 | 13.9 | 125.1 | 8.99× | 125.0 | 1_019_146.8 | 8_150.44× |
| Q9 | 107.0 | 1_212.8 | 11.34× | 1_220.0 | 26_577.3 | 21.78× |
| Q10 | 27.0 | 920.5 | 34.05× | 229.7 | 23_923.4 | 104.14× |
| Q11 | 16.1 | 101.2 | 6.28× | 134.4 | 1_306.3 | 9.72× |
| Q12 | 39.6 | 661.3 | 16.69× | 387.3 | 8_720.0 | 22.51× |
| Q13 | 60.0 | 995.8 | 16.61× | 292.3 | 22_103.4 | 75.62× |
| Q14 | 31.8 | 3_591.4 | 112.81× | 305.3 | 120_467.8 | 394.63× |
| Q15 | 30.1 | 297.7 | 9.90× | 287.6 | 5_051.0 | 17.56× |
| Q16 | 36.2 | 80.6 | 2.23× | 321.3 | 979.6 | 3.05× |
| Q17 | 3.8 | 40.4 | 10.57× | 26.5 | 478.5 | 18.06× |
| Q18 | 33.9 | 368.7 | 10.88× | 299.5 | 5_222.5 | 17.44× |
| Q19 | 5.2 | 21.5 | 4.13× | 35.7 | 294.2 | 8.24× |
| Q20 | 13.5 | 54.4 | 4.04× | 121.2 | 1_507.9 | 12.44× |
| Q21 | 52.4 | 1_097.3 | 20.95× | 605.2 | 13_781.6 | 22.77× |
| Q22 | 9.1 | 31.3 | 3.44× | 36.2 | 343.5 | 9.48× |

</details>

## Startup and storage

SQLite opened the database and returned the first row in **0.1 ms**
after a load of one million accounts. ZoneTree.Sql took **54.1 ms**.
In a separate profile load, ZoneTree.Sql used more peak resident memory
and finished with smaller files once background work completed.

| Profile load | ZoneTree.Sql | SQLite |
| --- | ---: | ---: |
| Peak process memory, server GC | 830.4 MiB | 271.1 MiB |
| Files immediately after load | 298.1 MiB | 194.2 MiB |
| Files after background work | 99.7 MiB | 177.9 MiB |

Peak resident memory excludes much of the operating system's file cache.
The [SQL dump benchmark](perf-imports.md#memory-during-import) measures
total memory including file cache on three different databases.

<details>
<summary>Startup, recovery and memory measurements</summary>

| Workload | ZoneTree.Sql | SQLite |
| --- | ---: | ---: |
| L1 open and first query, empty | 0.5 ms | 0.1 ms |
| L1 open and first query, 1M rows | 54.1 ms | 0.1 ms |
| L1 open and first query after a kill, 1M rows | 286.6 ms | 0.5 ms |
| L2 new process, JIT | 374.1 ms | 27.7 ms |
| L2 new process, Native AOT | 68.9 ms | 4.2 ms |
| L3 peak RSS, server GC | 830.4 MiB | 271.1 MiB |
| L3 peak RSS, workstation GC | 1_014.4 MiB | — |
| L3 files after load | 298.1 MiB | 194.2 MiB |
| L3 files after settling | 99.7 MiB | 177.9 MiB |

L1 times open and the first point query, excluding close, after loading
the accounts database and waiting for background work. It reports the
median of five trials after warm-up. The recovery test kills a child
process after it loads 1_000_000 rows. L2 reports the median of three new
processes including exit. Its JIT child uses standard tiering.

When account transfers and mixed reads and writes ran first, ZoneTree.Sql
took 18.8 ms to open and read the first row, 266.0 ms in a new JIT process
and 32.8 ms in a new Native AOT process. Only ZoneTree.Sql ran this sequence.

L3 loads 1_000_000 profiles with three secondary indexes in batches of
10_000 in a fresh process for each configuration. Linux `VmHWM` measures
peak RSS through settling. File sizes sum file lengths in the database
directory.

</details>

<details>
<summary>Creating an index, deleting rows and dropping a table</summary>

| Workload | ZoneTree.Sql | SQLite |
| --- | ---: | ---: |
| L4 `CREATE INDEX` | 404.2 ms | 455.6 ms |
| L4 `DELETE` all rows, 3 indexes | 27.1 ms | 31.0 ms |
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
| O7 bulk insert, one transaction (native) | 738_184 ops/s | 785_776 ops/s | 1.06× |
| O1 primary key (native) | 2_313_187 ops/s | 2_336_995 ops/s | 1.01× |
| O2 unique index (native) | 1_957_851 ops/s | 1_977_109 ops/s | 1.01× |
| O3 index range, `LIMIT 50` (native) | 2_794_217 ops/s | 2_778_102 ops/s | 0.99× |
| O1, 16 clients (native) | 19_365_255 ops/s | 12_852_293 ops/s | 0.66× |
| O3, 16 clients (native) | 23_503_800 ops/s | 21_504_018 ops/s | 0.91× |
| O1, 20 clients (native) | 24_094_121 ops/s | 25_259_446 ops/s | 1.05× |
| O3, 20 clients (native) | 27_395_797 ops/s | 26_395_985 ops/s | 0.96× |
| O4 autocommit insert, 3 indexes (native) | 314_238 ops/s | 268_116 ops/s | 0.85× |
| O5 autocommit update, indexed column (native) | 252_278 ops/s | 201_874 ops/s | 0.80× |
| O6 autocommit delete by primary key (native) | 272_514 ops/s | 321_810 ops/s | 1.18× |
| O1, 16 clients (ADO.NET) | 16_082_034 ops/s | 6_949_325 ops/s | 0.43× |
| O8 bank transfer (16 clients) | 115_605 ops/s | 143_745 ops/s | 1.24× |
| O8 TPC-C-like (16 clients) | 30_155 ops/s | 32_198 ops/s | 1.07× |
| O9 durable insert (1 client) | 384 ops/s | 1_050 ops/s | 2.73× |
| O9 durable insert (16 clients) | 3_237 ops/s | 4_799 ops/s | 1.48× |
| O10 reads/writes, 95/5 (16 clients) | 3_121_127 ops/s | 3_399_825 ops/s | 1.09× |
| O10 reads/writes, 50/50 (16 clients) | 557_087 ops/s | 499_641 ops/s | 0.90× |
| L1 open and first query, 1M rows | 54.1 ms | 57.6 ms | 0.94× |
| L1 open and first query after a kill, 1M rows | 286.6 ms | 300.6 ms | 0.95× |
| L3 peak RSS, server GC | 830.4 MiB | 895.1 MiB | 0.93× |
| L3 files after settling | 99.7 MiB | 378.0 MiB | 0.26× |
| L4 `CREATE INDEX` | 404.2 ms | 528.4 ms | 0.76× |
| L4 `DELETE` all rows, 3 indexes | 27.1 ms | 31.8 ms | 0.85× |
| A1 `count`, `sum`, `avg`, `min`, `max` | 6.1 ms | 6.5 ms | 0.94× |
| A2 `GROUP BY`, up to 200K groups | 32.9 ms | 28.0 ms | 1.18× |
| A4 fact and dimension join, filter, `GROUP BY` | 15.0 ms | 14.4 ms | 1.04× |
| A6 `count(DISTINCT)` | 10.8 ms | 11.6 ms | 0.93× |
| A6 `row_number() OVER (PARTITION BY … ORDER BY …)` | 394.5 ms | 372.9 ms | 1.06× |
| TPC-H-derived SF1, 22 queries | 709.7 ms | 682.1 ms | 1.04× |
| SF1 load and stabilization | 25.8 s | 22.6 s | 1.14× |

All 22 SF1 result counts and checksums matched between layouts.
The totals include Q13 at 60.0 ms in a directory and 29.7 ms in a single file.
With Q13 timed in sequence alongside the other 21 queries, the SF1 totals
were 681.5 ms in a directory and 682.5 ms in a single file.

A single file reuses space freed by merges and truncates a free tail
once it reaches 16 MiB. Punching holes in freed extents is opt-in via
`SingleFileOptions.PunchThreshold`.

</details>

## Benchmark details

The reference run on 2026-12-19 used an Intel Core Ultra 7 265KF with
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
| O3 statement, per query | 332 ns | 32 B |
| Walk 50 index entries | 2_149 ns | 5_888 B |
| Create and dispose an iterator | 201 ns | 1_056 B |
| Seek and advance 50 times on a reused iterator | 1_256 ns | 0 B |
| Fetch 50 hot rows | 975 ns | 380 B |

The [row cache](../src/ZoneTree.Sql/Storage/RowCache.cs) serves repeated point reads
in read-only transactions. Per-bucket commit timestamps and writer counts protect
snapshot visibility. The cache samples its own hit rate and steps aside below 10%.

The standalone `bulk` test measures three fresh O7 loads. The median was
**843_522 rows/s**, with 1_044 ns per row in statements and 141 ns per row at
commit for that trial. This separate test builds another index after the load.
The index builds took 222–439 ms.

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
| Autocommit insert, no index | 1_529.0 ns | 11_621.2 ns | 14_392.0 ns |
| Autocommit insert, 4 secondary indexes | 4_896.4 ns | 63_559.5 ns | — |
| Bulk insert, one transaction, per row | 288.8 ns | 442.8 ns | — |
| Random point read, 1 thread, memory | 1_185.5 ns | 1_012.9 ns | 1_586.6 ns |
| Random point read, 16 threads, memory | 127.3 ns | 454.1 ns | — |
| Point read, new command per call | — | — | 2_802.4 ns |
| Full scan, per row | 52.8 ns disk / 65.2 ns memory | 67.1 ns (step + column) | — |
| `count(*)`, `sum(length(v))`, per row | — | 26.0 ns | — |

- **Inline key prefix.** The separate `keys` experiment measured random MVCC
  reads at 787.4 ns with `byte[]` keys and 620.2 ns with inline keys. On the plain
  tree the times were 391.1 and 234.3 ns. `StoreKey` keeps the first 15 bytes
  inline so short keys need no separate array. Reusing one read transaction
  brought the `byte[]` MVCC time to 640.6 ns.
- **Writes.** Direct MVCC autocommit throughput was 7.6× that of raw SQLite
  with no index and 13.0× with four indexes. The lead narrowed for
  one large transaction. O7 also includes SQL execution and three indexes.
- **Scans.** SQLite's bytecode loop computed the aggregate in 26.0 ns per row.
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

Run this command from the repository root on the reference machine.
It measures **ZoneTree.Sql only**, reuses the [SQLite measurements](../benchmarks/reference/README.md)
and updates this report, [the query report](perf-query.md), the README and all ten charts.

```bash
python3 scripts/refresh-perf.py
```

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

The report setting enables full-precision logs, uses all available processors
and adds the host's processor count to the O1 and O3 client counts.

```bash
mkdir -p .tmp/perf-bench
work=$(mktemp -d "$PWD/.tmp/perf-bench/run-XXXXXX")
bench="$PWD/benchmarks/ZoneTree.Sql.Benchmarks"
export ZTSQL_REPORT=1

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
