# Performance (PostgreSQL)

Gnissel adds very little on top of Npgsql. In the benchmarks of this repository (`src/Cooke.Gnissel.Benchmarks`,
PostgreSQL in a local container) reading 1000 rows of 19 columns takes about 3 % longer than hand written
Npgsql code, and a single row query is within the noise. The time of a statement is dominated by the round
trip to the database, so the things that matter are the number of round trips and what the database does
with each statement:

- Send statements that belong together in one round trip: `db.Batch(...)`
  (see [transactions](https://github.com/Cooke/gnissel/blob/main/docs/transactions.md)).
- Prefer one statement or a batch to an interactive transaction, which holds a connection across round trips.
- Insert many rows with `db.Copy(...)` (binary COPY, [below](#inserting-many-rows)).
- Consider prepared statements (below).

## Inserting many rows

`Sql.Unnest(rows)` (in `Cooke.Gnissel.Npgsql`: add `using Cooke.Gnissel.Npgsql;`) turns rows into a table in one statement:
`unnest($1, $2, ...) AS rows (id, name, ...)`, one array parameter per column. The arrays are written by the
generated writer of the row type, one column per member in the order of the members, named by the name
provider. It works with row level security, `ON CONFLICT`, `RETURNING` and `Batch`:

```csharp
await db.NonQuery($"INSERT INTO users (id, name, age, email) SELECT * FROM {Sql.Unnest(users)}");

await db.NonQuery(
    $"""
    INSERT INTO users (id, name, age, email)
    SELECT u.id, u.name, u.age, u.email FROM {Sql.Unnest(users, "u")}
    ON CONFLICT (id) DO UPDATE SET name = excluded.name
    """
);
```

The second argument names the table (`rows` when omitted). Rows of a single value (`int`, a wrapper type) give
one column named `value`. The statement holds every row, so split very large inputs (for example
`users.Chunk(20_000)`) and send the statements in a `Batch`.

For large imports, `db.Copy(...)` imports rows with PostgreSQL's binary `COPY ... FROM STDIN`. The rows
are written by the generated writer of the row type, one value per column in the order of the type's members:

```csharp
public record NewUser(int Id, string Name, int Age, string? Email);

ulong imported = await db.Copy(
    $"COPY users (id, name, age, email) FROM STDIN (FORMAT BINARY)",
    users // IEnumerable<NewUser> or IAsyncEnumerable<NewUser>
);
```

- The import is atomic: if it fails or the rows throw, nothing is inserted.
- Inside `db.Transaction(...)` it is part of the transaction. Session variables are applied (in a transaction
  of their own outside `Transaction(...)`), for example for column defaults that read `current_setting`.
- A column list in another order than the type's members is rejected before anything is sent.
- The statement cannot have parameters; interpolate `Sql.Id(...)` for dynamic names.
- PostgreSQL does not allow COPY into a table with row level security, and COPY has no `ON CONFLICT`. Use
  `Sql.Unnest(rows)` there, or COPY into a temporary table and `INSERT ... SELECT` from it in the same
  transaction ([row level security](https://github.com/Cooke/gnissel/blob/main/docs/postgresql-row-level-security.md#importing-many-rows)).

Inserting 4 columns (`InsertRows` benchmark, PostgreSQL in a local container, so the round trip is far
shorter than over a network; mean of 20 iterations):

| Method | 100 rows | 1 000 rows | 10 000 rows |
| --- | ---: | ---: | ---: |
| Npgsql binary COPY, hand written | 1.5 ms | 6.7 ms | 11.3 ms |
| `db.Copy(...)` | 1.5 ms | 7.9 ms | 12.0 ms |
| `INSERT ... SELECT * FROM unnest(...)`, one statement | 1.1 ms | 4.8 ms | 17.7 ms |
| The same with `Sql.Unnest(rows)` | 1.4 ms | 3.2 ms | 18.3 ms |
| `db.Batch(...)` with one `INSERT` per row, one round trip | 2.7 ms | 19.4 ms | 126.6 ms |
| One `INSERT` per row in a transaction (Gnissel) | 20.7 ms | 159.2 ms | 1 558 ms |
| One `INSERT` per row in a transaction (Dapper) | 24.1 ms | 162.8 ms | 1 538 ms |

`Sql.Unnest` was measured in a separate run; it is within the noise of the hand written `unnest`, whose array
per column it builds for you. `db.Copy` allocates about 10 KB per import regardless of the number of rows. Up
to a few thousand rows `unnest` is as fast or faster and also works with `ON CONFLICT`, `RETURNING` and row level security; COPY is
the choice for large imports. One statement per row costs a round trip each: 14 to 130 times slower than COPY
even against a local database.

## Prepared statements (opt-in)

By default PostgreSQL parses and plans a statement every time it is executed. Npgsql can prepare statements
that are executed repeatedly, automatically. This is off by default and is turned on in the connection string:

```csharp
var connectionString = new NpgsqlConnectionStringBuilder(configuredConnectionString)
{
    MaxAutoPrepare = 20,        // number of statements kept prepared per connection; 0 (default) = off
    AutoPrepareMinUsages = 2,   // executions before a statement is prepared; default 5
}.ConnectionString;

var adapter = new NpgsqlDbAdapter(NpgsqlDataSource.Create(connectionString));
```

Gnissel renders the same SQL text for the same interpolated string (values are parameters, never text), so
its statements are prepared without further changes. Statements composed from optional parts have several texts:
see [dynamic SQL](https://github.com/Cooke/gnissel/blob/main/docs/dynamic-sql.md#prepared-statements). In the benchmark a single row query by primary key
became about 8 % faster; statements that are expensive to plan gain more, statements that return many rows
gain less. `Sql.Inject` and identifiers that vary produce different texts, each of which takes a slot.

Gnissel does not turn this on for you, because it is not safe in every setup:

### Connection poolers and proxies

A prepared statement belongs to one server connection. A proxy that hands out server connections per
transaction can send the next execution to a connection where the statement does not exist.

| Setup | Prepared statements |
| --- | --- |
| No proxy, or PgBouncer in session mode | Work |
| PgBouncer in transaction or statement mode, before 1.21 | Do not work: leave `Max Auto Prepare` at 0 |
| PgBouncer 1.21 – 1.23 in transaction or statement mode | Work when `max_prepared_statements` is set to a non-zero value in PgBouncer (default 0) |
| PgBouncer 1.24 and later | Work (`max_prepared_statements` defaults to 200) |
| Other poolers (RDS Proxy, Supavisor, PgCat, managed poolers) | Depends on the product and version: check its documentation and test before turning it on. A proxy may also pin the session to one connection, which removes the benefit of the proxy |

When Npgsql's own pool is used together with PgBouncer in transaction or statement mode, Npgsql also needs
`No Reset On Close=true` in the connection string.

This applies to the setup described in
[row level security](https://github.com/Cooke/gnissel/blob/main/docs/postgresql-row-level-security.md) as well:
session variables are safe with transaction pooling, prepared statements only under the conditions above.

### Schema changes

A prepared statement remembers the columns of its result. If a migration changes them while connections
that have prepared the statement are still open, PostgreSQL fails the statement with
`cached plan must not change result type`. `SELECT *` is the usual cause: adding a column to the table
changes the result. With prepared statements turned on:

- list the columns instead of `SELECT *` in statements that run during deployments, or
- make sure connections are replaced after a migration (restart the application instances; with PgBouncer,
  run `RECONNECT` on its admin console).
