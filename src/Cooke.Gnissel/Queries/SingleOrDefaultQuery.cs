using System.Data.Common;
using System.Runtime.CompilerServices;

namespace Cooke.Gnissel.Queries;

/// <summary>
/// A lazily executed query that returns one row, or default when the result is empty. Throws
/// <see cref="InvalidOperationException"/> when the result has more than one row. Await it directly or call
/// <see cref="ExecuteAsync"/>.
/// </summary>
public class SingleOrDefaultQuery<TOut>(Query<TOut> innerQuery) : IStatement<TOut?>
{
    public RenderedSql RenderedSql => innerQuery.RenderedSql;

    public async ValueTask<TOut?> ExecuteAsync(CancellationToken cancellationToken = default)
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

    private TOut? GetResult(List<TOut> rows, bool hasMore)
    {
        if (hasMore)
        {
            throw new InvalidOperationException(
                $"Expected at most one row of {typeof(TOut)} but the query returned more than one row. Add a LIMIT 1 or a more specific WHERE clause. SQL: {RenderedSql.CommandText}"
            );
        }

        return rows.Count == 0 ? default : rows[0];
    }

    public ValueTaskAwaiter<TOut?> GetAwaiter() => ExecuteAsync().GetAwaiter();
}
