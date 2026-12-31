![ZoneTree.Sql embedded SQL engine for .NET](https://raw.githubusercontent.com/ZoneTree/ZoneTree.Sql/main/docs/images/banner.png)

# ZoneTree.Sql

[![NuGet](https://img.shields.io/nuget/v/ZoneTree.Sql.svg)](https://www.nuget.org/packages/ZoneTree.Sql/)
[![Build and Test](https://github.com/ZoneTree/ZoneTree.Sql/actions/workflows/dotnet.yml/badge.svg)](https://github.com/ZoneTree/ZoneTree.Sql/actions/workflows/dotnet.yml)
![License](https://img.shields.io/badge/license-MIT-blue.svg)
![.NET](https://img.shields.io/badge/.NET-10%20%7C%2011-512BD4.svg)
[![Join Discord](https://img.shields.io/badge/Discord-Join-5865F2?logo=discord&logoColor=white)](https://discord.gg/d9aDtzVNNv)

**ZoneTree.Sql is an embedded SQL database for .NET with concurrent writers and parallel analytics.**
It runs inside your application, speaks SQLite’s SQL dialect and enforces strict column types.
Use it through ADO.NET, Dapper, the native C# API or [ZoneTree.Sql.Mapper](https://github.com/ZoneTree/ZoneTree.Sql/blob/main/docs/mapper.md).

Your application can process orders while a report totals sales across millions of rows.
[ZoneTree](https://github.com/ZoneTree/ZoneTree) uses multi-version concurrency control (MVCC)
to give readers consistent snapshots while independent writers work in parallel.
ACID transactions use **serializable isolation by default**.

[Quick start](#quick-start) · [SQL docs](https://zonetree.dev/docs/sql/) · [Server docs](https://zonetree.dev/docs/server/) · [Benchmarks](#performance) · [SQL features](#sql) · [Import from SQLite](#import-from-sqlite) · [CLI](#the-ztsql-shell)

![ZoneTree.Sql was faster than SQLite in 125 of 125 comparisons. Average speedups, with the largest in parentheses: 40.1× (217×) for reads, 10.7× (19.8×) for writes, 4.2× (9.2×) for transactions, 8.0× (42.2×) on sample databases, 24.0× (85.1×) for analytics and 245× (7_866×) for TPC-H-derived queries.](https://raw.githubusercontent.com/ZoneTree/ZoneTree.Sql/main/docs/images/readme-overview.svg)

On a 20-core machine, ZoneTree.Sql was faster than SQLite in **125 of 125** speed comparisons:
[reads and writes](https://github.com/ZoneTree/ZoneTree.Sql/blob/main/docs/perf.md#reads-and-writes) through three APIs,
[concurrent transactions](https://github.com/ZoneTree/ZoneTree.Sql/blob/main/docs/perf.md#concurrent-transactions),
[queries on three sample databases](https://github.com/ZoneTree/ZoneTree.Sql/blob/main/docs/perf-query.md),
[analytics](https://github.com/ZoneTree/ZoneTree.Sql/blob/main/docs/perf.md#analytics) and
[TPC-H-derived queries](https://github.com/ZoneTree/ZoneTree.Sql/blob/main/docs/perf.md#tpc-h-derived-queries)
at two scale factors.

## Quick start

Install the [NuGet package](https://www.nuget.org/packages/ZoneTree.Sql/) in a C# console project.
The library supports Native AOT and trimming. Its only package dependency is ZoneTree.

```bash
dotnet add package ZoneTree.Sql
```

### Native API

Paste this into `Program.cs`. It creates a local shop database, adds 12 keyboards to stock and reads
the new quantity and price. Run it again to add another shipment.

```csharp
using ZoneTree.Sql;

using var db = ZoneTreeSqlDatabase.Open("data/shop");
using var session = db.OpenSession();

session.Execute("""
    CREATE TABLE IF NOT EXISTS products (
        sku   TEXT PRIMARY KEY,
        stock INTEGER NOT NULL CHECK (stock >= 0),
        price DECIMAL(10, 2) NOT NULL
    )
    """);

session.Execute("""
    INSERT INTO products (sku, stock, price) VALUES (?1, ?2, ?3)
    ON CONFLICT (sku) DO UPDATE SET stock = products.stock + excluded.stock
    """, "keyboard", 12, 49.90m);

using (var query = session.Prepare("SELECT stock, price FROM products WHERE sku = ?1"))
{
    query.Bind(1, "keyboard");
    if (query.Step())
        Console.WriteLine($"{query.GetInt64(0)} in stock at {query.GetDecimal(1):F2} each");
}
```

Share the database across requests and open a session per concurrent operation. Use each session
from one thread at a time. To reuse a prepared query, call `Reset()` and bind the next values.
Typed getters and binders avoid boxing. `GetUtf8` lets you read text without allocating a string.

### Collection parameters

Bind an array or `IReadOnlyList<T>` to one parameter in `IN` or `NOT IN`. The same prepared
query accepts different numbers of items, including an empty list.

```csharp
using var products = session.Prepare("SELECT sku, stock FROM products WHERE sku IN @skus");
products.BindList("skus", new[] { "keyboard", "mouse" });
while (products.Step())
    Console.WriteLine($"{products.GetString(0)} has {products.GetInt64(1)} in stock");
```

With ADO.NET, use `command.Parameters.AddWithValue("@skus", skus)`. The
[collection guide](https://github.com/ZoneTree/ZoneTree.Sql/blob/main/docs/mapper.md#collection-parameters)
covers typing, NULLs, and Mapper examples.

### Source-generated mapping

[ZoneTree.Sql.Mapper](https://github.com/ZoneTree/ZoneTree.Sql/blob/main/docs/mapper.md) generates typed parameter binders and row readers at build time.
It checks constant SQL for syntax and argument mistakes, uses the native API directly
and runs under Native AOT without runtime reflection.
Add the `ZoneTree.Sql.Mapper` package and import `ZoneTree.Sql.Mapper` to query the shop above.

```csharp
var products = session.Query<Product>(
    "SELECT sku, stock, price FROM products WHERE price >= ?1", 10m);

foreach (var product in products)
    Console.WriteLine($"{product.Sku} has {product.Stock} in stock");

public record Product(string Sku, long Stock, decimal Price);
```

The same methods work on a ZoneTree.Sql.Server client session. The
[mapper guide](https://github.com/ZoneTree/ZoneTree.Sql/blob/main/docs/mapper.md) covers custom scalar types,
typed bulk writes, tuple projections, multiple result sets, streaming and prepared statements.

### ADO.NET and Dapper

`ZoneTreeSqlConnection` works with ADO.NET commands, transactions, data readers and `DbBatch`.
To try Dapper, run `dotnet add package Dapper` and replace `Program.cs` with this query against the same shop.

```csharp
using Dapper;
using ZoneTree.Sql;

using var connection = new ZoneTreeSqlConnection("Data Source=data/shop");
connection.Open();

var value = connection.QuerySingle<decimal>(
    "SELECT stock * price FROM products WHERE sku = @sku",
    new { sku = "keyboard" });

Console.WriteLine($"Inventory value: {value:F2}");
```

After one shipment the inventory value is `598.80`. The provider also supports `DbDataSource`,
`DbProviderFactory` and `GetSchema`.

### Transactions

Use `session.Execute` to commit a group of statements together. On a write conflict, it rolls back
and retries the whole callback. Keep external effects such as sending a receipt outside the callback.

<details>
<summary>Record a sale only if the product is in stock</summary>

Append this to the native example. The update returns the price only when it deducts a unit.

```csharp
session.Execute("""
    CREATE TABLE IF NOT EXISTS sales (
        sku TEXT NOT NULL REFERENCES products(sku),
        price DECIMAL(10, 2) NOT NULL
    )
    """);

var sold = session.Execute(tx =>
{
    var price = tx.ExecuteScalar("""
        UPDATE products SET stock = stock - 1
        WHERE sku = ?1 AND stock > 0
        RETURNING price
        """, "keyboard");

    if (price is null)
        return false;

    tx.Execute("INSERT INTO sales (sku, price) VALUES (?1, ?2)", "keyboard", price);
    return true;
});

Console.WriteLine(sold ? "Sale recorded" : "Out of stock");
```

</details>

You can also manage transactions explicitly with
`BEGIN`, `COMMIT`, `ROLLBACK` and savepoints, or opt into `BEGIN ISOLATION LEVEL SNAPSHOT`.
Schema changes participate in transactions too.

## Performance

We compared the embedded engines on a 20-core Intel Core Ultra 7 265KF with NVMe storage and
Linux x64. We used .NET 11 Release with Native AOT for the native API and ADO.NET, and the JIT for Dapper.

### Concurrent reads and writes

With 20 readers, ZoneTree.Sql handled **22_616_503 primary key lookups per second** across a million
profiles. A single writer committed **285_346 inserts per second** with three secondary indexes.
Both engines used WAL with `synchronous=NORMAL`.

At `synchronous=FULL`, ZoneTree.Sql lets concurrent commits share a disk sync. With 16 writers
it committed **3_252 inserts per second** compared with SQLite’s **356**. With 16 clients transferring
money between accounts, ZoneTree.Sql completed **179_526 transfers per second** at `NORMAL`.

[Read and write results by API](https://github.com/ZoneTree/ZoneTree.Sql/blob/main/docs/perf.md#reads-and-writes) · [Concurrent transactions](https://github.com/ZoneTree/ZoneTree.Sql/blob/main/docs/perf.md#concurrent-transactions)

### Sakila, Northwind and Employees

ZoneTree.Sql had lower median latency on **all 24 warm queries**, both with prepared statements
and with ad hoc SQL. The two modes returned identical results for **191 inputs**. Both engines
used compacted databases, and ZoneTree.Sql used its default parallelism.

![Prepared query speedups over SQLite, from 1.8× for order details to 42.2× for units by product.](https://raw.githubusercontent.com/ZoneTree/ZoneTree.Sql/main/docs/images/readme-queries.svg)

Grouping **609_283 order lines** by product took **3.95 ms** in ZoneTree.Sql and **166.83 ms** in SQLite.
With 20 readers cycling through 16 employee IDs, ZoneTree.Sql served **30_668_958 lookups per second**,
13.6× SQLite’s throughput.

[Queries, timings and allocations](https://github.com/ZoneTree/ZoneTree.Sql/blob/main/docs/perf-query.md) · [SQL import results](https://github.com/ZoneTree/ZoneTree.Sql/blob/main/docs/perf-imports.md)

### Parallel analytics

ZoneTree.Sql’s vectorized engine processes rows in batches and can split joins, aggregates, sorts
and window functions across cores. It led SQLite on **all ten analytical queries** with all 20 cores
available. Grouping 2 million rows into ten buckets took **7.0 ms** in ZoneTree.Sql and **594.0 ms** in SQLite.

![ZoneTree.Sql led on all ten analytical queries. Summed times for 22 TPC-H-derived queries gave speedups of 116.0× at SF1 and 185.6× at SF10.](https://raw.githubusercontent.com/ZoneTree/ZoneTree.Sql/main/docs/images/readme-analytics.svg)

The TPC-H-derived workload scales from about 6 million line items at SF1 to 60 million at SF10.
At SF1, the best times for the 22 queries add up to **690.4 ms** for ZoneTree.Sql and **80_077.2 ms**
for SQLite. Excluding SQLite’s slowest query at each scale still gives speedups of **20.4×** and
**42.5×**. These are project benchmarks with no official TPC-H score.

[Analytics](https://github.com/ZoneTree/ZoneTree.Sql/blob/main/docs/perf.md#analytics) · [All 22 queries at both scales](https://github.com/ZoneTree/ZoneTree.Sql/blob/main/docs/perf.md#tpc-h-derived-queries) · [Reproduce the results](https://github.com/ZoneTree/ZoneTree.Sql/blob/main/docs/perf.md#reproducing-the-results)

## SQL

ZoneTree.Sql passes **5_939_712 of 5_939_794**
[SQLite sqllogictest records](https://github.com/ZoneTree/ZoneTree.Sql/blob/main/docs/differences.md#results-in-sqllogictest).
The 82 exceptions come from how `CASE` and `COALESCE` resolve mixed types.

| Task | SQL features |
| --- | --- |
| Model data | Composite keys, foreign keys with cascading actions, `CHECK` constraints, generated columns, views and triggers |
| Speed up queries | Composite, partial, expression and covering indexes with `INCLUDE`, plus `ANALYZE` and `EXPLAIN ANALYZE` |
| Write data | Multi-row inserts, `INSERT … SELECT`, `ON CONFLICT DO UPDATE`, `UPDATE … FROM` and `RETURNING` |
| Build reports | Joins, correlated subqueries, recursive CTEs, window functions, aggregate `FILTER` and `generate_series` |
| Work with JSON | Validated JSON columns, `->`, `->>`, `json_each` and `json_tree` |
| Extend SQL in C# | Scalar, aggregate, window and table-valued functions, and custom collations |

### Types

Use `DECIMAL(p, s)` for money, `UUID` for identifiers and `DATE`, `TIME` or `TIMESTAMP` for temporal
data. Literal values and parameters convert to the target column’s type. An `INTEGER` column accepts
`'42'` as the number `42` and rejects `'abc'`.

<details>
<summary>SQL types and their .NET counterparts</summary>

| SQL | .NET |
| --- | --- |
| `INTEGER` | `long` |
| `REAL` | `double` |
| `TEXT`, `JSON` | `string` |
| `BLOB` | `byte[]` |
| `BOOLEAN` | `bool` |
| `DECIMAL`, `NUMERIC` | `decimal` |
| `DATE` | `DateOnly` |
| `TIME` | `TimeOnly` |
| `TIMESTAMP` | `DateTime` |
| `UUID` | `Guid` |

</details>

## The ztsql shell

Install the [CLI](https://www.nuget.org/packages/ZoneTree.Sql.Cli/) with the .NET 10 SDK or later, or
[download a standalone executable](https://github.com/ZoneTree/ZoneTree.Sql/releases).
Run these commands from the directory where you ran the C# example.

```bash
dotnet tool install -g ZoneTree.Sql.Cli
ztsql data/shop "SELECT * FROM products"
ztsql data/shop --csv "SELECT * FROM products" > products.csv
ztsql data/shop -c .dump > shop.sql
ztsql --bail data/shop-copy -f shop.sql
```

Run `ztsql data/shop` for an interactive session on a database directory, or `ztsql` for an
in-memory database. For a single-file database, use the [C# API](#opening-a-database).
Use `.help` to list commands, `.schema` to inspect tables and indexes, and `EXPLAIN ANALYZE`
to see how many rows each operation processed and how long it took.

The native CLI runs on Linux x64 and Arm64 with glibc 2.39 or later, macOS on Intel and Apple silicon,
and Windows x64. On other platforms, the .NET tool uses the .NET 11 runtime.

### Connect to a server

Use [ZoneTree.Sql.Server](https://github.com/ZoneTree/ZoneTree.Sql.Server) to share a database across
processes or machines. The same shell connects over TCP or a Unix domain socket. .NET applications
can use [ZoneTree.Sql.Client](https://www.nuget.org/packages/ZoneTree.Sql.Client/).

<details>
<summary>Query a remote database or stream a SQL dump to the server</summary>

```bash
ztsql zt://ada@db.example.com/shop "SELECT count(*) FROM products"
ztsql --bail zt://ada@db.example.com/shop-copy -f shop.sql
ztsql "zt+unix:///run/ztsqld/ztsqld.sock?database=shop"
```

The shell prompts for a password when needed or reads `ZTSQL_PASSWORD`. For imports, `-f` and
`.read` stream consecutive single-line inserts inside an explicit transaction. The server executes
them in order on one session. The source file stays on the client.

</details>

### Import from SQLite

ZoneTree.Sql uses its own storage format. To move a SQLite database, export its SQL, review the
dump and import it into a fresh destination.

```bash
sqlite3 -readonly source.db .dump > source.sql
ztsql --bail ./destination -f source.sql
ztsql ./destination -c "PRAGMA integrity_check; PRAGMA foreign_key_check;"
```

Look for `ok` from the integrity check and zero rows from the foreign key check.
The importer understands `unistr()` and preserves `AUTOINCREMENT` high-water marks, even for empty tables.
Declare a type for every column and check for mixed data before importing. Foreign keys are on by
default. The [compatibility guide](https://github.com/ZoneTree/ZoneTree.Sql/blob/main/docs/compatibility.md)
covers aliases from other databases and how to choose a type for bare `NUMBER` columns.

In the [SQL dump benchmark](https://github.com/ZoneTree/ZoneTree.Sql/blob/main/docs/perf-imports.md),
`ztsql` imported **3_919_015 Employees rows in 4.23 seconds**, including schema creation, index
builds and commit. The resulting database used **32.9% less disk space** than SQLite’s.

## Opening a database

| Layout | Native API | ADO.NET connection string |
| --- | --- | --- |
| Directory | `ZoneTreeSqlDatabase.Open("data/shop")` | `Data Source=data/shop` |
| Single file | Set `SingleFile = true` in [the open options](#backup) | `Data Source=shop.ztdb;Single File=True` |
| In memory | `ZoneTreeSqlDatabase.OpenInMemory()` | `Data Source=:memory:` |

<details>
<summary>Connection settings and defaults</summary>

| Key | Default | Options |
| --- | --- | --- |
| `Mode` | `ReadWriteCreate` | `ReadWriteCreate`, `ReadWrite`, `ReadOnly`, `Memory` |
| `Cache` | `Private` | `Private` or `Shared` for in-memory databases |
| `Synchronous` | `Normal` | `Off`, `Normal` or `Full` |
| `Write Concurrency` | `Optimistic` | `Optimistic` runs writers in parallel. `Serialized` admits one at a time. |
| `Busy Timeout` | `5` | Seconds to wait for a lock, including a database another process has open |
| `Foreign Keys` | `True` | Enforce referential integrity |
| `Pooling` | `True` | Keep the database open between connections |
| `Out Of Row Threshold` | `4_096` | Size in bytes above which a value is stored separately |
| `Query Memory Limit` | `0` | Per-statement limit in bytes. Zero means unlimited. Sorts, joins and aggregates can spill to disk. |
| `Temp Directory` | Layout dependent | `temp` inside a directory database, otherwise the system temporary directory |

</details>

### Durability

The default `Synchronous=Normal` protects committed transactions against a process crash.
Choose `Full` to wait for a disk sync before acknowledging a commit. With `Off`, even a process
crash can lose recent commits.

ZoneTree writes a log and moves data to disk in the background. Use `PRAGMA wal_checkpoint(FULL)`
to wait for a checkpoint or `VACUUM` to compact the database.

### Backup

Create a consistent backup while other sessions keep reading and writing. This example backs up the
shop to a new file, then opens the copy as an independent database.

```csharp
await db.BackupAsync("backups/shop.ztdb", singleFile: true);

using var backup = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions
{
    DataDirectory = "backups/shop.ztdb",
    SingleFile = true
});
```

Choose a fresh destination. The backup appears when complete. The shell also supports `.backup`.
Use `VACUUM INTO` to write a compacted copy.

### Moving a database to another process

One process has a database open at a time. To replace a running process, for example in a blue-green
deployment, let the new one wait for the old one to close it.

1. Start the new process and warm it up without opening the database.
2. In the old process, stop taking work, close every connection and release the database:

   ```csharp
   bool released = ZoneTreeSqlConnection.ClearPool(connection);
   ```

   `false` means a connection is still open. The database then closes with the last one. Ending the
   process releases it too.
3. In the new process, open the connection. `Open` and `OpenAsync` wait up to `Busy Timeout` seconds for the
   old process:

   ```csharp
   await using var connection = new ZoneTreeSqlConnection(
       "Data Source=shop.ztdb;Single File=True;Mode=ReadWrite;Busy Timeout=30");
   await connection.OpenAsync(cancellationToken);
   ```

4. Send traffic to the new process once the connection is open.

If the wait runs out, opening fails with `ZoneTreeSqlErrorCode.Busy`, and `IsTransient` is true. A missing database
fails at once with `CantOpen`. `ZoneTreeSqlDatabase.Open` in the native API does not wait.

## Documentation

- [ZoneTree.Sql documentation](https://zonetree.dev/docs/sql/) covers the embedded database and its APIs.
- [ZoneTree.Sql.Server documentation](https://zonetree.dev/docs/server/) covers deployment, client APIs, authentication and administration.
- [Engine design](https://github.com/ZoneTree/ZoneTree.Sql/blob/main/docs/design.md) explains the storage layout, MVCC, planner and vectorized execution.
- [Differences from SQLite](https://github.com/ZoneTree/ZoneTree.Sql/blob/main/docs/differences.md) covers typing, constraints, transaction semantics and SQL behavior.
- [SQL dump compatibility](https://github.com/ZoneTree/ZoneTree.Sql/blob/main/docs/compatibility.md) lists accepted aliases and migration examples.

## Building from source

```bash
dotnet build -c Release
dotnet test -c Release
```

With the [Native AOT prerequisites](https://learn.microsoft.com/dotnet/core/deploying/native-aot/#prerequisites)
installed, build a standalone shell for your machine.

```bash
dotnet publish tools/ZoneTree.Sql.Cli -c Release --use-current-runtime -o publish
```

The CLI builds against sibling checkouts of [ZoneTree.Sql.Server](https://github.com/ZoneTree/ZoneTree.Sql.Server)
and [PureGate.Socket](https://github.com/PureGate/PureGate.Socket) when present. Otherwise it uses the
`ZoneTree.Sql.Client` package. Pass `-p:UsePackages=true` to force the package.

Run `python3 scripts/readme_charts.py` to regenerate the README graphics from the published tables.

## Contributing

Issues and pull requests are welcome. See the [contribution guide](https://github.com/ZoneTree/ZoneTree.Sql/blob/main/.github/CONTRIBUTING.md)
or join the [discussion on Discord](https://discord.gg/d9aDtzVNNv).

## License

[MIT](https://github.com/ZoneTree/ZoneTree.Sql/blob/main/LICENSE)
