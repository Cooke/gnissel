using System.Linq.Expressions;
using Cooke.Gnissel.Queries;

namespace Cooke.Gnissel.Typed.Queries;

/// <summary>An ordered query. Add further sort keys with <c>ThenBy</c>/<c>ThenByDesc</c>.</summary>
public class OrderByQuery<T1, T2, T3>(ExpressionQuery expressionQuery) : IQuery<(T1, T2, T3)>
{
    private Query<(T1, T2, T3)>? _query;
    private Query<(T1, T2, T3)> LazyQuery => _query ??= expressionQuery.ToQuery<(T1, T2, T3)>();

    public RenderedSql RenderedSql => LazyQuery.RenderedSql;

    public IAsyncEnumerable<(T1, T2, T3)> ToAsyncEnumerable(
        CancellationToken cancellationToken = default
    ) => LazyQuery.ToAsyncEnumerable(cancellationToken);

    public OrderByQuery<T1, T2, T3> ThenBy<TProp>(Expression<Func<T1, T2, T3, TProp>> propSelector) =>
        new(expressionQuery.OrderBy(propSelector));

    public OrderByQuery<T1, T2, T3> ThenByDesc<TProp>(Expression<Func<T1, T2, T3, TProp>> propSelector) =>
        new(expressionQuery.OrderByDesc(propSelector));

    public SelectQuery<TSelect> Select<TSelect>(Expression<Func<T1, T2, T3, TSelect>> selector) =>
        new(expressionQuery.Select(selector));

    public SingleQuery<(T1, T2, T3)> First() => expressionQuery.First<(T1, T2, T3)>();

    public SingleOrDefaultQuery<(T1, T2, T3)> FirstOrDefault() => expressionQuery.FirstOrDefault<(T1, T2, T3)>();

    public TypedQuery<T1, T2, T3> Limit(int limit) => new(expressionQuery with { Limit = limit });
}
