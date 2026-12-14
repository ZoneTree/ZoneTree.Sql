# Importing SQL dumps with ztsql

From the repository root, **download just the three SQL dumps** with Python
3.10+ and the `sqlite3` CLI installed.

```bash
python3 scripts/fetch-import-dumps.py
```

Find `sakila.sql`, `northwind.sql` and `employees.sql` in
`.tmp/import-bench/dumps/`. To choose another directory, pass it
as the only argument.

**Run the full benchmark** on Linux x64 with the [.NET 11 build prerequisites](#run-the-full-suite).
This command also fetches the dumps if needed and publishes ztsql in Release Native AOT.

```bash
python3 scripts/bench-import.py
```

## Import times

Both CLIs use **WAL with `synchronous=NORMAL`**. The times below are medians
of nine imports into fresh databases. They include startup, database setup,
schema, rows, indexes, commit and shutdown. The last column compares the
unrounded median times, using sqlite3 as the baseline.

| Dump | Rows | ztsql | sqlite3 | ztsql time vs. sqlite3 |
| --- | ---: | ---: | ---: | ---: |
| Sakila | 46,273 | 178 ms | 126 ms | 52 ms more (40.9%) |
| Northwind | 625,890 | 738 ms | 1,170 ms | 431 ms less (36.9%) |
| Employees | 3,919,015 | 4,055 ms | 5,524 ms | 1,468 ms less (26.6%) |

ztsql finished sooner on Northwind and Employees. For both dumps,
even the slowest ztsql run took less time than the fastest sqlite3 run.
Across the full Employees import, ztsql processed about 966,000 rows
per second and sqlite3 processed 709,000. SQLite finished sooner on
Sakila, the smallest dump.

## Disk usage after shutdown

ztsql used **32.9% less disk space on Employees**. On Sakila and
Northwind it used 2.47× and 2.67× as much space as SQLite, respectively.

| Dump | ztsql on disk (MiB) | sqlite3 on disk (MiB) | ztsql file sizes (MiB) | sqlite3 file sizes (MiB) |
| --- | ---: | ---: | ---: | ---: |
| Sakila | 13.34 | 5.41 | 13.30 | 5.41 |
| Northwind | 62.11 | 23.29 | 62.07 | 23.29 |
| Employees | 159.89 | 238.39 | 159.84 | 238.39 |

Each value is the median of the nine timed imports. We measured after
the CLI exited, outside the timer and before reopening the database.
The **on disk** columns count allocated filesystem blocks, including
directories. The **file sizes** columns sum the lengths of regular files.
Both measures cover the entire ztsql database directory or the SQLite
database and any remaining sidecars. They exclude the SQL dump and
benchmark files.

SQLite left only the main database file after every timed import.
For ztsql, the WAL files and their tails accounted for 13.31 MiB on
Sakila and 62.07 MiB on Northwind. Neither reached the segment limit.
On Employees, ztsql had already merged part of the data into disk
segments. Those files occupied 35.66 MiB and the WAL files and tails
occupied 124.20 MiB. We requested no extra compaction or checkpoint.

## Import memory

On Employees, **peak total memory was 1.74× as high for ztsql as for
sqlite3**. The process RSS figures alone miss most of SQLite's footprint.
Linux also caches pages from the input, database and WAL files. These
peaks include cache used during import, even for files removed at close.
Each value is the median of nine peak-memory trials through shutdown.

| Dump | CLI | Peak total (MiB) | Peak file cache, sampled (MiB) | Peak process RSS (MiB) |
| --- | --- | ---: | ---: | ---: |
| Sakila | ztsql | 74.60 | 17.73 | 72.23 |
| Sakila | sqlite3 | 19.84 | 15.30 | 8.09 |
| Northwind | ztsql | 317.95 | 98.68 | 231.81 |
| Northwind | sqlite3 | 88.24 | 83.36 | 6.68 |
| Employees | ztsql | 1,319.52 | 512.14 | 813.51 |
| Employees | sqlite3 | 758.99 | 741.73 | 6.95 |

**Peak total** is the Linux [cgroup v2](https://docs.kernel.org/admin-guide/cgroup-v2.html#memory)
`memory.peak` of a fresh user scope containing the CLI and its small shell
and `time` launchers. It includes anonymous memory, file cache and kernel
memory charged to the scope. Pages already charged elsewhere, such as
shared libraries, can contribute to RSS without increasing this total.
The benchmark makes a private copy of the dump for each CLI, flushes it
and requests eviction of that copy's cached pages before import. This
lets each engine incur the cost of caching the input. The dumps are
4.40 MiB for Sakila, 36.58 MiB for Northwind and 263.07 MiB for Employees.

**File cache** is the highest `file` reading sampled from `memory.stat`
about every 5 ms. It can miss short spikes. Linux can reclaim clean file
pages under pressure, so peak total does not establish a minimum RAM
requirement. **Process RSS** covers resident pages mapped into the CLI.
The columns overlap and can peak at different times. Do not add them.

### Heap allocations

These figures are medians of nine imports into fresh databases, in MiB.
Timing, peak memory and allocation profiling use separate passes. Only
the allocation pass enables the profilers or forces a GC.

| Metric | Sakila | Northwind | Employees |
| --- | ---: | ---: | ---: |
| ztsql cumulative managed allocations | 77.41 | 327.44 | 2,473.26 |
| sqlite3 cumulative native heap allocations | 138.41 | 1,724.98 | 2,230.89 |
| ztsql live managed heap after close and GC | 5.48 | 2.72 | 4.52 |
| sqlite3 peak native heap | 3.18 | 2.22 | 2.22 |

Across the nine Employees trials, ztsql allocated between 2,228.28 and
2,478.81 MiB. Its median was 10.9% higher than SQLite's. The two counters
cover different heaps.

**Cumulative allocations** count bytes over the life of each CLI, including
memory allocated and freed repeatedly.
ztsql uses [GC.GetTotalAllocatedBytes](https://learn.microsoft.com/en-us/dotnet/api/system.gc.gettotalallocatedbytes)
across all managed threads. For sqlite3, glibc's
[libmemusage](https://man7.org/linux/man-pages/man1/memusage.1.html) tracks
native heap requests and peak outstanding heap bytes.

After closing the database, ztsql records the allocation count, then requests
a full collection with [GC.GetTotalMemory](https://learn.microsoft.com/en-us/dotnet/api/system.gc.gettotalmemory).
The live heap includes runtime state and buffers still held by pools. This
measurement cannot isolate the pool or predict how much memory a long-running
server will retain.

## Reproducing the measurements

We published ztsql from this repository with the ZoneTree 2.2.3 NuGet
package using .NET 11 Native AOT (Release, Linux x64, workstation GC).
We built the matching client package locally from ZoneTree.Sql.Server.
The machine had an Intel Core Ultra 7 265KF (20 cores), NVMe storage
and SQLite 3.53.4.

### Run the full suite

On Linux x64, install the .NET 11 SDK, Clang, the zlib development headers,
Python 3.10+ and the `sqlite3` CLI. The build uses the ZoneTree package pinned
in `Directory.Packages.props`. If you are testing an unreleased client,
clone the matching [ZoneTree.Sql.Server](https://github.com/ZoneTree/ZoneTree.Sql.Server)
beside this repository. The CLI automatically uses that checkout when
present and the pinned client package otherwise.

Run [bench-import.py](../scripts/bench-import.py) from the repository root
on an idle machine. It downloads about 76 MiB on the first run, prepares
the three dumps and publishes the native CLI under `.tmp/import-bench/`.
Downloads, exports and compilation all finish before timing starts.

```bash
python3 scripts/bench-import.py
```

The runner prints the individual times, medians and disk usage, then
reports peak memory and allocations in separate passes. Each pass runs
nine times per engine per dump, with a fresh database for every import.
For a single timing and disk check per engine and dump, run

```bash
python3 scripts/bench-import.py --runs 1 --memory-runs 0
```

Set `--memory-runs` to a positive number to control the memory passes independently.

Peak total and file cache require Linux cgroup v2 with
`memory.peak` and a working `systemd-run --user --scope`. Peak RSS uses
GNU or BusyBox `time` on Linux. Allocation profiling uses
`ztsql --memory-stats` and glibc's `libmemusage.so` for sqlite3. The
runner reports unavailable metrics. The section timings and small
queries below are separate diagnostics.

After running the suite, repeat only the Employees peak-memory measurements
from the repository root with the published CLI.

```bash
(
  repo=$PWD
  work="$repo/.tmp/import-bench"
  cd "$work" || exit 1
  TMPDIR="$work/temp" python3 "$repo/scripts/bench-import.py" --footprint-only \
    --runs 9 --ztsql "$work/cli/ztsql" dumps/employees.sql
)
```

### Sample databases and preparation

[fetch-import-dumps.py](../scripts/fetch-import-dumps.py) downloads pinned
SQLite databases and checks the SHA-256 of each download and each generated
SQL file. It reuses matching dumps and refuses to overwrite a different
file. The three dumps occupy about 304 MiB under the ignored `.tmp/`
directory. If an export checksum differs, check both `sqlite3 --version`
and `python3 -c "import sqlite3; print(sqlite3.sqlite_version)"`. We used
SQLite 3.53.4 for both.

All three dumps set `PRAGMA foreign_keys=OFF` and use one transaction per
file with one literal `INSERT` per row. The script reproduces the inputs
used for the results above.

| Source | Preparation |
| --- | --- |
| [Sakila, Bradley Grant](https://github.com/bradleygrant/sakila-sqlite3) ([license](https://github.com/bradleygrant/sakila-sqlite3/blob/main/LICENSE)) | Export with `sqlite3 .dump`. Compare the text column `cu.active` with `'1'` in the `customer_list` view. |
| [Northwind, JP White](https://github.com/jpwhite3/northwind-SQLite3) ([license](https://github.com/jpwhite3/northwind-SQLite3/blob/main/LICENSE)) | Export the 13 user tables and their data with Python's `sqlite3.Connection.iterdump()`. Omit the 17 views and the `sqlite_sequence` restoration block. |
| [Employees, siara-cc](https://github.com/siara-cc/employee_db) ([CC BY-SA 3.0](https://creativecommons.org/licenses/by-sa/3.0/)) | Decompress and export with `sqlite3 .dump`. Single-quote the gender literals in the `CHECK` constraint and declare `salaries.salary` as `INTEGER`. All 2,844,047 salaries are integers. The `DATE` columns are unchanged. |

The prepared Employees dump needs no `PRAGMA number_type`. For other dumps
with bare `NUMBER` columns, see [choosing a type for NUMBER](compatibility.md#choosing-a-type-for-number).

### Validation

The script alternates engines and checks that each import connection reports
`journal_mode=wal` and `synchronous=1`. After each process exits, it reopens
the database and checks every table's row count against SQLite. All counts
matched. Separate checks on both engines returned `ok` from
`PRAGMA integrity_check` and matching names for the user-defined indexes,
views and triggers. For Employees, `PRAGMA foreign_key_check` also
reported no violations in either database.

## What the comparison measures

Both engines import the same SQL in one atomic, serializable transaction.
The times answer how long a user waits for each CLI to finish. A single
session pays for concurrency control but cannot show how much work other
sessions could do during the import.

For local SQL files, ztsql groups consecutive single-line `INSERT` statements
inside an explicit transaction. A batch ends at 256 statements or 262,144
characters. For batches of at least 32 statements, ztsql can prepare one
parameterized `INSERT` and reuse it across consecutive batches with the
same target and column order. Up to four workers read literals directly
from reusable text buffers. This avoids allocating a SQL string and a
syntax tree for each typical dump row. Common dates and timestamps are
validated directly from the SQL text. More complex SQL goes through the
full parser and binder.

The session executes statements in file order, preserving the order of
constraint checks, triggers and errors. After 4,096 direct writes, the
transaction can send storage writes to background workers, including
inserts that check for an existing key. The transaction reuses pending
write dictionaries and pooled arrays once workers finish with them.

* **ZoneTree.Sql** uses [optimistic MVCC](design.md#5-transactions) by default.
  Readers can keep their snapshots while other sessions write. Writers can
  work on unrelated data concurrently, while schema changes are serialized.
  The import writes versioned rows and index entries to the WAL and tracks
  the keys it changes. ZoneTree uses those keys for conflict detection and
  to remove uncommitted versions on rollback. With no intervening commit
  to check, ZoneTree skips the final conflict scan but still prepares the
  sorted list of distinct keys.
* **SQLite** [allows one writer at a time](https://www.sqlite.org/isolation.html).
  In WAL mode readers can keep their snapshots while the writer appends
  changed pages to the log. SQLite can [checkpoint automatically](https://www.sqlite.org/wal.html#automatic_checkpoint)
  at commit or when the last connection closes. Both are inside the timer.

The script leaves automatic checkpoints enabled and requests no extra
checkpoint at the end. Sakila and Northwind fit in ZoneTree's default
1,000,000-record mutable segment. Employees crossed that limit and
triggered background merges. After close, all five Employees diagnostic
runs showed a disk segment and one remaining read-only memory segment.
A merge can overlap inserts, and close waits for a running merge. The
section timings below include that work but do not isolate its cost.

The engines also do different work when binding literals. ZoneTree.Sql
validates dates and timestamps and stores typed values. SQLite stored
Sakila's timestamps and the two dates in each Employees salary row as text.

## Where the time goes

For a separate diagnostic, we split each dump into files at the statement
boundaries listed below. Each CLI loaded the files in order with `.read`
on the same connection, preserving the original transaction. Reading files
lets ztsql use the same parallel parsing as the full import.

Each section ended when the CLI returned the result of a `SELECT 999`
marker. Startup includes the first marker. Close runs from EOF to process
exit. Each row is the median of five measurements. The extra file opens
and marker queries, along with taking each median independently, mean
the rows need not add up to the full import time.

| Section | ztsql | sqlite3 |
| --- | ---: | ---: |
| Sakila, startup | 35.1 ms | 7.0 ms |
| Sakila, tables, rows, views and triggers | 61.0 ms | 84.1 ms |
| Sakila, 24 secondary indexes | 52.4 ms | 14.9 ms |
| Sakila, commit | 12.9 ms | 11.9 ms |
| Sakila, close | 31.6 ms | 1.1 ms |
| Northwind, startup | 36.4 ms | 7.7 ms |
| Northwind, through the `Order Details` schema | 9.1 ms | 1.5 ms |
| Northwind, `Order Details` inserts | 615.6 ms | 1,101.2 ms |
| Northwind, remaining tables starting with `Orders` | 52.3 ms | 36.7 ms |
| Northwind, commit | 17.4 ms | 41.6 ms |
| Northwind, close | 63.8 ms | 3.2 ms |
| Employees, startup | 35.9 ms | 7.5 ms |
| Employees, first five tables and `salaries` schema | 1,055.7 ms | 1,474.6 ms |
| Employees, `salaries` inserts | 2,693.1 ms | 3,744.7 ms |
| Employees, commit | 118.5 ms | 271.5 ms |
| Employees, close | 364.6 ms | 15.6 ms |

On Sakila, ztsql loaded the tables, rows, views and triggers 23.1 ms
sooner. Startup and close together took 58.6 ms longer, and building
123,568 secondary index entries took 37.5 ms longer.

On Northwind, ztsql saved 486 ms loading the 609,283 rows of
`Order Details` and 24 ms at commit. Startup and close together took
89 ms longer. The other two loading stages took 23 ms longer in total.

On Employees, ztsql saved about 1,052 ms on the 2,844,047 inserts into
`salaries`, 419 ms on the first five tables and the `salaries` schema,
and 153 ms at commit. Startup and close together took 377 ms longer.
Closing the database took between 114 and 365 ms in ztsql.

## Small queries after import

The Sakila range workload varies the bounds in `SELECT * FROM film WHERE film_id
BETWEEN 2 AND 51`. The scan starts with a small buffer and grows it
on demand. The workload steps through all rows and reads the first column.
With these bounds, both engines returned the same 50 film IDs.

The Sakila join exposes a separate plan choice. Run the following on the freshly
imported database, using `EXPLAIN QUERY PLAN` for SQLite.

```sql
EXPLAIN ANALYZE
SELECT COUNT(*)
FROM rental r
JOIN inventory i ON r.inventory_id = i.inventory_id
JOIN film f ON i.film_id = f.film_id
WHERE f.film_id BETWEEN 100 AND 200;
```

ZoneTree.Sql joins 16,044 rentals to 4,581 inventory rows before applying the
film restriction. SQLite starts with the range on `idx_fk_film_id`. Adding the
equivalent predicate `AND i.film_id BETWEEN 100 AND 200` as a diagnostic makes
ZoneTree.Sql seek 454 inventory entries and probe `idx_rental_fk_inventory_id`.
Both plans return 1,580. Propagating the range through the inner join remains
a planner opportunity.
