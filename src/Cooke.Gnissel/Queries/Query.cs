using System.Buffers;
using System.Data.Common;
using System.Runtime.CompilerServices;
using Cooke.Gnissel.Internals;

namespace Cooke.Gnissel.Queries;

/// <summary>
/// A lazily executed query returning rows mapped to <typeparamref name="TOut"/>. Nothing is sent to the
/// database until the query is enumerated (<c>await foreach</c>) or materialized with
/// <c>ToArrayAsync</c>/<c>ToListAsync</c>. A query object can be executed multiple times, but not concurrently.
/// </summary>
public class Query<TOut> : IQuery<TOut>, IAsyncEnumerable<TOut>
{
    private readonly DbOptions _options;
    private readonly ObjectReader<TOut>? _objectReader;
    private readonly Func<DbDataReader, TOut>? _mapper;

    public Query(DbOptions options, RenderedSql renderedSql, ObjectReader<TOut> objectReader)
    {
        _options = options;
        RenderedSql = renderedSql;
        _objectReader = objectReader;
    }

    public Query(DbOptions options, RenderedSql renderedSql, Func<DbDataReader, TOut> mapper)
    {
        _options = options;
        RenderedSql = renderedSql;
        _mapper = mapper;
    }

    public RenderedSql RenderedSql { get; }

    public async IAsyncEnumerable<TOut> ToAsyncEnumerable(
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        var lease = await DbExecutor
            .ExecuteReaderAsync(_options, RenderedSql, cancellationToken)
            .ConfigureAwait(false);
        await using var _ = lease.ConfigureAwait(false);
        var reader = lease.Reader;

        if (_mapper is { } mapper)
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                // Buffered rows are read synchronously, where the driver does not observe the token
                cancellationToken.ThrowIfCancellationRequested();
                yield return mapper(reader);
            }

            yield break;
        }

        var objectReader = _objectReader!;
        var ordinals = ArrayPool<int>.Shared.Rent(objectReader.ReadDescriptors.Length);
        try
        {
            DbReaderUtils.PopulateOrdinals(reader, objectReader, ordinals);
            var ordinalReader = new OrdinalReader(ordinals);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                // Buffered rows are read synchronously, where the driver does not observe the token
                cancellationToken.ThrowIfCancellationRequested();
                ordinalReader.Reset();
                yield return objectReader.Read(reader, ordinalReader);
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(ordinals);
        }
    }

    public IAsyncEnumerator<TOut> GetAsyncEnumerator(
        CancellationToken cancellationToken = default
    ) => ToAsyncEnumerable(cancellationToken).GetAsyncEnumerator(cancellationToken);

    // Instance methods take precedence over the System.Linq.AsyncEnumerable extension methods with the same
    // names, which would otherwise be ambiguous with the IQuery<T> extensions.

    /// <summary>Executes the query and returns all rows as an array.</summary>
    public async ValueTask<TOut[]> ToArrayAsync(CancellationToken cancellationToken = default) =>
        (await ToListAsync(cancellationToken).ConfigureAwait(false)).ToArray();

    /// <summary>Executes the query and returns all rows as a list.</summary>
    public async ValueTask<List<TOut>> ToListAsync(CancellationToken cancellationToken = default)
    {
        var result = new List<TOut>();
        await ReadIntoAsync(result, int.MaxValue, cancellationToken).ConfigureAwait(false);
        return result;
    }

    /// <summary>Executes the query and returns the distinct rows as a set.</summary>
    public async ValueTask<HashSet<TOut>> ToHashSetAsync(
        CancellationToken cancellationToken = default
    ) => [.. await ToListAsync(cancellationToken).ConfigureAwait(false)];

    /// <summary>Executes the query and returns the rows as a dictionary.</summary>
    public async ValueTask<Dictionary<TKey, TOut>> ToDictionaryAsync<TKey>(
        Func<TOut, TKey> keySelector,
        CancellationToken cancellationToken = default
    )
        where TKey : notnull =>
        (await ToListAsync(cancellationToken).ConfigureAwait(false)).ToDictionary(keySelector);

    /// <summary>Executes the query and returns the rows as a dictionary.</summary>
    public async ValueTask<Dictionary<TKey, TElement>> ToDictionaryAsync<TKey, TElement>(
        Func<TOut, TKey> keySelector,
        Func<TOut, TElement> elementSelector,
        CancellationToken cancellationToken = default
    )
        where TKey : notnull =>
        (await ToListAsync(cancellationToken).ConfigureAwait(false)).ToDictionary(
            keySelector,
            elementSelector
        );

    /// <summary>
    /// Reads at most <paramref name="maxRows"/> rows into <paramref name="destination"/> without going
    /// through an async iterator. Returns true if more rows than <paramref name="maxRows"/> were available.
    /// </summary>
    internal async ValueTask<bool> ReadIntoAsync(
        List<TOut> destination,
        int maxRows,
        CancellationToken cancellationToken
    )
    {
        var lease = await DbExecutor
            .ExecuteReaderAsync(_options, RenderedSql, cancellationToken)
            .ConfigureAwait(false);
        await using var _ = lease.ConfigureAwait(false);
        var reader = lease.Reader;

        if (_mapper is { } mapper)
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                // Buffered rows are read synchronously, where the driver does not observe the token
                cancellationToken.ThrowIfCancellationRequested();
                if (destination.Count == maxRows)
                {
                    return true;
                }

                destination.Add(mapper(reader));
            }

            return false;
        }

        var objectReader = _objectReader!;
        var ordinals = ArrayPool<int>.Shared.Rent(objectReader.ReadDescriptors.Length);
        try
        {
            DbReaderUtils.PopulateOrdinals(reader, objectReader, ordinals);
            var ordinalReader = new OrdinalReader(ordinals);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                // Buffered rows are read synchronously, where the driver does not observe the token
                cancellationToken.ThrowIfCancellationRequested();
                if (destination.Count == maxRows)
                {
                    return true;
                }

                ordinalReader.Reset();
                destination.Add(objectReader.Read(reader, ordinalReader));
            }

            return false;
        }
        finally
        {
            ArrayPool<int>.Shared.Return(ordinals);
        }
    }
}
