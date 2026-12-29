# Changelog

## 0.20.1

### Fixed

- The first queries after a start could fail with a `NullReferenceException` in `ImmutableArrayExtensions.Select` when
  several threads used the same mapped type for the first time at once. The same applied to writers.

## 0.20.0

### Added

- [Dynamic SQL](https://github.com/Cooke/gnissel/blob/main/docs/dynamic-sql.md) helpers: `Sql.And(conditions)`,
  `Sql.Or(conditions)`, `Sql.Join(", ", parts)` and `Sql.Empty`. Null and empty parts are skipped, also when a null
  `Sql` is interpolated (previously a `NullReferenceException`). The new page also explains what statements with
  a varying text mean for prepared statements, and what to do about it.
- `GNISSEL101` (warning): a `string` that contains SQL is interpolated into SQL, for example
  `var filter = $"name = {name}"` or `{(on ? $"AND active" : $"")}`. It becomes a parameter value, not SQL.
- **Batches with results:** `var (users, count) = await db.Batch(db.Query<User>($"..."), db.QuerySingle<int>($"..."))`
  sends up to four different queries and statements in one round trip and returns the result of each. A list of
  queries of the same kind returns an array of results. See
  [transactions](https://github.com/Cooke/gnissel/blob/main/docs/transactions.md#2-a-batch).
- **Collections of ids and enums** as parameters and columns: `= ANY({ids})` with `UserId[]`, enums stored as text
  or integers, and any generic collection type (`IReadOnlyList<int>`, `HashSet<int>`, `ImmutableArray<int>`, ...).
  Previously only arrays and `List<T>` of types known to Npgsql worked, and others failed at run time. See
  [arrays and collections](https://github.com/Cooke/gnissel/blob/main/docs/mapping.md#arrays-and-collections).
- `SqlMigration(id, $"...")` for migrations that are only SQL.
- `[DbMap]` can be placed on structs.

### Changed (breaking)

- `SnakeCaseDbNameProvider` treats an acronym as one word: `UserID` maps to `user_id` and `HTTPServer` to
  `http_server` (previously `user_i_d`, `h_t_t_p_server`). Use `[DbName]` for columns with the old names.
- `Batch` takes `NonQuery` statements, or `IStatement<T>` for batches with results. `INonQuery` and `IQuery<T>` are
  removed: use `NonQuery` and `Query<T>`, or `IStatement<T>`.
- A collection of wrapper types sent with `{ids:jsonb}` is now an array of the values (`[1, 2]`), not of objects.
- Adapters: `IDbAdapter.Migrate` gets the `DbOptions` of the context, `IDbAdapter.CreateCommand` is removed, and
  `FixedConnectionDbConnector` no longer takes the adapter.

### Removed (breaking)

- `db.Transaction(statement1, statement2)` and `db.Transaction(statements)`: use `db.Batch(...)`, which is just as
  atomic. `db.Transaction(async tx => ...)` is unchanged.
- The `GroupBy` methods for tuples and the namespace `Cooke.Gnissel.AsyncEnumerable`: use LINQ, for example
  `rows.GroupBy(x => x.user, x => x.device)`.
- `ToHashSetAsync` and `ToDictionaryAsync` on `Query<T>`: the methods with the same names in `System.Linq` are used
  instead. Name the token if you pass one: `ToHashSetAsync(cancellationToken: ct)`.
- `Sql.AppendSql`, `AppendIdentifier`, `AppendParameter`, `AppendDbParameter` and the fragments
  `RuntimeTypedParameter` and `DbParameterContainer`: compose with interpolation, `Sql.And`, `Sql.Or` and `Sql.Join`,
  and give a database type with `{value:type}`.
- Unused members: `DbOptions.WithoutCommandTimeout`, the `GetReader(Type)`/`GetWriter(Type)` lookups,
  `IObjectReader.Create`, and `MemberChain` of the descriptors. `NpgsqlDbConnector` is internal.

### Fixed

- `Migrate` ignored `WithCommandTimeout`, so a slow migration failed after the default 30 seconds. Waiting for
  another application instance that is migrating is no longer limited by the command timeout either.
- `SnakeCaseDbNameProvider` depended on the culture: with Turkish, `Id` became `ıd`.
- An enum based on `long` or `uint` and mapped `AsInteger` was cut to 32 bits when written.
- `[DbMap(Technique = MappingTechnique.AsIs)]` on an enum generated code that did not compile.
- Parameters in a fragment (`Sql filter = $"price > {price}"`, `filters.Add($"...")`) are discovered by the
  source generator. Previously the statement failed at run time with "No writer found" unless the type was also
  used directly in a statement.

## 0.19.0

### Added

- Read only and deferrable transactions: `Transaction(...)` takes a `TransactionOptions` with an isolation level,
  `ReadOnly` and `Deferrable`, and the reasonable combinations are ready made, for example
  `db.Transaction(async tx => ..., TransactionOptions.ReadOnlyRepeatableRead)` for one consistent snapshot that
  cannot write, or `ReadOnlySerializableDeferrable` for long reports. A hand written `SET TRANSACTION READ ONLY`
  is no longer needed. See [isolation level and read only](https://github.com/Cooke/gnissel/blob/main/docs/transactions.md#isolation-level-and-read-only).
- [Row level security](https://github.com/Cooke/gnissel/blob/main/docs/postgresql-row-level-security.md#importing-many-rows)
  shows how to import large amounts with `Copy` into a table with policies: through a temporary table and one
  `INSERT ... SELECT`.

### Changed

- The isolation level parameter of `Transaction(...)` is now a `TransactionOptions`. An `IsolationLevel`
  converts to it, so calls that pass one compile unchanged; code compiled against 0.18.0 must be rebuilt, and
  a named argument `isolationLevel:` becomes `options:`.
- `IDbAdapter.RenderTransactionMode` (with a default implementation that throws): adapters render the
  statement that makes a transaction read only or deferrable.

## 0.18.0

### Added

- `db.WithCommandTimeout(TimeSpan)` (and `DbOptions.WithCommandTimeout`): how long the client waits for each
  command or batch, for example 10 minutes for an import sent as one batch. It applies to queries, statements,
  batches and `Copy`, and transactions started on the context keep it. Previously this needed an own
  `IDbConnector` that wrapped the connector. See
  [command timeout](https://github.com/Cooke/gnissel/blob/main/docs/transactions.md#command-timeout).
- `Transaction(...)` works on every context, also a derived context that does not implement
  `IDbContext<TSelf>`; `tx` is then a plain `DbContext` with the same options. An isolation level could already
  be passed; [transactions](https://github.com/Cooke/gnissel/blob/main/docs/transactions.md) now shows a
  consistent `REPEATABLE READ` snapshot for several reads.

## 0.17.0

### Added

- `Sql.Unnest(rows)` in `Cooke.Gnissel.Npgsql`: rows as a table in one statement,
  `unnest($1, $2, ...) AS rows (id, name, ...)`, with one array parameter per column written by the generated
  writer of the row type. Replaces hand written `unnest({a.Select(x => x.Id).ToArray()}, ...)`, and unlike COPY it
  works with row level security, `ON CONFLICT`, `RETURNING` and `Batch`.
- `Sql.AppendFragment(fragment)`: adapters can define their own fragments.

### Fixed

- `db.Copy` inside `Transaction(...)` failed when the context's connector wrapped the transaction's connector
  (for example to set a command timeout). It now asks the connector for the connection, and uses the
  connector's command timeout.

## 0.16.0

### Added

- `db.Copy(sql, rows)` in `Cooke.Gnissel.Npgsql`: bulk import with binary `COPY ... FROM STDIN`, written by the
  generated writer of the row type. Accepts `IEnumerable<T>` and `IAsyncEnumerable<T>`, works inside
  `Transaction(...)` and applies session variables. Columns listed in another order than the type's members
  are rejected. See [performance](https://github.com/Cooke/gnissel/blob/main/docs/postgresql-performance.md#inserting-many-rows).
- Benchmark `InsertRows`: COPY compared with `unnest`, `Batch`, one statement per row and Dapper.

## 0.15.0

The first release on NuGet since 0.14.0: it also contains the changes listed under 0.14.1. The 0.14.1
package on NuGet was published by mistake from the same code as 0.15.0, so it contains everything below.

### Fixed

- Row types that are not public (`internal`, nested in a non-public class, or used in a tuple or array) no
  longer make the generated readers fail to compile with `CS0053`.

### Added

- `GNISSEL006` (warning): a queried type is private and no `[DbMappers]` class can access it. Previously this
  was only noticed at run time ("No reader found").
- Documentation: [performance and prepared statements](https://github.com/Cooke/gnissel/blob/main/docs/postgresql-performance.md)
  (Npgsql auto-prepare as an opt-in, and when it is not safe behind a connection pooler).
- `Cooke.Gnissel.Benchmarks` (not shipped): BenchmarkDotNet comparison with plain Npgsql and Dapper.

### Changed

- `WithSessionVariables` adds to the session variables already set on the context or options instead of
  replacing them; a variable with the same name gets the new value. Previously
  `tenantDb.WithSessionVariables(actor)` silently dropped the tenant. Call `WithoutSessionVariables()` first
  to start from none.

### Performance

- Generated readers read members of built-in types (`int`, `string`, arrays, ...) inline instead of through
  the reader of the member's type, which saves a delegate call per column and row. A replaced reader for a
  built-in type (`Int32Reader = ...` on the generated `DbReaders`) is therefore no longer used for members
  of other types; it still applies to `Query<int>`.

## 0.14.1

### Fixed

- The source generator now finds `Query<T>`, `QuerySingle<T>`, `QuerySingleOrDefault<T>` and `NonQuery` calls
  without a receiver inside a derived context (`QuerySingle<int>(...)` instead of `this.QuerySingle<int>(...)`)
  and conditional calls (`db?.Query<T>(...)`). Previously these failed at run time with "No reader found".

## 0.14.0

### Added

- **Row level security support.** `DbOptions.WithSessionVariables(...)` / `db.WithSessionVariables(...)` set
  session variables transaction-locally in front of every statement, in the same round trip.
  `SessionVariable<T>` (Npgsql package) defines a variable's name and type once: `Set(value)` for the
  application and `Current` (an SQL expression) for policies and column defaults written as plain SQL.
- **Transactions with a callback:** `db.Transaction(async tx => { ... })` with read and write support,
  isolation level, cancellation and nested transactions joining the outer one.
- `IDbContext<TSelf>`: implement on derived contexts so that `Transaction` and `WithSessionVariables` return
  the derived type.
- `Sql` values compose: interpolating a `Sql` (or `Sql.Id(...)`) into another SQL string keeps its parameters.
- `Query<T>` instance methods `ToArrayAsync`, `ToListAsync`, `ToHashSetAsync`, `ToDictionaryAsync`.
- XML documentation and an agent usage guide (`AGENTS.md`) are shipped in the package. The README is shorter;
  details moved to `docs/`.
- Migrations take an advisory lock and can be started concurrently from several application instances.
- **Dependency injection:** `services.AddGnissel<TContext>(connectionString, mappers, sessionVariables?)` in
  the Npgsql package. With a session variable callback the context is scoped and tenant bound;
  `RootDbContext<TContext>` gives the context without a tenant.
- **Compiler diagnostics** from the source generator instead of crashes or confusing errors: `GNISSEL001`
  (mappers class not partial), `GNISSEL002` (recursive type, previously a compiler stack overflow),
  `GNISSEL003` (two mapped types with the same name, previously a generator crash), `GNISSEL004` (abstract
  row type), `GNISSEL005` (query on a type parameter, info) and `GNISSEL000` (generator failure).
- **Analyzer `GNISSEL100`:** warns when a query or statement is created but never executed (missing `await`).
- `PrefixNestedColumns` on `SnakeCaseDbNameProvider` / `DefaultDbNameProvider`: map `User.Address.Street` to
  `address_street` instead of `street`.

### Removed (breaking)

- **The `Cooke.Gnissel.Typed` namespace**: `Table<T>` and the typed insert, update, delete and LINQ-style
  queries (`Where`, `Select`, `Join`, `GroupBy`, `OrderBy`, `First`, `Db.*` aggregates). Gnissel is now SQL
  only. Replace `db.Users.Where(x => x.Name == name)` with `db.Query<User>($"SELECT * FROM users WHERE name = {name}")`
  and `db.Users.Insert(user)` with an `INSERT` statement that takes the members as parameters.
- `IDbAdapter.Generate(...)` and `IDbNameProvider.ToTableName`, which only served typed queries.
- Readers for anonymous types, and type discovery through `ToArrayAsync`/`ToListAsync`/`Select` calls. Row
  types are discovered from `Query<T>`, `QuerySingle<T>` and `QuerySingleOrDefault<T>`.
- `[DbName]` can no longer be placed on a type (it named the table of a `Table<T>`).

### Changed (source generator)

- Type discovery only inspects `Query<T>`/`QuerySingle<T>`/`QuerySingleOrDefault<T>` calls, SQL parameters and
  `[DbMap]`, which makes the generator considerably cheaper while typing.
- The generator pipeline no longer carries Roslyn symbols. Discovered types are turned into value-equal models
  in the first step, so the mappers are only generated again when a mapped type, a query's row type or the
  mappers class actually changes, and the generator no longer keeps old compilations alive in the IDE.
- Two `[DbMappers]` classes with the same name in different namespaces no longer collide (hint names include
  the namespace).

### Fixed (security and correctness)

- `[DbMap(Technique = MappingTechnique.AsString)]` (or `AsInteger`) on an enum was ignored; the enum was
  mapped with the default of the mappers class.
- Cancelling a query while enumerating rows that were already buffered was not observed; the token is now
  checked for every row.
- A nullable enum or struct property whose type is nested in another type made the generated writer fail to
  compile.

- The `{value:dbType}` format specifier was ignored.
- Identifiers are always quoted (reserved words such as `user` and `order` work as table names).
- A query or non query object can be executed more than once (parameters were bound to the first command).
- Nullable enums mapped as string/integer wrote an empty string / threw for null.
- `Batch`, `Transaction` and `Migrate` honour cancellation tokens; awaits use `ConfigureAwait(false)`.
- A failing or concurrent migration could leave the history table in a bad state.
- The same statement object can occur more than once in a batch.
- A non-nullable tuple whose elements are all nullable no longer throws when every column is NULL.
- Source generator: array parameters (`= ANY({ids})`) crashed the generator; an enum with `[DbMap]` used both
  directly and as a nullable member produced duplicate files.

### Changed (breaking)

- Targets .NET 11. Npgsql 11.
- `Query<T>`, `NonQuery`, `SingleQuery<T>` and `SingleOrDefaultQuery<T>` constructors take `DbOptions`.
- `IDbAdapter`: added `RenderSessionVariables`, removed `CreateBatchCommand`.
- `FixedConnectionDbConnector` takes an optional transaction and no longer creates connections.
- `ToListAsync`, `ToDictionaryAsync` and `ToHashSetAsync` return `ValueTask`; `Batch` returns the number of affected rows.
- `Sql.AppendLiteralValue` and the `Sql.LiteralValue` fragment were removed.
- `GeneratePackageOnBuild` is off; use `dotnet pack`.

### Performance

- One async state machine per query instead of three; direct materialization for `ToArrayAsync`/`ToListAsync`/`QuerySingle`.
- Reader/writer lookup uses frozen dictionaries.
- Smaller allocations in the `Sql` interpolated string handler.
