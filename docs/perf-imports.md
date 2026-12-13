# Importing SQL dumps with ztsql

The edited Sakila and Northwind dumps use one transaction per file and one literal
`INSERT` per row. Both start with `PRAGMA foreign_keys=OFF`. These measurements use
the embedded CLI on Linux x64 (Native AOT, workstation GC) and SQLite 3.53.4 with
each engine's default durability settings. They include process startup, schema,
data, indexes, commit and close. Neither command adds a checkpoint.

| Dump (SHA-256 prefix) | Rows | ztsql 1.0.2 | Updated ztsql | sqlite3 |
| --- | ---: | ---: | ---: | ---: |
| Sakila (`dc3d817aed5b`) | 46,273 | 1.278 s | 0.406 s | 0.115 s |
| Northwind (`97387c23b22d`) | 625,890 | 15.165 s | 2.066 s | 1.162 s |

The table gives medians of three runs per engine. The script starts with a fresh
database for every run and checks each table's row count against SQLite after
the timer stops. To compare the installed release with a local build, set
`dumps` to the directory containing the two edited files and run from the repo root.
The dumps are external inputs.

```bash
dotnet publish tools/ZoneTree.Sql.Cli -c Release -r linux-x64 -p:UsePackages=true -o .tmp/ztsql-final
python3 scripts/bench-import.py --ztsql ztsql --ztsql .tmp/ztsql-final/ztsql \
  "$dumps/sakila.sql" "$dumps/northwind/northwind-clean.sql"
```

In 1.0.2 even a single insert could allocate buffers for 2,048 rows. Changing
the literals missed the SQL text cache, so the engine planned each row from
scratch and cached thousands of single-use statements. The session now reuses
the previous insert plan for literal rows with the same target and columns
once the caller disposes the statement. Each row still goes through type
conversion and the ordinary write path. The CLI also reuses the statement
boundaries it found while reading the script.

For the first 40,000 Northwind `Order Details` inserts, allocations fell from
202,318 to 3,931 bytes per row. This probe prepared and executed each statement
separately in one in-memory transaction and measured the calling thread with
`GC.GetAllocatedBytesForCurrentThread`.

To locate the remaining gap, a separate run fed each script to the CLI over
stdin in sections, timing through a `SELECT 999` after each section. Median
times across three runs show where the engines still differ.

| Section | Updated ztsql | sqlite3 |
| --- | ---: | ---: |
| Northwind, 609,283 `Order Details` inserts | 1,726 ms | 1,147 ms |
| Northwind, remaining tables starting with `Orders` | 243 ms | 40 ms |
| Northwind, commit | 28 ms | 19 ms |
| Sakila, tables and rows | 200 ms | 91 ms |
| Sakila, 24 indexes | 123 ms | 14 ms |
| Sakila, commit | 16 ms | 8 ms |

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
