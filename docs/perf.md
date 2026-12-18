# ZoneTree.Sql performance

**ZoneTree.Sql led SQLite in 33 of 33 read and write comparisons** across
the native API, ADO.NET and Dapper. It also finished all ten analytics
queries sooner. On a 20-core machine, the native API served **18.30 million
primary key lookups per second** with 20 clients.

SQLite opened databases faster and used less peak resident memory during
the profile load.

[Transactions](#concurrent-transactions) · [Analytics](#analytics) · [TPC-H-derived queries](#tpc-h-derived-queries) · [Startup and storage](#startup-and-storage) · [Reproduce the results](#reproducing-the-results)

For tests on Sakila, Northwind and Employees, see [SQL imports](perf-imports.md)
and [query performance](perf-query.md).

## Reads and writes

With three secondary indexes, ZoneTree.Sql committed **265_152 individual
inserts per second** through the native API. SQLite committed 15_194.
With 20 clients reading up to 50 rows per query, ZoneTree.Sql completed
**14_744_913 range queries per second** compared with 132_101 for SQLite.

![ZoneTree.Sql throughput relative to SQLite for 11 workloads across three APIs. Individual inserts were 15.76× to 17.45× faster.](images/perf-oltp.svg)

When all one million profiles went into **one transaction**, SQLite loaded 479_934 rows/s
through the native API and ZoneTree.Sql loaded 739_284. ZoneTree.Sql led
on the same bulk load through ADO.NET and Dapper.

<details>
<summary>All 33 comparisons and native throughput</summary>

The first two rates are native operations per second, or rows per second
for the bulk insert. The last three columns compare each API with its
SQLite counterpart. A ratio above 1× favors ZoneTree.Sql.

| Workload | Clients | ZT native/s | SQLite raw/s | Native | ADO.NET | Dapper |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| O1 Primary key lookup | 1 | 2_424_049 | 978_649 | 2.48× | 2.37× | 3.60× |
| O2 Email lookup | 1 | 1_937_628 | 621_999 | 3.12× | 2.05× | 3.11× |
| O3 Range up to 50 rows | 1 | 2_729_779 | 75_217 | 36.29× | 33.81× | 7.86× |
| O1 Primary key lookup | 16 | 23_158_334 | 2_343_545 | 9.88× | 7.68× | 2.51× |
| O3 Range up to 50 rows | 16 | 13_379_716 | 127_047 | 105.31× | 63.56× | 3.20× |
| O1 Primary key lookup | 20 | 18_303_620 | 2_371_641 | 7.72× | 2.19× | 2.84× |
| O3 Range up to 50 rows | 20 | 14_744_913 | 132_101 | 111.62× | 96.60× | 4.37× |
| O4 Insert with 3 indexes | 1 | 265_152 | 15_194 | 17.45× | 17.12× | 15.76× |
| O5 Update indexed value | 1 | 242_812 | 24_461 | 9.93× | 11.04× | 9.44× |
| O6 Delete by key | 1 | 279_044 | 20_855 | 13.38× | 15.13× | 11.70× |
| O7 Bulk insert | 1 | 739_284 | 479_934 | 1.54× | 1.99× | 3.26× |

The [profiles benchmark](../benchmarks/ZoneTree.Sql.Benchmarks/Oltp.cs)
uses 1_000_000 profiles with indexes on email, country and status together,
and reputation. O7 includes commit. The following checkpoint took 1_869 ms
for ZoneTree.Sql and 9 ms for SQLite in the native run. Both engines then
warmed their read paths.

O1, O2 and O4–O6 each use 100_000 operations. O3 runs about 10_000 queries
with `LIMIT 50`. O4–O6 commit each change separately. The short concurrent
tests are sensitive to scheduling, especially O3 at 16 clients.

</details>

## Concurrent transactions

With 16 clients and a mix of 95% reads and 5% updates, ZoneTree.Sql
handled **4_060_551 operations per second**, 11.14× SQLite's throughput.
With half reads and half updates, it handled **603_056 operations per
second**, a 3.72× lead.

![At 16 clients ZoneTree.Sql led in all seven transaction workloads, including 2.59× the bank transfer rate and 8.06× the durable insert rate.](images/perf-transactions.svg)

With `synchronous=FULL`, one writer committed 400 inserts/s in
ZoneTree.Sql and 417 in SQLite. With 16 writers, ZoneTree.Sql could share
disk syncs across commits and reached **3_239 inserts/s**. SQLite
reached 402.

<details>
<summary>Transaction rates for one and 16 clients</summary>

| Workload | Clients | ZoneTree.Sql ops/s | SQLite ops/s | Speedup |
| --- | ---: | ---: | ---: | ---: |
| O8 Bank transfer | 1 | 140_564 | 36_504 | 3.85× |
| O8 Bank transfer | 16 | 153_371 | 59_211 | 2.59× |
| O8 Orders and payments | 1 | 22_745 | 6_124 | 3.71× |
| O8 Orders and payments | 16 | 38_978 | 11_033 | 3.53× |
| O9 Durable insert | 1 | 400 | 417 | 0.96× |
| O9 Durable insert | 16 | 3_239 | 402 | 8.06× |
| O10 95% reads, 5% writes | 16 | 4_060_551 | 364_467 | 11.14× |
| O10 50% reads, 50% writes | 16 | 603_056 | 162_279 | 3.72× |
| O11 Counters, serialized | 1 | 597_073 | 85_826 | 6.96× |
| O11 Counters, serialized | 16 | 349_680 | 137_863 | 2.54× |
| O11 Counters, optimistic | 1 | 603_630 | 85_826 | 7.03× |
| O11 Counters, optimistic | 16 | 328_712 | 137_863 | 2.38× |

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

Grouping **2 million rows into ten groups** took **7.1 ms** in ZoneTree.Sql
and **629.9 ms** in SQLite, an **88.68× speedup**. A query that joined
two tables, filtered the rows and summed amounts by region took **14.5 ms**
in ZoneTree.Sql and **564.7 ms** in SQLite.

![ZoneTree.Sql finished all ten analytics queries sooner. Speedups ranged from 3.83× for window functions to 88.68× for grouping into ten groups.](images/perf-analytics.svg)

After one warm-up, we timed each query three times. The chart shows
the fastest execution for each engine. Row counts and checksums matched
between the two ZoneTree.Sql layouts. Loading and checkpointing the data took
**3.4 seconds** for ZoneTree.Sql and **1.0 second** for SQLite.

<details>
<summary>All ten query times and the SQL workloads</summary>

| Query | ZoneTree.Sql | SQLite raw | Speedup |
| --- | ---: | ---: | ---: |
| A1 Five aggregates | 6.7 ms | 102.6 ms | 15.21× |
| A2 Group into 10 buckets | 7.1 ms | 629.9 ms | 88.68× |
| A2 Up to 200_000 groups | 32.6 ms | 947.7 ms | 29.11× |
| A3 Top 100 by amount | 7.1 ms | 51.2 ms | 7.17× |
| A3 Sort 1 million rows | 107.4 ms | 522.4 ms | 4.86× |
| A4 Join, filter and group | 14.5 ms | 564.7 ms | 38.85× |
| A6 Count distinct values | 13.9 ms | 384.6 ms | 27.75× |
| A6 Number rows by group | 401.7 ms | 1_538.4 ms | 3.83× |
| A7 Prefix search | 9.4 ms | 57.7 ms | 6.12× |
| A7 Substring search | 11.5 ms | 73.5 ms | 6.40× |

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
Summing the best time for each query gives a **111.9× speedup at SF1**
(about 6 million line items) and **150.8× at SF10** (about 60 million).

| Queries compared | ZoneTree.Sql | SQLite raw | Speedup |
| --- | ---: | ---: | ---: |
| SF1, all 22 | 730.1 ms | 81_667.3 ms | 111.9× |
| SF10, all 22 | 8_710.6 ms | 1_313_263.7 ms | 150.8× |

![TPC-H-derived query times in milliseconds on a logarithmic scale. ZoneTree.Sql led SQLite on all 22 queries at both SF1 and SF10.](images/perf-tpch.svg)

Q7 accounts for 83% of SQLite's time at SF1 and Q8 for 78% at SF10.
Excluding the slowest SQLite query at each scale leaves an **19.6×**
speedup at SF1 and **34.3×** at SF10.

The [workload](../benchmarks/ZoneTree.Sql.Benchmarks/Tpch.cs) uses TPC-H
data distributions and query parameters. These results have no official
TPC-H score.

<details>
<summary>ZoneTree.Sql load times, repetitions and data setup</summary>

| Scale | Load and stabilization | Executions per query | All 22 queries |
| --- | ---: | ---: | ---: |
| SF1 | 24.5 s | 2 | 730.1 ms |
| SF10 | 145.0 s | 3 | 8_710.6 ms |

The driver runs `ANALYZE` and checkpoints before timing. Each total sums
the fastest execution of each query before rounding. Row counts and
checksums matched across repetitions.

Money uses `REAL` and dates use `YYYY-MM-DD` text. Q15 uses a CTE.
The schema includes primary keys and indexes on `lineitem (l_partkey, l_suppkey)`,
`orders (o_custkey)` and `partsupp (ps_suppkey)`.

At SF10, Q14 ranged from 401.2 ms to 406.1 ms across its three executions.

</details>

<details>
<summary>Per-query times and the impact of Q7 and Q8</summary>

| Reduced query set | ZoneTree.Sql | SQLite raw | Speedup |
| --- | ---: | ---: | ---: |
| SF1, excluding Q7 | 692.2 ms | 13_567.4 ms | 19.6× |
| SF10, excluding Q8 | 8_575.3 ms | 294_116.9 ms | 34.3× |
| SF10, excluding Q7 and Q8 | 8_261.5 ms | 288_123.1 ms | 34.9× |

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
| Q1 | 50.6 | 2_794.1 | 55.25× | 626.7 | 32_954.2 | 52.58× |
| Q2 | 2.9 | 10.1 | 3.46× | 21.4 | 103.0 | 4.82× |
| Q3 | 26.7 | 384.8 | 14.42× | 359.9 | 10_956.0 | 30.44× |
| Q4 | 12.7 | 109.0 | 8.61× | 148.0 | 1_845.0 | 12.46× |
| Q5 | 39.5 | 404.0 | 10.23× | 559.7 | 7_605.4 | 13.59× |
| Q6 | 28.8 | 265.2 | 9.21× | 346.3 | 3_902.5 | 11.27× |
| Q7 | 37.9 | 68_099.9 | 1_797.95× | 313.7 | 5_993.8 | 19.11× |
| Q8 | 14.1 | 125.1 | 8.85× | 135.4 | 1_019_146.8 | 7_529.35× |
| Q9 | 111.2 | 1_212.8 | 10.91× | 1_265.6 | 26_577.3 | 21.00× |
| Q10 | 25.2 | 920.5 | 36.49× | 276.0 | 23_923.4 | 86.69× |
| Q11 | 15.6 | 101.2 | 6.50× | 159.8 | 1_306.3 | 8.18× |
| Q12 | 39.2 | 661.3 | 16.87× | 457.3 | 8_720.0 | 19.07× |
| Q13 | 87.8 | 995.8 | 11.35× | 1_169.6 | 22_103.4 | 18.90× |
| Q14 | 30.5 | 3_591.4 | 117.83× | 401.2 | 120_467.8 | 300.28× |
| Q15 | 30.6 | 297.7 | 9.72× | 376.9 | 5_051.0 | 13.40× |
| Q16 | 39.4 | 80.6 | 2.04× | 367.8 | 979.6 | 2.66× |
| Q17 | 4.2 | 40.4 | 9.63× | 32.5 | 478.5 | 14.74× |
| Q18 | 50.0 | 368.7 | 7.38× | 553.4 | 5_222.5 | 9.44× |
| Q19 | 5.2 | 21.5 | 4.16× | 41.2 | 294.2 | 7.14× |
| Q20 | 15.5 | 54.4 | 3.51× | 155.7 | 1_507.9 | 9.68× |
| Q21 | 53.5 | 1_097.3 | 20.50× | 900.2 | 13_781.6 | 15.31× |
| Q22 | 9.1 | 31.3 | 3.45× | 42.4 | 343.5 | 8.11× |

</details>

## Startup and storage

SQLite opened the database and returned the first row in **0.1 ms**
after a load of one million accounts. ZoneTree.Sql took **52.4 ms**.
In a separate profile load, ZoneTree.Sql used more peak resident memory
and finished with smaller files once background work completed.

| Profile load | ZoneTree.Sql | SQLite |
| --- | ---: | ---: |
| Peak process memory, server GC | 844.0 MiB | 271.1 MiB |
| Files immediately after load | 299.8 MiB | 194.2 MiB |
| Files after background work | 101.8 MiB | 177.9 MiB |

Peak resident memory excludes much of the operating system's file cache.
The [SQL dump benchmark](perf-imports.md#memory-during-import) measures
total memory including file cache on three different databases.

<details>
<summary>Startup, recovery and memory measurements</summary>

| Workload | ZoneTree.Sql | SQLite |
| --- | ---: | ---: |
| L1 open and first query, empty | 0.9 ms | 0.1 ms |
| L1 open and first query, 1M rows | 52.4 ms | 0.1 ms |
| L1 open and first query after a kill, 1M rows | 279.6 ms | 0.5 ms |
| L2 new process, JIT | 370.5 ms | 27.7 ms |
| L2 new process, Native AOT | 66.9 ms | 4.2 ms |
| L3 peak RSS, server GC | 844.0 MiB | 271.1 MiB |
| L3 peak RSS, workstation GC | 999.1 MiB | — |
| L3 files after load | 299.8 MiB | 194.2 MiB |
| L3 files after settling | 101.8 MiB | 177.9 MiB |

L1 times open and the first point query, excluding close, after loading
the accounts database and waiting for background work. It reports the
median of five trials after warm-up. The recovery test kills a child
process after it loads 1_000_000 rows. L2 reports the median of three new
processes including exit. Its JIT child uses standard tiering.

When account transfers and mixed reads and writes ran first, ZoneTree.Sql
took 16.4 ms to open and read the first row, 262.7 ms in a new JIT process
and 31.8 ms in a new Native AOT process. Only ZoneTree.Sql ran this sequence.

L3 loads 1_000_000 profiles with three secondary indexes in batches of
10_000 in a fresh process for each configuration. Linux `VmHWM` measures
peak RSS through settling. File sizes sum file lengths in the database
directory.

</details>

<details>
<summary>Creating an index, deleting rows and dropping a table</summary>

| Workload | ZoneTree.Sql | SQLite |
| --- | ---: | ---: |
| L4 `CREATE INDEX` | 406.8 ms | 455.6 ms |
| L4 `DELETE` all rows, 3 indexes | 22.3 ms | 31.0 ms |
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
| O7 bulk insert, one transaction (native) | 739_284 ops/s | 802_039 ops/s | 1.08× |
| O1 primary key (native) | 2_424_049 ops/s | 2_410_609 ops/s | 0.99× |
| O2 unique index (native) | 1_937_628 ops/s | 1_928_875 ops/s | 1.00× |
| O3 index range, `LIMIT 50` (native) | 2_729_779 ops/s | 2_812_781 ops/s | 1.03× |
| O1, 16 clients (native) | 23_158_334 ops/s | 22_185_247 ops/s | 0.96× |
| O3, 16 clients (native) | 13_379_716 ops/s | 13_386_881 ops/s | 1.00× |
| O1, 20 clients (native) | 18_303_620 ops/s | 23_158_334 ops/s | 1.27× |
| O3, 20 clients (native) | 14_744_913 ops/s | 15_822_785 ops/s | 1.07× |
| O4 autocommit insert, 3 indexes (native) | 265_152 ops/s | 208_424 ops/s | 0.79× |
| O5 autocommit update, indexed column (native) | 242_812 ops/s | 231_112 ops/s | 0.95× |
| O6 autocommit delete by primary key (native) | 279_044 ops/s | 326_877 ops/s | 1.17× |
| O1, 16 clients (ADO.NET) | 18_354_012 ops/s | 5_636_566 ops/s | 0.31× |
| O8 bank transfer (16 clients) | 153_371 ops/s | 176_085 ops/s | 1.15× |
| O8 TPC-C-like (16 clients) | 38_978 ops/s | 42_998 ops/s | 1.10× |
| O9 durable insert (1 client) | 400 ops/s | 1_083 ops/s | 2.71× |
| O9 durable insert (16 clients) | 3_239 ops/s | 4_608 ops/s | 1.42× |
| O10 reads/writes, 95/5 (16 clients) | 4_060_551 ops/s | 3_529_690 ops/s | 0.87× |
| O10 reads/writes, 50/50 (16 clients) | 603_056 ops/s | 524_147 ops/s | 0.87× |
| L1 open and first query, 1M rows | 52.4 ms | 55.2 ms | 0.95× |
| L1 open and first query after a kill, 1M rows | 279.6 ms | 270.2 ms | 1.03× |
| L3 peak RSS, server GC | 844.0 MiB | 914.9 MiB | 0.92× |
| L3 files after settling | 101.8 MiB | 377.3 MiB | 0.27× |
| L4 `CREATE INDEX` | 406.8 ms | 403.1 ms | 1.01× |
| L4 `DELETE` all rows, 3 indexes | 22.3 ms | 39.7 ms | 0.56× |
| A1 `count`, `sum`, `avg`, `min`, `max` | 6.7 ms | 6.5 ms | 1.03× |
| A2 `GROUP BY`, up to 200K groups | 32.6 ms | 35.1 ms | 0.93× |
| A4 fact and dimension join, filter, `GROUP BY` | 14.5 ms | 13.4 ms | 1.08× |
| A6 `count(DISTINCT)` | 13.9 ms | 14.3 ms | 0.97× |
| A6 `row_number() OVER (PARTITION BY … ORDER BY …)` | 401.7 ms | 385.2 ms | 1.04× |
| TPC-H-derived SF1, 22 queries | 730.1 ms | 829.0 ms | 0.88× |
| SF1 load and stabilization | 24.5 s | 25.0 s | 0.98× |

All 22 SF1 result counts and checksums matched between layouts.
The totals include Q13 at 87.8 ms in a directory and 147.6 ms in a single file.
With Q13 timed in sequence alongside the other 21 queries, the SF1 totals
were 804.9 ms in a directory and 774.0 ms in a single file.

A single file reuses space freed by merges and truncates a free tail
once it reaches 16 MiB. Punching holes in freed extents is opt-in via
`SingleFileOptions.PunchThreshold`.

</details>

## Benchmark details

The reference run on 2026-12-17 used an Intel Core Ultra 7 265KF with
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
| O3 statement, per query | 319 ns | 32 B |
| Walk 50 index entries | 1_841 ns | 5_872 B |
| Create and dispose an iterator | 184 ns | 984 B |
| Seek and advance 50 times on a reused iterator | 1_245 ns | 64 B |
| Fetch 50 hot rows | 956 ns | 380 B |

The [row cache](../src/ZoneTree.Sql/Storage/RowCache.cs) serves repeated point reads
in read-only transactions. Per-bucket commit timestamps and writer counts protect
snapshot visibility. The cache samples its own hit rate and steps aside below 10%.

The standalone `bulk` test measures three fresh O7 loads. The median was
**776_448 rows/s**, with 1_144 ns per row in statements and 144 ns per row at
commit for that trial. This separate test builds another index after the load.
The index builds took 289–427 ms.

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
| Autocommit insert, no index | 1_532.9 ns | 11_621.2 ns | 14_392.0 ns |
| Autocommit insert, 4 secondary indexes | 5_175.0 ns | 63_559.5 ns | — |
| Bulk insert, one transaction, per row | 252.4 ns | 442.8 ns | — |
| Random point read, 1 thread, memory | 1_166.3 ns | 1_012.9 ns | 1_586.6 ns |
| Random point read, 16 threads, memory | 133.5 ns | 454.1 ns | — |
| Point read, new command per call | — | — | 2_802.4 ns |
| Full scan, per row | 65.4 ns disk / 99.8 ns memory | 67.1 ns (step + column) | — |
| `count(*)`, `sum(length(v))`, per row | — | 26.0 ns | — |

- **Inline key prefix.** The separate `keys` experiment measured random MVCC
  reads at 795.7 ns with `byte[]` keys and 667.5 ns with inline keys. On the plain
  tree the times were 415.0 and 243.1 ns. `StoreKey` keeps the first 15 bytes
  inline so short keys need no separate array. Reusing one read transaction
  brought the `byte[]` MVCC time to 657.4 ns.
- **Writes.** Direct MVCC autocommit throughput was 7.6× that of raw SQLite
  with no index and 12.3× with four indexes. The lead narrowed for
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
