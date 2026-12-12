using System.Data.Common;
using Cooke.Gnissel.Typed.Queries;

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

    DbCommand CreateCommand();

    IDbConnector CreateConnector();

    ValueTask Migrate(
        IReadOnlyCollection<Migration> migrations,
        CancellationToken cancellationToken
    );

    Sql Generate(IInsertQuery query);

    Sql Generate(IDeleteQuery query, DbOptions options);

    Sql Generate(IUpdateQuery query, DbOptions options);

    Sql Generate(ExpressionQuery query, DbOptions options);
}
