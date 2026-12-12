using System.Data.Common;
using Cooke.Gnissel.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Cooke.Gnissel.Npgsql;

/// <summary>
/// PostgreSQL adapter based on Npgsql.
/// </summary>
/// <example>
/// <code>
/// var adapter = new NpgsqlDbAdapter(NpgsqlDataSource.Create(connectionString));
/// var db = new DbContext(new DbOptions(adapter, new Mappers(new SnakeCaseDbNameProvider())));
/// </code>
/// </example>
public sealed partial class NpgsqlDbAdapter(NpgsqlDataSource dataSource, ILogger? logger = null)
    : IDbAdapter
{
    private readonly ILogger _logger = logger ?? NullLogger.Instance;

    public DbParameter CreateParameter<TValue>(TValue value, string? dbType) =>
        typeof(TValue) == typeof(object)
            ? new NpgsqlParameter { Value = (object?)value ?? DBNull.Value, DataTypeName = dbType }
            : new NpgsqlParameter<TValue> { TypedValue = value, DataTypeName = dbType };

    public DbCommand CreateCommand() => new NpgsqlCommand();

    public IDbConnector CreateConnector() => new NpgsqlDbConnector(dataSource);
}
