# Query performance on compacted databases

From the repository root on an idle Linux x64 machine, run the full suite with

```bash
python3 scripts/bench-query.py
```

This downloads the [same samples as the import benchmark](perf-imports.md#sample-databases-and-preparation),
publishes the Release Native AOT binaries, and prepares both engines.
The suite covers 24 queries and two wider projections. It compares all
results before timing, then runs the warm queries, allocation profiling,
first queries after reopening and concurrent readers in separate processes.

To investigate just the Sakila range scans and join, run

```bash
python3 scripts/bench-query.py --phase warm --only S3,S3w,S7
```

Use [the import suite's prerequisites](perf-imports.md#run-the-full-suite).
The [runner](../scripts/bench-query.py) reuses the SQL in
`.tmp/import-bench/dumps/`. It keeps its own databases, builds and reports
under `.tmp/query-bench/`. Use `--work` with a fresh directory to rebuild
the databases. Use `--phase check` for correctness and plans alone.
The `first` and `readers` phases cover S3, N4 and E1. Run either on its
own with `--phase first` or `--phase readers`.

## Warm queries

**ZoneTree.Sql had the lower median on 23 of 24 queries in both prepared
and ad hoc modes.** These counts exclude the two wider projections.
Both engines used one thread per query. On Employees, SQLite led on
the overall mean salary (E4). ZoneTree.Sql led on the other seven queries.

The employee lookup shows how much the state of the database matters.
ZoneTree.Sql took 0.181 µs versus 1.553 µs for a warm prepared lookup.
For the [first query after reopening](#first-query-after-reopening),
SQLite led on all three workloads.

Each time is the **median per execution**. ZT means ZoneTree.Sql.
The row count gives the result size, including the minimum and maximum when inputs
vary. The underlying [reports](#reports) include p95 and throughput.
Small differences may reflect run-to-run variation. To reproduce the focused
warm runs of joins, salary scans and grouped aggregates, run

```bash
python3 scripts/bench-query.py --phase warm --only S7
python3 scripts/bench-query.py --phase warm --only S8
python3 scripts/bench-query.py --phase warm --only E4
python3 scripts/bench-query.py --phase warm --only E5,E7,E8
python3 scripts/bench-query.py --phase warm --only N6,N7,E6
```

### Sakila

| ID | Query | Rows | Prepared ZT | Prepared SQLite | Ad hoc ZT | Ad hoc SQLite |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| S1 | Film by ID, title | 1 | 0.224 µs | 1.589 µs | 0.265 µs | 2.475 µs |
| S1w | Film by ID, all 13 columns | 1 | 0.439 µs | 2.170 µs | 0.527 µs | 4.793 µs |
| S2 | Missing film ID | 0 | 0.299 µs | 1.364 µs | 0.357 µs | 2.216 µs |
| S3 | 50 films, IDs only | 50 | 3.291 µs | 4.535 µs | 3.436 µs | 5.892 µs |
| S3w | 50 films, all 13 columns | 50 | 15.72 µs | 32.40 µs | 16.02 µs | 35.65 µs |
| S4 | Customer by last name | 1 | 0.721 µs | 1.672 µs | 0.756 µs | 2.921 µs |
| S5 | Rentals by customer | 19–36 | 3.618 µs | 7.151 µs | 3.765 µs | 8.620 µs |
| S6 | Latest 20 rentals | 20 | 2.497 µs | 4.808 µs | 2.617 µs | 6.758 µs |
| S7 | Rentals for a film ID range | 1 | 84.15 µs | 101.67 µs | 67.41 µs | 105.69 µs |
| S8 | Total payments per customer | 599 | 678.54 µs | 848.60 µs | 679.94 µs | 853.66 µs |

S1w and S3w repeat S1 and S3 with `SELECT *`. For S3, SQLite can read
the IDs from the primary key index alone. Both engines have to retrieve
the other columns for S3w. The first range covers film IDs 2 through 51.

**S7** returns a count of 1,580 on both engines for the first input.

```sql
SELECT COUNT(*)
FROM rental r
JOIN inventory i ON r.inventory_id = i.inventory_id
JOIN film f ON i.film_id = f.film_id
WHERE f.film_id BETWEEN 100 AND 200;
```

ZoneTree.Sql applies the film range to `i.film_id` through the inner
join. It reads `idx_fk_film_id` and joins the matching inventory entries
to the filtered films. The first input yields 454 consecutive inventory
IDs. For the final join, `COUNT ONLY` in the plan means the engine counts
visible entries in `idx_rental_fk_inventory_id` without building joined
rows. Consecutive IDs in each batch share one bounded index scan.

**S8** groups 16,049 payments into 599 customer totals. ZoneTree.Sql
reads the customer ID and decimal amount directly from each payment,
then joins the IDs to the customer table. The hash join copies only
the requested columns. Consecutive payments for the same customer
share a group lookup. SQLite scans customers and looks up their payments
through `idx_fk_customer_id`.

### Northwind

| ID | Query | Rows | Prepared ZT | Prepared SQLite | Ad hoc ZT | Ad hoc SQLite |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| N1 | Customer by text ID | 1 | 0.216 µs | 1.617 µs | 0.265 µs | 2.597 µs |
| N2 | Order line by both key columns | 1 | 0.224 µs | 1.671 µs | 0.281 µs | 2.919 µs |
| N3 | Lines for one order | 3–77 | 4.842 µs | 11.06 µs | 5.045 µs | 12.35 µs |
| N4 | Order with customer, lines and products | 3–77 | 15.19 µs | 22.29 µs | 15.65 µs | 25.87 µs |
| N5 | Orders placed in 2016 | 1,506 | 664.49 µs | 966.29 µs | 653.43 µs | 961.78 µs |
| N6 | Quantity by product | 77 | 29.33 ms | 169.96 ms | 29.32 ms | 170.73 ms |
| N7 | Gross amount by order | 16,282 | 57.86 ms | 84.28 ms | 57.68 ms | 84.53 ms |
| N8 | Top 10 customers by net revenue | 10 | 160.05 ms | 166.52 ms | 160.60 ms | 167.34 ms |

For N4, ZoneTree.Sql looks up one order by primary key, uses index joins
for the customer and order lines, then joins the products by hash. The
joins copy only the columns needed by the query and grow their output
buffers as needed. To reproduce all N4 measurements, run

```bash
python3 scripts/bench-query.py --only N4
```

For N6, ZoneTree.Sql groups 609,283 order lines into 77 hash groups.
SQLite builds a temporary B-tree for the grouping. For N7 both engines use
the order ID prefix of the primary key to group consecutive order lines.
ZoneTree.Sql reuses the buffers for group IDs and decimal totals on repeated executions.
N8 took about 160 ms for ZoneTree.Sql and 167 ms for SQLite with prepared statements.

### Employees

| ID | Query | Rows | Prepared ZT | Prepared SQLite | Ad hoc ZT | Ad hoc SQLite |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| E1 | Employee name by ID | 1 | 0.181 µs | 1.553 µs | 0.265 µs | 2.474 µs |
| E2 | One employee’s salary history | 2–17 | 1.808 µs | 3.831 µs | 1.966 µs | 5.192 µs |
| E3 | Latest salary by employee ID | 1 | 0.591 µs | 1.640 µs | 0.686 µs | 2.995 µs |
| E4 | Mean of all 2,844,047 salaries | 1 | 70.90 ms | 43.32 ms | 70.85 ms | 43.23 ms |
| E5 | Current salaries above 100,000 | 17,497 | 79.22 ms | 89.16 ms | 78.70 ms | 89.21 ms |
| E6 | Highest salary per employee | 300,024 | 116.56 ms | 158.72 ms | 116.13 ms | 158.84 ms |
| E7 | 100 highest salary records | 100 | 74.27 ms | 79.12 ms | 74.27 ms | 79.03 ms |
| E8 | Current mean salary by department | 9 | 116.83 ms | 232.43 ms | 116.99 ms | 232.33 ms |

Both engines scan all 2,844,047 salaries for E4. ZoneTree.Sql reads each
salary at a fixed offset without decoding the composite primary key.
In a separate single-threaded profile, the transaction iterator took
about 60 ms to return the records. That step alone took longer than
SQLite's entire query. The medians above exclude profiling overhead.

E5 checks the end date and salary before decoding the employee ID.
The plan shows `SCAN salaries WITH EARLY FILTER`. The scan inspects
every record and passes 17,497 rows to the next operator.

For E6 the primary key `(emp_id, from_date)` keeps each employee's
salaries together. ZoneTree.Sql reads the employee ID and salary, skips
the date and starts a new group when the ID changes. The plan shows
`ORDERED AGGREGATE`. Repeated executions reuse the arrays holding the
maxima. The timings include reading all 600,048 output values through
each engine's API.

E7 orders by `salary DESC, emp_id, from_date`. ZoneTree.Sql inspects all
2,844,047 records. Once the heap holds 100 rows, the scan can skip decoding
the other columns for salaries below the current cutoff. Equal salaries still
need the remaining sort keys. In a single-threaded `EXPLAIN ANALYZE`, the
scan passed 2,927 rows to the sort.

E8 joins current department assignments to current salaries. The
`to_date = '9999-01-01'` predicate matches 240,124 rows in each table.
With one thread, ZoneTree.Sql checks the end date in both scans before
decoding the keys. It then uses hash joins to match salaries to assignments
and departments.

## First query after reopening

These are **microseconds** for 21 first executions per engine. Each trial
opens a new database handle and session, starts the timer, prepares
literal SQL, reads the results and disposes the statement. It stops
the timer before closing. A newly opened database starts with different
engine caches than the warm workloads.

| ID | ZT median | SQLite median | ZT p95 | SQLite p95 |
| --- | ---: | ---: | ---: | ---: |
| S3 | 48.64 | 13.88 | 79.51 | 18.19 |
| N4 | 9,546.29 | 51.93 | 14,595.69 | 62.52 |
| E1 | 7,073.87 | 10.24 | 14,201.84 | 13.52 |

SQLite led on all three. Even after compaction and with database open
excluded, ZoneTree.Sql took 7.07 ms for the first E1 lookup.
The timing includes first-use work inside query execution. It does
not isolate the cost of individual storage or planning steps.

## Concurrent readers

Values are **completed queries per second** across all readers.
Each reader has a dedicated thread, a separate session or SQLite
connection and its own prepared statement. Connections open and warm
up before the threads start together. The timer spans the first start
through the last completion. Each reader makes 12,000 S3 range reads,
3,000 N4 joins or 50,000 E1 point lookups per test.

| Readers | S3 ZT | S3 SQLite | N4 ZT | N4 SQLite | E1 ZT | E1 SQLite |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 1 | 253,741 | 200,599 | 60,283 | 49,286 | 4,079,441 | 568,202 |
| 2 | 478,226 | 391,416 | 122,690 | 95,613 | 7,282,027 | 1,014,274 |
| 4 | 940,775 | 773,891 | 233,557 | 192,026 | 14,092,332 | 1,949,246 |
| 8 | 1,800,028 | 1,483,499 | 464,542 | 373,278 | 25,565,831 | 2,790,072 |
| 16 | 3,421,769 | 2,345,593 | 817,296 | 716,804 | 27,284,995 | 2,432,463 |
| 20 | 4,249,646 | 2,278,487 | 1,046,479 | 893,526 | 28,243,486 | 2,393,918 |

At 20 readers ZoneTree.Sql handled 28.2 million E1 lookups per second
across the same 16 employee IDs. SQLite handled 2.39 million. For N4,
ZoneTree.Sql led at every tested reader count and completed 17% more
queries per second at 20 readers. These are read-only workloads with hot keys.

## Allocations per warm execution

Values are **mean bytes requested per query** in a separate process.
ZoneTree.Sql uses the process-wide managed allocation counter.
For SQLite, the runner wraps the native
[allocator](https://sqlite.org/c3ref/mem_methods.html) and counts
`xMalloc` requests and the full new size of `xRealloc` requests.
The SQLite column excludes managed wrapper allocations. A zero means
the counter saw no new requests. SQLite can reuse lookaside slots
and cached pages, and ZoneTree.Sql can reuse buffers. Neither counter
measures total or peak resident memory.

| ID | Prepared ZT | Prepared SQLite | Ad hoc ZT | Ad hoc SQLite |
| --- | ---: | ---: | ---: | ---: |
| S1 | 9.8 | 0 | 560 | 0 |
| S1w | 0 | 0 | 560 | 3,640 |
| S2 | 67.0 | 0 | 627 | 0 |
| S3 | 148 | 0 | 708 | 0 |
| S3w | 148 | 0 | 708 | 3,696 |
| S4 | 177 | 0 | 701 | 0 |
| S5 | 235 | 0 | 700 | 0 |
| S6 | 216 | 0 | 776 | 0 |
| S7 | 814 | 0 | 1,374 | 2,640 |
| S8 | 1,072 | 0 | 1,632 | 0 |
| N1 | 67.5 | 0 | 592 | 0 |
| N2 | 1.9 | 0 | 560 | 0 |
| N3 | 173 | 0 | 733 | 0 |
| N4 | 431 | 0 | 950 | 4,344 |
| N5 | 56.0 | 0 | 616 | 0 |
| N6 | 22,872 | 14,622,944 | 23,432 | 14,622,944 |
| N7 | 8,568 | 0 | 9,128 | 0 |
| N8 | 950,684 | 26,605,576 | 945,184 | 26,614,040 |
| E1 | 3.5 | 0 | 560 | 0 |
| E2 | 136 | 0 | 696 | 0 |
| E3 | 61.0 | 0 | 621 | 0 |
| E4 | 64,584 | 0 | 68,448 | 0 |
| E5 | 64,368 | 0 | 68,072 | 0 |
| E6 | 64,592 | 0 | 65,152 | 0 |
| E7 | 66,400 | 20,160 | 66,960 | 20,160 |
| E8 | 225,056 | 8,535,312 | 225,616 | 8,543,048 |

The allocation pass runs whole input cycles after warm-up, up to 512
executions per case and mode. The largest scans use two executions.
Session caches carry over between queries on the same database. A
focused run can therefore see different allocations and ad hoc timings.

## How the suite works

### Preparation and compaction

The runner imports each verified dump once per engine using the original
schema and indexes. It runs **`VACUUM` on both databases**. ZoneTree.Sql
checkpoints the data and system trees, waits for merges and compacts the
bottom segments. SQLite rebuilds its database and truncates the WAL.
The runner closes both CLIs and checks each database again in a new
process, including on subsequent runs. It requires `0|0|0` from
`PRAGMA wal_checkpoint(TRUNCATE)` before continuing. ZoneTree can retain
the last shared WAL chunk on disk even when no records remain in memory
segments. All three measured ZoneTree data trees had a single disk
segment, no read-only memory segments and no bottom segments.

The benchmark then opens the compacted databases read-only. Import,
compaction, WAL recovery, database open and close are outside every timer.
The first-query measurements also exclude connection setup. The runner
leaves the OS file cache intact.

### Measurements

- A Release Native AOT .NET 11 process with workstation GC calls
  ZoneTree.Sql's native .NET API and SQLite 3.53.4 through SQLitePCLRaw.
  The reference machine has an Intel Core Ultra 7 265KF with 20 cores and
  NVMe storage.
- The warm comparison uses one caller and sets ZoneTree.Sql's
  `MaxDegreeOfParallelism` to 1. SQLite has a 1 GiB page cache limit, a
  1 GiB mmap limit and in-memory temporary tables. Each engine runs
  individual reads in autocommit mode.
- [Queries.cs](../benchmarks/ZoneTree.Sql.Query/Queries.cs) defines the SQL,
  inputs and repetition counts. We cycle through the same inputs on both
  engines. Each case warms every input once before timing. Point lookups
  repeat small sets of keys and measure hot reads.
- **Prepared** reuses one statement. Timing includes binding the next
  values, stepping through every row, reading every projected column and
  resetting the statement. **Ad hoc** prepares and disposes a statement
  on every execution using literal SQL formatted before timing. Normal
  engine caches remain enabled, including ZoneTree.Sql's SQL text and
  plan caches. Repeated SQL can hit these caches.
- The [reader](../benchmarks/ZoneTree.Sql.Query/Engines.cs) consumes
  numeric values and reads text and blob spans without copying them.
  It uses the length and endpoint bytes in the timing pass. Validation
  compares full values, preserves duplicate rows and checks order when
  SQL specifies it. It normalizes ISO timestamps and compares numeric
  results to six decimal places. All 191 input combinations matched
  across both engines and execution modes.

### Reports

The runner writes these files under `.tmp/query-bench/results/`.
Each phase replaces its own files. A focused run reports only the selected cases.

| File | Contents |
| --- | --- |
| `check.csv` | Input counts and minimum and maximum row counts |
| `plans.txt` | First literal SQL and both `EXPLAIN QUERY PLAN` outputs for each case |
| `warm.csv` | Execution counts, median and p95 in microseconds, and queries per second |
| `memory.csv` | Mean allocation requests in bytes per execution, measured separately |
| `first.csv` | Latency of the first query after opening the compacted database |
| `readers.csv` | Per-query latency and total throughput by number of readers |
