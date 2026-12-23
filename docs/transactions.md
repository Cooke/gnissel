# Transactions

A transaction that spans several round trips keeps a connection checked out and holds its locks until it
ends. That limits throughput and is the usual cause of deadlocks. Gnissel therefore offers three ways to
change data atomically. Use the first one that fits.

## 1. A single statement

One statement is always atomic. Instead of reading a row, deciding in code and writing it back, let the
statement verify what the decision was based on. This is optimistic concurrency: nothing is locked between
the read and the write, and a conflict is detected when writing.

```csharp
public record Account(int Id, decimal Balance, int Version);

var account = await db.QuerySingle<Account>($"SELECT * FROM accounts WHERE id = {id}");
var newBalance = account.Balance - amount;

var updated = await db.NonQuery($"""
    UPDATE accounts SET balance = {newBalance}, version = version + 1
    WHERE id = {id} AND version = {account.Version}
    """);
if (updated == 0)
{
    // The row changed after it was read: reload and retry, or report a conflict to the caller
}
```

Often no version column is needed, because the condition itself can be part of the statement:

```csharp
var reserved = await db.NonQuery(
    $"UPDATE products SET stock = stock - {quantity} WHERE id = {productId} AND stock >= {quantity}");
```

## 2. A batch

`Batch` sends several statements in one round trip. They succeed or fail together, and the result is the
total number of affected rows.

```csharp
await db.Batch(
    db.NonQuery($"INSERT INTO orders(id, customer_id) VALUES ({orderId}, {customerId})"),
    db.NonQuery($"INSERT INTO order_lines(order_id, product_id) VALUES ({orderId}, {productId})"));
```

A batch can also hold queries, and then returns the result of each: an array of rows for `Query`, the row for
`QuerySingle`/`QuerySingleOrDefault` and the number of affected rows for `NonQuery`.

```csharp
var (inserted, lines, total) = await db.Batch(
    db.NonQuery($"INSERT INTO order_lines(order_id, product_id) VALUES ({orderId}, {productId})"),
    db.Query<OrderLine>($"SELECT * FROM order_lines WHERE order_id = {orderId}"),
    db.QuerySingle<decimal>($"SELECT sum(price) FROM order_lines WHERE order_id = {orderId}"));

// Any number of queries of the same kind
User[] users = await db.Batch(ids.Select(id => db.QuerySingle<User>($"SELECT * FROM users WHERE id = {id}")));
```

- Up to four different results; `NonQuery` statements only return their total.
- Use `NonQuery` only for statements that return no rows, otherwise the batch throws: results are matched to
  queries by position.
- The rows are read after the database has executed the batch. A row that cannot be mapped, or a `QuerySingle`
  without a row, throws but does not undo the other statements. Use a transaction around the batch if it must.

A batch cannot use the result of one statement in the next one in code, but SQL can: use a subquery, a CTE
(`WITH ... INSERT ... RETURNING`) or conditions like the ones above.

## 3. An interactive transaction

Use this when later statements depend on values that must be read inside the transaction and cannot be
expressed in SQL.

```csharp
await db.Transaction(async tx =>
{
    var balance = await tx.QuerySingle<decimal>($"SELECT balance FROM accounts WHERE id = {id} FOR UPDATE");
    await tx.NonQuery($"UPDATE accounts SET balance = {balance - amount} WHERE id = {id}");
});
```

- Use `tx`, not the outer context, inside the lambda. `tx` runs every statement on the transaction's connection.
- The transaction is committed when the lambda completes and rolled back when it throws.
- The lambda can return a value: `var x = await db.Transaction(async tx => ...)`.
- An isolation level and a cancellation token can be passed:
  `db.Transaction(async tx => ..., IsolationLevel.Serializable, cancellationToken)`. For read only and
  deferrable transactions, see [below](#isolation-level-and-read-only).
- `Transaction` works on any context. On a derived context that does not implement `IDbContext<TSelf>`
  (below), `tx` is a plain `DbContext` with the same options.
- Calling `Transaction` on a `tx` joins the same transaction; there are no savepoints.
- Do not run statements in parallel (`Task.WhenAll`) on one transaction.
- Do no slow work (HTTP calls, user interaction) inside the lambda.

## Isolation level and read only

The second argument is a `TransactionOptions`: an isolation level, `ReadOnly` and `Deferrable`. An
`IsolationLevel` converts to it, and the reasonable combinations are ready made:

| `TransactionOptions.` | Starts | Use for |
| --- | --- | --- |
| `ReadCommitted` | `READ COMMITTED` (PostgreSQL's default) | Ordinary work |
| `RepeatableRead` | `REPEATABLE READ` | Reads and writes that must see one snapshot |
| `Serializable` | `SERIALIZABLE` | As if transactions ran one at a time; retry on serialization failures |
| `ReadOnlyReadCommitted` | `READ COMMITTED, READ ONLY` | Reads that must not write |
| `ReadOnlyRepeatableRead` | `REPEATABLE READ, READ ONLY` | Several reads of one consistent state while others write: reports, exports |
| `ReadOnlySerializable` | `SERIALIZABLE, READ ONLY` | Reads next to serializable writers |
| `ReadOnlySerializableDeferrable` | `SERIALIZABLE, READ ONLY, DEFERRABLE` | Long reports and backups: may wait briefly at the start, then never fails with a serialization error (PostgreSQL) |

```csharp
var report = await db.Transaction(async tx =>
{
    var orders = await tx.Query<Order>($"SELECT * FROM orders").ToArrayAsync();
    var total = await tx.QuerySingle<decimal>($"SELECT sum(total) FROM orders");
    return new Report(orders, total);
}, TransactionOptions.ReadOnlyRepeatableRead);

// Any other combination
await db.Transaction(async tx => ..., new TransactionOptions(IsolationLevel.Serializable) { ReadOnly = true });
```

- A read only transaction rejects every statement that writes (`25006 read_only_sql_transaction`).
- The access mode is sent with `BEGIN` as the transaction's first statement (PostgreSQL:
  `SET TRANSACTION READ ONLY, DEFERRABLE`), before the session variables. It costs one round trip.
- Calling `Transaction` on a `tx` joins the outer transaction and ignores the options.

To get your own context type as `tx`, implement `IDbContext<TSelf>`:

```csharp
public class AppDbContext(DbOptions options) : DbContext(options), IDbContext<AppDbContext>
{
    public static AppDbContext Create(DbOptions options) => new(options);
}
```

## Command timeout

The client waits 30 seconds for a command or a whole batch by default (Npgsql's `Command Timeout`). A context
can wait longer, for example for an import sent as one large batch:

```csharp
await db.WithCommandTimeout(TimeSpan.FromMinutes(10)).Batch(statements);
```

The timeout applies to every statement, batch and `Copy` of that context, and contexts created by
`Transaction(...)` on it keep it. `Timeout.InfiniteTimeSpan` waits without limit. A server side limit such as
PostgreSQL's `statement_timeout` still applies to each statement. `DbOptions.WithCommandTimeout` does the same
for options.
