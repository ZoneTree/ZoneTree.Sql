# Differences from SQLite

ZoneTree.Sql uses SQLite syntax with strict column types. The [dialect policy](design.md#6-types-and-semantics)
prioritizes predictable results, data integrity and stable column metadata. Review these differences
when porting queries or [importing a dump](compatibility.md).

## Typing

| Behavior | SQLite | ZoneTree.Sql |
| --- | --- | --- |
| Column types | Any value in any column (affinity) | Every column has one type, as in `STRICT` tables; a value that does not convert losslessly is a `DataType` constraint error |
| A column without a type | Allowed | An error: `missing datatype` |
| `COALESCE`, `IFNULL`, `CASE`, `IIF`, scalar `MIN`/`MAX` results | The type of the value chosen | The common type of the arguments. `COALESCE(-14, AVG(x))` is `REAL`, so `69 / COALESCE(-14, AVG(x))` is a real division, as in PostgreSQL |
| `NULLIF(a, b)` | Returns NULL for equal values and `a` otherwise | Requires compatible arguments. When they compare unequal, the first value keeps its type and precision. For example, `NULLIF(3, 0.5)` returns the integer `3`. |
| The columns of `UNION`, `UNION ALL`, `INTERSECT`, `EXCEPT`, and of a recursive CTE's two parts | Each value keeps its type | Numbers widen and `DATE` can widen to `TIMESTAMP`. Incompatible types require an explicit `CAST`. `WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 0.5 FROM c WHERE x < 3)` is `REAL`, so its first row reads `1.0` |
| `ORDER BY` in a recursive CTE | Picks the queued row the recursion takes next, one row at a time | Refused: the recursion takes each step's rows at once. `LIMIT` and `OFFSET` there are SQLite's: `LIMIT` bounds the rows the CTE produces and stops the recursion, and `OFFSET`'s rows are skipped from its result but still recur |
| Literal `ORDER BY` terms on limited `UPDATE` and `DELETE` | Builds with this extension can accept string literals and interpret integers as positions | Rejected before writing. Use an explicit column or expression to select the target rows. |
| `'1' + 1` | 2 | 2: an untyped literal adapts to its context |
| Concatenating two BLOBs | The result is TEXT | The result is a BLOB. All bytes are preserved, including zeros. Concatenation with TEXT still returns TEXT. |
| `text_column = integer_column` | Compares by affinity | A type error that suggests a `CAST` |
| `CAST(x AS INTEGER)` | Reads the integer prefix of text, so `'1.5e2'` gives `1` and `'abc'` gives `0`. Overflow clamps to the nearest limit. | Text and UTF-8 BLOBs must spell a whole number. `'1.5e2'` gives `150`. `'123.99'` and `'15kg'` raise an error. Numeric `REAL` and `DECIMAL` values truncate toward zero, so `-123.99` gives `-123`. An integer outside the signed 64-bit range raises an error. `NULL` stays `NULL`. |
| `CAST(x AS DECIMAL)` and `CAST(x AS REAL)` | Reads a leading number and returns zero if there is none. | Text and UTF-8 BLOBs must spell a complete number. Surrounding whitespace, signs and exponents are allowed. `'12kg'`, `'bad'` and empty strings raise an error. `NULL` stays `NULL`. |
| `CAST(text AS BOOLEAN)` | `BOOLEAN` has numeric affinity. `'true'` converts to zero. | Accepts `'true'`, `'false'`, `'1'` and `'0'` with any case and surrounding whitespace. Other text raises an error. Plain conditions still read a leading number. |
| A literal of another storage class: `'hello' = int_column` | False | False: values of different storage classes never compare equal, and order numbers before text before blobs |
| Integer overflow in `+`, `-`, `*` | The result becomes `REAL` | An error: `integer overflow` |
| `date()`, `time()`, `datetime()`, `CURRENT_DATE`, `CURRENT_TIME`, `CURRENT_TIMESTAMP` | TEXT | TEXT, as in SQLite. Beside a `DATE`, `TIME` or `TIMESTAMP` value (a column default, an `INSERT`, a comparison, `BETWEEN`, `IN`, `CASE`, `COALESCE`) the text takes the type it spells, as a literal adapts: `created_at TIMESTAMP DEFAULT CURRENT_TIMESTAMP` and `WHERE day >= date('now', '-7 days')` need no `CAST` |
| `typeof()` | `integer`, `real`, `text`, `blob`, `null` | Those, plus `boolean`, `decimal`, `date`, `time`, `timestamp`, `uuid` |
| `json_extract(j, path)`, `j ->> path` | The JSON value's own type: `1`, `1.5`, `'x'` | Returns TEXT such as `'1'`, `'1.5'` and `'x'`. JSON `true` and `false` read as `'1'` and `'0'`. Use `CAST(j ->> 'n' AS INTEGER)` for whole numbers. |
| `DECIMAL(p, s)` | NUMERIC affinity: precision and scale are ignored | As PostgreSQL's `numeric(p, s)`: a stored value rounds half away from zero to `s` places, keeping `p - s` or more integer digits is a `numeric field overflow`, and it reads back with `s` places (`2.50`, not `2.5`); `DECIMAL(p)` is `DECIMAL(p, 0)`. `CAST(x AS DECIMAL(p, s))` rounds and checks the same way. A `REAL` converts through the 15 digits it shows, as PostgreSQL converts float8, so `1.005` stores as `1.01` |
| A numeric literal stored in a `DECIMAL` column | Its nearest double | The value 123_456_789.123456789 keeps every digit |
| `json_each`, `json_tree`: `key` | INTEGER for array elements, TEXT for object members | TEXT for both: `'0'`, `'1'`, ...; `value` and `atom` are TEXT as `->>` returns them |

`INSERT` and `UPDATE` require lossless conversion to an `INTEGER` column. They accept `'123.00'` and
`'1.5e2'` and reject both `1.5` and `'1.5'`. To discard the fraction of a numeric value explicitly,
use `CAST(1.5 AS INTEGER)`. The numeric accessors (`GetInt64`, `GetDouble`, `GetDecimal` and their
`SqlValue` equivalents) and `printf('%d', …)` still read a leading number from text.

For CSV imports, use `CAST(NULLIF(amount, '') AS DECIMAL)` if an empty field means `NULL`.
An out-of-range value such as `CAST('1e400' AS REAL)` raises a range error.

## Expressions and functions

| Expression | ZoneTree.Sql behavior |
| --- | --- |
| `x IN (SELECT … UNION ALL SELECT …)` | Compare with the exposed result column. Its collation comes from the first SELECT. Later terms can affect set operations and sorting without overriding the membership comparison. Use an explicit `COLLATE` on `x` to choose another comparison. |
| `date('2024-02-31')` | Returns NULL. Date functions validate the input day before applying modifiers. A timestamp can use whitespace or a single `T` between date and time. Repeated `T` separators and a trailing `T` are invalid. Explicit month arithmetic keeps its calendar overflow rules. |
| `hex(NULL)` | Returns NULL. `hex(X'')` returns empty text. Use `coalesce(hex(value), '')` to treat them alike. |
| `printf` and `format` | Unknown or incomplete directives raise a SQL error. Write `%%` for a literal percent sign. Text precision limits UTF-8 bytes and preserves complete code points. The `!` flag counts code points. |
| Embedded zeros in formatted text | `%s` and `%z` preserve zeros. `%Q` uses a complete `unistr(...)` expression when needed. Plain `%q` and `%w` reject fragments containing a zero. Binary inputs used as text must be valid UTF-8. |

## Constraints

| Behavior | SQLite | ZoneTree.Sql |
| --- | --- | --- |
| Foreign keys | Off unless `PRAGMA foreign_keys = ON` | On by default (`Foreign Keys=false` or the PRAGMA turns them off) |
| `pragma_foreign_key_check()` when a table or view has the same name | The object hides the function | Parentheses select the built-in function. The bare name selects the object. |
| Checking a temporary child table | `pragma_foreign_key_check('child', 'temp')` | `temp.pragma_foreign_key_check('child')` |
| Changing `PRAGMA foreign_keys` in a transaction | Silently ignored | An error unless the value already matches. Set it before `BEGIN` or the outermost `SAVEPOINT`. The same rule applies to `session.ForeignKeys`. |
| Primary key columns | May hold NULL in rowid tables (a legacy bug) | `NOT NULL` |
| Conflict policies in triggers | The outer statement's explicit policy takes precedence | An explicit policy on a trigger step takes precedence. Steps without one inherit the nearest enclosing policy. For example, an outer `OR REPLACE` preserves an inner `OR IGNORE`. |

## Statements

| Behavior | SQLite | ZoneTree.Sql |
| --- | --- | --- |
| Repeated names in `JOIN ... USING(k,K)` | Accepts the repeated key | A binding error. List each key once. Names are compared case-insensitively. |
| A subquery in `UPDATE ... SET` or `WHERE` that reads the updated table | Each row sees the rows updated before it | Every row sees the table as the statement began, as in PostgreSQL |
| An interrupted `INSERT`, `UPDATE` or `DELETE` in an explicit transaction | Rolls the whole transaction back | Undoes the statement only, as any failed statement; the transaction stays open |
| A query still in its rows when its transaction commits or rolls back | Reads on, unless a `ROLLBACK` undid a schema change | Reads on in a read-only transaction; in a read-write one, keeps the rows it holds and fails with `Misuse` when it needs to read the transaction again (design §5.1) |
| TEMP tables on a read-only database or session | Allowed: the temp schema is a separate file | Refused with `ReadOnly`: TEMP rows are stored in the database's tree |
| A statement's memory | Bounded by the process's heap limits (`sqlite3_hard_heap_limit64`); sorts and temporary b-trees use temp files (`temp_store`) | Unbounded by default. Under `Query Memory Limit` or `PRAGMA query_memory_limit` (an extension), sorts, hash aggregates, hash joins, DISTINCT and set operations spill to disk with the same results, and other rows past the limit fail the statement with `NoMem` (design §9.5) |
| How deeply a statement nests | An expression up to 1_000 levels (`SQLITE_MAX_EXPR_DEPTH`), 500 compound terms, 64 tables in a join, triggers 1_000 deep | 400 levels in all, a query, view or join counting two, so that a thread pool's stack holds them (design §7): past them `Expression tree is too large (maximum depth 400)`, or for triggers and foreign key actions `too many levels of trigger recursion`. A thread with a smaller stack fails sooner with the same errors |
| `EXPLAIN` of a statement without a plan: DDL, `PRAGMA`, transaction control, administration | Lists the statement's bytecode | Refused when it is prepared: `EXPLAIN` shows the plan of a query, an `INSERT`, an `UPDATE` or a `DELETE` |
| Administration statements: `CREATE DATABASE`, `ALTER DATABASE … SET OFFLINE` or `SET ONLINE`, `DROP DATABASE`, `BACKUP DATABASE`, `CREATE USER`, `ALTER USER`, `DROP USER`, `GRANT`, `REVOKE`, `KILL [SESSION]`, `SHUTDOWN` | None: SQLite has no server, no users and no sessions to administer | ZoneTree.Sql's own, for a server: it parses them and passes their arguments to the session's host (`ZoneTreeSqlSession.Administration`, an `IZoneTreeSqlAdministration`), which authorizes and runs them, as ZoneTree.Sql.Server does. Without a host they fail as not supported. They run outside transactions, failing inside one; `BACKUP DATABASE` and `SHUTDOWN` return one row. A parameter may stand in for the value of `PASSWORD`, `TO`, `KILL` and `WITH TIMEOUT` |
| `PRAGMA threads` | The default of 0 disables auxiliary threads. Sorts can use up to the set number, clamped to `SQLITE_MAX_WORKER_THREADS`. | Defaults to `MaxDegreeOfParallelism - 1` (up to 15). Selective scans, aggregates, sorts, join build sides and window functions can use that many auxiliary threads (design §9.6). Accepts 0 to 1_023 and rejects larger values. |

## Schema

| Behavior | SQLite | ZoneTree.Sql |
| --- | --- | --- |
| Application-defined table-valued functions | Virtual tables (`sqlite3_create_module`), eponymous ones called as `FROM f(args)` | `ZoneTreeSqlDatabase.CreateTableFunction`: columns declared when registered, rows a callback adds for the session that runs the query, once per execution without arguments; queries filter, sort, join and limit them. No `xBestIndex`: a `WHERE` filters the rows the callback gave |
| Application-defined functions in index expressions | Allowed when deterministic | Direct calls in index expressions are rejected. CHECK constraints, generated columns and partial-index `WHERE` can use deterministic functions. Register the same implementation on reopen. After replacing a function used by a partial-index predicate or an indexed virtual column, run `REINDEX` on the affected indexes before writing to the table. |
| `VACUUM` | Rebuilds the file | Writes memory segments to disk and merges the disk segments into one; without it they merge size-tiered in the background |
| `VACUUM INTO 'path'` | Writes a compacted copy to a new file | Writes a compacted copy, from one snapshot, to a new directory; TEMP tables stay out, as in SQLite |
| `ANALYZE` | Gathers statistics into `sqlite_stat1` | Gathers row counts and per-column distinct values and NULLs, which the planner uses; there is no `sqlite_stat1` table |
| Large values | Spill to overflow pages; `sqlite3_blob` reads part of one by rowid, and Microsoft.Data.Sqlite's `GetStream` uses it when the results hold the row's rowid | Past `Out Of Row Threshold` (4_096 bytes), stored in 64 KiB chunks out of row (design §3.1). ADO.NET's `GetStream`, `GetBytes` and `GetChars` read only the chunks a part needs, for any value a query returns unchanged, with or without the rowid in the results; in a read-write transaction the query reads whole values |
| A database | One file | A directory, or one file with `Single File=True` (a ZoneTree single-file container, design §2.7) |
| `sqlite_version()` | The version of the SQLite library | Always `3.46.0`: the SQLite feature level ZoneTree.Sql speaks, for tools and ORMs that check the version before they use newer syntax such as `RETURNING`, `DROP COLUMN`, `STRICT` tables or `->>`. It is not the engine. `zonetree_sql_version()` returns ZoneTree.Sql's own version, which ztsql's `.info` shows |

## Results in sqllogictest

SQLite's sqllogictest corpus, run by `tools/ZoneTree.Sql.Slt`:

| Part | Records | Passed |
| --- | ---: | ---: |
| `select1`–`select5` | 10_706 | 100% |
| `evidence` | 404 | 100% |
| `index` | 2_058_307 | 100% |
| `random` | 3_870_377 | 99.998%: the 82 others are the `COALESCE`/`CASE` typing difference above |
