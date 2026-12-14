![ZoneTree.Sql: high-performance SQL engine for ZoneTree](https://raw.githubusercontent.com/ZoneTree/ZoneTree.Sql/main/docs/images/banner.png)

# ZoneTree.Sql

**An embedded SQL database for .NET. SQLite's SQL with strict types, on the ZoneTree storage engine, faster than SQLite.**

[![NuGet](https://img.shields.io/nuget/v/ZoneTree.Sql.svg)](https://www.nuget.org/packages/ZoneTree.Sql/)
[![Build and Test](https://github.com/ZoneTree/ZoneTree.Sql/actions/workflows/dotnet.yml/badge.svg)](https://github.com/ZoneTree/ZoneTree.Sql/actions/workflows/dotnet.yml)
![License](https://img.shields.io/badge/license-MIT-blue.svg)
![.NET](https://img.shields.io/badge/.NET-10%20%7C%2011-512BD4.svg)
[![Join Discord](https://img.shields.io/badge/Discord-Join-5865F2?logo=discord&logoColor=white)](https://discord.gg/d9aDtzVNNv)

ZoneTree.Sql runs in your process, as SQLite does, and stores a database in a directory or a single file. You
write the SQL you know from SQLite. Underneath, [ZoneTree](https://github.com/ZoneTree/ZoneTree)'s LSM tree and
MVCC transactions let commits append to a log instead of rewriting pages, let readers never wait for writers,
and let queries run vectorized on every core.

- **Fast where applications spend their time:** commits 18 to 34 times faster than SQLite, point reads 1.5 times
  faster on one thread and 4.7 times on 16, and analytical queries 3.8 to 69 times faster
  ([numbers below](#performance)).
- **SQLite's SQL:** its grammar, functions, parameter styles, `PRAGMA`s and error codes. It passes 99.998% of
  SQLite's sqllogictest corpus (5.9 million records); the rest is one documented typing difference.
- **Strict types:** every column has one type, as in SQLite `STRICT` tables, plus `BOOLEAN`, `DECIMAL(p, s)`,
  `DATE`, `TIME`, `TIMESTAMP`, `UUID` and `JSON`.
- **ACID and serializable:** optimistic MVCC with many concurrent writers, `SERIALIZABLE` by default,
  `SNAPSHOT` on request, and transactional DDL.
- **Two APIs:** an ADO.NET provider that works with Dapper and existing ADO.NET code, and a native API whose
  typed getters and binders do not box.
- **One dependency:** the ZoneTree package. The library is AOT-compatible and trimmable, for .NET 10 and 11.

## Install

```bash
dotnet add package ZoneTree.Sql
```

The `ztsql` shell is a native .NET tool:

```bash
dotnet tool install -g ZoneTree.Sql.Cli
```

It installs a native executable, which starts in milliseconds and needs no .NET runtime, on Linux (x64,
Arm64; glibc 2.39 or later), macOS (Intel, Apple silicon) and Windows (x64), and the JIT build, which needs
.NET 11, on other platforms. Installing takes the .NET 10 SDK or later.

The [releases](https://github.com/ZoneTree/ZoneTree.Sql/releases) also have the native executables to
download, which need no .NET at all. On macOS, a downloaded `ztsql` runs after
`xattr -d com.apple.quarantine ztsql`, since it is not notarized.

## Quick start

### Native API

```csharp
using ZoneTree.Sql;

using var db = ZoneTreeSqlDatabase.Open("data/shop");
using var session = db.OpenSession();

session.Execute("""
    CREATE TABLE products (
        id INTEGER PRIMARY KEY,
        name TEXT NOT NULL UNIQUE,
        price DECIMAL(10, 2) NOT NULL
    )
    """);

session.Execute("INSERT INTO products (name, price) VALUES (?1, ?2)", "Keyboard", 49.90m);
session.Execute("INSERT INTO products (name, price) VALUES (?1, ?2)", "Mouse", 19.50m);

var count = (long)session.ExecuteScalar("SELECT count(*) FROM products");

using var query = session.Prepare("SELECT name, price FROM products WHERE price < ?1 ORDER BY name");
query.Bind(1, 30m);
while (query.Step())
    Console.WriteLine($"{query.GetString(0)}: {query.GetDecimal(1)}");   // Mouse: 19.50
```

A database serves many sessions at once; each session belongs to one thread at a time. A prepared statement
keeps its plan: bind new values, `Step` through the rows, and `Reset` it to run it again. `GetUtf8` reads text
without creating a string.

### ADO.NET

```csharp
using ZoneTree.Sql;

using var connection = new ZoneTreeSqlConnection("Data Source=data/app");
connection.Open();

using var create = connection.CreateCommand();
create.CommandText = "CREATE TABLE users (id INTEGER PRIMARY KEY, email TEXT NOT NULL UNIQUE, joined TIMESTAMP NOT NULL)";
create.ExecuteNonQuery();

using var insert = connection.CreateCommand();
insert.CommandText = "INSERT INTO users (email, joined) VALUES (@email, @joined)";
insert.Parameters.AddWithValue("@email", "ada@example.com");
insert.Parameters.AddWithValue("@joined", DateTime.UtcNow);
insert.ExecuteNonQuery();

using var select = connection.CreateCommand();
select.CommandText = "SELECT id, email, joined FROM users";
using var reader = select.ExecuteReader();
while (reader.Read())
    Console.WriteLine($"{reader.GetInt64(0)} {reader.GetString(1)} {reader.GetDateTime(2)}");
```

Dapper works on `ZoneTreeSqlConnection` as on any ADO.NET connection. The provider also has transactions,
`DbBatch`, `DbDataSource`, `DbProviderFactory` and `GetSchema`. Parameters take the `@`, `:` and `$` prefixes, and
`?` or `?NNN` positionally.

### Transactions

```csharp
// Runs the body in a transaction and commits it; on a write conflict it runs the body again.
session.Execute(tx =>
{
    tx.Execute("UPDATE accounts SET balance = balance - 25 WHERE id = 1");
    tx.Execute("UPDATE accounts SET balance = balance + 25 WHERE id = 2");
});
```

`BEGIN`, `COMMIT`, `ROLLBACK` and savepoints work as in SQLite, through SQL or `BeginTransaction`, `Commit` and
`Rollback`. A statement outside a transaction commits by itself and retries its own conflicts.

## Opening a database

| Layout | Native API | Connection string |
| --- | --- | --- |
| A directory | `ZoneTreeSqlDatabase.Open("data/app")` | `Data Source=data/app` |
| A single file | `Open(new ZoneTreeSqlOptions { DataDirectory = "app.ztdb", SingleFile = true })` | `Data Source=app.ztdb;Single File=True` |
| In memory | `ZoneTreeSqlDatabase.OpenInMemory()` | `Data Source=:memory:` |

Other connection string keys (`ZoneTreeSqlOptions` has the same settings, and more):

| Key | Values | Default |
| --- | --- | --- |
| `Mode` | `ReadWriteCreate`, `ReadWrite`, `ReadOnly`, `Memory` | `ReadWriteCreate` |
| `Cache` | `Private`, `Shared` (in-memory databases) | `Private` |
| `Synchronous` | `Off`, `Normal`, `Full` | `Normal` |
| `Write Concurrency` | `Optimistic` (many writers), `Serialized` (one writer at a time, as SQLite) | `Optimistic` |
| `Busy Timeout` | Seconds to wait for a lock | `5` |
| `Foreign Keys` | `True`, `False` | `True` |
| `Pooling` | Keep the database open after its last connection closes, so the next open is free | `True` |
| `Out Of Row Threshold` | Bytes past which a value is stored apart from its row | 4_096 bytes |
| `Query Memory Limit` | Bytes per statement, past which sorts, aggregates and joins spill to disk | `0`, no limit |
| `Temp Directory` | Where statements spill | `temp` inside a directory database, else the system's |

## Durability

| `Synchronous` | A commit survives |
| --- | --- |
| `Off` | Nothing is guaranteed: a process crash can lose the last commits |
| `Normal` | A process crash. A power loss keeps the commits up to the last sync. |
| `Full` | A power loss. Concurrent commits share one sync. |

`Off` is chosen when the database opens; `PRAGMA synchronous` switches a session between `Normal` and `Full`
at any time.

New records collect in a memory segment, logged to the write-ahead log, and move to disk in the background when
it holds `MutableSegmentMaxItemCount` records (1 million by default), or at a checkpoint. A checkpoint runs every
`CheckpointInterval` (60 minutes by default; `TimeSpan.Zero` turns it off), so a database that writes little
neither keeps its records in memory nor makes the next open replay a long log. `PRAGMA wal_checkpoint` starts
one at once, and `PRAGMA wal_checkpoint(FULL)` or `Checkpoint()` waits for it. `VACUUM` also merges the disk
segments into one.

## Backup

```csharp
await db.BackupAsync("backups/shop");                        // the database's layout
await db.BackupAsync("backups/shop.ztdb", singleFile: true); // or one file
```

`BackupAsync` (and `Backup`, which blocks) copies the database while sessions go on reading and writing. It
copies ZoneTree's files instead of rewriting rows, and the copy holds the database at one commit: every
commit that returned before the call, none that began after it returned, and each transaction whole. The
copy is a database that `Open` opens, and appears at the destination only when it is complete. An in-memory
database backs up to disk too. `VACUUM INTO` writes a compacted copy instead, by rewriting every row.

## The ztsql shell

```text
ztsql ./shop                                    Start the shell on ./shop
ztsql ./shop "SELECT * FROM orders LIMIT 5"     Run a query and exit
ztsql ./shop -f schema.sql                      Run a script
ztsql ./shop --csv "SELECT * FROM orders" > orders.csv
ztsql ./shop -c ".import orders.csv"            Load a CSV file into a new table
ztsql ./shop -c .dump > shop.sql                Back up as SQL
ztsql ./shop -c ".backup ../shop-copy"          Back up online: a copy that opens as a database
ztsql                                           An in-memory database
```

ztsql also works on a database of a [ZoneTree.Sql.Server](https://github.com/ZoneTree/ZoneTree.Sql.Server), the
same shell over the server's client:

```text
ztsql zt://ada@db.example.com/shop              A database on a server (port 9663 by default)
ztsql zt://ada@db.example.com:9700/shop "SELECT count(*) FROM orders"
ztsql --bail zt://ada@db.example.com/shop -f dump.sql
ztsql zt+unix://admin@/run/ztsqld/ztsqld.sock   A server's Unix socket, without a database
ztsql "zt+unix:///run/ztsqld/ztsqld.sock?database=shop"
ztsql --server "Server=db.example.com;Database=shop;User=ada;Tls=VerifyFull;Tls Root Certificate=ca.pem"
```

A user's password comes from `ZTSQL_PASSWORD`, or ztsql asks for it without echoing it; an address takes none.
Over a Unix socket, or with a client certificate, ztsql asks only when the server wants a password: a server's
peer logins and certificate-only users need none.
An address's query sets the client's connection string keys, such as `?tls=VerifyCA&tlsrootcertificate=ca.pem`.

`-f dump.sql` and `.read dump.sql` stream consecutive single-line `INSERT` statements inside an explicit
transaction. Long lines can span multiple network frames. The server executes the statements in order on the
same session. The file stays on the client. The shell handles commands, transaction boundaries and `RETURNING`
results as usual. Standard input and echo mode use ordinary statement execution.

Statements, scripts, every output mode, `.tables`, `.schema`, `.describe`, `EXPLAIN`, transactions, `.import`
(batches of inserts in one transaction), `.dump` and `.backup` work as they do on a file (a server places its
backups and names them, `.backup [NAME]`), and Ctrl+C cancels the statement on the server. On a server, `.help` lists its commands, which an administrator runs:

```text
.databases                                      The databases, and the sessions open on each
.use [DATABASE]                                 Move the shell to another database of the server
.create-database NAME [--single-file]           Create a database, in one file with --single-file
.drop-database NAME                             Drop a database: its sessions end, and it is deleted
.users                                          The users, their roles, and who administers
.set-user NAME [--admin] [--role DB=read|write|owner ...] [--keep-password | --certificate]
                                                Add or change a user; asks for its password twice,
                                                or logs it in by client certificate
.remove-user NAME                               Remove a user; its sessions end
.sessions                                       Who runs what, and for how long
.kill ID                                        End a session, interrupting its statement
.drain [SECONDS]                                Let work finish, end every session, open no more
```

In the shell, `.help` lists the dot commands (`.tables`, `.schema`, `.indexes`, `.timer`, `.mode` and more),
and `EXPLAIN`, `EXPLAIN QUERY PLAN` and `EXPLAIN ANALYZE` show plans:

```sql
EXPLAIN ANALYZE SELECT customer, sum(total) FROM orders GROUP BY customer;
```

```text
QUERY PLAN
├── PROJECT (2 columns) (rows=3 loops=1 time=0.227 ms)
│   └── HASH AGGREGATE (1 keys) (rows=3 loops=1 time=0.227 ms)
│       └── HASH AGGREGATE (1 keys) (rows=3 loops=1 time=0.213 ms)
│           └── SCAN orders (rows=5 loops=1 time=0.171 ms)
├── Planning time: 0.075 ms
└── Execution time: 0.28 ms (3 rows)
```

## SQL

ZoneTree.Sql follows one rule for every behavior. It matches SQLite where SQLite's behavior does not come from
dynamic typing, and follows SQLite `STRICT` tables where it does. Where neither defines a behavior, it follows
the SQL standard, with PostgreSQL as the reference.

- **Tables:** composite primary keys, `INTEGER PRIMARY KEY` rowids, `AUTOINCREMENT`, `UNIQUE`, `CHECK`, `DEFAULT`,
  `COLLATE`, foreign keys with actions and `DEFERRABLE`, generated columns, `CREATE TABLE ... AS SELECT`,
  `ALTER TABLE` (rename, add and drop columns), `TEMP` tables.
- **Indexes:** composite, `ASC`/`DESC`, unique, partial (`WHERE`), on expressions, and covering (`INCLUDE`, an
  extension).
- **Queries:** every join type, subqueries (correlated too), `WITH` and `WITH RECURSIVE`, `UNION`, `INTERSECT`,
  `EXCEPT`, every SQLite window function with `ROWS`/`RANGE`/`GROUPS` frames, aggregate `FILTER`, and the
  table-valued `json_each`, `json_tree` and `generate_series`.
- **Changes:** multi-row `INSERT`, `INSERT ... SELECT`, `INSERT OR REPLACE/IGNORE/...`, upsert
  (`ON CONFLICT DO UPDATE`), `UPDATE ... FROM`, `RETURNING`.
- **Views and triggers:** `BEFORE`, `AFTER` and `INSTEAD OF`, `FOR EACH ROW`, `WHEN`.
- **Functions:** SQLite's core, math, date and time, and JSON functions (`->` and `->>` too), `REGEXP`, and your
  own scalar, aggregate, window and table-valued functions and collations, written in C#.
- **Transactions:** `BEGIN [DEFERRED | IMMEDIATE | EXCLUSIVE]`, `SAVEPOINT`, `RELEASE`, `ROLLBACK TO`, and the
  extensions `BEGIN READ ONLY` and `BEGIN ISOLATION LEVEL SNAPSHOT`.
- **Administration:** `ANALYZE`, `VACUUM`, `VACUUM INTO`, `PRAGMA integrity_check`, `table_info`, `index_list`,
  `foreign_keys`, `user_version` and the other common `PRAGMA`s, and the `sqlite_schema` view; and for a server,
  which runs them, `CREATE DATABASE`, `CREATE USER`, `GRANT`, `KILL SESSION`, `SHUTDOWN` and the other
  administration statements (differences.md).

A function of your own, in C#:

```csharp
using ZoneTree.Sql.Types;

db.CreateFunction("slugify", 1, SqlType.Text, args =>
    args[0].IsNull ? SqlValue.Null : SqlValue.Text(args[0].TextValue.ToLowerInvariant().Replace(' ', '-')));
```

### Types

| Type | Names | .NET |
| --- | --- | --- |
| `INTEGER` | `INTEGER`, `INT`, `BIGINT`, `SMALLINT`, `TINYINT` | `long` |
| `REAL` | `REAL`, `DOUBLE`, `FLOAT` | `double` |
| `TEXT` | `TEXT`, `VARCHAR(n)`, `CHAR(n)`, `CLOB` | `string` |
| `BLOB` | `BLOB` | `byte[]` |
| `BOOLEAN` | `BOOLEAN`, `BOOL` | `bool` |
| `DECIMAL` | `DECIMAL(p, s)`, `NUMERIC` | `decimal` |
| `DATE` | `DATE` | `DateOnly` |
| `TIME` | `TIME` | `TimeOnly` |
| `TIMESTAMP` | `TIMESTAMP`, `DATETIME` | `DateTime` |
| `UUID` | `UUID`, `GUID` | `Guid` |
| `JSON` | `JSON` (validated text) | `string` |

Literals and parameters adapt to the column they meet, so `WHERE id = '5'` works. A value that does not convert
without loss is an error, as in a `STRICT` table:

```sql
CREATE TABLE t (n INTEGER);
INSERT INTO t VALUES ('42');    -- stores the integer 42
INSERT INTO t VALUES ('abc');   -- error: cannot convert TEXT value 'abc' to INTEGER
```

## Differences from SQLite

The main ones are below. [differences.md](https://github.com/ZoneTree/ZoneTree.Sql/blob/main/docs/differences.md)
lists them all, each with a test.

- Every column has one type, and a column without a type is an error.
- Comparing a `TEXT` column with an `INTEGER` column is an error that suggests a `CAST`.
- Integer overflow is an error, where SQLite switches to `REAL`.
- Foreign keys are on by default.
- A database is a directory, or one file with `Single File=True`. It is not a SQLite file, and SQLite cannot
  open it.
- `sqlite_version()` returns `3.46.0`, the SQLite feature level ZoneTree.Sql speaks, for tools that check it.
  `zonetree_sql_version()` returns the engine's version.

## Performance

Measured in one process per engine, on the same data, with equal result checksums. SQLite runs in WAL mode with
`synchronous=NORMAL`, a 1 GB page cache and memory-mapped I/O. ZoneTree.Sql runs with its defaults, which are
equally durable. The machine is an Intel Core Ultra 7 265KF (20 cores) with an NVMe disk, on Linux, .NET 11 and server GC.
Above 1x, ZoneTree.Sql is faster.

| Workload (1M rows, 3 secondary indexes) | Native API vs raw SQLite | ADO.NET vs Microsoft.Data.Sqlite |
| --- | ---: | ---: |
| Point select by primary key | 1.49x | 1.51x |
| Point select by primary key, 16 threads | 4.70x | 4.79x |
| Index range, `LIMIT 50` | 2.51x | 3.66x |
| Index range, `LIMIT 50`, 16 threads | 9.01x | 9.47x |
| Autocommit insert | 21.4x | 19.0x |
| Autocommit update of an indexed column | 17.9x | 16.5x |
| Autocommit delete | 33.9x | 32.1x |
| Bulk insert in one transaction | 1.03x | 1.23x |

| Workload | ZoneTree.Sql faster by |
| --- | ---: |
| Bank transfers (read 2 rows, update 2), 1 thread | 4.91x |
| TPC-C-like new-order and payment, 16 threads | 3.62x |
| Durable autocommit insert (`synchronous=FULL`), 16 threads | 17.4x |
| `count`, `sum`, `avg`, `min`, `max` over 2M rows | 11.6x |
| `GROUP BY` into 10 groups, 2M rows | 69.4x |
| Fact-dimension join, filter, `GROUP BY` | 22.2x |
| `count(DISTINCT)` | 19.8x |
| TPC-H-derived, scale factor 1, all 22 queries | 58x in total; every query faster, from 1.66x to 970x |

SQLite is still ahead on the following:

| Measurement | ZoneTree.Sql | SQLite |
| --- | ---: | ---: |
| Open a 1M-row database and run one point query | 17.4 ms | under 0.1 ms |
| A new process that opens, queries once and exits (NativeAOT) | 33 ms | 4 ms |
| Reopen after the process is killed (replays the log) | 250 ms | 0.4 ms |
| Peak memory while loading 1M rows | 810 MB | 269 MB |
| `DELETE` of all 1M rows | 49.5 ms | 35.1 ms |
| Loading 2M rows in one transaction | 3.6 s | 1.1 s |

The peak memory is ZoneTree's memory segment, which holds up to 1M records by default
(`MutableSegmentMaxItemCount`). After the data settles to disk, the database is smaller than SQLite's
(102 MB against 178 MB).

[perf.md](https://github.com/ZoneTree/ZoneTree.Sql/blob/main/docs/perf.md) explains how to rerun these
benchmarks. The [import](https://github.com/ZoneTree/ZoneTree.Sql/blob/main/docs/perf-imports.md)
and [query](https://github.com/ZoneTree/ZoneTree.Sql/blob/main/docs/perf-query.md) benchmarks
use Sakila, Northwind and Employees.

## Documentation

- [SQL dump compatibility](https://github.com/ZoneTree/ZoneTree.Sql/blob/main/docs/compatibility.md) covers type
  and function aliases, escaped text, and restoring SQLite AUTOINCREMENT values.
- [design.md](https://github.com/ZoneTree/ZoneTree.Sql/blob/main/docs/design.md): storage layout, transactions,
  types, planner and execution engine.
- [differences.md](https://github.com/ZoneTree/ZoneTree.Sql/blob/main/docs/differences.md): every behavior that
  differs from SQLite.
- [perf.md](https://github.com/ZoneTree/ZoneTree.Sql/blob/main/docs/perf.md): benchmarks and the measurements
  behind the design.
- [plan.md](https://github.com/ZoneTree/ZoneTree.Sql/blob/main/docs/plan.md): goals and the road to 1.0.

## Building from source

```bash
dotnet build -c Release
dotnet test -c Release
```

A native `ztsql` for the machine you are on (Native AOT needs
[its prerequisites](https://learn.microsoft.com/dotnet/core/deploying/native-aot/#prerequisites): clang and
zlib on Linux, Xcode's command line tools on macOS, Visual Studio's C++ tools on Windows):

```bash
dotnet publish tools/ZoneTree.Sql.Cli -c Release --use-current-runtime -o publish
```

ztsql builds against ZoneTree.Sql.Server's client from source when
[ZoneTree.Sql.Server](https://github.com/ZoneTree/ZoneTree.Sql.Server) and
[PureGate.Socket](https://github.com/PureGate/PureGate.Socket) are cloned next to this repository, and against the
`ZoneTree.Sql.Client` package otherwise (`-p:UsePackages=true` forces the package). Only ztsql and its tests use
them: the `ZoneTree.Sql` package depends on ZoneTree alone.

## Contributing

Issues and pull requests are welcome. Read
[CONTRIBUTING.md](https://github.com/ZoneTree/ZoneTree.Sql/blob/main/.github/CONTRIBUTING.md) first.

## License

[MIT](https://github.com/ZoneTree/ZoneTree.Sql/blob/main/LICENSE)
