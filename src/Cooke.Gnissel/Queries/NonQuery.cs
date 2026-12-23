using System.Data.Common;
using System.Runtime.CompilerServices;
using Cooke.Gnissel.Internals;

namespace Cooke.Gnissel.Queries;

/// <summary>
/// A lazily executed statement that returns the number of affected rows. Nothing is sent to the database
/// until the statement is awaited or <see cref="ExecuteAsync"/> is called.
/// </summary>
public class NonQuery(DbOptions options, RenderedSql renderedSql) : IStatement<int>
{
    public RenderedSql RenderedSql => renderedSql;

    public ValueTaskAwaiter<int> GetAwaiter() => ExecuteAsync().GetAwaiter();

    public ValueTask<int> ExecuteAsync(CancellationToken cancellationToken = default) =>
        DbExecutor.ExecuteNonQueryAsync(options, renderedSql, cancellationToken);

    bool IStatement.ReadsRows => false;

    ValueTask<object?> IStatement.ReadResultAsync(
        DbDataReader reader,
        CancellationToken cancellationToken
    ) => throw new InvalidOperationException("The statement has no result set.");
}
