# Query performance on Sakila, Northwind and Employees

With default parallelism, **ZoneTree.Sql had lower median latency than SQLite
on all 24 warm queries** in both prepared and ad hoc runs. It also led on
the two extra `SELECT *` cases. Prepared and ad hoc results matched across
all 191 inputs.

The largest speedup came from grouping **609_283 Northwind order lines**
by product. With a prepared statement, ZoneTree.Sql took **4.03 ms** and
SQLite took **169.73 ms**, a **42.1× speedup**. SQLite led on all three
[first queries after reopening](#first-query-after-reopening).

[Full results](#full-results) · [Run the benchmark](#run-the-benchmark) · [SQL and inputs](../benchmarks/ZoneTree.Sql.Query/Queries.cs)

## Reporting and analytics

ZoneTree.Sql calculated the gross amount for **16_282 orders in 5.85 ms**,
including the time to read every total. SQLite took 83.29 ms. On Employees,
finding the highest salary for each of 300_024 people took **14.03 ms** in
ZoneTree.Sql and 158.74 ms in SQLite.

![Prepared reports and scans. ZoneTree.Sql speedups range from 5.25× for average salary to 42.07× for grouping order lines by product.](images/query-analytics.svg)

Filtering current salaries above 100_000 (E5) returned 17_497 rows. With a
prepared statement, ZoneTree.Sql took 9.21 ms and SQLite took 88.97 ms.

## Primary key lookups

A prepared lookup took **109–158 nanoseconds** in ZoneTree.Sql across integer,
text and two-column keys. These medians reflect repeated reads of 8 or 16 keys
per query with warm caches.

![ZoneTree.Sql took 0.109 to 0.158 microseconds per lookup. SQLite took 0.906 to 1.010 microseconds.](images/query-lookups.svg)

## Concurrent readers

With **20 readers**, ZoneTree.Sql completed **29.4 million employee lookups per
second** across 16 employee IDs, **12.6×** SQLite's throughput. In separate
runs it also completed **6.16 million range queries** and **1.48 million
four-table joins** per second.

![ZoneTree.Sql led on all three workloads at every reader count from 2 to 20. Each plot uses its own vertical scale.](images/query-readers.svg)

Each reader used its own session or connection and prepared statement.
The readers cycled through the same 16 film ranges, 12 orders or 16 employees.

<details>
<summary>Completed queries per second across all readers</summary>

| Readers | S3 ZoneTree.Sql | S3 SQLite | N4 ZoneTree.Sql | N4 SQLite | E1 ZoneTree.Sql | E1 SQLite |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 2 | 734_426 | 472_098 | 155_082 | 101_550 | 9_680_120 | 943_161 |
| 4 | 1_467_272 | 937_600 | 306_903 | 203_103 | 19_127_448 | 2_389_733 |
| 8 | 2_689_683 | 1_820_604 | 620_518 | 404_118 | 29_452_275 | 2_358_175 |
| 16 | 5_076_782 | 2_603_727 | 1_194_232 | 777_922 | 30_162_914 | 2_249_529 |
| 20 | 6_163_420 | 2_464_577 | 1_480_830 | 939_222 | 29_419_436 | 2_333_269 |

</details>

## First query after reopening

SQLite led in all three cases. For example, the first employee lookup took
**9.384 µs** in SQLite and **6.31 ms** in ZoneTree.Sql. Each of the 21 trials
per engine opened a fresh connection before timing the query. The operating
system kept its file cache.

| Query | ZoneTree.Sql median | SQLite median | ZoneTree.Sql p95 | SQLite p95 |
| --- | ---: | ---: | ---: | ---: |
| S3 · 50 film IDs | 47.37 µs | 11.98 µs | 76.34 µs | 15.30 µs |
| N4 · Order details | 7.49 ms | 51.32 µs | 11.14 ms | 66.10 µs |
| E1 · Employee name | 6.31 ms | 9.384 µs | 14.19 ms | 13.02 µs |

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
| S1 | Film title by ID | 1 | 0.109 µs | 0.912 µs | 0.214 µs | 1.719 µs |
| S1w | Film by ID, all 13 columns | 1 | 0.334 µs | 1.455 µs | 0.414 µs | 4.012 µs |
| S2 | Missing film ID | 0 | 0.256 µs | 0.715 µs | 0.334 µs | 1.496 µs |
| S3 | 50 films, IDs only | 50 | 2.052 µs | 3.806 µs | 2.176 µs | 5.103 µs |
| S3w | 50 films, all 13 columns | 50 | 10.49 µs | 31.23 µs | 10.68 µs | 34.16 µs |
| S4 | Customer by last name | 1 | 0.222 µs | 1.010 µs | 0.280 µs | 2.193 µs |
| S5 | Rentals by customer | 19–36 | 0.767 µs | 6.307 µs | 0.855 µs | 7.731 µs |
| S6 | Latest 20 rentals | 20 | 0.475 µs | 4.071 µs | 0.551 µs | 5.924 µs |
| S7 | Rental count for a range of film IDs | 1 | 45.31 µs | 97.42 µs | 45.61 µs | 100.80 µs |
| S8 | Total payments per customer | 599 | 636.84 µs | 822.24 µs | 635.25 µs | 823.89 µs |

</details>

<details>
<summary>Northwind · warm query times</summary>

| ID | Query | Rows | Prepared ZT | Prepared SQLite | Ad hoc ZT | Ad hoc SQLite |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| N1 | Customer by text ID | 1 | 0.147 µs | 0.972 µs | 0.218 µs | 1.925 µs |
| N2 | Line by order and product ID | 1 | 0.158 µs | 1.010 µs | 0.230 µs | 2.243 µs |
| N3 | Lines for one order | 3–77 | 3.524 µs | 10.52 µs | 3.756 µs | 11.71 µs |
| N4 | Order, customer, lines and products | 3–77 | 11.31 µs | 20.66 µs | 11.76 µs | 25.12 µs |
| N5 | Orders placed in 2016 | 1_506 | 148.54 µs | 974.17 µs | 148.80 µs | 964.95 µs |
| N6 | Quantity by product | 77 | 4.03 ms | 169.73 ms | 4.10 ms | 169.30 ms |
| N7 | Gross amount by order | 16_282 | 5.85 ms | 83.29 ms | 5.80 ms | 83.28 ms |
| N8 | Top 10 customers by net revenue | 10 | 10.34 ms | 169.96 ms | 10.45 ms | 170.38 ms |

</details>

<details>
<summary>Employees · warm query times</summary>

| ID | Query | Rows | Prepared ZT | Prepared SQLite | Ad hoc ZT | Ad hoc SQLite |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| E1 | Employee name by ID | 1 | 0.118 µs | 0.906 µs | 0.222 µs | 1.765 µs |
| E2 | One employee’s salary history | 2–17 | 1.398 µs | 3.289 µs | 1.547 µs | 4.526 µs |
| E3 | Latest salary by employee ID | 1 | 0.191 µs | 0.977 µs | 0.284 µs | 2.299 µs |
| E4 | Average salary across all records | 1 | 8.285 ms | 43.514 ms | 8.29 ms | 43.52 ms |
| E5 | Current salaries above 100_000 | 17_497 | 9.21 ms | 88.97 ms | 9.24 ms | 89.05 ms |
| E6 | Highest salary per employee | 300_024 | 14.03 ms | 158.74 ms | 13.98 ms | 158.57 ms |
| E7 | 100 highest salary records | 100 | 8.76 ms | 78.06 ms | 8.78 ms | 78.58 ms |
| E8 | Current average salary by department | 9 | 25.20 ms | 237.26 ms | 25.10 ms | 236.89 ms |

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
| S8 | 816 | 0 | 1_464 | 0 |
| N1 | 35.5 | 0 | 648 | 0 |
| N2 | 1.9 | 0 | 648 | 0 |
| N3 | 117.3 | 0 | 765.3 | 0 |
| N4 | 223 | 0 | 829.3 | 4_344 |
| N5 | 40_025.6 | 0 | 42_535.2 | 0 |
| N6 | 254_300 | 14_622_944 | 253_700 | 14_622_944 |
| N7 | 195_592 | 0 | 196_176 | 0 |
| N8 | 672_160 | 26_605_576 | 672_744 | 26_614_040 |
| E1 | 3.5 | 0 | 648 | 0 |
| E2 | 80 | 0 | 728 | 0 |
| E3 | 14.2 | 0 | 648 | 0 |
| E4 | 214_424 | 0 | 214_752 | 0 |
| E5 | 210_544 | 0 | 211_216 | 0 |
| E6 | 215_936 | 0 | 216_648 | 0 |
| E7 | 754_632 | 20_160 | 755_152 | 20_160 |
| E8 | 412_828 | 8_535_312 | 412_108 | 8_543_048 |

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
