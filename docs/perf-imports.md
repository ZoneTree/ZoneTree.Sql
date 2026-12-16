# SQL import performance on Sakila, Northwind and Employees

**ZoneTree.Sql imported all 3_919_015 rows in the Employees database in
4.23 seconds** and used **32.9% less disk space** than SQLite.
Its command-line tool, ztsql, took **23.7% less time on Employees** and
**36.2% less time on Northwind** than sqlite3. On both databases, the
slowest ztsql run finished before the fastest sqlite3 run.

SQLite finished the smallest dump, Sakila, 51 ms sooner and used less peak
memory on all three databases.

[Full results](#full-results) · [Run the full suite](#run-the-full-suite) · [Query performance](perf-query.md)

## Import time

We timed each command from startup through shutdown, including schema
creation, inserts, index builds and commit. Both CLIs used WAL with
`synchronous=NORMAL`. Each trial started with a fresh database.

![Median import times in milliseconds. ztsql and sqlite3 took 177 and 125 on Sakila, 750 and 1_176 on Northwind, and 4_229 and 5_543 on Employees.](images/import-time.svg)

On Employees, that works out to **926_654 rows per second** for ztsql
and **707_076** for sqlite3. Each dump uses a separate SQL `INSERT`
for every row and a single transaction for the whole file.

## Disk usage after shutdown

The Employees database occupied **159.91 MiB** with ztsql and
**238.39 MiB** with sqlite3. SQLite produced smaller databases on Sakila
and Northwind.

![Allocated disk space after shutdown. ztsql used 2.47× as much space on Sakila, 2.67× as much on Northwind and 32.9% less on Employees.](images/import-disk.svg)

The runner measures the entire database, including any remaining log
files, before reopening it. It requests no extra checkpoint or compaction.

## Memory during import

On Employees, ztsql peaked at **1_288 MiB** and sqlite3 at
**759 MiB**. Looking only at the sqlite3 process would show
6.97 MiB and miss most of the memory Linux used to cache the files.

![Peak memory including file cache. ztsql used 4.00× as much as sqlite3 on Sakila, 3.45× on Northwind and 1.70× on Employees.](images/import-memory.svg)

Linux can reclaim clean cache pages under pressure. These peaks describe
this run and do not establish a minimum RAM requirement.

## Full results

Each value is the median of nine imports per engine and database unless
a range is shown. Percentages use unrounded medians relative to sqlite3.
We measured elapsed time, peak memory and allocations in separate passes.

<details>
<summary>Import times and throughput</summary>

| Database | CLI | Rows | Median | Fastest–slowest | Rows/s |
| --- | --- | ---: | ---: | ---: | ---: |
| Sakila | ztsql | 46_273 | 177 ms | 171–190 ms | 261_998 |
| Sakila | sqlite3 | 46_273 | 125 ms | 116–127 ms | 369_841 |
| Northwind | ztsql | 625_890 | 750 ms | 634–784 ms | 834_127 |
| Northwind | sqlite3 | 625_890 | 1_176 ms | 1_167–1_198 ms | 532_351 |
| Employees | ztsql | 3_919_015 | 4_229 ms | 3_752–4_516 ms | 926_654 |
| Employees | sqlite3 | 3_919_015 | 5_543 ms | 5_486–5_680 ms | 707_076 |

</details>

<details>
<summary>Allocated disk space and file sizes in MiB</summary>

Allocated space includes filesystem blocks for directories. File sizes
sum the lengths of regular files. Both measurements exclude the input
dump and benchmark files.

| Database | ztsql on disk | sqlite3 on disk | ztsql file sizes | sqlite3 file sizes |
| --- | ---: | ---: | ---: | ---: |
| Sakila | 13.34 | 5.41 | 13.30 | 5.41 |
| Northwind | 62.11 | 23.29 | 62.07 | 23.29 |
| Employees | 159.91 | 238.39 | 159.85 | 238.39 |

</details>

<details>
<summary>Peak total memory, file cache and process RSS in MiB</summary>

| Database | CLI | Peak total | Peak file cache | Peak process RSS |
| --- | --- | ---: | ---: | ---: |
| Sakila | ztsql | 79.04 | 17.73 | 77.27 |
| Sakila | sqlite3 | 19.78 | 15.30 | 8.07 |
| Northwind | ztsql | 304.67 | 98.68 | 219.24 |
| Northwind | sqlite3 | 88.24 | 83.36 | 6.66 |
| Employees | ztsql | 1_287.59 | 437.66 | 858.30 |
| Employees | sqlite3 | 759.23 | 741.76 | 6.97 |

Linux [cgroup v2](https://docs.kernel.org/admin-guide/cgroup-v2.html#memory)
records peak total memory for each CLI and its launchers, including file
cache and kernel memory. For each peak memory trial, the runner makes a
private copy of the dump and asks Linux to evict its cached pages before
the import starts.

The runner samples file cache about every 5 ms, so it can miss short
spikes. RSS counts resident pages mapped into the CLI. The three
measurements overlap and can peak at different times.

</details>

<details>
<summary>Heap allocations in MiB</summary>

| Metric | Sakila | Northwind | Employees |
| --- | ---: | ---: | ---: |
| ztsql cumulative managed allocations | 71.67 | 299.68 | 2_293.23 |
| sqlite3 cumulative native allocations | 138.41 | 1_724.98 | 2_230.89 |
| ztsql live managed heap after close and GC | 5.50 | 2.76 | 5.04 |
| sqlite3 peak native heap | 3.18 | 2.22 | 2.22 |

Cumulative allocations include memory allocated and freed repeatedly.
ztsql counts managed allocations across all threads and measures the
live heap after a full collection. For sqlite3, glibc's `libmemusage`
records native allocations and peak outstanding heap bytes. The two
profilers cover different heaps.

</details>

## Run the full suite

On Linux x64, install the .NET 11 SDK, Clang, zlib development headers,
Python 3.10+ and the `sqlite3` CLI. From the repository root on an idle
machine, run

```bash
python3 scripts/bench-import.py
```

The [runner](../scripts/bench-import.py) fetches the dumps, verifies their
checksums and publishes ztsql in Release Native AOT. It alternates engines,
verifies WAL and `synchronous=NORMAL` and reopens every database to check
each table's row count. **All table counts matched.**

Find the individual measurements in `.tmp/import-bench/results/imports.csv`.
The full run also generates the SVGs. To redraw them from the saved CSV
and refresh this page's images, run

```bash
python3 scripts/bench-import.py --phase charts
cp .tmp/import-bench/results/import-*.svg docs/images/
```

<details>
<summary>Quick checks and memory prerequisites</summary>

For one timing and disk measurement per engine, use a separate directory
to preserve the full report.

```bash
python3 scripts/bench-import.py --work .tmp/import-quick --runs 1 --memory-runs 0
```

Peak total memory and its chart require Linux cgroup v2 with `memory.peak`
and a working `systemd-run --user --scope`. Peak RSS requires GNU or BusyBox
`time`. SQLite allocation profiling requires glibc's `libmemusage.so`.
The script reports unavailable metrics.

For just the Employees peak measurements after a full run, use

```bash
python3 scripts/bench-import.py --work .tmp/import-bench --footprint-only --runs 9 \
  --ztsql .tmp/import-bench/cli/ztsql .tmp/import-bench/dumps/employees.sql
```

</details>

<details>
<summary>Test environment and transaction behavior</summary>

The machine has a 20-core Intel Core Ultra 7 265KF, 62 GiB of RAM and NVMe
storage. We used .NET 11 Release Native AOT with workstation GC and SQLite
3.53.4. The build uses the ZoneTree package pinned in `Directory.Packages.props`.
The CLI uses the local [ZoneTree.Sql.Server](https://github.com/ZoneTree/ZoneTree.Sql.Server)
client when that repository is alongside this one, as it was for this run.
Otherwise it uses the pinned client package.

Both engines import one dump in one serializable transaction. ztsql can
parse batches of inserts in parallel while executing statements in file
order. It validates dates and timestamps as typed values. SQLite stores
the corresponding values in these dumps as text.

ZoneTree.Sql uses [optimistic MVCC](design.md#5-transactions). It tracks
versioned rows and index entries for conflict detection and rollback.
Readers can keep their snapshots and writers can work on unrelated data
concurrently. Schema changes are serialized. SQLite in WAL mode also
supports concurrent readers and [allows one writer at a time](https://www.sqlite.org/isolation.html).
This benchmark measures one importing session per database.

</details>

## Sample databases and preparation

To download just the SQL dumps, run

```bash
python3 scripts/fetch-import-dumps.py
```

The [download script](../scripts/fetch-import-dumps.py) verifies the SHA-256
of each source and the resulting SQL. It reuses matching files in
`.tmp/import-bench/dumps/` and refuses to replace a different file.
The dumps occupy about 304 MiB. All three disable foreign key checks
during import.

| Source | Preparation |
| --- | --- |
| [Sakila, Bradley Grant](https://github.com/bradleygrant/sakila-sqlite3) ([license](https://github.com/bradleygrant/sakila-sqlite3/blob/main/LICENSE)) | Export with `sqlite3 .dump`. Declare both film descriptions as `TEXT` in place of `BLOB SUB_TYPE TEXT`. Compare the text column `cu.active` with `'1'` in the `customer_list` view. |
| [Northwind, JP White](https://github.com/jpwhite3/northwind-SQLite3) ([license](https://github.com/jpwhite3/northwind-SQLite3/blob/main/LICENSE)) | Export the 13 user tables and their data with Python's `sqlite3.Connection.iterdump()`. Omit the 17 views and the `sqlite_sequence` restoration block. |
| [Employees, siara-cc](https://github.com/siara-cc/employee_db) ([CC BY-SA 3.0](https://creativecommons.org/licenses/by-sa/3.0/)) | Decompress and export with `sqlite3 .dump`. Single-quote the gender literals in the `CHECK` constraint and declare `salaries.salary` as `INTEGER`. All 2_844_047 salaries are integers. The `DATE` columns are unchanged. |

The prepared Employees dump needs no `PRAGMA number_type`. For other dumps
with bare `NUMBER` columns, see [choosing a type for NUMBER](compatibility.md#choosing-a-type-for-number).
