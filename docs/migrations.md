# Migrations

A migration has an id and SQL, or code, that changes the database. `Migrate` applies the migrations that have not
been applied yet, in the order of the list, and records each id.

```csharp
Migration[] migrations =
[
    new SqlMigration("create users", $"create table users(id integer primary key)"),
    new SqlMigration("add name to users", $"alter table users add column name text"),
    new FuncMigration("fill names", async (db, ct) =>
    {
        var ids = await db.Query<int>($"select id from users").ToArrayAsync(ct);
        await db.NonQuery($"update users set name = 'user ' || id where id = any({ids})").ExecuteAsync(ct);
    }),
];
await dbContext.Migrate(migrations);
```

A `SqlMigration` may hold several statements separated by `;`. PostgreSQL accepts no parameters in DDL or in a
text with several statements. For a class per migration, derive from `Migration`. The context passed to a
migration maps single values (`Query<int>`), not objects.

`db.WithCommandTimeout(TimeSpan.FromMinutes(10)).Migrate(migrations)` gives every statement of the migrations
more time than the default 30 seconds.

Never change the id or the content of a migration that has been applied; add a new one.

## What the adapter decides

How migrations are recorded and protected is up to the database adapter (`IDbAdapter.Migrate`), because
databases differ in transactional DDL and in locking.

**PostgreSQL (`Cooke.Gnissel.Npgsql`)**

- Applied ids are stored in the table `__migration_history`.
- Each migration runs in its own transaction together with its history row, so a failing migration leaves
  nothing behind (PostgreSQL DDL is transactional).
- Concurrent migrators, for example several application instances starting at the same time, are serialized
  with a session level advisory lock (`pg_advisory_lock`). The others wait, for as long as it takes (pass a
  cancellation token to limit it), and then find nothing left to do.
- Run migrations with a role that is allowed to change the schema. With row level security, use a context
  without session variables (see [row level security](postgresql-row-level-security.md)).
