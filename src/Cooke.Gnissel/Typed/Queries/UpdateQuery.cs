using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using Cooke.Gnissel.Queries;
using Cooke.Gnissel.Typed.Internals;

namespace Cooke.Gnissel.Typed.Queries;

public interface IUpdateQuery : INonQuery
{
    ITable Table { get; }

    Expression? Condition { get; }

    IReadOnlyCollection<Setter> Setters { get; }
}

public abstract record Setter(IColumn Column);

public record ExpressionSetter(IColumn Column, Expression Value) : Setter(Column);

public abstract record ValueSetter(IColumn Column) : Setter(Column)
{
    public abstract void AppendParameter(Sql sql);
}

public record ValueSetter<T>(IColumn Column, T Value) : ValueSetter(Column)
{
    public override void AppendParameter(Sql sql)
    {
        sql.AppendParameter(Value);
    }
}

/// <summary>
/// An UPDATE statement that cannot be executed yet: call <c>Where(...)</c> to restrict the rows or
/// <c>WithoutWhere()</c> to explicitly update every row.
/// </summary>
public class UpdateQueryWithoutWhere<T>(
    Table<T> table,
    DbOptions options,
    IReadOnlyCollection<Setter> setters
)
{
    public UpdateQueryWithoutWhere<T> Set<TProperty>(
        Expression<Func<T, TProperty>> propertySelector,
        TProperty value
    ) =>
        new(
            table,
            options,
            [.. setters, SetterFactory.CreateSetter(table, propertySelector, value)]
        );

    public UpdateQueryWithoutWhere<T> Set<TProperty>(
        Expression<Func<T, TProperty>> propertySelector,
        Expression<Func<T, TProperty>> value
    ) =>
        new(
            table,
            options,
            [.. setters, SetterFactory.CreateSetter(table, propertySelector, value)]
        );

    public UpdateQuery<T> Where(Expression<Func<T, bool>> predicate) =>
        new(table, options, TypedPredicate.Bind(table, predicate), setters);

    /// <summary>Updates every row in the table.</summary>
    public UpdateQuery<T> WithoutWhere() => new(table, options, null, setters);
}

/// <summary>An executable UPDATE statement. Await it to execute; the result is the number of updated rows.</summary>
public class UpdateQuery<T>(
    Table<T> table,
    DbOptions options,
    Expression? predicate,
    IReadOnlyCollection<Setter> setters
) : IUpdateQuery
{
    public ITable Table { get; } = table;

    public Expression? Condition { get; } = predicate;

    public IReadOnlyCollection<Setter> Setters { get; } = setters;

    /// <summary>Adds a column assignment, keeping the existing condition.</summary>
    public UpdateQuery<T> Set<TProperty>(
        Expression<Func<T, TProperty>> propertySelector,
        TProperty value
    ) =>
        new(
            table,
            options,
            Condition,
            [.. Setters, SetterFactory.CreateSetter(table, propertySelector, value)]
        );

    /// <summary>Adds a column assignment, keeping the existing condition.</summary>
    public UpdateQuery<T> Set<TProperty>(
        Expression<Func<T, TProperty>> propertySelector,
        Expression<Func<T, TProperty>> value
    ) =>
        new(
            table,
            options,
            Condition,
            [.. Setters, SetterFactory.CreateSetter(table, propertySelector, value)]
        );

    /// <summary>Adds a condition that is combined with the existing condition using AND.</summary>
    public UpdateQuery<T> Where(Expression<Func<T, bool>> predicate) =>
        new(
            table,
            options,
            TypedPredicate.And(Condition, TypedPredicate.Bind(table, predicate)),
            Setters
        );

    public ValueTaskAwaiter<int> GetAwaiter() => ExecuteAsync().GetAwaiter();

    public ValueTask<int> ExecuteAsync(CancellationToken cancellationToken = default) =>
        new NonQuery(options, RenderedSql).ExecuteAsync(cancellationToken);

    public RenderedSql RenderedSql => options.RenderSql(options.DbAdapter.Generate(this, options));
}

internal static class TypedPredicate
{
    public static Expression Bind<T>(Table<T> table, Expression<Func<T, bool>> predicate) =>
        ParameterExpressionReplacer.Replace(
            predicate.Body,
            [(predicate.Parameters.Single(), new TableExpression(new TableSource(table)))]
        );

    public static Expression And(Expression? existing, Expression added) =>
        existing is null ? added : Expression.AndAlso(existing, added);
}
