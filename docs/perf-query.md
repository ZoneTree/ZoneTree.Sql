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

**ZoneTree.Sql had the lower median on 16 of 24 prepared queries and
15 of 24 ad hoc queries.** These counts exclude the two wider projections.
Both engines used one thread per query. SQLite led on all five Employees
queries that aggregate, filter or sort large inputs.

The employee lookup shows how much the state of the database matters.
ZoneTree.Sql took 0.181 µs versus 1.553 µs for a warm prepared lookup.
For the [first query after reopening](#first-query-after-reopening),
SQLite led on all three workloads.

Each time is the **median per execution**. ZT means ZoneTree.Sql.
The row count gives the result size, including the minimum and maximum when inputs
vary. The underlying [reports](#reports) include p95 and throughput.
Small differences may reflect run-to-run variation.

### Sakila

| ID | Query | Rows | Prepared ZT | Prepared SQLite | Ad hoc ZT | Ad hoc SQLite |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| S1 | Film by ID, title | 1 | 0.175 µs | 1.603 µs | 0.260 µs | 2.480 µs |
| S1w | Film by ID, all 13 columns | 1 | 0.437 µs | 2.179 µs | 0.514 µs | 4.797 µs |
| S2 | Missing film ID | 0 | 0.299 µs | 1.373 µs | 0.367 µs | 2.224 µs |
| S3 | 50 films, IDs only | 50 | 3.326 µs | 4.563 µs | 3.481 µs | 5.915 µs |
| S3w | 50 films, all 13 columns | 50 | 16.12 µs | 32.33 µs | 22.42 µs | 35.48 µs |
| S4 | Customer by last name | 1 | 0.706 µs | 1.691 µs | 4.082 µs | 2.935 µs |
| S5 | Rentals by customer | 19–36 | 3.696 µs | 7.146 µs | 7.647 µs | 8.554 µs |
| S6 | Latest 20 rentals | 20 | 2.463 µs | 4.875 µs | 6.133 µs | 6.801 µs |
| S7 | Rentals for a film ID range | 1 | 1.458 ms | 0.102 ms | 1.660 ms | 0.106 ms |
| S8 | Total payments per customer | 599 | 1.583 ms | 0.843 ms | 1.679 ms | 0.845 ms |

S1w and S3w repeat S1 and S3 with `SELECT *`. For S3, SQLite can read
the IDs from the primary key index alone. Both engines have to retrieve
the other columns for S3w. The first range covers film IDs 2 through 51.

**S7 showed the largest relative gap.** ZoneTree.Sql took 1.46 ms
versus SQLite's 0.10 ms for the prepared join. The first input returns
a count of 1,580 on both engines.

```sql
SELECT COUNT(*)
FROM rental r
JOIN inventory i ON r.inventory_id = i.inventory_id
JOIN film f ON i.film_id = f.film_id
WHERE f.film_id BETWEEN 100 AND 200;
```

ZoneTree.Sql scans rentals and inventory for a hash join before joining
the filtered films. SQLite uses the film range on `idx_fk_film_id` and
probes `idx_rental_fk_inventory_id`. The benchmark keeps the predicate
on `f.film_id` alone. Propagating the range to `i.film_id` through the
inner join is a planner opportunity.

### Northwind

| ID | Query | Rows | Prepared ZT | Prepared SQLite | Ad hoc ZT | Ad hoc SQLite |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| N1 | Customer by text ID | 1 | 0.216 µs | 1.617 µs | 0.265 µs | 2.597 µs |
| N2 | Order line by both key columns | 1 | 0.224 µs | 1.671 µs | 0.281 µs | 2.919 µs |
| N3 | Lines for one order | 3–77 | 4.842 µs | 11.06 µs | 5.045 µs | 12.35 µs |
| N4 | Order with customer, lines and products | 3–77 | 26.36 µs | 21.40 µs | 27.33 µs | 25.74 µs |
| N5 | Orders placed in 2016 | 1,506 | 664.49 µs | 966.29 µs | 653.43 µs | 961.78 µs |
| N6 | Quantity by product | 77 | 28.72 ms | 180.15 ms | 28.93 ms | 177.14 ms |
| N7 | Gross amount by order | 16,282 | 69.06 ms | 84.36 ms | 68.73 ms | 84.03 ms |
| N8 | Top 10 customers by net revenue | 10 | 169.12 ms | 173.26 ms | 168.53 ms | 173.90 ms |

For N6, ZoneTree.Sql groups 609,283 order lines into 77 hash groups.
SQLite builds a temporary B-tree for the grouping. The prepared medians
were 29 ms and 180 ms. For N7 SQLite can use the order ID prefix of
the primary key index. N8 took about 169 ms for ZoneTree.Sql and
173 ms for SQLite with prepared statements.

### Employees

| ID | Query | Rows | Prepared ZT | Prepared SQLite | Ad hoc ZT | Ad hoc SQLite |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| E1 | Employee name by ID | 1 | 0.181 µs | 1.553 µs | 0.265 µs | 2.474 µs |
| E2 | One employee’s salary history | 2–17 | 1.808 µs | 3.831 µs | 1.966 µs | 5.192 µs |
| E3 | Latest salary by employee ID | 1 | 0.591 µs | 1.640 µs | 0.686 µs | 2.995 µs |
| E4 | Mean of all 2,844,047 salaries | 1 | 115.05 ms | 42.80 ms | 114.98 ms | 43.09 ms |
| E5 | Current salaries above 100,000 | 17,497 | 142.04 ms | 89.20 ms | 147.84 ms | 88.96 ms |
| E6 | Highest salary per employee | 300,024 | 168.18 ms | 158.83 ms | 168.04 ms | 158.54 ms |
| E7 | 100 highest salary records | 100 | 210.57 ms | 79.11 ms | 208.65 ms | 79.57 ms |
| E8 | Current mean salary by department | 9 | 422.80 ms | 241.12 ms | 393.82 ms | 231.62 ms |

The E4 plans both scan the salaries table. E6 produces 300,024 rows,
so it includes getting all 600,048 output values through the two APIs.
E8 joins current department assignments to current salaries. The
`to_date = '9999-01-01'` predicate identifies current records.

## First query after reopening

These are **microseconds** for 21 first executions per engine. Each trial
opens a new database handle and session, starts the timer, prepares
literal SQL, reads the results and disposes the statement. It stops
the timer before closing. A newly opened database starts with different
engine caches than the warm workloads.

| ID | ZT median | SQLite median | ZT p95 | SQLite p95 |
| --- | ---: | ---: | ---: | ---: |
| S3 | 48.64 | 13.88 | 79.51 | 18.19 |
| N4 | 9,256.32 | 56.05 | 12,397.26 | 72.24 |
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
| 1 | 253,741 | 200,599 | 39,643 | 47,099 | 4,079,441 | 568,202 |
| 2 | 478,226 | 391,416 | 79,329 | 94,453 | 7,282,027 | 1,014,274 |
| 4 | 940,775 | 773,891 | 154,345 | 195,832 | 14,092,332 | 1,949,246 |
| 8 | 1,800,028 | 1,483,499 | 297,792 | 370,165 | 25,565,831 | 2,790,072 |
| 16 | 3,421,769 | 2,345,593 | 561,444 | 725,890 | 27,284,995 | 2,432,463 |
| 20 | 4,249,646 | 2,278,487 | 696,573 | 893,118 | 28,243,486 | 2,393,918 |

At 20 readers ZoneTree.Sql handled 28.2 million E1 lookups per second
across the same 16 employee IDs. SQLite handled 2.39 million. SQLite
led at every reader count for N4, the four-table order lookup. These
are read-only workloads with hot keys.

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
| S3w | 148 | 0 | 27,582 | 3,696 |
| S4 | 177 | 0 | 25,289 | 0 |
| S5 | 235 | 0 | 22,116 | 0 |
| S6 | 216 | 0 | 18,672 | 0 |
| S7 | 311,558 | 0 | 2,814,710 | 2,640 |
| S8 | 302,880 | 0 | 1,506,616 | 0 |
| N1 | 67.5 | 0 | 592 | 0 |
| N2 | 1.9 | 0 | 560 | 0 |
| N3 | 173 | 0 | 733 | 0 |
| N4 | 343 | 0 | 861 | 4,344 |
| N5 | 56.0 | 0 | 616 | 0 |
| N6 | 31,992 | 14,622,944 | 32,552 | 14,622,944 |
| N7 | 1,229,040 | 0 | 1,229,600 | 0 |
| N8 | 1,225,928 | 26,605,576 | 1,226,488 | 26,614,040 |
| E1 | 3.5 | 0 | 560 | 0 |
| E2 | 136 | 0 | 696 | 0 |
| E3 | 61.0 | 0 | 621 | 0 |
| E4 | 73,064 | 0 | 73,624 | 0 |
| E5 | 64,368 | 0 | 64,928 | 0 |
| E6 | 8,137,744 | 0 | 8,138,304 | 0 |
| E7 | 123,176 | 20,160 | 123,736 | 20,160 |
| E8 | 13,585,652 | 8,535,312 | 13,576,072 | 8,543,048 |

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
