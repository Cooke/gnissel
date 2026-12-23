using System.Data.Common;

namespace Cooke.Gnissel.Services;

/// <summary>Database specific services: parameter creation, SQL rendering, connections and migrations.</summary>
public interface IDbAdapter
{
    DbParameter CreateParameter<TValue>(TValue value, string? dbType = null);

    RenderedSql RenderSql(Sql sql, DbOptions options);

    /// <summary>
    /// Renders one statement that sets the given session variables for the current transaction only
    /// (PostgreSQL: <c>SELECT set_config($1, $2, true), ...</c>). Names and values must be sent as parameters.
    /// </summary>
    RenderedSql RenderSessionVariables(IReadOnlyList<SessionVariable> variables);

    /// <summary>
    /// Renders the statement that sets the access mode of a transaction that has just begun, sent before any
    /// other statement in it (PostgreSQL: <c>SET TRANSACTION READ ONLY, DEFERRABLE</c>). Only called when
    /// <see cref="TransactionOptions.HasTransactionMode"/> is true.
    /// </summary>
    RenderedSql RenderTransactionMode(TransactionOptions options) =>
        throw new NotSupportedException(
            $"{GetType().Name} does not support read only or deferrable transactions"
        );

    IDbConnector CreateConnector();

    /// <summary>
    /// Applies the migrations that have not been applied. <paramref name="options"/> are those of the context:
    /// use its command timeout for the statements of the migrations.
    /// </summary>
    ValueTask Migrate(
        IReadOnlyCollection<Migration> migrations,
        DbOptions options,
        CancellationToken cancellationToken
    );
}
