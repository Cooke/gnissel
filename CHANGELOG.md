# Changelog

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
- Typed queries: `!`, `??`, `/`, `%`, `HasValue`/`Value`, string `StartsWith`/`EndsWith`/`Contains`,
  `collection.Contains(column)`, nested member columns, enum comparison with captured variables.
- Typed queries: `collection.Contains(enumColumn)` for all enum mapping techniques.
- Typed queries on joins (2-4 tables): `Select`, `OrderBy`/`OrderByDesc`/`ThenBy`, `GroupBy` with aggregates,
  and `Where`/`First`/`FirstOrDefault` with a predicate over the first 1..N tables. Ordered queries support
  `Select`, `First()` and `FirstOrDefault()`.
- `Delete().Where(a).Where(b)` combines the conditions with AND.
- `Query<T>` instance methods `ToArrayAsync`, `ToListAsync`, `ToHashSetAsync`, `ToDictionaryAsync`.
- XML documentation and an agent usage guide (`AGENTS.md`) are shipped in the package.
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

### Removed

- `TypedQuery<T1,T2,T3,T4>.OrderByDesc(Func<T1,TProp>)` (a copy-paste mistake; use the four parameter overload).

### Changed (source generator)

- The generator pipeline no longer carries Roslyn symbols. Discovered types are turned into value-equal models
  in the first step, so the mappers are only generated again when a mapped type, a query's row type or the
  mappers class actually changes, and the generator no longer keeps old compilations alive in the IDE.
- Two `[DbMappers]` classes with the same name in different namespaces no longer collide (hint names include
  the namespace).

### Fixed (security and correctness)

- Cancelling a query while enumerating rows that were already buffered was not observed; the token is now
  checked for every row.
- A nullable enum or struct property whose type is nested in another type made the generated writer fail to
  compile.

- Typed queries rendered binary expressions without parentheses, so `(a || b) && c` and chained `Where` calls
  containing `||` produced wrong results (possible cross-tenant data exposure).
- `UpdateQuery.Set(...)` and `UpdateQuery.Where(...)` dropped an existing condition, which could update every row.
- String constants in typed queries were inlined without escaping (SQL injection for constants built at
  runtime, broken SQL for values containing `'`). All values are now parameters.
- Numeric constants in typed queries were formatted with the current culture.
- `== null` / `!= null` in typed queries now render `IS NULL` / `IS NOT NULL`.
- The `{value:dbType}` format specifier was ignored.
- Identifiers are always quoted (reserved words such as `user` and `order` work as table names).
- A query, non query or insert object can be executed more than once (parameters were bound to the first command).
- Nullable enums mapped as string/integer wrote an empty string / threw for null.
- `Batch`, `Transaction` and `Migrate` honour cancellation tokens; awaits use `ConfigureAwait(false)`.
- A failing or concurrent migration could leave the history table in a bad state.
- The same statement object can occur more than once in a batch.
- Inserting an empty collection is a no-op instead of a syntax error.
- `new DateTime(...)`, `new Guid(...)` etc. in a typed predicate are sent as parameters.
- A non-nullable tuple whose elements are all nullable no longer throws when every column is NULL.
- Source generator: array parameters (`= ANY({ids})`) crashed the generator; an enum with `[DbMap]` used both
  directly and as a nullable member produced duplicate files; anonymous `Select` members of an otherwise
  unused type did not get a reader.

### Changed (breaking)

- Targets .NET 11. Npgsql 11.
- `Query<T>`, `NonQuery`, `SingleQuery<T>` and `SingleOrDefaultQuery<T>` constructors take `DbOptions`.
- `IDbAdapter`: added `RenderSessionVariables`, removed `CreateBatchCommand`.
- `FixedConnectionDbConnector` takes an optional transaction and no longer creates connections.
- `ToListAsync`, `ToDictionaryAsync` and `ToHashSetAsync` return `ValueTask`; `Batch` returns the number of affected rows.
- `UpdateQuery<T>.Set/Where` return `UpdateQuery<T>` (keeping the condition).
- `Sql.AppendLiteralValue` and the `Sql.LiteralValue` fragment were removed.
- `GeneratePackageOnBuild` is off; use `dotnet pack`.

### Performance

- One async state machine per query instead of three; direct materialization for `ToArrayAsync`/`ToListAsync`/`QuerySingle`.
- Reader/writer lookup uses frozen dictionaries; typed queries no longer compile expression trees per execution.
- Smaller allocations in the `Sql` interpolated string handler.
