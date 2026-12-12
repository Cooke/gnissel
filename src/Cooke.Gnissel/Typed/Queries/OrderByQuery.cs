using System.Linq.Expressions;
using Cooke.Gnissel.Queries;

namespace Cooke.Gnissel.Typed.Queries;

/// <summary>An ordered query. Add further sort keys with <c>ThenBy</c>/<c>ThenByDesc</c>.</summary>
public class OrderByQuery<T>(ExpressionQuery expressionQuery) : IQuery<T>
{
    private Query<T>? _query;
    private Query<T> LazyQuery => _query ??= expressionQuery.ToQuery<T>();

    public RenderedSql RenderedSql => LazyQuery.RenderedSql;

    public IAsyncEnumerable<T> ToAsyncEnumerable(
        CancellationToken cancellationToken = default
    ) => LazyQuery.ToAsyncEnumerable(cancellationToken);

    public OrderByQuery<T> ThenBy<TProp>(Expression<Func<T, TProp>> propSelector) =>
        new(expressionQuery.OrderBy(propSelector));

    public OrderByQuery<T> ThenByDesc<TProp>(Expression<Func<T, TProp>> propSelector) =>
        new(expressionQuery.OrderByDesc(propSelector));

    public SelectQuery<TSelect> Select<TSelect>(Expression<Func<T, TSelect>> selector) =>
        new(expressionQuery.Select(selector));

    public SingleQuery<T> First() => expressionQuery.First<T>();

    public SingleOrDefaultQuery<T> FirstOrDefault() => expressionQuery.FirstOrDefault<T>();

    public TypedQuery<T> Limit(int limit) => new(expressionQuery with { Limit = limit });
}
