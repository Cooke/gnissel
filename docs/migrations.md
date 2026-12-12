# Migrations

A migration has an id and a method that changes the database. `Migrate` applies the migrations that have not
been applied yet, in the order of the list, and records each id.

```csharp
public class InitialMigration : Migration
{
    public override string Id => "Initial migration";

    public override async ValueTask Migrate(DbContext db, CancellationToken cancellationToken) =>
        await db.NonQuery($"create table users(id integer primary key)").ExecuteAsync(cancellationToken);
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

Never change the id or the content of a migration that has been applied; add a new one.

## What the adapter decides

How migrations are recorded and protected is up to the database adapter (`IDbAdapter.Migrate`), because
databases differ in transactional DDL and in locking.

**PostgreSQL (`Cooke.Gnissel.Npgsql`)**

- Applied ids are stored in the table `__migration_history`.
- Each migration runs in its own transaction together with its history row, so a failing migration leaves
  nothing behind (PostgreSQL DDL is transactional).
- Concurrent migrators, for example several application instances starting at the same time, are serialized
  with a session level advisory lock (`pg_advisory_lock`). The others wait and then find nothing left to do.
- Run migrations with a role that is allowed to change the schema. With row level security, use a context
  without session variables (see [row level security](postgresql-row-level-security.md)).
