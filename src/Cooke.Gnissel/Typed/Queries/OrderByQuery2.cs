using System.Linq.Expressions;
using Cooke.Gnissel.Queries;

namespace Cooke.Gnissel.Typed.Queries;

/// <summary>An ordered query. Add further sort keys with <c>ThenBy</c>/<c>ThenByDesc</c>.</summary>
public class OrderByQuery<T1, T2>(ExpressionQuery expressionQuery) : IQuery<(T1, T2)>
{
    private Query<(T1, T2)>? _query;
    private Query<(T1, T2)> LazyQuery => _query ??= expressionQuery.ToQuery<(T1, T2)>();

    public RenderedSql RenderedSql => LazyQuery.RenderedSql;

    public IAsyncEnumerable<(T1, T2)> ToAsyncEnumerable(
        CancellationToken cancellationToken = default
    ) => LazyQuery.ToAsyncEnumerable(cancellationToken);

    public OrderByQuery<T1, T2> ThenBy<TProp>(Expression<Func<T1, T2, TProp>> propSelector) =>
        new(expressionQuery.OrderBy(propSelector));

    public OrderByQuery<T1, T2> ThenByDesc<TProp>(Expression<Func<T1, T2, TProp>> propSelector) =>
        new(expressionQuery.OrderByDesc(propSelector));

    public SelectQuery<TSelect> Select<TSelect>(Expression<Func<T1, T2, TSelect>> selector) =>
        new(expressionQuery.Select(selector));

    public SingleQuery<(T1, T2)> First() => expressionQuery.First<(T1, T2)>();

    public SingleOrDefaultQuery<(T1, T2)> FirstOrDefault() => expressionQuery.FirstOrDefault<(T1, T2)>();

    public TypedQuery<T1, T2> Limit(int limit) => new(expressionQuery with { Limit = limit });
}
