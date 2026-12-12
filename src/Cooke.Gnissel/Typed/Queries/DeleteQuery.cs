using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using Cooke.Gnissel.Queries;

namespace Cooke.Gnissel.Typed.Queries;

public interface IDeleteQuery : INonQuery
{
    ITable Table { get; }

    Expression? Condition { get; }
}

/// <summary>
/// A DELETE statement that cannot be executed yet: call <c>Where(...)</c> to restrict the rows or
/// <c>WithoutWhere()</c> to explicitly delete every row.
/// </summary>
public class DeleteQueryWithoutWhere<T>(Table<T> table, DbOptions options)
{
    public ITable Table { get; } = table;

    public DeleteQuery<T> Where(Expression<Func<T, bool>> predicate) =>
        new(table, options, TypedPredicate.Bind(table, predicate));

    /// <summary>Deletes every row in the table.</summary>
    public DeleteQuery<T> WithoutWhere() => new(table, options, null);
}

/// <summary>An executable DELETE statement. Await it to execute; the result is the number of deleted rows.</summary>
public class DeleteQuery<T>(Table<T> table, DbOptions options, Expression? condition) : IDeleteQuery
{
    public ITable Table { get; } = table;

    public Expression? Condition { get; } = condition;

    /// <summary>Adds a condition that is combined with the existing condition using AND.</summary>
    public DeleteQuery<T> Where(Expression<Func<T, bool>> predicate) =>
        new(table, options, TypedPredicate.And(Condition, TypedPredicate.Bind(table, predicate)));

    public ValueTaskAwaiter<int> GetAwaiter() => ExecuteAsync().GetAwaiter();

    public ValueTask<int> ExecuteAsync(CancellationToken cancellationToken = default) =>
        new NonQuery(options, RenderedSql).ExecuteAsync(cancellationToken);

    public RenderedSql RenderedSql => options.RenderSql(options.DbAdapter.Generate(this, options));
}
