using System.Data.Common;
using System.Runtime.CompilerServices;

namespace Cooke.Gnissel.Queries;

/// <summary>
/// A lazily executed query that returns exactly one row. Throws <see cref="InvalidOperationException"/>
/// when the result has no rows or more than one row. Await it directly or call <see cref="ExecuteAsync"/>.
/// </summary>
public class SingleQuery<TOut>(Query<TOut> innerQuery) : IStatement<TOut>
{
    public RenderedSql RenderedSql => innerQuery.RenderedSql;

    public async ValueTask<TOut> ExecuteAsync(CancellationToken cancellationToken = default)
    {
        var rows = new List<TOut>(1);
        var hasMore = await innerQuery.ReadIntoAsync(rows, 1, cancellationToken).ConfigureAwait(false);
        return GetResult(rows, hasMore);
    }

    bool IStatement.ReadsRows => true;

    async ValueTask<object?> IStatement.ReadResultAsync(
        DbDataReader reader,
        CancellationToken cancellationToken
    )
    {
        var rows = new List<TOut>(1);
        var hasMore = await innerQuery
            .ReadIntoAsync(reader, rows, 1, cancellationToken)
            .ConfigureAwait(false);
        return GetResult(rows, hasMore);
    }

    private TOut GetResult(List<TOut> rows, bool hasMore)
    {
        if (rows.Count == 0)
        {
            throw new InvalidOperationException(
                $"Expected exactly one row of {typeof(TOut)} but the query returned no rows. Use QuerySingleOrDefault if no row is a valid outcome. SQL: {RenderedSql.CommandText}"
            );
        }

        if (hasMore)
        {
            throw new InvalidOperationException(
                $"Expected exactly one row of {typeof(TOut)} but the query returned more than one row. Add a LIMIT 1 or a more specific WHERE clause. SQL: {RenderedSql.CommandText}"
            );
        }

        return rows[0];
    }

    public ValueTaskAwaiter<TOut> GetAwaiter() => ExecuteAsync().GetAwaiter();
}
