# Writing an adapter for another database

`Cooke.Gnissel` has no dependency on PostgreSQL. Everything database specific is behind `IDbAdapter`
(namespace `Cooke.Gnissel.Services`) and uses the ADO.NET base classes (`DbConnection`, `DbCommand`,
`DbBatch`). `Cooke.Gnissel.Npgsql` is the reference implementation and is small enough to read in full.

| Member | Responsibility | PostgreSQL implementation |
| --- | --- | --- |
| `RenderSql` | Turn the fragments of a `Sql` value into command text and parameters: placeholder syntax and identifier quoting | `$1`, `$2`, ... and `"identifier"` |
| `CreateParameter<T>` | Create a provider parameter, with an optional database type name | `NpgsqlParameter<T>` (no boxing) |
| `CreateConnector` | Create commands, batches and connections | From an `NpgsqlDataSource` |
| `RenderSessionVariables` | One statement that sets session variables for the current transaction only | `SELECT set_config($1, $2, true)` |
| `RenderTransactionMode` | The first statement of a read only or deferrable transaction. Optional: the default throws `NotSupportedException` | `SET TRANSACTION READ ONLY, DEFERRABLE` |
| `Migrate` | Apply migrations: history table, transactions and protection against concurrent migrators. Gets the options of the context for the command timeout | `__migration_history`, one transaction per migration, `pg_advisory_lock` |

Things to decide for another database:

- **Placeholders and quoting.** For example `@p1` and backticks for MySQL.
- **Batching.** Statements with session variables and `Batch` use `DbBatch`, so
  the ADO.NET provider must support it.
- **Session variables.** The contract is that the values only apply to the current transaction, which is what
  makes them safe with connection pooling. If the database has no transaction-local settings, throw
  `NotSupportedException` rather than setting them for the whole session.
- **Migration locking.** Advisory locks are a PostgreSQL feature. Use what the database offers, for example
  `GET_LOCK` in MySQL or `sp_getapplock` in SQL Server. Where DDL is not transactional (MySQL), a failed
  migration can be partly applied, so the history row should be written after the migration succeeds.
- **Mapping.** The generated mappers read from a standard `DbDataReader` and write through
  `CreateParameter<T>`. They do not depend on the adapter.

`SessionVariable<T>`, `AddGnissel` and everything described in
[row level security](postgresql-row-level-security.md) belong to the Npgsql package.
