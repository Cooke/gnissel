# Gnissel usage guide for AI coding agents

This file ships inside the `Cooke.Gnissel` NuGet package. It is the shortest correct path to working code.
Gnissel is a micro ORM for .NET (PostgreSQL adapter: `Cooke.Gnissel.Npgsql`): you write SQL as interpolated
strings, values become parameters, and rows are mapped by source generated code. There is no query builder,
no change tracking and no navigation properties: every read and write is SQL.

## Setup (once per application)

```csharp
using Cooke.Gnissel;
using Cooke.Gnissel.Npgsql;
using Npgsql;

[DbMappers]                              // must be partial; the source generator fills it in
public partial class Mappers;

public record User(int Id, string Name, int? Age);

var adapter = new NpgsqlDbAdapter(NpgsqlDataSource.Create(connectionString));
var db = new DbContext(new DbOptions(adapter, new Mappers(new SnakeCaseDbNameProvider())));
// DbContext is thread safe: register it as a singleton.
```

`SnakeCaseDbNameProvider` maps `UserName` to column `user_name`.
`DefaultDbNameProvider` keeps names as they are. Column matching is case-sensitive.
A nested object (`User.Address.Street`) maps to the leaf column `street`; use
`new SnakeCaseDbNameProvider { PrefixNestedColumns = true }` for `address_street`.
A type with exactly one member of a built-in type (`record UserId(int Value)`) is a value wrapper: it maps to
one unnamed column, so it works as a column of another type and as `Query<UserId>($"SELECT id ...")`.

## Rules

1. SQL is always an interpolated string (`$"..."`). Every `{value}` becomes a database parameter, never text.
   Do not quote placeholders: write `WHERE name = {name}`, not `WHERE name = '{name}'`.
2. A plain `string` cannot be passed as SQL. For dynamic identifiers use `{Sql.Id(tableName)}`. Compose SQL by
   interpolating another `Sql` value, declared as `Sql` and never as `var` or `string` (a string becomes a
   parameter, warning `GNISSEL101`). `{Sql.Inject(text)}` inserts raw text: never use it with user input.
3. Queries are lazy. Nothing runs until you `await` (`NonQuery`, `QuerySingle`, `QuerySingleOrDefault`),
   enumerate with `await foreach`, or call `ToArrayAsync()` / `ToListAsync()`. A statement that is created
   but not awaited does nothing.
4. Types used in `Query<T>`, `QuerySingle<T>`, `QuerySingleOrDefault<T>` and as parameters are discovered at
   compile time.
   If you get "No reader found for type X" or "No writer found for type X", add `[DbMap(typeof(X))]` to the
   mappers class. Generic methods like `Get<T>() => db.Query<T>(...)` need this for each `T`.
5. Result columns are matched to constructor parameters/properties by name through the name provider.
   Alias columns when names differ: `SELECT full_name AS name`.
6. Pass a `CancellationToken` to `ToArrayAsync(ct)` / `ExecuteAsync(ct)`.

## Everyday operations

```csharp
// Many rows
User[] adults = await db.Query<User>($"SELECT * FROM users WHERE age >= {18}").ToArrayAsync(ct);

// Exactly one row (throws if 0 or >1) / zero or one row
User user = await db.QuerySingle<User>($"SELECT * FROM users WHERE id = {id}");
User? maybe = await db.QuerySingleOrDefault<User>($"SELECT * FROM users WHERE name = {name} LIMIT 1");

// Scalars and tuples
int count = await db.QuerySingle<int>($"SELECT count(*)::int FROM users");
var pairs = await db.Query<(User user, Device? device)>(
    $"SELECT u.*, d.* FROM users u LEFT JOIN devices d ON d.user_id = u.id").ToArrayAsync();
// A nullable complex type is null when all of its columns are null (LEFT JOIN without match).

// Write; the result is the number of affected rows
int affected = await db.NonQuery($"UPDATE users SET name = {name} WHERE id = {id}");

// Explicit database type for a parameter
await db.NonQuery($"INSERT INTO docs(body) VALUES ({json:jsonb})");

// IN lists: pass a collection (int[], List<int>, UserId[], IReadOnlyList<SomeEnum>, ...)
var some = await db.Query<User>($"SELECT * FROM users WHERE id = ANY({ids})").ToArrayAsync();

// Optional filters. Sql.And without conditions is TRUE (every row): check for that before UPDATE/DELETE.
// Also: Sql.Or(conditions), Sql.Join(", ", parts), {(on ? $"LIMIT {n}" : Sql.Empty)}
List<Sql> filters = [];
if (name is not null) filters.Add($"name = {name}");
if (minAge is not null) filters.Add($"age >= {minAge}");
var found = await db.Query<User>($"SELECT * FROM users WHERE {Sql.And(filters)}").ToArrayAsync();

// With prepared statements turned on (Max Auto Prepare) every combination of filters takes a slot. For a
// statement that runs often use one fixed text instead, and = ANY({ids}) for lists:
//   WHERE ({name} IS NULL OR name = {name}) AND ({minAge} IS NULL OR age >= {minAge})

// Several statements in one round trip (atomic)
int total = await db.Batch(db.NonQuery($"..."), db.NonQuery($"..."));

// Several queries in one round trip: T[] for Query, the row for QuerySingle, affected rows for NonQuery (max 4)
var (page, count) = await db.Batch(
    db.Query<User>($"SELECT * FROM users ORDER BY id LIMIT 20"),
    db.QuerySingle<int>($"SELECT count(*)::int FROM users"));

// A long batch: wait longer than the default 30 s on the client
await db.WithCommandTimeout(TimeSpan.FromMinutes(10)).Batch(statements);

// Reads that must see one consistent state. Also: TransactionOptions.Serializable, ReadOnlySerializable,
// ReadOnlySerializableDeferrable, ..., or new TransactionOptions(level) { ReadOnly = true, Deferrable = true }
var (orders, total) = await db.Transaction(async tx => (
    await tx.Query<Order>($"SELECT * FROM orders").ToArrayAsync(),
    await tx.QuerySingle<decimal>($"SELECT sum(total) FROM orders")), TransactionOptions.ReadOnlyRepeatableRead);

// Many rows in one statement (PostgreSQL, using Cooke.Gnissel.Npgsql): one array parameter per column, columns in
// the order of the record's members. Works with row level security, ON CONFLICT and RETURNING.
await db.NonQuery($"INSERT INTO users (id, name) SELECT * FROM {Sql.Unnest(users)}");

// Large imports: binary COPY. Not allowed on tables with row level security: COPY into a temporary table
// and INSERT ... SELECT from it in one transaction (docs/postgresql-row-level-security.md).
ulong imported = await db.Copy($"COPY users (id, name) FROM STDIN (FORMAT BINARY)", users);
```

## Atomic changes: prefer one statement or a batch

Avoid read-then-write inside a transaction when the write can check its own precondition:

```csharp
// Optimistic concurrency: 0 affected rows means the row changed since it was read
int updated = await db.NonQuery(
    $"UPDATE accounts SET balance = {newBalance}, version = version + 1 WHERE id = {id} AND version = {readVersion}");

// Several statements, one round trip, all or nothing
await db.Batch(
    db.NonQuery($"UPDATE accounts SET balance = balance - {amount} WHERE id = {from} AND balance >= {amount}"),
    db.NonQuery($"UPDATE accounts SET balance = balance + {amount} WHERE id = {to}"));
```

Use an interactive transaction only when later statements depend on values read inside it:

```csharp
await db.Transaction(async tx =>
{
    var balance = await tx.QuerySingle<decimal>($"SELECT balance FROM accounts WHERE id = {id} FOR UPDATE");
    await tx.NonQuery($"UPDATE accounts SET balance = {balance - amount} WHERE id = {id}");
}, cancellationToken: ct);
```

Use `tx` (not `db`) inside the lambda. The transaction commits when the lambda returns and rolls back when it
throws. Calling `Transaction` on a `tx` joins the same transaction. Do not run statements in parallel
(`Task.WhenAll`) on one transaction, and keep it short.

## Multi-tenancy with PostgreSQL row level security

Define the variable once and create the policy with plain SQL in a migration (the application role must not
be a superuser or have BYPASSRLS). `Current` renders `NULLIF(current_setting('app.tenant_id', true), '')::uuid`:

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

Scope a context to a tenant; every statement then runs with `app.tenant_id` set for its transaction only
(safe with connection pooling, one round trip):

```csharp
var tenantDb = db.WithSessionVariables(Session.TenantId.Set(tenantId));
var users = await tenantDb.Query<User>($"SELECT * FROM users").ToArrayAsync(); // only this tenant's rows
await tenantDb.NonQuery($"INSERT INTO users(name) VALUES ({name})");            // tenant_id is defaulted
```

`WithSessionVariables` adds to the variables already set on the context (same name: the new value wins), so
`tenantDb.WithSessionVariables(Session.ActorId.Set(actorId))` keeps the tenant. `WithoutSessionVariables()`
removes them all.

In ASP.NET Core register the context with `AddGnissel` (namespace `Microsoft.Extensions.DependencyInjection`,
package `Cooke.Gnissel.Npgsql`). With a session variable callback the injected context is scoped and tenant
bound; the callback runs for every statement, so throw when there is no tenant:

```csharp
builder.Services.AddGnissel<AppDbContext>(
    connectionString,
    new Mappers(new SnakeCaseDbNameProvider()),
    sp => [Session.TenantId.Set(sp.GetRequiredService<ITenantAccessor>().TenantId)]);

// Injected AppDbContext: scoped, every statement runs as the current tenant.
// Injected RootDbContext<AppDbContext>: no tenant; use .Context for migrations and cross-tenant jobs.
```

Without the callback, `AddGnissel<AppDbContext>(connectionString, mappers)` registers a singleton context.
The context type must implement `IDbContext<TSelf>` (see below); plain `DbContext` already does.

Without the session variable the policy matches no rows and rejects writes (fail closed). Do not also add
`WHERE tenant_id = ...` filters as a substitute for the policy; the policy is the security boundary.

## Derived contexts (optional)

A derived context is a place for the application's queries. Implement `IDbContext<TSelf>` so that
`Transaction` and `WithSessionVariables` return the derived type:

```csharp
public class AppDbContext(DbOptions options) : DbContext(options), IDbContext<AppDbContext>
{
    public static AppDbContext Create(DbOptions options) => new(options);   // required by IDbContext<T>

    public Query<User> UsersOlderThan(int age) => Query<User>($"SELECT * FROM users WHERE age > {age}");
}
```

There is no insert/update helper for objects: write the statement and pass the members as parameters
(`INSERT INTO users(name, age) VALUES ({user.Name}, {user.Age})`).

## Common mistakes

| Symptom | Cause and fix |
| --- | --- |
| `cannot convert from 'string' to 'Sql'` | Add `$` in front of the string, or use `Sql.Id` / `Sql.Inject`. |
| Statement has no effect, warning `GNISSEL100` | It was not awaited. |
| Warning `GNISSEL101`, or a syntax error near `$1` | SQL text in a `string` was sent as a parameter. Declare the fragment as `Sql`; use `Sql.Empty` for the empty branch. |
| Error `GNISSEL001` | The `[DbMappers]` class (or a type containing it) is not `partial`. |
| Error `GNISSEL002` | A row type contains itself. Query a flat row type and build the graph in code. |
| Error `GNISSEL003` | Two mapped types have the same name. Use separate `[DbMappers]` classes or rename one. |
| Error `GNISSEL004` | An abstract type is queried. Query a concrete type or use `[DbMap(Technique = MappingTechnique.Custom)]`. |
| A complex object passed as one parameter fails | A parameter is one value. Pass the members separately, or map the type with `[DbMap(Technique = MappingTechnique.AsIs, DbTypeName = "jsonb")]`. |
| `No reader/writer found for type X` | Add `[DbMap(typeof(X))]` to the `[DbMappers]` class; the class must be `partial`. |
| Warning `GNISSEL006` | A queried type is `private`. Make it `internal`/`public`, or declare a `[DbMappers]` class inside the same class. |
| `column "x" was not found` | Name provider mismatch or missing alias; the message lists the returned columns. |
| `TContext must implement IDbContext<TContext>` (`WithSessionVariables`, `WithCommandTimeout`), or `tx` is a `DbContext` instead of the derived type | Add `IDbContext<AppDbContext>` and the static `Create` method to the derived context. |
| `Exception while reading from stream` / `TimeoutException` on a long batch | The client's 30 s default; use `db.WithCommandTimeout(...)`. |
| `ArgumentException` from `Copy` about column order | List the COPY columns in the order of the row type's members (constructor/properties). |
| `COPY FROM not supported with row-level security` | PostgreSQL limitation: `INSERT ... SELECT * FROM {Sql.Unnest(rows)}`, or COPY into a `TEMP` table and `INSERT ... SELECT` from it in one `Transaction`. |
| `cannot execute INSERT in a read-only transaction` | The transaction was started with `ReadOnly`; use options without it for writes. |
| Tenant sees no rows | The context was not created with `WithSessionVariables`, or the value does not match the column type. |
