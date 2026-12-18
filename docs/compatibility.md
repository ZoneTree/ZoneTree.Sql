# SQL dump compatibility

ZoneTree.Sql accepts common type and function names from other databases so
that a dump needs fewer edits. The embedded engine and ZoneTree.Sql.Server
apply the same rules. Columns keep a fixed type, and an incompatible
value still fails. For a column declared as bare `NUMBER`, choose a
[mapping for the import session](#choosing-a-type-for-number).

| Source | What can stay in the SQL |
| --- | --- |
| SQLite | `unistr(...)` text literals and the AUTOINCREMENT restoration block |
| Firebird | `BLOB SUB_TYPE TEXT` |
| Oracle | `NUMBER`, `VARCHAR2`, `NVARCHAR2`, `NCLOB`, `RAW`, `LONG RAW`, `NVL` |
| SQL Server | `NTEXT`, `IMAGE`, `DATETIME2`, `SMALLDATETIME`, `REPLICATE` |
| MySQL | Text and blob size variants, `IF`, `LCASE`, `UCASE`, `REPEAT` |
| PostgreSQL | `BYTEA`, `FLOAT4`, `FLOAT8`, `CHARACTER VARYING`, `CHAR_LENGTH` |
| ClickHouse | `DateTime64` within the precision limits below |

## Import a SQLite dump

Use a fresh destination and stop on the first error. Review the SQL first,
since a dump can contain executable statements and shell commands.

With foreign keys enabled, `DROP TABLE` on a parent applies the referencing
tables' delete actions. **`ON DELETE CASCADE` can delete rows in tables
outside the dump.** If the dump changes `PRAGMA foreign_keys`, place that
change before `BEGIN` or after `COMMIT`.

```sh
sqlite3 -readonly source.db .dump > source.sql
ztsql --bail ./destination -f source.sql
ztsql ./destination -c "PRAGMA integrity_check; PRAGMA foreign_key_check;"
```

Expect `ok` from the integrity check and no rows from the foreign key check.
Compare table counts with the source. Keep the dump's transaction boundaries
and its `sqlite_sequence` block, even when an AUTOINCREMENT table is empty.

## Repeated UPDATE assignments

When `SET` names a column more than once, the last assignment wins.
For example, `UPDATE t SET x=3, x=4, x=5` stores `5`. ZoneTree.Sql validates
all assignments and evaluates only the surviving expressions against the
original row. This also applies to `UPDATE FROM`, UPSERT and aliases of
the same rowid.

## Type names

These names work in column declarations and `CAST`. The catalog keeps the
declared spelling except for bare `NUMBER` columns. The second column gives
the type used for storage, comparisons, expression binding and `typeof()`.

The complete name must match a supported type or alias. For example,
`DOUBLE PRECISION` is a recognized alias for `REAL`. `INT UNSIGNED` and
`TIMESTAMP WITH TIME ZONE` are rejected. The recognized alias
`UNSIGNED BIG INT` still maps to signed `INTEGER`. To require nonnegative
values, declare `n INTEGER CHECK (n >= 0)`. Normalize time zones before
loading timestamps. Existing columns retain their stored types. Check
stored expressions and dumps for unsupported type names before reuse.

| Accepted names | ZoneTree.Sql type | What to expect |
| --- | --- | --- |
| `NTEXT`, `NCHAR`, `NVARCHAR`, `VARCHAR2`, `NVARCHAR2`, `NCLOB` | `TEXT` | UTF-8 text. A declared length such as `NVARCHAR2(100)` is enforced: a longer value fails. |
| `CHARACTER VARYING`, `NATIONAL CHARACTER`, `NATIONAL CHAR`, `NATIONAL VARCHAR`, `NATIONAL CHARACTER VARYING`, `NATIONAL CHAR VARYING` | `TEXT` | No fixed-width padding. |
| `TINYTEXT`, `MEDIUMTEXT`, `LONGTEXT` | `TEXT` | All use the same text representation. |
| `BLOB SUB_TYPE TEXT` | `TEXT` | Stores UTF-8 text, including Sakila film descriptions. Plain `BLOB` keeps its binary type. |
| `TINYBLOB`, `MEDIUMBLOB`, `LONGBLOB`, `BYTEA`, `RAW`, `LONG RAW`, `IMAGE` | `BLOB` | Use binary parameters or literals such as `X'00FF'`. Writing text requires an explicit `CAST(value AS BLOB)` to store the UTF-8 bytes. A type alias does not decode a vendor's binary literal syntax. |
| `FLOAT4`, `FLOAT8` | `REAL` | Both use 64-bit floating point. No rounding to 32 bits. |
| `NUMBER` column | `INTEGER`, `REAL` or `DECIMAL` | Requires `PRAGMA number_type` or an explicit column type. |
| `NUMBER(p)`, `NUMBER(p,s)` | `DECIMAL` | Always uses the declared precision and scale. |
| `DATETIME2`, `SMALLDATETIME`, `DATETIME64` | `TIMESTAMP` | Date and time in 100 ns ticks. No stored time zone or minute rounding. |

For `NUMBER(p,s)`, precision must be 1 through 28 and
scale must be 0 through `p`. This ensures every value of the declared size
fits. `NUMBER(p)` has scale zero. Assignments and casts round halfway values
away from zero, then check for overflow. A declaration such as `NUMBER(38)`
or `NUMBER(10,-2)` fails. Check the source range before changing it.

`DATETIME2(n)` and `DATETIME64(n)` accept a single precision from 0 through
7. The annotation does not round values. ZoneTree.Sql retains the fractional
seconds supported by `TIMESTAMP`. Convert nanosecond values and named time
zones explicitly before loading. Use a timestamp string such as
`'2026-03-01 10:11:12.1234567'`.

Converting a `TIME` or `TIMESTAMP` to text preserves every 100 ns tick.
Whole seconds have no fractional digits, exact milliseconds have three,
and finer values have seven. The CLI uses the same format for display,
CSV, JSON and SQL dumps.

An explicit offset in timestamp text is applied before storage. For example,
`'2024-01-01 01:00:00+02:00'` stores `'2023-12-31 23:00:00'`. Both the input
and its UTC instant must fit in years 1 through 9_999. Without an offset the
clock value is preserved.

### Choosing a type for NUMBER

Bare `NUMBER` gives no precision or scale. A new session rejects it in
`CREATE TABLE` and `ALTER TABLE ... ADD COLUMN` until you choose a mapping.
Check the source values before choosing. If two columns need different
types, declare their types explicitly.

| Setting | Use for |
| --- | --- |
| `PRAGMA number_type = INTEGER;` | Whole values in the signed 64-bit range |
| `PRAGMA number_type = REAL;` | Approximate values in 64-bit floating point |
| `PRAGMA number_type = DECIMAL;` | Exact values within the .NET decimal range, up to 28 or 29 significant digits |
| `PRAGMA number_type = DEFAULT;` | Require an explicit choice again |

`PRAGMA number_type;` returns the current setting. It lasts until you
change it, reset the session or disconnect. Other sessions start at
`DEFAULT`. The setting applies when the declaration executes. Existing
columns, `NUMERIC`, `DECIMAL` and sized `NUMBER` declarations keep their
types. `CAST(x AS NUMBER)` always uses `DECIMAL`, so stored expressions
behave consistently across sessions.

For example, the original Employees dump declares `salaries.salary` as
`NUMBER`. All salaries are whole values. After fixing the gender check
described [below](#what-still-needs-review), use the same integer storage
as the [import benchmark](perf-imports.md) without editing the salary type.

```sh
ztsql --bail ./destination -c "PRAGMA number_type = INTEGER" -f employees.sql
```

The catalog and `.dump` record the resolved type, so restoring the dump
requires no setting. When exporting an older database that stored bare
`NUMBER` columns as decimals, `.dump` writes `DECIMAL` for those columns.
A single-column `NUMBER PRIMARY KEY` mapped to integers is written as
`INT PRIMARY KEY` to keep its key explicit.

Use `INTEGER PRIMARY KEY` for automatic row IDs. An omitted rowid alias
receives an allocated ID even if the column declares a default. A table
constraint such as `PRIMARY KEY(id DESC)` also aliases the rowid when
`id` is declared as `INTEGER`. The inline form `id INTEGER PRIMARY KEY DESC`,
sized declarations such as `INTEGER(8)`, and keys on `WITHOUT ROWID`
tables keep explicit keys.

## Functions

| Function | Behavior |
| --- | --- |
| `CHAR_LENGTH(x)`, `CHARACTER_LENGTH(x)` | Same as `LENGTH(x)`. Counts Unicode code points in text and bytes in blobs. |
| `LCASE(x)`, `UCASE(x)` | Same ASCII case mapping as `LOWER(x)` and `UPPER(x)`. |
| `NVL(x,y)` | Same as `IFNULL(x,y)`. Evaluates `y` only for rows where `x` is NULL. |
| `IF(test,x,y)` | Same as `IIF(test,x,y)` and `CASE WHEN test THEN x ELSE y END`. Nonzero numbers select `x`. Zero and NULL select `y`. |
| `POWER(x,y)` | Existing spelling of `POW(x,y)`. |
| `LEFT(text,n)`, `RIGHT(text,n)` | Take up to `n` code points from that end. A negative count drops that many from the opposite end. |
| `REVERSE(text)` | Reverses Unicode code points. A combining mark counts separately from the character it modifies. |
| `REPEAT(text,n)`, `REPLICATE(text,n)` | Repeat text `n` times. Zero or negative counts give empty text. Results over the engine's 1_000_000_000-byte limit fail. |

Conditional expressions bind their results to a common type. For each row,
`CASE` stops at the first matching branch and evaluates only its result.
`COALESCE` stops at the first non-NULL argument. Unknown functions and type errors
can still fail during binding. The string operations above return NULL
when an argument is NULL.

### Text comparisons

Each `WHEN` in `CASE x WHEN y THEN ... END` compares `x` and `y` using the
same collation rules as `x = y`. Collations in the operand and conditions
affect only those tests. The first explicit `COLLATE` in a `THEN` or `ELSE`
value governs the text result. A `COLLATE` after `END` overrides it.

For `x IN (SELECT y ...)`, both expressions participate in choosing the
collation. An explicit `COLLATE`, including `BINARY`, takes precedence over
a column's default. The left operand wins a tie.

For a compound subquery, `IN` uses the result column's collation from the
first SELECT. To make the membership test case-insensitive, write
`x COLLATE NOCASE IN (SELECT y FROM a UNION ALL SELECT z FROM b)`.
The comparison used to eliminate duplicates in `UNION` is independent.

An `IN` list uses one collation for every item. An explicit `COLLATE` on
the left wins. Otherwise an explicit collation in the list overrides the
left operand's default. For example, `s IN ('A' COLLATE BINARY, 'Z')`
compares both values case-sensitively even when `s` defaults to `NOCASE`.
If items specify different collations, choose one on the left. Collection
parameters use the left operand's collation.

An explicit `COLLATE` inside a function can govern comparisons of its text
result. A column's default collation applies only to the input. For example,
`upper(s) = 'a'` uses binary comparison even if `s` defaults to `NOCASE`.

`MIN(k COLLATE NOCASE)` uses case-insensitive ordering to choose a value.
`MIN(k) COLLATE NOCASE` uses the ordering of `k` to choose the value and
applies `NOCASE` to comparisons of the result. The same rule applies to
`MAX` and their window forms.

### JSON values

JSON functions embed the output of another JSON function as a JSON value.
For example, `json_group_array(json('[1]'))` returns `[[1]]` for one input
row, while `json_group_array('[1]')` returns `["[1]"]`. A `CASE`, `IIF`,
`IFNULL` or `COALESCE` expression preserves the selected branch's JSON
status. This also applies to JSON aggregates used as window functions.

A direct scalar subquery such as `json_array((SELECT json_array(1)))`
preserves the inner JSON value. A scalar subquery with `ORDER BY`,
`DISTINCT` or a set operation returns ordinary SQL text, as do stored
text and columns read from a derived table. Use `json(expression)` to
validate and embed that text as JSON.

`json_extract` with multiple paths produces a JSON array, with `null` for
each missing path. A single path returns SQL text or NULL.

JSON objects preserve duplicate labels in input order. Paths read, update
or remove the first matching member. `json_each` and `json_tree` visit all
members. Their `fullkey` paths escape quotes and backslashes.

`json_set` and `json_insert` can create missing objects and arrays. For
example, `json_set('{}', '$.items[0].name', 'Ann')` returns
`{"items":[{"name":"Ann"}]}`. An index beyond the end of an array or a
path through an existing JSON null leaves that path unchanged.

`json_valid(value)` checks strict JSON text. The optional flags argument
must be an integer from 1 through 15. Bit 1 enables strict text validation.
Bits 4 and 8 request SQLite JSONB checks, so either alone returns 0 for
text. A request to validate a BLOB as JSONB or to parse text as JSON5
(bit 2) raises a SQL error.

### Window functions

- Window names must be unique within a SELECT. A derived window inherits
  the partition and can add ordering only if its base has none. Use
  `OVER name` to reference a window that already defines a frame.
- An aggregate window's `FILTER` can test a grouped aggregate, as in
  `sum(count(*)) FILTER (WHERE count(*) > 1) OVER ()`. The filter selects
  which groups contribute to the sum. All groups remain in the output.
- `LAG` and `LEAD` use the supplied default when the offset is NULL. Without
  a default they return NULL.
- `NTILE` takes the bucket count from the first ordered row in each partition.
- `NTH_VALUE` requires a positive integer position. As in SQLite, when an
  explicit `EXCLUDE` clause leaves an empty frame, the result is NULL and
  the position is not validated for that row.
- `RANGE` accepts non-negative fractional offsets with a single numeric
  ordering key. `ROWS` and `GROUPS` require non-negative integer offsets.
  A frame cannot end in an earlier boundary category than it starts in.
  For example, `CURRENT ROW AND 1 PRECEDING` is invalid, while
  `2 FOLLOWING AND 1 FOLLOWING` defines an empty frame.

### Escaped text in dumps

SQLite can emit [`unistr(...)`](https://sqlite.org/lang_corefunc.html#unistr)
when a value contains a line break or another control character. Ordinary
SQL strings keep backslashes literally. Only `UNISTR` decodes these forms.

| Escape | Meaning |
| --- | --- |
| `\0041`, `\u0041` | Four hexadecimal digits, here `A` |
| `\+01F388`, `\U0001F388` | Six or eight hexadecimal digits, here 🎈 |
| `\\` | One literal backslash |

Paired UTF-16 surrogate escapes are accepted. Malformed escapes, unpaired
surrogates and values above U+10FFFF fail. `UNISTR(NULL)` returns SQL NULL.

`UNISTR_QUOTE(x)` produces SQL source. Ordinary text uses single quotes with
doubled apostrophes. If text contains U+0000 through U+001F, the output uses
`unistr(...)` and escapes the control characters and backslashes. This also
preserves embedded NULs. Other types follow `QUOTE`, so `UNISTR_QUOTE(NULL)`
returns the four characters `NULL`. The CLI's `.dump` uses the same escaping
for text, keeping each value on one line.

```sql
SELECT hex(unistr('A\u000aB'));           -- 410A42
SELECT unistr_quote('A'||char(10)||'B');  -- unistr('A\u000aB')
SELECT left('a🎈b', 2), right('abc', -1); -- a🎈 and bc
```

## Preserving AUTOINCREMENT values

SQLite's [`sqlite_sequence`](https://sqlite.org/fileformat2.html#seqtab)
records IDs that can exceed the largest row still present. For example,
deleting order 900 leaves its ID reserved. Loading only the surviving rows
could cause the destination to issue order 900 again.

### Exporting from ZoneTree.Sql

The local and remote `.dump` commands preserve the counter for each
persistent AUTOINCREMENT table, even when every row has been deleted.
Use the read-only `PRAGMA sequence_list` to see the table names (`name`)
and current counters (`seq`). A new table starts at zero. Reading the
list consumes no IDs.

The counter reflects the current session's pending sequence imports and
the IDs allocated by the database. While the database is open, it excludes
unused IDs reserved ahead of time. After reopening, the counter starts at
the greater of the persisted reservation and the largest remaining ID.
Gaps are therefore possible after a restart.

For example, if the counter is 900, `.dump orders` writes these statements
after the table and its rows, inside the dump transaction.

```sql
DELETE FROM sqlite_sequence WHERE name = 'orders';
INSERT INTO sqlite_sequence VALUES('orders',900);
```

Each pair affects one table. Loading a single-table dump into ZoneTree.Sql
or SQLite leaves the counters for other tables intact.

### Loading a SQLite dump

ZoneTree.Sql recognizes the following block in an explicit writable
transaction. The target table must already exist and have an
`INTEGER PRIMARY KEY AUTOINCREMENT` column.

```sql
BEGIN;
CREATE TABLE orders(id INTEGER PRIMARY KEY AUTOINCREMENT, description TEXT);
INSERT INTO orders VALUES(1,'first');
PRAGMA writable_schema=ON;
CREATE TABLE IF NOT EXISTS sqlite_sequence(name,seq);
DELETE FROM sqlite_sequence;
INSERT INTO sqlite_sequence VALUES('orders',900);
PRAGMA writable_schema=OFF;
COMMIT;
INSERT INTO orders(description) VALUES('next') RETURNING id; -- 901 in this session
```

- `writable_schema=ON` is accepted only inside a transaction. The catalog
  stays protected. Reading the pragma returns `0`. The exact `CREATE TABLE
  IF NOT EXISTS` above creates no user table.
- `DELETE FROM sqlite_sequence` starts restoration. Older dumps can omit
  the pragmas and the `CREATE`. The optional `WHERE name = 'orders'` form
  restricts restoration to the named table. The delete never resets local
  counters.
- Each `INSERT` supplies one literal table name and one nonnegative signed
  64-bit integer. An explicit `(name,seq)` column list and a table name
  escaped by `unistr(...)` are accepted. Missing, temporary and ordinary
  non-AUTOINCREMENT tables fail. Arbitrary catalog updates remain unsupported.
- `writable_schema=OFF` ends the block. Values are staged until commit.
  Rollback discards pending values. Rolling back to a savepoint restores
  the block's state at that savepoint. An automatic insert in the same
  transaction observes the restored value immediately.
- Local counters only advance. Previously reserved IDs, concurrent writes,
  and reservations made before a rollback or failed commit can leave gaps.
  After reopening, the next ID can exceed the imported value plus one
  because ZoneTree.Sql reserves IDs in blocks. Exhausting the signed
  64-bit range raises `Full`.

## Migration metadata

`PRAGMA user_version`, `PRAGMA application_id` and `PRAGMA schema_version`
return zero for compatibility. Assignments fail because ZoneTree.Sql does
not persist those fields. Track migrations in an application table and
update it in the same transaction as the schema change.

## What still needs review

The source must use SQL syntax and values ZoneTree.Sql can bind. Quote text
with single quotes. For example, change the original Employees check to
`CHECK (gender IN ('M','F'))` because double quotes denote identifiers.
Translate dialect-specific syntax such as `NVARCHAR(MAX)`, vendor-specific
date constructors and binary encodings before importing. See
[differences from SQLite](differences.md) for the broader typing rules.
