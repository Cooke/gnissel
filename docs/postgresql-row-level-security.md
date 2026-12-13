# Multi-tenancy with row level security (PostgreSQL)

> This page is specific to PostgreSQL and the `Cooke.Gnissel.Npgsql` adapter. The core mechanism
> (`WithSessionVariables`) is part of the adapter contract, but the policies below are PostgreSQL features.

PostgreSQL [row level security](https://www.postgresql.org/docs/current/ddl-rowsecurity.html) (RLS) lets the
database enforce tenant isolation, so that a forgotten `WHERE tenant_id = ...` cannot leak data. Gnissel
supports the common pattern where policies compare a tenant column with a session variable.

## 1. Define the session variable and create the policy

Policies are plain SQL, typically in a migration:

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

`SessionVariable<T>` defines the name and type once. `Current` renders
`NULLIF(current_setting('app.tenant_id', true), '')::uuid`, which is NULL when the variable is not set. The
policies are ordinary SQL, so shape them as you need (per command, extra conditions, no column default).

## 2. Scope a context to the tenant

```csharp
var tenantDb = dbContext.WithSessionVariables(Session.TenantId.Set(tenantId));

var users = await tenantDb.Query<User>($"SELECT * FROM users").ToArrayAsync(); // only this tenant's rows
await tenantDb.NonQuery($"INSERT INTO users(name) VALUES ({name})");            // tenant_id is set by default
```

`WithSessionVariables` adds to the variables of the context it is called on. A variable that is already set
is replaced by the new value (here with a second variable, `Session.ActorId`):

```csharp
var actorDb = tenantDb.WithSessionVariables(Session.ActorId.Set(actorId)); // tenant and actor
var plainDb = tenantDb.WithoutSessionVariables();                          // none
```

Creating the scoped context is cheap. In ASP.NET Core, `AddGnissel` registers it per request:

```csharp
builder.Services.AddGnissel<AppDbContext>(
    connectionString,
    new Mappers(new SnakeCaseDbNameProvider()),
    sp => [Session.TenantId.Set(sp.GetRequiredService<ITenantAccessor>().TenantId)]);
```

The injected `AppDbContext` is then scoped and runs every statement as the current tenant. The callback is
evaluated per statement; throw from it when there is no tenant. `RootDbContext<AppDbContext>` gives the
context without a tenant for migrations and cross-tenant jobs. See
[dependency injection](dependency-injection.md).

Alternatively keep a single context and resolve the tenant when each statement executes:

```csharp
var tenantDb = dbContext.WithSessionVariables(() => [Session.TenantId.Set(tenantAccessor.TenantId)]);
```

## How it works

With session variables configured, each statement is sent as a batch with
`SELECT set_config('app.tenant_id', $1, true)` in front of it. The setting is local to the (implicit or
explicit) transaction, so it cannot leak to another request through the connection pool, it works with
PgBouncer transaction pooling, and it costs no extra round trip.

## Things to get right

- The application must connect as a role that is not a superuser, does not have `BYPASSRLS`, and preferably
  does not own the tables. `FORCE ROW LEVEL SECURITY` restricts owners too.
- Without the session variable the policy matches no rows and rejects all writes (fail closed).
- Run migrations and cross-tenant jobs with a separate role/connection; `WithoutSessionVariables()` returns an
  unscoped context.
- Do not add `WHERE tenant_id = ...` as a substitute for the policy; the policy is the security boundary.
- PostgreSQL does not allow `COPY ... FROM` on a table with row level security
  (`COPY FROM not supported with row-level security`), so `db.Copy(...)` cannot import into such a table
  directly. See [importing many rows](#importing-many-rows).

## Importing many rows

Up to a few thousand rows, insert them in one statement with `Sql.Unnest(rows)` (or hand written `unnest`); the
policies check every row:

```csharp
await tenantDb.NonQuery($"INSERT INTO docs (id, title) SELECT * FROM {Sql.Unnest(docs)}");
```

For large imports, `COPY` into a temporary table, which has no policies, and move the rows with one
`INSERT ... SELECT`, which the policies check (`WITH CHECK`, column defaults that read the tenant). Both belong
in one transaction: a temporary table only exists on its own connection.

```csharp
var imported = await tenantDb.Transaction(async tx =>
{
    await tx.NonQuery($"CREATE TEMP TABLE new_docs (LIKE docs) ON COMMIT DROP");
    await tx.Copy($"COPY new_docs (id, title) FROM STDIN (FORMAT BINARY)", docs);
    return await tx.NonQuery($"INSERT INTO docs (id, title) SELECT id, title FROM new_docs");
});
```

The application role needs the `TEMPORARY` privilege on the database, which PostgreSQL grants to everyone by
default. A temporary table is not written to the WAL.
