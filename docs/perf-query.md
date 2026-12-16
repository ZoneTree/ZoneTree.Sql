# Query performance on Sakila, Northwind and Employees

With default parallelism, **ZoneTree.Sql had lower median latency than SQLite
on all 24 warm queries** in both prepared and ad hoc runs. It also led on
the two extra `SELECT *` cases. Results matched across all 191 inputs.

The largest speedup came from grouping **609_283 Northwind order lines**
by product. With a prepared statement, ZoneTree.Sql took **4.13 ms** and
SQLite took **169.73 ms**, a **41.1× speedup**. SQLite led on all three
[first queries after reopening](#first-query-after-reopening).

[Full results](#full-results) · [Run the benchmark](#run-the-benchmark) · [SQL and inputs](../benchmarks/ZoneTree.Sql.Query/Queries.cs)

## Reporting and analytics

ZoneTree.Sql calculated the gross amount for **16_282 orders in 5.92 ms**,
including the time to read every total. SQLite took 83.29 ms. On Employees,
finding the highest salary for each of 300_024 people took **16.92 ms** in
ZoneTree.Sql and 158.74 ms in SQLite.

![Prepared reports and scans. ZoneTree.Sql speedups range from 5.21× for average salary to 41.12× for grouping order lines by product.](images/query-analytics.svg)

Filtering current salaries above 100_000 (E5) returned 17_497 rows. With a
prepared statement, ZoneTree.Sql took 9.25 ms and SQLite took 88.97 ms.

## Primary key lookups

A prepared lookup took **157–198 nanoseconds** in ZoneTree.Sql across integer,
text and two-column keys. These medians reflect repeated reads of 8 or 16 keys
per query with warm caches.

![ZoneTree.Sql took 0.157 to 0.198 microseconds per lookup. SQLite took 0.906 to 1.010 microseconds.](images/query-lookups.svg)

## Concurrent readers

With **20 readers**, ZoneTree.Sql completed **28.1 million employee lookups per
second** across 16 employee IDs, **12.1×** SQLite's throughput. In separate
runs it also completed **6.24 million range queries** and **1.44 million
four-table joins** per second.

![ZoneTree.Sql led on all three workloads at every reader count from 2 to 20. Each plot uses its own vertical scale.](images/query-readers.svg)

Each reader used its own session or connection and prepared statement.
The readers cycled through the same 16 film ranges, 12 orders or 16 employees.

<details>
<summary>Completed queries per second across all readers</summary>

| Readers | S3 ZoneTree.Sql | S3 SQLite | N4 ZoneTree.Sql | N4 SQLite | E1 ZoneTree.Sql | E1 SQLite |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 2 | 721_301 | 472_098 | 152_137 | 101_550 | 7_765_832 | 943_161 |
| 4 | 1_427_413 | 937_600 | 298_398 | 203_103 | 15_036_296 | 2_389_733 |
| 8 | 2_736_630 | 1_820_604 | 522_636 | 404_118 | 24_907_870 | 2_358_175 |
| 16 | 4_598_495 | 2_603_727 | 1_156_884 | 777_922 | 28_081_638 | 2_249_529 |
| 20 | 6_237_855 | 2_464_577 | 1_436_174 | 939_222 | 28_128_019 | 2_333_269 |

</details>

## First query after reopening

SQLite led in all three cases. For example, the first employee lookup took
**9.384 µs** in SQLite and **7.06 ms** in ZoneTree.Sql. Each of the 21 trials
per engine opened a fresh connection before timing the query. The operating
system kept its file cache.

| Query | ZoneTree.Sql median | SQLite median | ZoneTree.Sql p95 | SQLite p95 |
| --- | ---: | ---: | ---: | ---: |
| S3 · 50 film IDs | 49.07 µs | 11.98 µs | 75.83 µs | 15.30 µs |
| N4 · Order details | 7.51 ms | 51.32 µs | 11.11 ms | 66.10 µs |
| E1 · Employee name | 7.06 ms | 9.384 µs | 9.84 ms | 13.02 µs |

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
| S1 | Film title by ID | 1 | 0.157 µs | 0.912 µs | 0.246 µs | 1.719 µs |
| S1w | Film by ID, all 13 columns | 1 | 0.332 µs | 1.455 µs | 0.409 µs | 4.012 µs |
| S2 | Missing film ID | 0 | 0.280 µs | 0.715 µs | 0.340 µs | 1.496 µs |
| S3 | 50 films, IDs only | 50 | 2.061 µs | 3.806 µs | 2.184 µs | 5.103 µs |
| S3w | 50 films, all 13 columns | 50 | 10.48 µs | 31.23 µs | 10.66 µs | 34.16 µs |
| S4 | Customer by last name | 1 | 0.636 µs | 1.010 µs | 0.682 µs | 2.193 µs |
| S5 | Rentals by customer | 19–36 | 2.942 µs | 6.307 µs | 3.105 µs | 7.731 µs |
| S6 | Latest 20 rentals | 20 | 1.681 µs | 4.071 µs | 1.776 µs | 5.924 µs |
| S7 | Rental count for a range of film IDs | 1 | 46.00 µs | 97.42 µs | 46.49 µs | 100.80 µs |
| S8 | Total payments per customer | 599 | 647.24 µs | 822.24 µs | 648.00 µs | 823.89 µs |

</details>

<details>
<summary>Northwind · warm query times</summary>

| ID | Query | Rows | Prepared ZT | Prepared SQLite | Ad hoc ZT | Ad hoc SQLite |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| N1 | Customer by text ID | 1 | 0.198 µs | 0.972 µs | 0.266 µs | 1.925 µs |
| N2 | Line by order and product ID | 1 | 0.186 µs | 1.010 µs | 0.255 µs | 2.243 µs |
| N3 | Lines for one order | 3–77 | 3.618 µs | 10.52 µs | 3.908 µs | 11.71 µs |
| N4 | Order, customer, lines and products | 3–77 | 11.70 µs | 20.66 µs | 12.04 µs | 25.12 µs |
| N5 | Orders placed in 2016 | 1_506 | 155.56 µs | 974.17 µs | 152.91 µs | 964.95 µs |
| N6 | Quantity by product | 77 | 4.13 ms | 169.73 ms | 4.28 ms | 169.30 ms |
| N7 | Gross amount by order | 16_282 | 5.92 ms | 83.29 ms | 6.00 ms | 83.28 ms |
| N8 | Top 10 customers by net revenue | 10 | 10.96 ms | 169.96 ms | 10.93 ms | 170.38 ms |

</details>

<details>
<summary>Employees · warm query times</summary>

| ID | Query | Rows | Prepared ZT | Prepared SQLite | Ad hoc ZT | Ad hoc SQLite |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| E1 | Employee name by ID | 1 | 0.160 µs | 0.906 µs | 0.245 µs | 1.765 µs |
| E2 | One employee’s salary history | 2–17 | 1.416 µs | 3.289 µs | 1.577 µs | 4.526 µs |
| E3 | Latest salary by employee ID | 1 | 0.559 µs | 0.977 µs | 0.656 µs | 2.299 µs |
| E4 | Average salary across all records | 1 | 8.35 ms | 43.51 ms | 8.29 ms | 43.52 ms |
| E5 | Current salaries above 100_000 | 17_497 | 9.25 ms | 88.97 ms | 9.36 ms | 89.05 ms |
| E6 | Highest salary per employee | 300_024 | 16.92 ms | 158.74 ms | 16.90 ms | 158.57 ms |
| E7 | 100 highest salary records | 100 | 8.69 ms | 78.06 ms | 8.77 ms | 78.58 ms |
| E8 | Current average salary by department | 9 | 25.01 ms | 237.26 ms | 25.19 ms | 236.89 ms |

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
| S1 | 9.8 | 0 | 600.1 | 0 |
| S1w | 0 | 0 | 600 | 3_640 |
| S2 | 67 | 0 | 667 | 0 |
| S3 | 91.5 | 0 | 691.5 | 0 |
| S3w | 91.5 | 0 | 691.5 | 3_696 |
| S4 | 120.6 | 0 | 685 | 0 |
| S5 | 179.1 | 0 | 684 | 0 |
| S6 | 160 | 0 | 760 | 0 |
| S7 | 590 | 0 | 1_190 | 2_640 |
| S8 | 1_128 | 0 | 1_728 | 0 |
| N1 | 67.5 | 0 | 632 | 0 |
| N2 | 1.9 | 0 | 600 | 0 |
| N3 | 117.3 | 0 | 717.3 | 0 |
| N4 | 319 | 0 | 877.3 | 4_344 |
| N5 | 39_405.6 | 0 | 34_309.6 | 0 |
| N6 | 268_672 | 14_622_944 | 267_696 | 14_622_944 |
| N7 | 193_000 | 0 | 193_728 | 0 |
| N8 | 1_197_680 | 26_605_576 | 1_198_400 | 26_614_040 |
| E1 | 3.5 | 0 | 600 | 0 |
| E2 | 80 | 0 | 680 | 0 |
| E3 | 5 | 0 | 605 | 0 |
| E4 | 212_176 | 0 | 212_648 | 0 |
| E5 | 204_800 | 0 | 204_992 | 0 |
| E6 | 213_536 | 0 | 214_008 | 0 |
| E7 | 751_520 | 20_160 | 752_056 | 20_160 |
| E8 | 495_144 | 8_535_312 | 496_536 | 8_543_048 |

</details>

## Run the benchmark

From the repository root on an idle Linux x64 machine with the
[build prerequisites](perf-imports.md#run-the-full-suite) installed, run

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
