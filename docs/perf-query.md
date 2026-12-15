# Query performance on Sakila, Northwind and Employees

With default parallelism, **ZoneTree.Sql had lower median latency than SQLite
on all 24 warm queries** in both prepared and ad hoc runs. It also led on
the two extra `SELECT *` cases. Results matched across all 191 inputs.

The largest speedup came from grouping **609_283 Northwind order lines**
by product. With a prepared statement, ZoneTree.Sql took **4.57 ms** and
SQLite took **191.35 ms**, a **41.8× speedup**. SQLite led on all three
[first queries after reopening](#first-query-after-reopening).

[Full results](#full-results) · [Run the benchmark](#run-the-benchmark) · [SQL and inputs](../benchmarks/ZoneTree.Sql.Query/Queries.cs)

## Reporting and analytics

ZoneTree.Sql calculated the gross amount for **16_282 orders in 6.47 ms**,
including the time to read every total. SQLite took 83.83 ms. On Employees,
finding the highest salary for each of 300_024 people took **20.36 ms** in
ZoneTree.Sql and 158.61 ms in SQLite.

![Prepared reports and scans. ZoneTree.Sql speedups range from 5.11× for average salary to 41.84× for grouping order lines by product.](images/query-analytics.svg)

Filtering current salaries above 100_000 (E5) returned 17_497 rows. With a
prepared statement, ZoneTree.Sql took 9.53 ms and SQLite took 88.80 ms.

## Primary key lookups

A prepared lookup took **180–225 nanoseconds** in ZoneTree.Sql across integer,
text and two-column keys. These medians reflect repeated reads of 8 or 16 keys
per query with warm caches.

![ZoneTree.Sql took 0.180 to 0.225 microseconds per lookup. SQLite took 0.910 to 1.024 microseconds.](images/query-lookups.svg)

## Concurrent readers

With **20 readers**, ZoneTree.Sql completed **30.8 million employee lookups per
second** across 16 employee IDs, **13.5×** SQLite's throughput. In separate
runs it also completed **5.79 million range queries** and **1.26 million
four-table joins** per second.

![ZoneTree.Sql led on all three workloads at every reader count from 2 to 20. Each plot uses its own vertical scale.](images/query-readers.svg)

Each reader used its own session or connection and prepared statement.
The readers cycled through the same 16 film ranges, 12 orders or 16 employees.

<details>
<summary>Completed queries per second across all readers</summary>

| Readers | S3 ZoneTree.Sql | S3 SQLite | N4 ZoneTree.Sql | N4 SQLite | E1 ZoneTree.Sql | E1 SQLite |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 2 | 660_398 | 504_063 | 138_641 | 101_460 | 5_979_787 | 688_885 |
| 4 | 1_291_204 | 894_368 | 273_184 | 202_333 | 14_047_664 | 2_845_365 |
| 8 | 2_460_810 | 1_842_762 | 488_842 | 399_017 | 26_445_571 | 2_514_311 |
| 16 | 4_659_505 | 2_510_793 | 1_038_464 | 796_310 | 29_396_187 | 2_271_971 |
| 20 | 5_790_276 | 2_508_125 | 1_262_278 | 939_637 | 30_825_497 | 2_285_635 |

</details>

## First query after reopening

SQLite led in all three cases. For example, the first employee lookup took
**9.961 µs** in SQLite and **5.97 ms** in ZoneTree.Sql. Each of the 21 trials
per engine opened a fresh connection before timing the query. The operating
system kept its file cache.

| Query | ZoneTree.Sql median | SQLite median | ZoneTree.Sql p95 | SQLite p95 |
| --- | ---: | ---: | ---: | ---: |
| S3 · 50 film IDs | 48.71 µs | 12.29 µs | 77.19 µs | 15.76 µs |
| N4 · Order details | 7.18 ms | 49.83 µs | 11.18 ms | 62.61 µs |
| E1 · Employee name | 5.97 ms | 9.961 µs | 10.55 ms | 16.47 µs |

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
| S1 | Film title by ID | 1 | 0.219 µs | 0.925 µs | 0.260 µs | 1.749 µs |
| S1w | Film by ID, all 13 columns | 1 | 0.430 µs | 1.496 µs | 0.506 µs | 4.078 µs |
| S2 | Missing film ID | 0 | 0.294 µs | 0.732 µs | 0.357 µs | 1.519 µs |
| S3 | 50 films, IDs only | 50 | 2.373 µs | 3.823 µs | 2.503 µs | 5.155 µs |
| S3w | 50 films, all 13 columns | 50 | 14.93 µs | 31.62 µs | 15.13 µs | 34.85 µs |
| S4 | Customer by last name | 1 | 0.676 µs | 1.032 µs | 0.721 µs | 2.218 µs |
| S5 | Rentals by customer | 19–36 | 3.384 µs | 6.463 µs | 3.564 µs | 7.922 µs |
| S6 | Latest 20 rentals | 20 | 1.937 µs | 4.247 µs | 2.037 µs | 6.021 µs |
| S7 | Rental count for a range of film IDs | 1 | 47.11 µs | 100.02 µs | 47.76 µs | 102.86 µs |
| S8 | Total payments per customer | 599 | 664.12 µs | 838.25 µs | 663.32 µs | 842.17 µs |

</details>

<details>
<summary>Northwind · warm query times</summary>

| ID | Query | Rows | Prepared ZT | Prepared SQLite | Ad hoc ZT | Ad hoc SQLite |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| N1 | Customer by text ID | 1 | 0.225 µs | 1.017 µs | 0.273 µs | 1.926 µs |
| N2 | Line by order and product ID | 1 | 0.210 µs | 1.024 µs | 0.270 µs | 2.233 µs |
| N3 | Lines for one order | 3–77 | 4.185 µs | 10.59 µs | 4.361 µs | 11.72 µs |
| N4 | Order, customer, lines and products | 3–77 | 13.47 µs | 20.67 µs | 13.81 µs | 25.12 µs |
| N5 | Orders placed in 2016 | 1_506 | 176.95 µs | 971.87 µs | 177.25 µs | 976.59 µs |
| N6 | Quantity by product | 77 | 4.574 ms | 191.348 ms | 4.26 ms | 191.34 ms |
| N7 | Gross amount by order | 16_282 | 6.47 ms | 83.83 ms | 6.63 ms | 83.12 ms |
| N8 | Top 10 customers by net revenue | 10 | 12.023 ms | 167.694 ms | 11.85 ms | 167.57 ms |

</details>

<details>
<summary>Employees · warm query times</summary>

| ID | Query | Rows | Prepared ZT | Prepared SQLite | Ad hoc ZT | Ad hoc SQLite |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| E1 | Employee name by ID | 1 | 0.180 µs | 0.910 µs | 0.254 µs | 1.767 µs |
| E2 | One employee’s salary history | 2–17 | 1.670 µs | 3.216 µs | 1.778 µs | 4.463 µs |
| E3 | Latest salary by employee ID | 1 | 0.569 µs | 0.976 µs | 0.671 µs | 2.284 µs |
| E4 | Average salary across all records | 1 | 8.39 ms | 42.91 ms | 8.40 ms | 42.72 ms |
| E5 | Current salaries above 100_000 | 17_497 | 9.53 ms | 88.80 ms | 9.57 ms | 89.43 ms |
| E6 | Highest salary per employee | 300_024 | 20.36 ms | 158.61 ms | 20.76 ms | 158.55 ms |
| E7 | 100 highest salary records | 100 | 9.53 ms | 79.18 ms | 9.28 ms | 78.91 ms |
| E8 | Current average salary by department | 9 | 25.10 ms | 240.83 ms | 25.18 ms | 239.77 ms |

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
| S1 | 9.8 | 0 | 560.1 | 0 |
| S1w | 0 | 0 | 560 | 3_640 |
| S2 | 67 | 0 | 627 | 0 |
| S3 | 91.5 | 0 | 651.5 | 0 |
| S3w | 91.5 | 0 | 651.5 | 3_696 |
| S4 | 120.6 | 0 | 645 | 0 |
| S5 | 179.1 | 0 | 644 | 0 |
| S6 | 160 | 0 | 720 | 0 |
| S7 | 590 | 0 | 1_150 | 2_640 |
| S8 | 1_128 | 0 | 1_688 | 0 |
| N1 | 67.5 | 0 | 592 | 0 |
| N2 | 1.9 | 0 | 560 | 0 |
| N3 | 117.3 | 0 | 677.3 | 0 |
| N4 | 319 | 0 | 837.3 | 4_344 |
| N5 | 39_299.2 | 0 | 32_312 | 0 |
| N6 | 269_088 | 14_622_944 | 268_368 | 14_622_944 |
| N7 | 192_424 | 0 | 193_112 | 0 |
| N8 | 1_203_488 | 26_605_576 | 1_203_816 | 26_614_040 |
| E1 | 3.5 | 0 | 560 | 0 |
| E2 | 80 | 0 | 640 | 0 |
| E3 | 5 | 0 | 565 | 0 |
| E4 | 211_536 | 0 | 212_096 | 0 |
| E5 | 204_224 | 0 | 204_376 | 0 |
| E6 | 212_832 | 0 | 213_456 | 0 |
| E7 | 752_544 | 20_160 | 753_168 | 20_160 |
| E8 | 474_568 | 8_535_312 | 477_916 | 8_543_048 |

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
