# Importing SQL dumps with ztsql

The edited Sakila and Northwind dumps use one transaction per file and one literal
`INSERT` per row. Both start with `PRAGMA foreign_keys=OFF`. All ztsql timings
use the embedded CLI published with .NET 11 Native AOT (Release, Linux x64,
workstation GC). The machine has an Intel Core Ultra 7 265KF and NVMe storage.
Each CLI used its default durability settings. The clock includes process
startup, schema, data, indexes, commit and close. Neither CLI was asked to
checkpoint.

| Dump (SHA-256 prefix) | Rows | ztsql 1.0.2 | ztsql `254c01d` | Updated ztsql | sqlite3 3.53.4 |
| --- | ---: | ---: | ---: | ---: | ---: |
| Sakila (`dc3d817aed5b`) | 46,273 | 1.178 s | 0.385 s | 0.273 s | 0.115 s |
| Northwind (`97387c23b22d`) | 625,890 | 13.680 s | 1.887 s | 1.328 s | 1.134 s |

The table gives medians of three runs per engine. The script starts with a fresh
database for every run and checks each table's row count against SQLite after
the timer stops. Both updated databases also passed a separate
`PRAGMA integrity_check`. Their `.dump` contents after the header matched
1.0.2 byte for byte. To compare the installed release with a local build, set
`dumps` to the directory containing the two edited files and run from the repo root.
The dumps are external inputs.

```bash
dotnet publish tools/ZoneTree.Sql.Cli -c Release -r linux-x64 -p:UsePackages=true -o .tmp/ztsql-final
python3 scripts/bench-import.py --ztsql ztsql --ztsql .tmp/ztsql-final/ztsql \
  "$dumps/sakila.sql" "$dumps/northwind/northwind-clean.sql"
```

## What changed

In 1.0.2 even a single insert could allocate buffers for 2,048 rows. Changing
the literals missed the SQL text cache, so the engine planned each row from
scratch and cached thousands of single-use statements. The session now reuses
the previous insert plan for literal rows with the same target and columns
once the caller disposes the statement. Each row still goes through type
conversion and the ordinary write path. The CLI also reuses the statement
boundaries it found while reading the script.

For the first 40,000 Northwind `Order Details` inserts, allocations fell from
202,318 to 3,931 bytes per row by `254c01d`. This separate managed .NET 11
probe prepared and executed each statement in one in-memory transaction and
measured the calling thread with `GC.GetAllocatedBytesForCurrentThread`.

The next round removed three more sources of work.

* **Finding the first rowid.** A reverse scan for the largest rowid of a new,
  empty table could walk all 609,283 uncommitted rows in `Order Details`.
  This happened on the first insert into five subsequent tables, costing
  about 29 ms each. Skipping the scan for newly created storage brought each
  below 0.3 ms. Reopened tables recover the largest rowid from storage, and
  `AUTOINCREMENT` still respects its persisted high-water mark.
* **Parsing each row.** The CLI recognizes complete one-line inserts and
  leaves ambiguous boundaries to the script scanner. The parser reuses a
  small token buffer and skips operator precedence checks for literals that
  end a list item. Common timestamp formats are tried first.
* **Building indexes.** After a batch of index writes, small catalog updates
  run directly to avoid waking background workers and immediately waiting
  for them. Plain indexes decode only the columns they need. That last
  change alone reduced the median for Sakila's 24 indexes from 81 to 68 ms
  over seven runs.

## Where SQLite still leads

A separate diagnostic sent the scripts to each CLI over stdin in sections.
Each section ended with a `SELECT 999` and the timer stopped when its result
arrived. Startup includes the first such query. Close runs from EOF to process
exit. The independent medians of three trials need not sum to the file timings.

| Section | Updated ztsql | sqlite3 |
| --- | ---: | ---: |
| Northwind, startup | 35.5 ms | 1.4 ms |
| Northwind, through the `Order Details` schema | 8.0 ms | 1.5 ms |
| Northwind, 609,283 `Order Details` inserts | 1,187.7 ms | 1,111.8 ms |
| Northwind, remaining tables starting with `Orders` | 58.2 ms | 36.9 ms |
| Northwind, commit | 25.9 ms | 19.3 ms |
| Northwind, close | 46.1 ms | 0.6 ms |
| Sakila, startup | 33.2 ms | 1.4 ms |
| Sakila, tables and rows | 126.4 ms | 82.7 ms |
| Sakila, 24 indexes | 70.1 ms | 13.8 ms |
| Sakila, commit | 10.4 ms | 8.8 ms |
| Sakila, close | 30.2 ms | 0.5 ms |

On Northwind, startup and close together added about 80 ms, roughly as much
as the extra time for the entire `Order Details` load. In a separate Linux
`perf` profile of the native executable, 30% of main-thread CPU samples
included statement preparation, 13% included rebinding the literal values
and 28% included the transactional key check and write (`TryAdd`).

On Sakila the largest differences were startup and close (61 ms combined)
and index creation (56 ms). Of the main-thread samples inside index creation,
59% included writing the ordered batches, including time spent sorting and
deduplicating transaction keys. Gathering index entries accounted for 24%.
These samples identify where ztsql uses CPU. The section timings above
measure the wall-clock differences against SQLite.

File synchronization explains part of the cost even on NVMe. In three
separate Sakila runs, ztsql made five `fsync` calls and two `msync` calls
per run, taking 27 ms in total at the median. The first three flushed the
shared WAL manifest and the metadata of the data and system trees. Even
creating a fresh database and running only `SELECT 999` made the same seven
calls, taking 15 ms at the median. These costs depend on the filesystem
and storage device.

## Small queries after import

The Sakila range workload varies the bounds in `SELECT * FROM film WHERE film_id
BETWEEN 2 AND 51`. With a warm embedded session and a new statement for every
range, the scan previously allocated a full batch even for 50 rows. Starting
small and growing on demand cut allocations from 403 KB to 42 KB per query.
Reusing a prepared statement with bound endpoints already avoided most of that
cost. The measurement steps through all rows and reads the first column.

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
