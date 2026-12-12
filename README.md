# Gnissel - Micro ORM

A micro ORM for .NET and PostgreSQL. An alternative to Dapper and Entity Framework for people (and coding
agents) who prefer to write SQL.

## Features

- SQL as interpolated strings where every value becomes a parameter
- Source generated mapping (no reflection, trimming and Native AOT friendly)
- Thread safe database context (can be used as a singleton)
- Async enumerable interface
- Transactions and batching
- Row level security support for multi-tenant applications
- Migrations
- Optional strongly typed queries via the [Typed namespace](#typed-namespace)
- No change tracking, no navigation properties

Requires .NET 11. Currently only a PostgreSQL adapter exists.

## Installation

```
dotnet add package Cooke.Gnissel
dotnet add package Cooke.Gnissel.Npgsql
```

Using a coding agent? The package ships a compact usage guide: [docs/AGENTS.md](docs/AGENTS.md).

## Setup

Define a "mappers" class to hold the source generated code for mapping to and from the database:

```csharp
[DbMappers]
public partial class Mappers;
```

Create a DbContext:

```csharp
var adapter = new NpgsqlDbAdapter(NpgsqlDataSource.Create(connectionString));
var mappers = new Mappers(new SnakeCaseDbNameProvider());
var dbContext = new DbContext(new DbOptions(adapter, mappers));
```

## Usage examples

#### Example types

```csharp
public record User(int Id, string Name);
public record Device(int Id, string Name, int UserId);
```

#### Query

Queries are lazy: nothing is sent to the database until the query is awaited, enumerated or materialized.

```csharp
var allUsers = await dbContext.Query<User>($"SELECT * FROM users").ToArrayAsync();
var user = await dbContext.QuerySingle<User>($"SELECT * FROM users WHERE id = 1");
var maybeUser = await dbContext.QuerySingleOrDefault<User>($"SELECT * FROM users WHERE name = 'chad' LIMIT 1");

await foreach (var u in dbContext.Query<User>($"SELECT * FROM users"))
{
    // streamed row by row
}
```

#### Non query

```csharp
int affectedRows = await dbContext.NonQuery($"INSERT INTO users(name) VALUES('Foo')");
```

#### Parameters

Interpolated values are sent as database parameters and can never cause SQL injection.

```csharp
var userId = 1;
var userById = await dbContext.QuerySingle<User>($"SELECT * FROM users WHERE id = {userId}");
```

A database type can be specified with a format specifier:

```csharp
await dbContext.NonQuery($"INSERT INTO documents(body) VALUES ({json:jsonb})");
```

#### Query multiple types

```csharp
var devicesWithUserName = await dbContext.Query<(string userName, Device device)>(
    $"SELECT u.name, ud.* FROM users AS u JOIN user_devices AS ud ON u.id = ud.user_id")
    .ToArrayAsync();
```

#### Null support

If all columns of a complex type are null, the result is null for that complex type.

```csharp
var usersWithDevices = await dbContext.Query<(User user, Device? device)>(
    $"SELECT u.*, ud.* FROM users AS u LEFT JOIN user_devices AS ud ON u.id = ud.user_id")
    .ToArrayAsync();
```

#### Dynamic SQL

```csharp
// Identifiers are quoted
var names = await dbContext.Query<string>($"SELECT name FROM {Sql.Id("users")}").ToArrayAsync();

// SQL fragments compose and keep their parameters
Sql filter = $"age > {minAge}";
var adults = await dbContext.Query<User>($"SELECT * FROM users WHERE {filter}").ToArrayAsync();

// Raw injection, never use with user input
var raw = await dbContext.Query<string>($"SELECT name FROM {Sql.Inject("users")}").ToArrayAsync();
```

#### Custom ad-hoc mapping

```csharp
var userIds = await dbContext.Query<int>(
    $"SELECT id FROM users", dbReader => dbReader.GetInt32(0))
    .ToArrayAsync();
```

#### Transactions

```csharp
await dbContext.Transaction(async tx =>
{
    var balance = await tx.QuerySingle<decimal>($"SELECT balance FROM accounts WHERE id = {id} FOR UPDATE");
    await tx.NonQuery($"UPDATE accounts SET balance = {balance - amount} WHERE id = {id}");
});
```

The transaction is committed when the lambda completes and rolled back if it throws. An isolation level and a
cancellation token can be passed. For a fixed set of statements there is a shorthand that uses one round trip:

```csharp
await dbContext.Transaction(
    dbContext.NonQuery($"INSERT INTO users(name) VALUES('foo')"),
    dbContext.NonQuery($"INSERT INTO users(name) VALUES('bar')"));
```

#### Batching

Statements in a batch are sent in one round trip and succeed or fail together.

```csharp
await dbContext.Batch(
    dbContext.NonQuery($"INSERT INTO users(name) VALUES('foo')"),
    dbContext.NonQuery($"INSERT INTO users(name) VALUES('bar')"));
```

#### Utils

`Query<T>` implements `IAsyncEnumerable<T>`, so the operators in `System.Linq.AsyncEnumerable` can be used.
A few extra helpers are provided:

```csharp
usersWithDevices // Type: IAsyncEnumerable<(User user, Device device)>
    .GroupBy(
        (u, d) => u, // Group by selector
        (u, device) => device, // Element selector
        (u, devices) => (u, devices.ToArray()) // Result selector
    );
```

#### Database migration

Each migration runs in its own transaction. Concurrent migrators (for example several application instances
starting at the same time) are serialized with an advisory lock.

```csharp
public class InitialMigration : Migration
{
    public override string Id => "Initial migration";

    public override async ValueTask Migrate(DbContext db, CancellationToken cancellationToken) =>
        await db.NonQuery($"create table users(id integer)").ExecuteAsync(cancellationToken);
}

var migrations = new List<Migration>
{
    new InitialMigration(),
    new FuncMigration(
        "add name to users",
        async (db, ct) => await db.NonQuery($"alter table users add column name text").ExecuteAsync(ct)
    ),
};
await dbContext.Migrate(migrations);
```

#### Cancellation support

```csharp
await dbContext.Query<User>($"SELECT * FROM users").ToArrayAsync(cancellationToken);
await dbContext.NonQuery($"INSERT INTO users(name) VALUES('Foo')").ExecuteAsync(cancellationToken);
```

# Multi-tenancy with row level security

PostgreSQL [row level security](https://www.postgresql.org/docs/current/ddl-rowsecurity.html) (RLS) lets the
database enforce tenant isolation, so that a forgotten `WHERE tenant_id = ...` cannot leak data. Gnissel
supports the common pattern where policies compare a tenant column with a session variable.

**1. Define the session variable and create the policy** (plain SQL, typically in a migration):

```csharp
public static class Session
{
    public static readonly SessionVariable<Guid> TenantId = new("app.tenant_id", "uuid");
}

new FuncMigration("users tenant isolation", async (db, ct) => await db.Batch([
    db.NonQuery($"ALTER TABLE users ENABLE ROW LEVEL SECURITY"),
    db.NonQuery($"ALTER TABLE users FORCE ROW LEVEL SECURITY"),   // also applies to the table owner
    db.NonQuery($"""
        CREATE POLICY tenant_isolation ON users
        USING (tenant_id = {Session.TenantId.Current})
        WITH CHECK (tenant_id = {Session.TenantId.Current})
        """),
    db.NonQuery($"ALTER TABLE users ALTER COLUMN tenant_id SET DEFAULT {Session.TenantId.Current}"),
], ct))
```

`SessionVariable<T>` (in `Cooke.Gnissel.Npgsql`) defines the name and type once. `Current` renders
`NULLIF(current_setting('app.tenant_id', true), '')::uuid`, which is NULL when the variable is not set. The
policies are ordinary SQL, so shape them as you need (per command, extra conditions, no column default).

**2. Scope a context to the tenant:**

```csharp
var tenantDb = dbContext.WithSessionVariables(Session.TenantId.Set(tenantId));

var users = await tenantDb.Query<User>($"SELECT * FROM users").ToArrayAsync(); // only this tenant's rows
await tenantDb.NonQuery($"INSERT INTO users(name) VALUES ({name})");            // tenant_id is set by default
```

Creating the scoped context is cheap. In ASP.NET Core, `AddGnissel` (in `Cooke.Gnissel.Npgsql`) registers
it per request:

```csharp
builder.Services.AddGnissel<AppDbContext>(
    connectionString,
    new Mappers(new SnakeCaseDbNameProvider()),
    sp => [Session.TenantId.Set(sp.GetRequiredService<ITenantAccessor>().TenantId)]);
```

The injected `AppDbContext` is then scoped and runs every statement as the current tenant (the callback is
evaluated per statement; throw from it when there is no tenant). `RootDbContext<AppDbContext>` gives the
context without a tenant for migrations and cross-tenant jobs. Without the callback, `AddGnissel` registers a
singleton context.

Alternatively keep a single context and resolve the tenant when each statement executes:

```csharp
var tenantDb = dbContext.WithSessionVariables(() => [Session.TenantId.Set(tenantAccessor.TenantId)]);
```

**How it works.** With session variables configured, each statement is sent as a batch with
`SELECT set_config('app.tenant_id', $1, true)` in front of it. The setting is local to the (implicit or
explicit) transaction, so it cannot leak to another request through the connection pool, it works with
PgBouncer transaction pooling, and it costs no extra round trip.

**Things to get right.**

- The application must connect as a role that is not a superuser, does not have `BYPASSRLS`, and preferably
  does not own the tables. `FORCE ROW LEVEL SECURITY` restricts owners too.
- Without the session variable the policy matches no rows and rejects all writes (fail closed).
- Run migrations and cross-tenant jobs with a separate role/connection; `WithoutSessionVariables()` returns an
  unscoped context.

# Source Generation & Mapping

## Automatic Type Discovery

Gnissel uses a Roslyn source generator to discover types that need mapping. The generator finds types from:

- `Table<T>` property declarations
- `.Query<T>()`, `.QuerySingle<T>()`, `.QuerySingleOrDefault<T>()` method calls
- `.Select()` projections (including anonymous types)
- parameters in interpolated SQL
- Types marked with the `[DbMap]` attribute
- Types specified on the `[DbMappers]` class with `[DbMap(typeof(T))]`

Types that are only used through a generic method (`Get<T>() => db.Query<T>(...)`) are not discovered; list
them with `[DbMap(typeof(T))]` on the mappers class.

### Compiler diagnostics

The package contains the generator and an analyzer that report mistakes at compile time:

| Id | Severity | Meaning |
| --- | --- | --- |
| GNISSEL001 | Error | The `[DbMappers]` class is not `partial` |
| GNISSEL002 | Error | A mapped type (directly or indirectly) contains itself |
| GNISSEL003 | Error | Two mapped types get the same mapper name |
| GNISSEL004 | Error | An abstract type is queried without a custom reader |
| GNISSEL005 | Info | `Query<T>` on a type parameter: the concrete types must be registered with `[DbMap(typeof(...))]` |
| GNISSEL100 | Warning | A query or statement is created but never executed (usually a missing `await`) |
| GNISSEL000 | Error | The generator failed (please report it) |

## Name Providers

Name providers control how C# names are mapped to database names:

- **`DefaultDbNameProvider`**: maps names as-is (`UserName` → `UserName`, type `User` → table `Users`)
- **`SnakeCaseDbNameProvider`**: converts PascalCase to snake_case (`UserName` → `user_name`, type `User` → table `users`)

```csharp
var mappers = new Mappers(new SnakeCaseDbNameProvider());
```

Columns of nested objects are named after the leaf member by default (`User.Address.Street` → `street`).
Set `PrefixNestedColumns` to include the parent (`address_street`), or override `CombineColumnNames` in your
own `IDbNameProvider`:

```csharp
var mappers = new Mappers(new SnakeCaseDbNameProvider { PrefixNestedColumns = true });
```

A type with exactly one member of a built-in type (`record UserId(int Value)`) is treated as a wrapper of that
value and maps to a single column.

### Custom Column Names

Override individual mappings with the `[DbName]` attribute:

```csharp
public record User(
    [property: DbName("user_id")] int Id,
    [property: DbName("full_name")] string Name
);
```

## Enum Mapping

By default enums are passed as-is to the database driver. To map enums as strings or integers:

```csharp
[DbMappers(EnumMappingTechnique = MappingTechnique.AsString)]
public partial class Mappers;
```

## Mapping a type to a single database value

```csharp
// Map as JSONB in PostgreSQL
[DbMap(Technique = MappingTechnique.AsIs, DbTypeName = "jsonb")]
public record UserData(string Username, int Level);
```

# Typed namespace

The Typed namespace adds strongly typed inserts, updates, deletes and simple queries.

## Setup

```csharp
public record User(int Id, string Name, int Age, DateTime? LastLogin);
public record Device(int Id, string Name, int UserId);

[DbMappers]
public partial class Mappers;

public class AppDbContext(DbOptions options) : DbContext(options), IDbContext<AppDbContext>
{
    // Lets Transaction(...) and WithSessionVariables(...) return an AppDbContext
    public static AppDbContext Create(DbOptions options) => new(options);

    public Table<User> Users { get; } = new(options);

    public Table<Device> Devices { get; } = new(options);
}
```

```csharp
var adapter = new NpgsqlDbAdapter(NpgsqlDataSource.Create(connectionString));
var mappers = new Mappers(new SnakeCaseDbNameProvider());
var dbContext = new AppDbContext(new DbOptions(adapter, mappers));
```

## Usage examples

#### Querying

```csharp
var allUsers = await dbContext.Users.ToArrayAsync();
var allBobs = await dbContext.Users.Where(x => x.Name == "Bob").ToArrayAsync();
var allNames = await dbContext.Users.Select(x => x.Name).ToArrayAsync();
var partialDevices = await dbContext.Devices.Select(x => new { x.Id, DeviceName = x.Name }).ToArrayAsync();
```

Supported in predicates: comparisons, `&&`, `||`, `!`, arithmetic, `??`, null checks, string
`StartsWith`/`EndsWith`/`Contains`, `collection.Contains(x.Column)` and any value that does not depend on the
row (captured variables, method calls). All values are sent as parameters. Anything else throws
`NotSupportedException`; use a SQL query instead.

#### First or default

First queries are implemented with LIMIT 1.

```csharp
var firstUser = await dbContext.Users.First();
var firstOrNoUser = await dbContext.Users.FirstOrDefault();
var firstBob = await dbContext.Users.First(x => x.Name == "Bob");
var firstOrNoBob = await dbContext.Users.FirstOrDefault(x => x.Name == "Bob");
```

#### Joining

Supported join types are: (inner) join, left join, right join, full (outer) join and cross join.

```csharp
(User, Device)[] bobWithDevices = await dbContext.Users
    .Join(dbContext.Devices, (u, d) => u.Id == d.UserId)
    .Where((u, d) => u.Name == "Bob")
    .ToArrayAsync();
```

#### Insert

```csharp
await dbContext.Users.Insert(new User(0, "Bob", 25, null));
await dbContext.Users.Insert(new User(1, "Alice", 30, null), new User(2, "Greta", 35, null));
```

#### Update

An update must end with `Where(...)` or an explicit `WithoutWhere()`.

```csharp
await dbContext.Users.Set(x => x.Name, "Robert").Where(x => x.Name == "Bob");
await dbContext.Users.Set(x => x.Age, x => x.Age + 1).Where(x => x.Id == 1);
await dbContext.Users.Set(x => x.LastLogin, null).WithoutWhere();
```

#### Delete

```csharp
await dbContext.Users.Delete().Where(x => x.Name == "Bob");
await dbContext.Users.Delete().WithoutWhere();
```

#### Grouping and aggregation

```csharp
var userSummaryByName = await dbContext.Users
    .GroupBy(x => x.Name)
    .Select(x => new {
        x.Name,
        Count = Db.Count(),
        MaxAge = Db.Max(x.Age),
        MinAge = Db.Min(x.Age),
        SumAge = Db.Sum(x.Age),
        AvgAge = Db.Avg(x.Age)
    }).ToArrayAsync();
```

#### Ordering

```csharp
var users = await dbContext.Users
    .OrderBy(x => x.Name)
    .ThenByDesc(x => x.Age)
    .ToArrayAsync();
```

#### Transactions with typed tables

```csharp
await dbContext.Transaction(async tx =>
{
    await tx.Users.Insert(new User(3, "Dan", 40, null));
    await tx.Devices.Insert(new Device(1, "Phone", 3));
});
```
