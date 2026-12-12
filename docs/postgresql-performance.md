# Performance (PostgreSQL)

Gnissel adds very little on top of Npgsql. In the benchmarks of this repository (`src/Cooke.Gnissel.Benchmarks`,
PostgreSQL in a local container) reading 1000 rows of 19 columns takes about 3 % longer than hand written
Npgsql code, and a single row query is within the noise. The time of a statement is dominated by the round
trip to the database, so the things that matter are the number of round trips and what the database does
with each statement:

- Send statements that belong together in one round trip: `db.Batch(...)`
  (see [transactions](https://github.com/Cooke/gnissel/blob/main/docs/transactions.md)).
- Prefer one statement or a batch to an interactive transaction, which holds a connection across round trips.
- Consider prepared statements (below).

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
its statements are prepared without further changes. In the benchmark a single row query by primary key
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
