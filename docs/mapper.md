# ZoneTree.Sql.Mapper

Map SQL results to C# records, structs, classes, tuples and scalar values using the native APIs of
[ZoneTree.Sql](https://github.com/ZoneTree/ZoneTree.Sql) and
[ZoneTree.Sql.Server](https://github.com/ZoneTree/ZoneTree.Sql.Server).
A Roslyn source generator writes typed readers and parameter binders at build time. The same code runs under JIT
and Native AOT, with no runtime reflection, dynamic code generation or Dapper dependency.

## Quick start

Create a console app and install the mapper.

```bash
dotnet new console -n Shop
cd Shop
dotnet add package ZoneTree.Sql.Mapper
```

Replace `Program.cs` with this example and run `dotnet run`.

```csharp
using ZoneTree.Sql;
using ZoneTree.Sql.Mapper;

using var db = ZoneTreeSqlDatabase.Open("data/shop");
using var session = db.OpenSession();

session.ExecuteCommand("""
    CREATE TABLE IF NOT EXISTS customers (
        id INTEGER PRIMARY KEY, name TEXT NOT NULL, balance DECIMAL(12,2)
    )
    """);
session.ExecuteCommand("""
    INSERT INTO customers VALUES (?1, ?2, ?3)
    ON CONFLICT(id) DO UPDATE SET balance = excluded.balance
    """, 1, "Alice", 125.75m);

var customers = session.Query<Customer>(
    "SELECT name, balance, id FROM customers WHERE balance > ?1", 100m);

foreach (var customer in customers)
    Console.WriteLine($"{customer.Name} has {customer.Balance:F2}");

public record Customer(long Id, string Name, decimal Balance);
```

For a server application add `ZoneTree.Sql.Client` as well. Use the same calls on an
[open client session](https://github.com/ZoneTree/ZoneTree.Sql.Server#quick-start).
The mapper package references only ZoneTree.Sql. Each project using the extensions needs
its own package reference so the compiler can generate that project's readers.

## Query methods

| Method | Result |
| --- | --- |
| `Query<T>` | A buffered `List<T>` |
| `QueryInto` | Refill a caller-owned `List<T>` and return the same list |
| `QuerySingle<T>` | Exactly one row, otherwise throws |
| `QuerySingleOrDefault<T>` | Zero or one row, otherwise throws |
| `QueryFirst<T>` | First row, throws for an empty result |
| `QueryFirstOrDefault<T>` | First row or `default(T)` |
| `ExecuteCommand` | Number of rows changed |
| `ExecuteMany` | Total rows changed by a parameterized write over a collection |
| `QueryMultiple<T1, T2>` | A tuple of typed lists, one per query |
| `Stream<T>` on a prepared statement | Rows as an `IEnumerable<T>` |

All have async counterparts. `StreamAsync<T>` returns `IAsyncEnumerable<T>` and the others
return `ValueTask` results. For session queries and `ExecuteCommandAsync`, put the
cancellation token just before the bind values, after the destination for
`QueryIntoAsync`. For `ExecuteManyAsync`, pass it after the rows. A bare `default`
in the token position means no cancellation. Use `SqlArg.Null` for a SQL NULL.
Use one statement per call except with `QueryMultiple`. For a write with `RETURNING`, use a
query method. To distinguish an absent row from zero, use a nullable result such as
`QuerySingleOrDefault<int?>`.

```csharp
var customer = await session.QuerySingleOrDefaultAsync<Customer>(
    "SELECT * FROM customers WHERE id = ?1", cancellationToken, 1);
```

## Typed parameters and tuples

Pass one class, record or struct to a session method to bind named parameters.
Use a tuple for a short positional projection. For example, with the shop above,
the query reads two columns in order and returns a value tuple.

```csharp
var key = new CustomerKey(1);
var (name, balance) = session.QuerySingle<(string Name, decimal Balance)>(
    "SELECT name, balance FROM customers WHERE id = @Id", key);

public readonly record struct CustomerKey(long Id);
```

Named placeholders (`@Id`, `:Id`, `$Id`) match readable properties ignoring case.
`[Column("customer_id")]` changes the name and `[NotMapped]` excludes a property.
Properties such as `Id` and `ID` need distinct SQL names or one must be excluded.
An override inherits the base property's mapping attributes. An explicit `[Column]`
on the override takes precedence. If a derived field hides a mapped base property,
Mapper reads and writes the base property. To populate a hidden `init` property,
provide a matching constructor parameter or rename the field.
Every placeholder needs a matching property with a supported type. Unused properties
are skipped. The generator binds enum properties as checked integers.
Use a concrete input type visible to the generator. Anonymous objects are unsupported.
When an input model accepts an implicit conversion from a scalar, passing the scalar
still binds its original value. Pass a model instance to bind its named properties.

Tuple inputs bind by position. Tuple results require exactly one column per element,
in order. For a one-element tuple, use `ValueTuple.Create(42)` as input and
`ValueTuple<int>` as the result type. Element names in C# are for the caller.
Use consistent nullability for the same tuple shape, since `(int, string)` and
`(int, string?)` share a runtime type.
Use distinct record types when the required columns or nullability differ.

Call Mapper extensions directly on the session or statement. If you need a
delegate, use a lambda so the generator can see the exact input and result types.

```csharp
Func<string, CustomerKey, long> execute = (sql, key) => session.ExecuteCommand(sql, key);
```

You can pass a query result directly to another Mapper call. The list returned by
`Query` can supply an `IN` parameter or the rows for `ExecuteMany`. For a single
row such as `rows[0]` or `rows.Single()`, Mapper uses the row's compile-time type
to select the property mappings. If Mapper reports `ZTM004` because it cannot
resolve that type, assign the result to a local with an explicit concrete type.

## Collection parameters

Use `IN @Ids` or `NOT IN ?1` to bind a whole array or `IReadOnlyList<T>` as one typed
parameter. The SQL text stays the same as the number of items changes. The same
syntax works for queries, updates and deletes in embedded and server sessions.

```csharp
long[] ids = [1, 3, 5];
var customers = session.Query<Customer>(
    "SELECT * FROM customers WHERE id IN ?1 ORDER BY id", ids);

var remaining = await session.QueryAsync<Customer>(
    "SELECT * FROM customers WHERE id NOT IN @Ids", new CustomerFilter(ids));

public readonly record struct CustomerFilter(long[] Ids);
```

Use a typed named model, a tuple or individual arguments as usual. `SqlArg.List(ids)`
also works when assembling positional arguments explicitly. For a domain ID that
implements `ISqlConverter<TSelf, TStorage>`, pass the typed array directly. The generator
converts each non-null element once before binding and preserves NULL elements.

- `IN (?1)` is a parenthesized list of one scalar. Use `IN ?1` for one collection.
  A slot cannot be both a scalar and a collection in a statement.
- The element SQL type must match the left operand, even for an empty list. Use
  a typed empty array such as `Array.Empty<long>()` or cast the SQL operand explicitly.
  Each native SQL scalar type has a collection form. `byte[]` binds a single BLOB,
  `byte[][]` binds a collection of BLOBs, and `SqlArg.List(bytes)` binds byte values as integers.
- Enum collections bind as checked integers, including when passed through
  `SqlArg.List`. Values above `long.MaxValue` throw `OverflowException`.
- Duplicates never multiply rows. An empty list makes `IN` false and `NOT IN` true,
  even for a NULL operand. For a nonempty list a NULL operand gives NULL. A match
  wins over any NULL element. Without a match, a NULL element makes both tests NULL.
- The collection itself must be non-null. Keep the input and any nested byte arrays
  unchanged until the call completes. A prepared statement retains its bindings.
  If you reuse an input list as the `QueryInto` destination, bind the intended input
  again before the next execution.
- `ExecuteMany` still takes a sequence of rows. A row can have a collection property.

The native API offers `statement.BindList(1, ids)` and `statement.BindList("Ids", ids)`.
For ADO.NET, pass the collection directly to `command.Parameters.AddWithValue("@Ids", ids)`.
Use `BindList` for reference-type arrays such as `string[]` when calling native code.
C# can otherwise pass the elements individually to a `params object[]` method.

The engine can use ordered, deduplicated index seeks or filter a scan. Crossing
the estimated seek limit triggers replanning. Use `EXPLAIN ANALYZE` with the actual
binding to inspect the choice. Large lists can require a hash set. The client
sends the collection in one parameter within the usual request size limit.

## Custom scalar types

Implement `ISqlConverter<TSelf, TStorage>` on a domain type to map it to one SQL
column. For example, a customer ID can use an `INTEGER` while remaining distinct
from an order ID in C#.

```csharp
var id = new CustomerId(1);
var account = session.QuerySingle<Account>(
    "SELECT id, balance FROM customers WHERE id = ?1", id);

session.ExecuteCommand(
    "UPDATE customers SET balance = @Balance WHERE id = @Id",
    new Account(id, new Money(99.95m)));

public readonly record struct CustomerId(long Value) : ISqlConverter<CustomerId, long>
{
    public static CustomerId FromSql(long value) => new(value);
    public static long ToSql(CustomerId value) => value.Value;
}

public readonly record struct Money(decimal Amount) : ISqlConverter<Money, decimal>
{
    public static Money FromSql(decimal value) => new(value);
    public static decimal ToSql(Money value) => value.Amount;
}

public record Account(CustomerId Id, Money? Balance);
```

The generator resolves the conversion at build time. It reads the native scalar
before calling `FromSql` and calls `ToSql` before binding. No registration is
required. The same conversion works for scalar results, members, tuples, named
and positional parameters, bulk writes, streams and multiple results.
If `CustomerId` accepts an implicit conversion from `int`, passing an `int` still
binds its original value. Pass a `CustomerId` to apply its converter.

- Use the implementing type as `TSelf` and one supported non-nullable scalar as
  `TStorage`. Mapper rejects multiple conversions and converter chains.
- Use `Money?` on a nullable member. Mapper handles SQL NULL and null arguments
  without calling the converter. Both conversion methods must return non-null values.
- SQL type checks and checked integer narrowing still apply. Conversion exceptions
  propagate to the caller. When reusing SQL with a different parameter type and an
  untyped NULL, specify the intended type in SQL, for example `CAST(?1 AS TEXT)`.
- For manual binding through a native prepared statement, pass the storage value
  explicitly, for example `statement.Bind(1, CustomerId.ToSql(id))`.

## Bulk writes

`ExecuteMany` and `ExecuteManyAsync` accept an array or `IReadOnlyList<T>` and run one
`INSERT`, `UPDATE` or `DELETE` without `RETURNING` for each element. A scalar supplies
one value. Tuples supply positional values and objects supply named values.
An empty collection returns zero. The result counts affected rows.

```csharp
const string insert = """
    INSERT INTO customers (id, name, balance) VALUES (@Id, @Name, @Balance)
    """;
var batch = new[] { new Customer(2, "Bob", 10m), new Customer(3, "Cat", 25m) };

session.BeginTransaction();
try
{
    long inserted = session.ExecuteMany(insert, batch);
    session.Commit();
}
catch
{
    session.Rollback();
    throw;
}
```

For embedded SQL, Mapper reuses a single prepared statement. On the server it sends
up to 256 rows in each native batch and reuses the binding slots. Lower `batchSize`
for large values to stay within the request byte limit. Batch size affects only server
requests. You can make the row type explicit with `ExecuteMany<Customer>`.
For a collection expression such as `[first, ..remaining]`, Mapper uses the
common row type inferred by the C# compiler, including the spread elements.
If a row type defines an implicit conversion to `SqlArg`, both `ExecuteCommand`
and `ExecuteMany` use it before looking for named properties. The converted
value fills one parameter slot. Mapper follows the same conversion rules as
`SqlArg argument = row;` even if a derived type also declares an explicit conversion.

```csharp
var changed = await remote.ExecuteManyAsync(
    "UPDATE customers SET balance = ?1 WHERE id = ?2",
    new[] { (15m, 2L), (30m, 3L) }, cancellationToken, batchSize: 128);
```

The caller controls the transaction. Without an explicit transaction, earlier
writes can remain committed if a later row fails or the call is cancelled.
For atomic server writes, use `BeginTransactionAsync`, `CommitAsync` and
`RollbackAsync` on the same client session.

## Multiple result sets

Use `QueryMultiple` or `QueryMultipleAsync` for two or more `SELECT` or `VALUES`
queries. Supply one result type per query. Empty results keep their position.

```csharp
var (customers, totals) = await session.QueryMultipleAsync<Customer, long>(
    """
    SELECT id, name, balance FROM customers WHERE balance > ?1 ORDER BY id;
    SELECT count(*) FROM customers WHERE balance > ?1;
    """, cancellationToken, 10m);
```

Parameter numbers span the whole script. Repeat `?1` or the same named parameter
to reuse a value. Each bare `?` takes the next slot. Mapper checks the query count,
statement kinds and argument count before execution. Each result gets a separate
buffered list. Wrap the call in a transaction when the queries need a common snapshot.

The native client sends the script in one request and reads each result in order.
Large results can require additional cursor requests. Embedded sessions run the
queries individually using the script's parameter numbers.

## Prepared statements

For repeated queries prepare once, bind by position and call the extension on the
statement. It resets after each execution and keeps its bindings, including when you
break out of a stream. The caller owns the statement. Use `await using` on the server.

```csharp
using var query = session.Prepare(
    "SELECT * FROM customers WHERE balance > ?1 ORDER BY id");
query.Bind(1, 100m);
await foreach (var row in query.StreamAsync<Customer>())
    Console.WriteLine(row.Name);

query.Bind(1, 200m);
var highBalances = query.Query<Customer>();
```

Finish enumerating before reusing a statement or session. For concurrent work, open
separate sessions. Transactions and conflict handling follow the underlying native session.

## Reusing memory

When you need a list repeatedly, allocate it once. `QueryInto` and `QueryIntoAsync` infer
the result type from the destination. They consume the input parameters before
clearing and refilling the list, so the same list can supply a collection parameter.
An empty result clears the list. A failed read can leave partial results in it.

```csharp
var customers = new List<Customer>(128);
const string sql = "SELECT * FROM customers WHERE balance > ?1";
session.QueryInto(sql, customers, 100m);
Console.WriteLine(customers.Count);
await session.QueryIntoAsync(sql, customers, 200m);
Console.WriteLine(customers.Count);
```

For a prepared statement, bind the parameters and call `query.QueryInto(customers)`.
For one pass, use `foreach` over `query.Stream<Customer>()` or `await foreach` over
`query.StreamAsync<Customer>()` directly. Both use struct enumerators. Passing the
stream through an interface or LINQ can allocate. Streams reuse the last column layout
for each result type. Each active stream keeps its own view of the layout.

Embedded and server queries use `LeaseStatement` to borrow a prepared statement from
the session cache and return it after use. When you supply a prepared statement,
Mapper resets it and keeps its bindings. Materializing classes, strings and byte
arrays still allocates.

## Mapping rules

- Use a concrete result type accessible to generated code in the calling assembly. No
  attributes or partial declarations are required. The generator reports `ZTM001` for
  unsupported result models. Call extensions directly with a concrete type argument.
- A record or class uses its accessible parameterless constructor when available, or
  one accessible constructor. Parameters and writable properties (including `init`)
  map by name, ignoring case. Use SQL aliases, `[Column("name")]` or `[NotMapped]` on
  properties. A constructor parameter matching a `[NotMapped]` property needs a
  default value. All other constructor parameters require a column. Extra result
  columns are ignored. A constructor that initializes required members needs
  `[SetsRequiredMembers]` if Mapper cannot initialize those members itself.
- SQL can be assembled at runtime. Column positions and SQL types are checked once
  when the first row arrives. Missing or duplicate mapped columns throw. No result rows
  means there is no shape to check. Scalar queries must return one column.
- Nullable members accept SQL NULL. A NULL for a required member or non-nullable value
  type throws. Scalar reference types can return null. Integer narrowing is
  checked. Use an explicit SQL `CAST` for different storage types.
- Supported results include integer types, enums backed by integers, `float`, `double`,
  `decimal`, `bool`, `Guid`, `DateOnly`, `TimeOnly`, `DateTime`, `string` and `byte[]`.
  Individual parameters bind in order (`?1`, `?2`, …) using typed `SqlArg` conversions.
  A `char` parameter binds as one character of SQL text. Read it back as a `string`.
  Session calls reject missing or extra positional arguments before execution, even
  for runtime SQL. Supply one argument per slot through the highest index. Repeating
  `?1` uses the same slot. Use `SqlArg.Null` for an untyped NULL or an unused slot.
  Cast individual enum parameters to an integer. A `ulong` above `long.MaxValue`
  throws `OverflowException`.
  For custom bindings, prepare and bind with the native API.

## Compiler diagnostics

The generator checks constant SQL passed to Mapper session methods using the
ZoneTree.Sql grammar. It needs no database connection or schema. Runtime SQL is
supported and checked at execution. Column names, storage types and schema validity
are checked at runtime.

| Code | Severity | How to resolve it |
| --- | --- | --- |
| `ZTM001` | Error | Use a supported, accessible result type with an unambiguous constructor and consistent nullability. |
| `ZTM002` | Warning | Fix the SQL syntax at the reported line and column. |
| `ZTM003` | Warning | Match the highest parameter slot. Pass `SqlArg.Null` for an intentional NULL. |
| `ZTM004` | Error | Use a concrete input type with readable supported properties or specify the batch row type. |
| `ZTM005` | Warning | Check statement kinds, result count, placeholder names and scalar or collection arguments. |
| `ZTM006` | Error | Call the extension directly. Use a lambda for a delegate so another call's overload cannot choose the wrong binder. |

Argument counts are checked when the generator can determine them. Arrays and spans
of arguments supplied at runtime can have variable lengths. To fail builds on SQL
warnings, add `ZTM002;ZTM003;ZTM005` to `WarningsAsErrors` in the project.

## Native AOT

With the [Native AOT build prerequisites](https://learn.microsoft.com/dotnet/core/deploying/native-aot/)
installed, publish the application with `dotnet publish -c Release -p:PublishAot=true`.
The compiler plug-in stays in the build toolchain.
