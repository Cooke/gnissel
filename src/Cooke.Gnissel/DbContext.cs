using System.Data;
using System.Data.Common;
using System.Diagnostics.Contracts;
using Cooke.Gnissel.Internals;
using Cooke.Gnissel.Queries;
using Cooke.Gnissel.Services.Implementations;

namespace Cooke.Gnissel;

/// <summary>
/// Entry point for executing SQL. A context is thread safe and can be registered as a singleton; contexts
/// created by <c>Transaction(...)</c> or <c>WithSessionVariables(...)</c> are cheap, short-lived copies.
/// SQL is written as interpolated strings where every interpolated value becomes a database parameter:
/// <c>db.Query&lt;User&gt;($"SELECT * FROM users WHERE id = {id}")</c>.
/// </summary>
/// <remarks>
/// When deriving from this class (for example to add your own query methods), implement
/// <see cref="IDbContext{TSelf}"/> on the derived class so that <c>Transaction</c> and
/// <c>WithSessionVariables</c> return the derived type.
/// </remarks>
public class DbContext(DbOptions dbOptions) : IDbContext<DbContext>
{
    public DbContext(Services.IDbAdapter adapter, IMapperProvider mapperProvider)
        : this(new DbOptions(adapter, mapperProvider)) { }

    /// <summary>The options this context executes with.</summary>
    public DbOptions Options { get; } = dbOptions;

    static DbContext IDbContext<DbContext>.Create(DbOptions options) => new(options);

    /// <summary>Creates a query returning any number of rows mapped to <typeparamref name="TOut"/>.</summary>
    /// <example><code>var users = await db.Query&lt;User&gt;($"SELECT * FROM users WHERE age > {minAge}").ToArrayAsync();</code></example>
    [Pure]
    public Query<TOut> Query<TOut>(Sql sql) =>
        new(Options, Options.RenderSql(sql), Options.GetReader<TOut>());

    /// <summary>Creates a query where each row is mapped by <paramref name="mapper"/>.</summary>
    [Pure]
    public Query<TOut> Query<TOut>(Sql sql, Func<DbDataReader, TOut> mapper) =>
        new(Options, Options.RenderSql(sql), mapper);

    /// <summary>Creates a query that must return exactly one row. Await the returned query to execute it.</summary>
    [Pure]
    public SingleQuery<TOut> QuerySingle<TOut>(Sql sql) => new(Query<TOut>(sql));

    [Pure]
    public SingleQuery<TOut> QuerySingle<TOut>(Sql sql, Func<DbDataReader, TOut> mapper) =>
        new(Query(sql, mapper));

    /// <summary>Creates a query that returns one row or default. Await the returned query to execute it.</summary>
    [Pure]
    public SingleOrDefaultQuery<TOut> QuerySingleOrDefault<TOut>(Sql sql) => new(Query<TOut>(sql));

    [Pure]
    public SingleOrDefaultQuery<TOut> QuerySingleOrDefault<TOut>(
        Sql sql,
        Func<DbDataReader, TOut> mapper
    ) => new(Query(sql, mapper));

    /// <summary>
    /// Creates a statement that returns the number of affected rows (INSERT, UPDATE, DELETE, DDL).
    /// The statement is not executed until awaited.
    /// </summary>
    /// <example><code>await db.NonQuery($"UPDATE users SET name = {name} WHERE id = {id}");</code></example>
    [Pure]
    public NonQuery NonQuery(Sql sql) => new(Options, Options.RenderSql(sql));

    /// <summary>
    /// Executes the statements in one round trip and returns the total number of affected rows. All statements
    /// succeed or fail together.
    /// </summary>
    public ValueTask<int> Batch(params NonQuery[] statements) =>
        Batch(statements, CancellationToken.None);

    /// <inheritdoc cref="Batch(NonQuery[])"/>
    public ValueTask<int> Batch(
        IEnumerable<NonQuery> statements,
        CancellationToken cancellationToken = default
    ) =>
        DbExecutor.ExecuteBatchAsync(
            Options,
            DbExecutor.CreateBatch(Options),
            statements.Select(x => x.RenderedSql),
            cancellationToken
        );

    /// <summary>
    /// Executes queries and statements in one round trip and returns the result of each: an array of rows for
    /// <c>Query</c>, the row for <c>QuerySingle</c>/<c>QuerySingleOrDefault</c>, and the number of affected rows for
    /// <c>NonQuery</c>. The database executes all of them or none.
    /// </summary>
    /// <remarks>
    /// The rows are read after the statements have been executed: outside a transaction, a row that cannot be
    /// mapped or a <c>QuerySingle</c> without a row throws but does not undo the other statements.
    /// </remarks>
    /// <example>
    /// <code>
    /// var (users, total) = await db.Batch(
    ///     db.Query&lt;User&gt;($"SELECT * FROM users ORDER BY id LIMIT 20"),
    ///     db.QuerySingle&lt;int&gt;($"SELECT count(*)::int FROM users"));
    /// </code>
    /// </example>
    public async ValueTask<(T1, T2)> Batch<T1, T2>(
        IStatement<T1> statement1,
        IStatement<T2> statement2,
        CancellationToken cancellationToken = default
    )
    {
        var results = await DbExecutor
            .ExecuteBatchWithResultsAsync(Options, [statement1, statement2], cancellationToken)
            .ConfigureAwait(false);
        return ((T1)results[0]!, (T2)results[1]!);
    }

    /// <inheritdoc cref="Batch{T1,T2}(IStatement{T1},IStatement{T2},CancellationToken)"/>
    public async ValueTask<(T1, T2, T3)> Batch<T1, T2, T3>(
        IStatement<T1> statement1,
        IStatement<T2> statement2,
        IStatement<T3> statement3,
        CancellationToken cancellationToken = default
    )
    {
        var results = await DbExecutor
            .ExecuteBatchWithResultsAsync(Options, [statement1, statement2, statement3], cancellationToken)
            .ConfigureAwait(false);
        return ((T1)results[0]!, (T2)results[1]!, (T3)results[2]!);
    }

    /// <inheritdoc cref="Batch{T1,T2}(IStatement{T1},IStatement{T2},CancellationToken)"/>
    public async ValueTask<(T1, T2, T3, T4)> Batch<T1, T2, T3, T4>(
        IStatement<T1> statement1,
        IStatement<T2> statement2,
        IStatement<T3> statement3,
        IStatement<T4> statement4,
        CancellationToken cancellationToken = default
    )
    {
        var results = await DbExecutor
            .ExecuteBatchWithResultsAsync(Options, [statement1, statement2, statement3, statement4], cancellationToken)
            .ConfigureAwait(false);
        return ((T1)results[0]!, (T2)results[1]!, (T3)results[2]!, (T4)results[3]!);
    }

    /// <summary>
    /// Executes any number of queries of the same kind in one round trip and returns the result of each, in order.
    /// </summary>
    /// <inheritdoc cref="Batch{T1,T2}(IStatement{T1},IStatement{T2},CancellationToken)" path="/remarks"/>
    public async ValueTask<T[]> Batch<T>(
        IEnumerable<IStatement<T>> statements,
        CancellationToken cancellationToken = default
    )
    {
        var results = await DbExecutor
            .ExecuteBatchWithResultsAsync(Options, [.. statements], cancellationToken)
            .ConfigureAwait(false);
        return Array.ConvertAll(results, x => (T)x!);
    }

    /// <summary>Applies the migrations that have not yet been applied, in order, one transaction each.</summary>
    /// <remarks>
    /// The command timeout of the context applies to each statement of a migration. Session variables are not set.
    /// </remarks>
    public ValueTask Migrate(
        IReadOnlyList<Migration> migrations,
        CancellationToken cancellationToken = default
    ) => Options.DbAdapter.Migrate(migrations, Options, cancellationToken);
}

/// <summary>
/// Implemented by <see cref="DbContext"/> subclasses so that the library can create scoped copies of the
/// context (for transactions and session variables) without reflection.
/// </summary>
/// <example>
/// <code>
/// public class AppDbContext(DbOptions options) : DbContext(options), IDbContext&lt;AppDbContext&gt;
/// {
///     public static AppDbContext Create(DbOptions options) => new(options);
///     public Query&lt;User&gt; UsersOlderThan(int age) => Query&lt;User&gt;($"SELECT * FROM users WHERE age > {age}");
/// }
/// </code>
/// </example>
public interface IDbContext<TSelf>
    where TSelf : DbContext, IDbContext<TSelf>
{
    /// <summary>Creates a context of the implementing type using the given options.</summary>
    static abstract TSelf Create(DbOptions options);
}

public static class DbContextExtensions
{
    /// <summary>
    /// Runs <paramref name="action"/> in a database transaction. The context passed to the action executes
    /// every statement on the transaction's connection; the transaction is committed when the action
    /// completes and rolled back when it throws. Calling this on a context that is already in a transaction
    /// joins that transaction.
    /// </summary>
    /// <example>
    /// <code>
    /// await db.Transaction(async tx =>
    /// {
    ///     var balance = await tx.QuerySingle&lt;decimal&gt;($"SELECT balance FROM accounts WHERE id = {id} FOR UPDATE");
    ///     await tx.NonQuery($"UPDATE accounts SET balance = {balance - amount} WHERE id = {id}");
    /// });
    /// </code>
    /// </example>
    public static Task<TResult> Transaction<TContext, TResult>(
        this TContext db,
        Func<TContext, Task<TResult>> action,
        TransactionOptions options = default,
        CancellationToken cancellationToken = default
    )
        where TContext : DbContext, IDbContext<TContext> =>
        RunTransaction(db, TContext.Create, action, options, cancellationToken);

    /// <summary>
    /// Runs <paramref name="action"/> in a database transaction, as
    /// <see cref="Transaction{TContext,TResult}(TContext,Func{TContext,Task{TResult}},TransactionOptions,CancellationToken)"/>,
    /// for a context that does not implement <see cref="IDbContext{TSelf}"/>: the context passed to the action is a
    /// plain <see cref="DbContext"/> with the same options (session variables, command timeout).
    /// </summary>
    /// <example>
    /// <code>
    /// // One consistent, read only snapshot for several queries
    /// var report = await db.Transaction(async tx => new Report(
    ///     await tx.Query&lt;Order&gt;($"SELECT * FROM orders").ToArrayAsync(),
    ///     await tx.QuerySingle&lt;decimal&gt;($"SELECT sum(total) FROM orders")
    /// ), new TransactionOptions(IsolationLevel.RepeatableRead) { ReadOnly = true });
    /// </code>
    /// </example>
    public static Task<TResult> Transaction<TResult>(
        this DbContext db,
        Func<DbContext, Task<TResult>> action,
        TransactionOptions options = default,
        CancellationToken cancellationToken = default
    ) => RunTransaction(db, o => new DbContext(o), action, options, cancellationToken);

    /// <inheritdoc cref="Transaction{TResult}(DbContext,Func{DbContext,Task{TResult}},TransactionOptions,CancellationToken)"/>
    public static async Task Transaction(
        this DbContext db,
        Func<DbContext, Task> action,
        TransactionOptions options = default,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(action);
        await db.Transaction(
                async tx =>
                {
                    await action(tx).ConfigureAwait(false);
                    return 0;
                },
                options,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private static async Task<TResult> RunTransaction<TContext, TResult>(
        TContext db,
        Func<DbOptions, TContext> create,
        Func<TContext, Task<TResult>> action,
        TransactionOptions transactionOptions,
        CancellationToken cancellationToken
    )
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(action);
        var options = db.Options;
        if (options.DbConnector.IsInTransaction)
        {
            return await action(db).ConfigureAwait(false);
        }

        var connection = options.DbConnector.CreateConnection();
        await using var _ = connection.ConfigureAwait(false);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        var transaction = await connection
            .BeginTransactionAsync(transactionOptions.IsolationLevel, cancellationToken)
            .ConfigureAwait(false);
        await using var __ = transaction.ConfigureAwait(false);

        var transactionDbOptions = options.WithConnector(
            new FixedConnectionDbConnector(connection, transaction)
        );
        if (transactionOptions.HasTransactionMode)
        {
            // Must be the transaction's first statement (DEFERRABLE fails after a query), so without the
            // session variables, which DbExecutor would send in front of it. Npgsql sends BEGIN with it.
            await DbExecutor
                .ExecuteNonQueryAsync(
                    transactionDbOptions.WithoutSessionVariables(),
                    options.DbAdapter.RenderTransactionMode(transactionOptions),
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        var transactionContext = create(transactionDbOptions);
        var result = await action(transactionContext).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    /// <inheritdoc cref="Transaction{TContext,TResult}"/>
    public static async Task Transaction<TContext>(
        this TContext db,
        Func<TContext, Task> action,
        TransactionOptions options = default,
        CancellationToken cancellationToken = default
    )
        where TContext : DbContext, IDbContext<TContext>
    {
        ArgumentNullException.ThrowIfNull(action);
        await db.Transaction(
                async tx =>
                {
                    await action(tx).ConfigureAwait(false);
                    return 0;
                },
                options,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Returns a copy of the context where the given session variables are set transaction-locally in front
    /// of every statement. This is the building block for row level security in multi-tenant applications:
    /// create one copy per request (or register it as a scoped service).
    /// </summary>
    /// <remarks>
    /// The variables are added to the session variables of <paramref name="db"/>. A variable with the same
    /// name as an existing one replaces it. Use <c>WithoutSessionVariables</c> to start from none.
    /// </remarks>
    /// <example>
    /// <code>
    /// var tenantDb = db.WithSessionVariables(("app.tenant_id", tenantId.ToString()));
    /// var users = await tenantDb.Query&lt;User&gt;($"SELECT * FROM users").ToArrayAsync(); // only this tenant's rows
    /// </code>
    /// </example>
    public static TContext WithSessionVariables<TContext>(
        this TContext db,
        params SessionVariable[] variables
    )
        where TContext : DbContext, IDbContext<TContext> =>
        TContext.Create(db.Options.WithSessionVariables(variables));

    /// <summary>
    /// Returns a copy of the context where session variables are resolved by <paramref name="provider"/> each
    /// time a statement executes (ambient tenant with a singleton context).
    /// </summary>
    /// <remarks>
    /// The variables are added to the session variables of <paramref name="db"/>. A variable with the same
    /// name as an existing one replaces it.
    /// </remarks>
    public static TContext WithSessionVariables<TContext>(
        this TContext db,
        Func<IReadOnlyList<SessionVariable>> provider
    )
        where TContext : DbContext, IDbContext<TContext> =>
        TContext.Create(db.Options.WithSessionVariables(provider));

    /// <summary>
    /// Returns a copy of the context without session variables, for example for cross-tenant maintenance
    /// jobs running under a role that bypasses row level security.
    /// </summary>
    public static TContext WithoutSessionVariables<TContext>(this TContext db)
        where TContext : DbContext, IDbContext<TContext> =>
        TContext.Create(db.Options.WithoutSessionVariables());

    /// <summary>
    /// Returns a copy of the context where the client waits <paramref name="timeout"/> for each command or batch,
    /// for example for an import sent as one large batch. Transactions started on the copy keep it.
    /// </summary>
    /// <example><code>await db.WithCommandTimeout(TimeSpan.FromMinutes(10)).Batch(statements);</code></example>
    public static TContext WithCommandTimeout<TContext>(this TContext db, TimeSpan timeout)
        where TContext : DbContext, IDbContext<TContext> =>
        TContext.Create(db.Options.WithCommandTimeout(timeout));
}
