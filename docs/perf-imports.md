# Importing SQL dumps with ztsql

Both CLIs use **WAL with `synchronous=NORMAL`**. The times below are medians
of nine imports into fresh databases. They include startup, database setup,
schema, rows, indexes, commit and shutdown. Lower times are better.

| Dump | Rows | ztsql | sqlite3 | Extra time in ztsql |
| --- | ---: | ---: | ---: | ---: |
| Sakila | 46,273 | 235 ms | 127 ms | 108 ms (85%) |
| Northwind | 625,890 | 1,309 ms | 1,188 ms | 121 ms (10%) |

Sakila took almost twice as long in ztsql. On both dumps ztsql spent more
time on startup, loading data and shutdown, and less on commit.

## Import memory

Each figure is the median of nine imports into fresh databases, in MiB.
The benchmark runs timing, peak resident memory and allocation profiling
separately. Only the allocation pass enables the profilers or forces a GC.

| Metric | Sakila | Northwind |
| --- | ---: | ---: |
| ztsql peak RSS | 82.68 | 257.74 |
| sqlite3 peak RSS | 8.12 | 6.65 |
| ztsql cumulative managed allocations | 237.88 | 2,124.34 |
| sqlite3 cumulative native heap allocations | 138.41 | 1,724.98 |
| ztsql live managed heap after close and GC | 5.31 | 2.06 |
| sqlite3 peak native heap | 3.18 | 2.22 |

**Peak RSS** is the most useful comparison of process memory. It includes
resident code, stacks, managed and native data through shutdown. On Northwind,
ztsql reached about 39 times SQLite's peak RSS.

**Cumulative allocations** count bytes over the life of each CLI, including
memory allocated and freed repeatedly. The counters cover different heaps.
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

We built ztsql from the local ZoneTree.Sql and ZoneTree sources using
.NET 11 Native AOT (Release, Linux x64, workstation GC). The machine had
an Intel Core Ultra 7 265KF, NVMe storage and SQLite 3.53.4.

Run from the repository root with ZoneTree checked out at `../ZoneTree`
and `dumps` set to the directory containing the edited SQL files. Both files
set `PRAGMA foreign_keys=OFF` and use one transaction per file with one
literal `INSERT` per row. The commands below use the ZoneTree.Sql working
tree and the latest committed local ZoneTree source in a temporary copy.
`UsePackages` selects the packaged server client independently of the
embedded storage engine.

```bash
mkdir -p .tmp
build=$(mktemp -d "$PWD/.tmp/import-XXXXXX")
rsync -aR --exclude=bin --exclude=obj .editorconfig LICENSE README.md \
  Directory.*.props src/ZoneTree.Sql tools/ZoneTree.Sql.Cli "$build/ZoneTree.Sql/"
mkdir "$build/ZoneTree"
git -C ../ZoneTree archive HEAD .editorconfig LICENSE README.md \
  src/Directory.Packages.props src/ZoneTree | tar -xf - -C "$build/ZoneTree"
sed -i 's|<PackageReference Include="ZoneTree" />|<ProjectReference Include="../../../ZoneTree/src/ZoneTree/ZoneTree.csproj" />|' \
  "$build/ZoneTree.Sql/src/ZoneTree.Sql/ZoneTree.Sql.csproj"
dotnet publish "$build/ZoneTree.Sql/tools/ZoneTree.Sql.Cli" -c Release -r linux-x64 \
  -p:UsePackages=true --disable-build-servers -p:UseSharedCompilation=false -o "$build/cli"
python3 scripts/bench-import.py --runs 9 --ztsql "$build/cli/ztsql" \
  "$dumps/sakila.sql" "$dumps/northwind/northwind-clean.sql"
```

By default, each memory pass uses the same run count as the timer.
`--memory-runs` sets it independently. Use `--memory-runs 0` for timing
alone. Peak RSS uses GNU or BusyBox `time` on Linux. Allocation profiling
uses `ztsql --memory-stats` and glibc's `libmemusage.so` for sqlite3.

The script alternates engines and checks that each import connection reports
`journal_mode=wal` and `synchronous=1`. After each process exits, it reopens
the database and checks every table's row count against SQLite. All counts
matched. Separate checks on both engines returned `ok` from
`PRAGMA integrity_check` and matching names for the user-defined indexes,
views and triggers.

## What the comparison measures

Both engines import the same SQL in one atomic, serializable transaction.
The times answer how long a user waits for each CLI to finish. A single
session pays for concurrency control but cannot show how much work other
sessions could do during the import.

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

The script leaves automatic checkpoints enabled. Neither dump triggered a
ZoneTree segment merge. The engines also do different work when binding
literals. For example, ZoneTree.Sql validates timestamps and stores typed
values. SQLite stored Sakila's timestamp values as text.

## Where the time goes

A separate diagnostic fed each dump to the CLI over stdin in sections.
The timer for each section stopped when the CLI returned the result of a
`SELECT 999` marker. Startup includes the first marker, and close runs from
EOF to process exit. These are independent medians of five runs. The input
method and marker queries differ from the file benchmark, so the sections
need not add up to the totals above.

| Section | ztsql | sqlite3 |
| --- | ---: | ---: |
| Sakila, startup | 26.7 ms | 7.0 ms |
| Sakila, tables, rows, views and triggers | 132.3 ms | 82.8 ms |
| Sakila, 24 secondary indexes | 41.1 ms | 14.3 ms |
| Sakila, commit | 10.3 ms | 11.5 ms |
| Sakila, close | 28.9 ms | 0.7 ms |
| Northwind, startup | 34.9 ms | 7.2 ms |
| Northwind, through the `Order Details` schema | 8.1 ms | 1.7 ms |
| Northwind, `Order Details` inserts | 1,180.9 ms | 1,089.6 ms |
| Northwind, remaining tables starting with `Orders` | 64.0 ms | 36.5 ms |
| Northwind, commit | 17.7 ms | 41.0 ms |
| Northwind, close | 45.5 ms | 1.8 ms |

On Sakila, startup and close together took about 48 ms longer in ztsql.
Loading the tables, rows, views and triggers took about 49 ms longer.
Building 123,568 secondary index entries took 27 ms longer. The index
builder reuses buffers across statements and sorts the positions of the
entries before writing them in batches.

Garbage collection can fall on either side of the last index statement.
In a separate CPU profile of 23 Sakila imports, all 11 commits that took
over 10 ms showed garbage collection during commit. The other 12 took
under 3 ms. For that reason, consider index creation and commit together
when evaluating changes to the index builder.

On Northwind, startup and close together took about 71 ms longer in ztsql.
The 609,283 single-row inserts into `Order Details` took 91 ms longer.
Commit finished 23 ms sooner.

## Small queries after import

The Sakila range workload varies the bounds in `SELECT * FROM film WHERE film_id
BETWEEN 2 AND 51`. The scan starts with a small buffer and grows it
on demand. The workload steps through all rows and reads the first column.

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
