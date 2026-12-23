using System.Data.Common;

namespace Cooke.Gnissel.Queries;

/// <summary>
/// A query or statement that has not been executed: <see cref="Query{TOut}"/>, <see cref="SingleQuery{TOut}"/>,
/// <see cref="SingleOrDefaultQuery{TOut}"/> or <see cref="NonQuery"/>. Pass several to <c>db.Batch(...)</c> to
/// send them in one round trip. Implemented by the library only.
/// </summary>
public interface IStatement
{
    /// <summary>The SQL text and parameters that are sent to the database.</summary>
    RenderedSql RenderedSql { get; }

    /// <summary>Whether the statement reads a result set; otherwise its result is the number of affected rows.</summary>
    internal bool ReadsRows { get; }

    /// <summary>Reads the result of the statement from the current result set.</summary>
    internal ValueTask<object?> ReadResultAsync(
        DbDataReader reader,
        CancellationToken cancellationToken
    );
}

/// <inheritdoc/>
/// <typeparam name="TResult">What the statement returns: an array of rows, one row, or the number of affected rows.</typeparam>
public interface IStatement<out TResult> : IStatement;
