# Query performance on Sakila, Northwind and Employees

With default parallelism, **ZoneTree.Sql had lower median latency than SQLite
on all 24 warm queries** in both prepared and ad hoc runs. It also led on
the two extra `SELECT *` cases. Results matched across all 191 inputs.

The largest speedup came from grouping **609,283 Northwind order lines**
by product. With a prepared statement, ZoneTree.Sql took **4.76 ms** and
SQLite took **173.18 ms**, a **36.4× speedup**. SQLite led on all three
[first queries after reopening](#first-query-after-reopening).

[Full results](#full-results) · [Run the benchmark](#run-the-benchmark) · [SQL and inputs](../benchmarks/ZoneTree.Sql.Query/Queries.cs)

## Reporting and analytics

ZoneTree.Sql calculated the gross amount for **16,282 orders in 6.96 ms**,
including the time to read every total. SQLite took 83.67 ms. On Employees,
finding the highest salary for each of 300,024 people took **22.72 ms** in
ZoneTree.Sql and 164.72 ms in SQLite.

![Prepared reports and scans. ZoneTree.Sql speedups range from 1.09× for filtering salaries to 36.42× for grouping order lines by product.](images/query-analytics.svg)

The engines were closest when filtering current salaries above 100,000 (E5).
Both engines returned 17,497 rows. With ad hoc SQL they finished within 2% of each other.

## Primary key lookups

A prepared lookup took **180–229 nanoseconds** in ZoneTree.Sql across integer,
text and two-column keys. These medians reflect repeated reads of 8 or 16 keys
per query with warm caches.

![ZoneTree.Sql took 0.180 to 0.229 microseconds per lookup. SQLite took 1.561 to 1.716 microseconds.](images/query-lookups.svg)

## Concurrent readers

With **20 readers**, ZoneTree.Sql completed **29.1 million employee lookups per
second** across 16 employee IDs, **11.9×** SQLite's throughput. In separate
runs it also completed **4.17 million range queries** and **1.14 million
four-table joins** per second.

![ZoneTree.Sql led on all three workloads at every reader count from 2 to 20. Each plot uses its own vertical scale.](images/query-readers.svg)

Each reader used its own session or connection and prepared statement.
The readers cycled through the same 16 film ranges, 12 orders or 16 employees.

<details>
<summary>Completed queries per second across all readers</summary>

| Readers | S3 ZoneTree.Sql | S3 SQLite | N4 ZoneTree.Sql | N4 SQLite | E1 ZoneTree.Sql | E1 SQLite |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 2 | 477,244 | 380,647 | 119,361 | 97,123 | 7,250,251 | 993,200 |
| 4 | 928,270 | 796,335 | 235,808 | 196,038 | 14,738,952 | 1,851,656 |
| 8 | 1,779,781 | 1,485,364 | 430,433 | 378,954 | 25,676,642 | 2,810,316 |
| 16 | 3,364,361 | 2,473,582 | 909,699 | 749,219 | 27,881,537 | 2,483,894 |
| 20 | 4,168,827 | 2,559,742 | 1,138,652 | 913,492 | 29,057,174 | 2,442,516 |

</details>

## First query after reopening

SQLite led in all three cases. For example, the first employee lookup took
**10.26 µs** in SQLite and **3.87 ms** in ZoneTree.Sql. Each of the 21 trials
per engine opened a fresh connection before timing the query. The operating
system kept its file cache.

| Query | ZoneTree.Sql median | SQLite median | ZoneTree.Sql p95 | SQLite p95 |
| --- | ---: | ---: | ---: | ---: |
| S3 · 50 film IDs | 50.47 µs | 13.44 µs | 73.10 µs | 15.54 µs |
| N4 · Order details | 7.56 ms | 53.14 µs | 11.32 ms | 66.48 µs |
| E1 · Employee name | 3.87 ms | 10.26 µs | 14.02 ms | 13.81 µs |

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
| S1 | Film title by ID | 1 | 0.211 µs | 1.653 µs | 0.270 µs | 2.488 µs |
| S1w | Film by ID, all 13 columns | 1 | 0.433 µs | 2.178 µs | 0.508 µs | 4.769 µs |
| S2 | Missing film ID | 0 | 0.290 µs | 1.384 µs | 0.346 µs | 2.240 µs |
| S3 | 50 films, IDs only | 50 | 3.338 µs | 4.669 µs | 3.573 µs | 5.886 µs |
| S3w | 50 films, all 13 columns | 50 | 16.22 µs | 33.72 µs | 15.99 µs | 36.38 µs |
| S4 | Customer by last name | 1 | 0.708 µs | 1.744 µs | 0.762 µs | 3.015 µs |
| S5 | Rentals by customer | 19–36 | 3.688 µs | 7.334 µs | 3.893 µs | 8.678 µs |
| S6 | Latest 20 rentals | 20 | 2.616 µs | 4.979 µs | 2.721 µs | 6.768 µs |
| S7 | Rental count for a range of film IDs | 1 | 56.45 µs | 101.79 µs | 57.56 µs | 108.50 µs |
| S8 | Total payments per customer | 599 | 674.75 µs | 853.40 µs | 668.67 µs | 852.16 µs |

</details>

<details>
<summary>Northwind · warm query times</summary>

| ID | Query | Rows | Prepared ZT | Prepared SQLite | Ad hoc ZT | Ad hoc SQLite |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| N1 | Customer by text ID | 1 | 0.221 µs | 1.646 µs | 0.281 µs | 2.649 µs |
| N2 | Line by order and product ID | 1 | 0.229 µs | 1.716 µs | 0.298 µs | 2.961 µs |
| N3 | Lines for one order | 3–77 | 4.949 µs | 11.25 µs | 5.165 µs | 12.45 µs |
| N4 | Order, customer, lines and products | 3–77 | 15.41 µs | 21.50 µs | 15.82 µs | 26.27 µs |
| N5 | Orders placed in 2016 | 1,506 | 468.26 µs | 967.56 µs | 467.19 µs | 954.81 µs |
| N6 | Quantity by product | 77 | 4.76 ms | 173.18 ms | 4.71 ms | 183.09 ms |
| N7 | Gross amount by order | 16,282 | 6.96 ms | 83.67 ms | 6.78 ms | 84.72 ms |
| N8 | Top 10 customers by net revenue | 10 | 14.54 ms | 169.14 ms | 13.72 ms | 167.62 ms |

</details>

<details>
<summary>Employees · warm query times</summary>

| ID | Query | Rows | Prepared ZT | Prepared SQLite | Ad hoc ZT | Ad hoc SQLite |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| E1 | Employee name by ID | 1 | 0.180 µs | 1.561 µs | 0.261 µs | 2.472 µs |
| E2 | One employee’s salary history | 2–17 | 1.812 µs | 3.834 µs | 1.948 µs | 5.202 µs |
| E3 | Latest salary by employee ID | 1 | 0.599 µs | 1.644 µs | 0.699 µs | 3.010 µs |
| E4 | Average salary across all records | 1 | 8.28 ms | 42.80 ms | 8.42 ms | 43.19 ms |
| E5 | Current salaries above 100,000 | 17,497 | 81.17 ms | 88.55 ms | 87.85 ms | 89.17 ms |
| E6 | Highest salary per employee | 300,024 | 22.72 ms | 164.72 ms | 21.93 ms | 164.37 ms |
| E7 | 100 highest salary records | 100 | 9.90 ms | 78.35 ms | 9.60 ms | 78.38 ms |
| E8 | Current average salary by department | 9 | 28.38 ms | 234.91 ms | 29.72 ms | 236.31 ms |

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
| S1w | 0 | 0 | 560 | 3,640 |
| S2 | 67 | 0 | 627 | 0 |
| S3 | 147.5 | 0 | 707.5 | 0 |
| S3w | 147.5 | 0 | 707.5 | 3,696 |
| S4 | 176.6 | 0 | 701 | 0 |
| S5 | 235.1 | 0 | 700 | 0 |
| S6 | 216 | 0 | 776 | 0 |
| S7 | 814 | 0 | 1,374 | 2,640 |
| S8 | 1,624 | 0 | 2,184 | 0 |
| N1 | 67.5 | 0 | 592 | 0 |
| N2 | 1.9 | 0 | 560 | 0 |
| N3 | 173.3 | 0 | 733.3 | 0 |
| N4 | 431 | 0 | 949.3 | 4,344 |
| N5 | 56 | 0 | 616 | 0 |
| N6 | 500,616 | 14,622,944 | 498,680 | 14,622,944 |
| N7 | 194,960 | 0 | 195,304 | 0 |
| N8 | 9,602,528 | 26,605,576 | 9,604,792 | 26,614,040 |
| E1 | 3.5 | 0 | 560 | 0 |
| E2 | 136 | 0 | 696 | 0 |
| E3 | 61 | 0 | 621 | 0 |
| E4 | 215,564 | 0 | 215,864 | 0 |
| E5 | 64,368 | 0 | 64,928 | 0 |
| E6 | 217,336 | 0 | 217,480 | 0 |
| E7 | 1,692,920 | 20,160 | 1,693,544 | 20,160 |
| E8 | 14,608,716 | 8,535,312 | 14,607,008 | 8,543,048 |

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
