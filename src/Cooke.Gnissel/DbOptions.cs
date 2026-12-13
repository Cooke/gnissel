using System.Data.Common;
using Cooke.Gnissel.Services;

namespace Cooke.Gnissel;

/// <summary>
/// Immutable configuration shared by a <see cref="DbContext"/> and its tables: the database adapter, the
/// (source generated) mappers, the connector that decides which connection statements run on, and optional
/// session variables used for row level security.
/// </summary>
/// <example>
/// <code>
/// var adapter = new NpgsqlDbAdapter(NpgsqlDataSource.Create(connectionString));
/// var options = new DbOptions(adapter, new Mappers(new SnakeCaseDbNameProvider()));
/// var db = new DbContext(options);
/// </code>
/// </example>
public class DbOptions
{
    private readonly Func<IReadOnlyList<SessionVariable>>? _sessionVariablesProvider;
    private readonly int? _commandTimeoutSeconds;

    public DbOptions(IDbAdapter adapter, IMapperProvider mapperProvider)
        : this(adapter, mapperProvider, adapter.CreateConnector()) { }

    public DbOptions(IDbAdapter adapter, IMapperProvider mapperProvider, IDbConnector connector)
        : this(adapter, mapperProvider, connector, null, null) { }

    private DbOptions(
        IDbAdapter adapter,
        IMapperProvider mapperProvider,
        IDbConnector connector,
        Func<IReadOnlyList<SessionVariable>>? sessionVariablesProvider,
        int? commandTimeoutSeconds
    )
    {
        _commandTimeoutSeconds = commandTimeoutSeconds;
        DbAdapter = adapter ?? throw new ArgumentNullException(nameof(adapter));
        MapperProvider = mapperProvider ?? throw new ArgumentNullException(nameof(mapperProvider));
        DbConnector = connector ?? throw new ArgumentNullException(nameof(connector));
        _sessionVariablesProvider = sessionVariablesProvider;
    }

    public IDbAdapter DbAdapter { get; }

    public IDbConnector DbConnector { get; }

    public IMapperProvider MapperProvider { get; }

    /// <summary>True when session variables are configured (statements are then sent as a batch).</summary>
    public bool HasSessionVariables => _sessionVariablesProvider != null;

    /// <summary>Returns a copy of the options that executes statements through <paramref name="newConnector"/>.</summary>
    public DbOptions WithConnector(IDbConnector newConnector) =>
        new(DbAdapter, MapperProvider, newConnector, _sessionVariablesProvider, _commandTimeoutSeconds);

    /// <summary>
    /// How long the client waits for each command or batch, in whole seconds (0: no limit), or null for the
    /// default of the connection (Npgsql: 30 s, for a whole batch).
    /// </summary>
    public int? CommandTimeoutSeconds => _commandTimeoutSeconds;

    /// <summary>
    /// Returns a copy of the options where the client waits <paramref name="timeout"/> for each command or batch
    /// (rounded up to whole seconds), for example for a large import sent as one batch. Contexts created by
    /// <c>Transaction(...)</c> keep it. <see cref="Timeout.InfiniteTimeSpan"/> waits without limit. A timeout on the
    /// server, such as PostgreSQL's <c>statement_timeout</c>, still applies to each statement.
    /// </summary>
    public DbOptions WithCommandTimeout(TimeSpan timeout)
    {
        int seconds;
        if (timeout == Timeout.InfiniteTimeSpan)
        {
            seconds = 0;
        }
        else if (timeout <= TimeSpan.Zero || timeout.TotalSeconds > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(
                nameof(timeout),
                timeout,
                "The timeout must be positive (or Timeout.InfiniteTimeSpan for no limit)."
            );
        }
        else
        {
            seconds = (int)Math.Ceiling(timeout.TotalSeconds);
        }

        return new(DbAdapter, MapperProvider, DbConnector, _sessionVariablesProvider, seconds);
    }

    /// <summary>Returns a copy of the options that uses the connection's default command timeout.</summary>
    public DbOptions WithoutCommandTimeout() =>
        new(DbAdapter, MapperProvider, DbConnector, _sessionVariablesProvider, null);

    /// <summary>
    /// Returns a copy of the options where the given session variables are set transaction-locally in front of
    /// every statement, in the same round trip. Use for row level security, typically one options/context
    /// instance per request: <c>options.WithSessionVariables(("app.tenant_id", tenantId))</c>.
    /// </summary>
    /// <remarks>
    /// The variables are added to the session variables already configured. A variable with the same name as
    /// an existing one replaces it. Use <see cref="WithoutSessionVariables"/> to start from none.
    /// </remarks>
    public DbOptions WithSessionVariables(params SessionVariable[] variables)
    {
        ArgumentNullException.ThrowIfNull(variables);
        Validate(variables);
        var copy = (SessionVariable[])variables.Clone();
        return WithSessionVariables(() => copy);
    }

    /// <summary>
    /// Returns a copy of the options where the session variables are resolved by <paramref name="provider"/>
    /// each time a statement is executed. Use with a singleton <see cref="DbContext"/> and an ambient tenant
    /// (for example backed by <c>IHttpContextAccessor</c> or an <c>AsyncLocal</c>). The provider must throw when
    /// no tenant is available if statements must never run without one; returning an empty list executes the
    /// statement without setting any variables.
    /// </summary>
    /// <remarks>
    /// The variables are added to the session variables already configured. A variable with the same name as
    /// an existing one replaces it. Use <see cref="WithoutSessionVariables"/> to start from none.
    /// </remarks>
    public DbOptions WithSessionVariables(Func<IReadOnlyList<SessionVariable>> provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var existing = _sessionVariablesProvider;
        return new(
            DbAdapter,
            MapperProvider,
            DbConnector,
            existing is null ? provider : () => Merge(existing(), provider()),
            _commandTimeoutSeconds
        );
    }

    private static IReadOnlyList<SessionVariable> Merge(
        IReadOnlyList<SessionVariable>? existing,
        IReadOnlyList<SessionVariable>? added
    )
    {
        // Null is reported by RenderSessionVariables
        if (existing is null || added is null)
        {
            return null!;
        }

        var result = new List<SessionVariable>(existing.Count + added.Count);
        result.AddRange(existing);
        foreach (var variable in added)
        {
            var index = result.FindIndex(x => x.Name == variable.Name);
            if (index >= 0)
            {
                result[index] = variable;
            }
            else
            {
                result.Add(variable);
            }
        }

        return result;
    }

    /// <summary>Returns a copy of the options without session variables.</summary>
    public DbOptions WithoutSessionVariables() =>
        new(DbAdapter, MapperProvider, DbConnector, null, _commandTimeoutSeconds);

    /// <summary>
    /// Renders the statement that applies the configured session variables, or null when there are none.
    /// A fresh statement (with fresh parameters) is rendered for every execution.
    /// </summary>
    public RenderedSql? RenderSessionVariables()
    {
        if (_sessionVariablesProvider is null)
        {
            return null;
        }

        var variables =
            _sessionVariablesProvider()
            ?? throw new InvalidOperationException(
                "The session variables provider returned null. Return an empty list to execute without session variables or throw to prevent execution."
            );
        if (variables.Count == 0)
        {
            return null;
        }

        Validate(variables);
        return DbAdapter.RenderSessionVariables(variables);
    }

    public DbParameter CreateParameter<T>(T value, string? dbType) =>
        DbAdapter.CreateParameter(value, dbType);

    public RenderedSql RenderSql(Sql sql) => DbAdapter.RenderSql(sql, this);

    public ObjectReader<T> GetReader<T>() => MapperProvider.ReaderProvider.Get<T>();

    public IObjectReader GetReader(Type type) => MapperProvider.ReaderProvider.Get(type);

    public ObjectWriter<T> GetWriter<T>() => MapperProvider.WriterProvider.Get<T>();

    public IObjectWriter GetWriter(Type type) => MapperProvider.WriterProvider.Get(type);

    private static void Validate(IReadOnlyList<SessionVariable> variables)
    {
        for (var i = 0; i < variables.Count; i++)
        {
            var variable = variables[i];
            if (string.IsNullOrWhiteSpace(variable.Name))
            {
                throw new ArgumentException("Session variable name must not be empty.");
            }

            if (variable.Value is null)
            {
                throw new ArgumentException(
                    $"Session variable '{variable.Name}' has a null value. A missing tenant must not silently become an empty setting; throw or omit the variable instead."
                );
            }
        }
    }
}
