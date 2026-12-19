# Query performance on Sakila, Northwind and Employees

With default parallelism, **ZoneTree.Sql had lower median latency than SQLite
on all 24 warm queries** in both prepared and ad hoc runs. It also led on
the two extra `SELECT *` cases. Prepared and ad hoc results matched across
all 191 inputs.

The largest speedup came from grouping **609_283 Northwind order lines**
by product. With a prepared statement, ZoneTree.Sql took **3.95 ms** and
SQLite took **166.83 ms**, a **42.2× speedup**. SQLite led on all three
[first queries after reopening](#first-query-after-reopening).

[Full results](#full-results) · [Run the benchmark](#run-the-benchmark) · [SQL and inputs](../benchmarks/ZoneTree.Sql.Query/Queries.cs)

## Reporting and analytics

ZoneTree.Sql calculated the gross amount for **16_282 orders in 5.98 ms**,
including the time to read every total. SQLite took 84.11 ms. On Employees,
finding the highest salary for each of 300_024 people took **14.24 ms** in
ZoneTree.Sql and 157.81 ms in SQLite.

![Prepared reports and scans. ZoneTree.Sql speedups range from 5.23× for average salary to 42.19× for quantity by product.](images/query-analytics.svg)

Filtering current salaries above 100_000 (E5) returned 17_497 rows. With a
prepared statement, ZoneTree.Sql took 9.30 ms and SQLite took 89.99 ms.

## Primary key lookups

A prepared lookup took **118–161 nanoseconds** in ZoneTree.Sql across integer,
text and two-column keys. These medians reflect repeated reads of 8 or 16 keys
per query with warm caches.

![ZoneTree.Sql took 0.118 to 0.161 microseconds per lookup. SQLite took 0.927 to 1.286 microseconds.](images/query-lookups.svg)

## Concurrent readers

With **20 readers**, ZoneTree.Sql completed **30.7 million employee lookups per
second** across 16 employee IDs, **13.6×** SQLite's throughput. In separate
runs it also completed **6.31 million range queries** and **1.50 million
four-table joins** per second.

![ZoneTree.Sql led on all three workloads at every reader count from 2 to 20. Each plot uses its own vertical scale.](images/query-readers.svg)

Each reader used its own session or connection and prepared statement.
The readers cycled through the same 16 film ranges, 12 orders or 16 employees.

<details>
<summary>Completed queries per second across all readers</summary>

| Readers | S3 ZoneTree.Sql | S3 SQLite | N4 ZoneTree.Sql | N4 SQLite | E1 ZoneTree.Sql | E1 SQLite |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 2 | 721_421 | 505_059 | 154_204 | 101_861 | 9_662_058 | 1_077_203 |
| 4 | 1_427_720 | 967_680 | 305_959 | 199_657 | 19_157_470 | 2_196_410 |
| 8 | 2_673_596 | 1_832_581 | 611_548 | 394_588 | 31_559_139 | 2_383_999 |
| 16 | 5_120_552 | 2_394_769 | 1_187_426 | 774_223 | 30_048_428 | 2_132_977 |
| 20 | 6_306_766 | 2_231_797 | 1_500_300 | 960_159 | 30_668_958 | 2_262_832 |

</details>

## First query after reopening

SQLite led in all three cases. For example, the first employee lookup took
**11.651 µs** in SQLite and **6.31 ms** in ZoneTree.Sql. Each of the 21 trials
per engine opened a fresh connection before timing the query. The operating
system kept its file cache.

| Query | ZoneTree.Sql median | SQLite median | ZoneTree.Sql p95 | SQLite p95 |
| --- | ---: | ---: | ---: | ---: |
| S3 · 50 film IDs | 47.87 µs | 15.77 µs | 69.30 µs | 19.16 µs |
| N4 · Order details | 7.38 ms | 58.61 µs | 11.14 ms | 74.84 µs |
| E1 · Employee name | 6.31 ms | 11.65 µs | 14.23 ms | 13.80 µs |

## Full results

Each time is the median for one execution, including reading every row and
column. **Prepared** reuses a statement and binds new values. **Ad hoc**
prepares and disposes a statement each time with the normal query caches
enabled. ZT stands for ZoneTree.Sql. Chart speedups divide SQLite's median
by ZoneTree.Sql's median before rounding.

<details>
<summary>Sakila · warm query times</summary>

| ID | Query | Rows | Prepared ZT | Prepared SQLite | Ad hoc ZT | Ad hoc SQLite |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| S1 | Film title by ID | 1 | 0.137 µs | 1.286 µs | 0.217 µs | 1.753 µs |
| S1w | Film by ID, all 13 columns | 1 | 0.323 µs | 1.478 µs | 0.417 µs | 4.051 µs |
| S2 | Missing film ID | 0 | 0.249 µs | 0.733 µs | 0.336 µs | 1.530 µs |
| S3 | 50 films, IDs only | 50 | 2.066 µs | 3.817 µs | 2.201 µs | 5.134 µs |
| S3w | 50 films, all 13 columns | 50 | 10.67 µs | 31.73 µs | 10.85 µs | 34.73 µs |
| S4 | Customer by last name | 1 | 0.219 µs | 1.027 µs | 0.280 µs | 2.225 µs |
| S5 | Rentals by customer | 19–36 | 0.776 µs | 6.383 µs | 0.866 µs | 7.830 µs |
| S6 | Latest 20 rentals | 20 | 0.487 µs | 4.124 µs | 0.565 µs | 5.975 µs |
| S7 | Rental count for a range of film IDs | 1 | 48.40 µs | 99.09 µs | 48.43 µs | 101.78 µs |
| S8 | Total payments per customer | 599 | 431.10 µs | 839.37 µs | 430.33 µs | 843.62 µs |

</details>

<details>
<summary>Northwind · warm query times</summary>

| ID | Query | Rows | Prepared ZT | Prepared SQLite | Ad hoc ZT | Ad hoc SQLite |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| N1 | Customer by text ID | 1 | 0.151 µs | 0.991 µs | 0.218 µs | 1.955 µs |
| N2 | Line by order and product ID | 1 | 0.161 µs | 1.029 µs | 0.217 µs | 2.263 µs |
| N3 | Lines for one order | 3–77 | 3.556 µs | 10.70 µs | 3.786 µs | 11.82 µs |
| N4 | Order, customer, lines and products | 3–77 | 11.57 µs | 20.98 µs | 11.83 µs | 25.48 µs |
| N5 | Orders placed in 2016 | 1_506 | 152.56 µs | 973.06 µs | 152.98 µs | 972.92 µs |
| N6 | Quantity by product | 77 | 3.95 ms | 166.83 ms | 4.19 ms | 166.73 ms |
| N7 | Gross amount by order | 16_282 | 5.98 ms | 84.11 ms | 6.08 ms | 84.25 ms |
| N8 | Top 10 customers by net revenue | 10 | 8.17 ms | 166.32 ms | 8.19 ms | 166.56 ms |

</details>

<details>
<summary>Employees · warm query times</summary>

| ID | Query | Rows | Prepared ZT | Prepared SQLite | Ad hoc ZT | Ad hoc SQLite |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| E1 | Employee name by ID | 1 | 0.118 µs | 0.927 µs | 0.219 µs | 1.792 µs |
| E2 | One employee’s salary history | 2–17 | 1.395 µs | 3.200 µs | 1.548 µs | 4.529 µs |
| E3 | Latest salary by employee ID | 1 | 0.192 µs | 0.987 µs | 0.279 µs | 2.332 µs |
| E4 | Average salary across all records | 1 | 8.27 ms | 43.28 ms | 8.30 ms | 43.18 ms |
| E5 | Current salaries above 100_000 | 17_497 | 9.30 ms | 89.99 ms | 9.37 ms | 89.70 ms |
| E6 | Highest salary per employee | 300_024 | 14.24 ms | 157.81 ms | 14.14 ms | 157.79 ms |
| E7 | 100 highest salary records | 100 | 8.83 ms | 78.22 ms | 8.78 ms | 78.27 ms |
| E8 | Current average salary by department | 9 | 25.36 ms | 231.29 ms | 25.19 ms | 231.15 ms |

</details>

<details>
<summary>Allocation requests per warm query</summary>

These are mean bytes requested per execution in a separate pass. ZoneTree.Sql
reports managed allocations across the process. SQLite reports native heap
requests, including the full size of each reallocation. Both engines can
reuse memory. A zero means the counter saw no new requests. These figures
do not measure total memory use.

| ID | Prepared ZT | Prepared SQLite | Ad hoc ZT | Ad hoc SQLite |
| --- | ---: | ---: | ---: | ---: |
| S1 | 9.8 | 0 | 648.1 | 0 |
| S1w | 0 | 0 | 648 | 3_640 |
| S2 | 67 | 0 | 715 | 0 |
| S3 | 91.5 | 0 | 739.5 | 0 |
| S3w | 91.5 | 0 | 739.5 | 3_696 |
| S4 | 43.5 | 0 | 648 | 0 |
| S5 | 129.7 | 0 | 648 | 0 |
| S6 | 7.8 | 0 | 648 | 0 |
| S7 | 374 | 0 | 1_022 | 2_640 |
| S8 | 792 | 0 | 1_440 | 0 |
| N1 | 37.4 | 0 | 648 | 0 |
| N2 | 1.9 | 0 | 648 | 0 |
| N3 | 117.3 | 0 | 765.3 | 0 |
| N4 | 223 | 0 | 829.3 | 4_344 |
| N5 | 40_605.6 | 0 | 40_622.4 | 0 |
| N6 | 254_128 | 14_622_944 | 253_680 | 14_622_944 |
| N7 | 195_528 | 0 | 196_176 | 0 |
| N8 | 671_928 | 26_605_576 | 673_136 | 26_614_040 |
| E1 | 3.5 | 0 | 648 | 0 |
| E2 | 80 | 0 | 728 | 0 |
| E3 | 14.2 | 0 | 648 | 0 |
| E4 | 214_744 | 0 | 214_752 | 0 |
| E5 | 210_696 | 0 | 211_280 | 0 |
| E6 | 215_872 | 0 | 216_520 | 0 |
| E7 | 754_696 | 20_160 | 755_216 | 20_160 |
| E8 | 410_072 | 8_535_312 | 411_920 | 8_543_048 |

</details>

## Run the benchmark

To refresh this report and [the full suite](perf.md) together on the reference
machine, run the following command. It measures **ZoneTree.Sql only** and
reuses the [SQLite measurements](../benchmarks/reference/README.md).

```bash
python3 scripts/refresh-perf.py
```

To measure **both engines** for the query suite, run the following command
on an idle Linux x64 machine with the [build prerequisites](perf-imports.md#run-the-full-suite)
installed.

```bash
python3 scripts/bench-query.py
```

The [runner](../scripts/bench-query.py) fetches the [sample databases](perf-imports.md#sample-databases-and-preparation),
publishes Release Native AOT binaries and compacts both engines with `VACUUM`.
It verifies clean checkpoints and matching query results before timing.
Subsequent runs reuse the compacted databases. Use a fresh `--work` directory
to start over.

Find the CSVs, query plans and three SVG charts in `.tmp/query-bench/results/`.
To regenerate the charts from the saved measurements and refresh this page's images, run

```bash
python3 scripts/bench-query.py --phase charts
cp .tmp/query-bench/results/query-*.svg docs/images/
```

<details>
<summary>Test environment and measurement details</summary>

- The reference machine has a 20-core Intel Core Ultra 7 265KF, 62 GiB of RAM
  and NVMe storage. The runner uses .NET 11 Release Native AOT with workstation GC.
- ZoneTree.Sql uses **default parallelism**, up to 16 workers for eligible
  queries on this machine. SQLite 3.53.4 uses a 1 GiB page cache limit,
  a 1 GiB memory mapping limit and in-memory temporary tables.
- Both engines run embedded, read-only and in separate timing passes.
  Import, compaction, WAL recovery, opening and closing stay outside the timers.
  Each warm run exercises every input before timing.
- The [query definitions](../benchmarks/ZoneTree.Sql.Query/Queries.cs) specify
  the SQL, inputs and repetition counts. Validation compares every value,
  checks ordering where specified and rounds numeric results to six decimal places.
- `warm.csv`, `first.csv` and `readers.csv` include median and p95 latency in
  microseconds and throughput. `memory.csv` holds allocations. `check.csv` and
  `plans.txt` record result sizes and query plans.
- For a focused run, use `python3 scripts/bench-query.py --phase warm --only S3,S3w,S7`.
  Each phase replaces its own reports. Keep a separate `--work` directory
  for focused runs if you want to preserve a complete set.

</details>
