# Gnissel - Micro ORM

A micro ORM for .NET for people (and coding agents) who prefer to write SQL. An alternative to Dapper and
Entity Framework.

- SQL as interpolated strings where every value becomes a parameter
- Source generated mapping (no reflection, trimming and Native AOT friendly)
- Thread safe database context (can be used as a singleton)
- Async enumerable interface
- Batching (several queries in one round trip), transactions and migrations
- Many rows in one statement (`unnest`) and bulk import with binary COPY (PostgreSQL)
- No query builder, no change tracking, no navigation properties

Requires .NET 11. The core package is database agnostic; currently a PostgreSQL adapter exists
(`Cooke.Gnissel.Npgsql`). See [writing an adapter](https://github.com/Cooke/gnissel/blob/main/docs/adapters.md)
for other databases.

## Installation

```
dotnet add package Cooke.Gnissel
dotnet add package Cooke.Gnissel.Npgsql
```

Using a coding agent? The package ships a compact usage guide:
[AGENTS.md](https://github.com/Cooke/gnissel/blob/main/docs/AGENTS.md).

## Setup

Define a "mappers" class to hold the source generated mapping code, and create a context:

```csharp
[DbMappers]
public partial class Mappers;

var adapter = new NpgsqlDbAdapter(NpgsqlDataSource.Create(connectionString));
var dbContext = new DbContext(new DbOptions(adapter, new Mappers(new SnakeCaseDbNameProvider())));
```

The context is thread safe; keep one for the lifetime of the application. With dependency injection:
`services.AddGnissel<DbContext>(connectionString, new Mappers(new SnakeCaseDbNameProvider()))`.

## Usage

The examples use these types:

```csharp
public record User(int Id, string Name);
public record Device(int Id, string Name, int UserId);
```

#### Query

Queries are lazy: nothing is sent to the database until the query is awaited, enumerated or materialized.

```csharp
var allUsers = await dbContext.Query<User>($"SELECT * FROM users").ToArrayAsync();
var user = await dbContext.QuerySingle<User>($"SELECT * FROM users WHERE id = {id}");
var maybeUser = await dbContext.QuerySingleOrDefault<User>($"SELECT * FROM users WHERE name = {name} LIMIT 1");

await foreach (var u in dbContext.Query<User>($"SELECT * FROM users"))
{
    // streamed row by row
}
```

Interpolated values are sent as database parameters and can never cause SQL injection. A database type can be
given with a format specifier: `{json:jsonb}`.

#### Non query

```csharp
int affectedRows = await dbContext.NonQuery($"INSERT INTO users(name) VALUES({name})");
```

#### Several queries in one round trip

```csharp
var (page, total) = await dbContext.Batch(
    dbContext.Query<User>($"SELECT * FROM users ORDER BY id LIMIT 20"),
    dbContext.QuerySingle<int>($"SELECT count(*)::int FROM users"));
```

The result is an array for `Query`, the row for `QuerySingle` and the number of affected rows for `NonQuery`.

#### A list of values (PostgreSQL)

```csharp
UserId[] ids = [new(1), new(2)];   // or List<int>, IReadOnlyList<Role>, ...
var some = await dbContext.Query<User>($"SELECT * FROM users WHERE id = ANY({ids})").ToArrayAsync();
```

#### Many rows (PostgreSQL)

```csharp
// One statement, one array parameter per column (works with row level security and ON CONFLICT)
await dbContext.NonQuery($"INSERT INTO users (id, name) SELECT * FROM {Sql.Unnest(users)}");

// Binary COPY for large imports
ulong imported = await dbContext.Copy($"COPY users (id, name) FROM STDIN (FORMAT BINARY)", users);
```

Many times faster than one `INSERT` per row; see
[inserting many rows](https://github.com/Cooke/gnissel/blob/main/docs/postgresql-performance.md#inserting-many-rows).

#### Several types per row

If all columns of a nullable complex type are null, the value is null (a left join without a match).

```csharp
var usersWithDevices = await dbContext.Query<(User user, Device? device)>(
    $"SELECT u.*, d.* FROM users AS u LEFT JOIN devices AS d ON u.id = d.user_id")
    .ToArrayAsync();

// One user with a list of devices: group in memory with LINQ
var devicesByUser = usersWithDevices.GroupBy(x => x.user, x => x.device);
```

#### Dynamic SQL

```csharp
// Identifiers are quoted
var names = await dbContext.Query<string>($"SELECT name FROM {Sql.Id("users")}").ToArrayAsync();

// SQL fragments compose and keep their parameters
List<Sql> filters = [];
if (name is not null)
    filters.Add($"name = {name}");
if (minAge is not null)
    filters.Add($"age >= {minAge}");
var found = await dbContext.Query<User>($"SELECT * FROM users WHERE {Sql.And(filters)}").ToArrayAsync();

// Raw injection, never use with user input
var raw = await dbContext.Query<string>($"SELECT name FROM {Sql.Inject("users")}").ToArrayAsync();
```

`Sql.And` without conditions is `TRUE` (every row). Declare fragments as `Sql`, not `var`: a string becomes a
parameter. Every combination of filters is a separate statement to the database, which matters with prepared
statements. See [dynamic SQL](https://github.com/Cooke/gnissel/blob/main/docs/dynamic-sql.md) for this and for
`Sql.Or`, `Sql.Join` and `Sql.Empty`.

#### Custom ad-hoc mapping

```csharp
var userIds = await dbContext.Query<int>($"SELECT id FROM users", reader => reader.GetInt32(0)).ToArrayAsync();
```

#### Cancellation

```csharp
await dbContext.Query<User>($"SELECT * FROM users").ToArrayAsync(cancellationToken);
await dbContext.NonQuery($"DELETE FROM users WHERE id = {id}").ExecuteAsync(cancellationToken);
```

## Changing data atomically

Prefer the first option that fits. They are ordered from cheapest to most expensive for the database.

**1. One statement.** A single statement is atomic. Let the statement itself check what it depends on
(optimistic concurrency) instead of reading first and locking:

```csharp
var updated = await dbContext.NonQuery(
    $"UPDATE accounts SET balance = {newBalance}, version = version + 1 WHERE id = {id} AND version = {readVersion}");
if (updated == 0)
{
    // Someone else changed the row since it was read: reload and retry, or report a conflict
}
```

**2. A batch.** Statements in a batch are sent in one round trip and succeed or fail together.

```csharp
await dbContext.Batch(
    dbContext.NonQuery($"UPDATE accounts SET balance = balance - {amount} WHERE id = {from} AND balance >= {amount}"),
    dbContext.NonQuery($"UPDATE accounts SET balance = balance + {amount} WHERE id = {to}"));
```

**3. An interactive transaction.** Only when later statements depend on results that must be read inside the
transaction. It holds a connection and locks across round trips, so keep it short.

```csharp
await dbContext.Transaction(async tx =>
{
    var balance = await tx.QuerySingle<decimal>($"SELECT balance FROM accounts WHERE id = {id} FOR UPDATE");
    await tx.NonQuery($"UPDATE accounts SET balance = {balance - amount} WHERE id = {id}");
});
```

More in [transactions](https://github.com/Cooke/gnissel/blob/main/docs/transactions.md).

## Mapping

Rows are mapped by code generated at compile time for the types used in `Query<T>`, `QuerySingle<T>` and
`QuerySingleOrDefault<T>` and for the types passed as parameters. Columns are matched by name to constructor
parameters and settable properties through the name provider (`SnakeCaseDbNameProvider`: `UserName` ↔
`user_name`). Mistakes such as a mappers class that is not `partial`, or a statement that is never awaited,
are reported by the compiler.

```csharp
public record User(int Id, [DbName("full_name")] string Name, Role Role, UserSettings Settings);

[DbMap(Technique = MappingTechnique.AsString)]             // stored as text
public enum Role { Admin, Member }

[DbMap(Technique = MappingTechnique.AsIs, DbTypeName = "jsonb")]   // one jsonb column
public record UserSettings(string Theme);
```

Name providers, nested objects, wrapper types, enums, type discovery and compiler diagnostics are described in
[mapping](https://github.com/Cooke/gnissel/blob/main/docs/mapping.md).

## More documentation

- [Mapping](https://github.com/Cooke/gnissel/blob/main/docs/mapping.md)
- [Dynamic SQL](https://github.com/Cooke/gnissel/blob/main/docs/dynamic-sql.md)
- [Transactions](https://github.com/Cooke/gnissel/blob/main/docs/transactions.md)
- [Migrations](https://github.com/Cooke/gnissel/blob/main/docs/migrations.md)
- [Dependency injection](https://github.com/Cooke/gnissel/blob/main/docs/dependency-injection.md)
- [Performance and prepared statements](https://github.com/Cooke/gnissel/blob/main/docs/postgresql-performance.md) (PostgreSQL)
- [Multi-tenancy with row level security](https://github.com/Cooke/gnissel/blob/main/docs/postgresql-row-level-security.md) (PostgreSQL)
- [Writing an adapter for another database](https://github.com/Cooke/gnissel/blob/main/docs/adapters.md)
- [Usage guide for coding agents](https://github.com/Cooke/gnissel/blob/main/docs/AGENTS.md)
- [Changelog](https://github.com/Cooke/gnissel/blob/main/CHANGELOG.md)
