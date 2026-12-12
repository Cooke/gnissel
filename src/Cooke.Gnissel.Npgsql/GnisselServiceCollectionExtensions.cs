using Cooke.Gnissel.Npgsql;
using Microsoft.Extensions.Logging;
using Npgsql;

// Same namespace as the other Add* methods so that the extension is found without an extra using
namespace Microsoft.Extensions.DependencyInjection;

public static class GnisselServiceCollectionExtensions
{
    /// <summary>
    /// Registers <typeparamref name="TContext"/> using a data source created from
    /// <paramref name="connectionString"/> (owned and disposed by the service provider).
    /// </summary>
    /// <inheritdoc cref="AddGnissel{TContext}(IServiceCollection,Func{IServiceProvider,NpgsqlDataSource},Cooke.Gnissel.IMapperProvider,Func{IServiceProvider,IReadOnlyList{Cooke.Gnissel.SessionVariable}}?)"/>
    public static IServiceCollection AddGnissel<TContext>(
        this IServiceCollection services,
        string connectionString,
        Cooke.Gnissel.IMapperProvider mappers,
        Func<IServiceProvider, IReadOnlyList<Cooke.Gnissel.SessionVariable>>? sessionVariables =
            null
    )
        where TContext : Cooke.Gnissel.DbContext, Cooke.Gnissel.IDbContext<TContext>
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        // Registered through a factory so that the container owns and disposes the data source
        services.AddSingleton(_ => new OwnedDataSource<TContext>(
            NpgsqlDataSource.Create(connectionString)
        ));
        return services.AddGnissel<TContext>(
            provider => provider.GetRequiredService<OwnedDataSource<TContext>>().DataSource,
            mappers,
            sessionVariables
        );
    }

    /// <summary>
    /// Registers <typeparamref name="TContext"/> for dependency injection.
    /// <para>
    /// Without <paramref name="sessionVariables"/> the context is a singleton (a context is thread safe).
    /// </para>
    /// <para>
    /// With <paramref name="sessionVariables"/> (row level security) the injected context is scoped: every
    /// statement it executes first sets the variables returned by the callback, which is resolved from the
    /// current scope each time a statement runs. Throw from the callback when no tenant is available so
    /// that nothing can execute without one. The context without session variables is available as
    /// <see cref="RootDbContext{TContext}"/> for migrations and cross-tenant jobs.
    /// </para>
    /// </summary>
    /// <example>
    /// <code>
    /// builder.Services.AddGnissel&lt;AppDbContext&gt;(
    ///     connectionString,
    ///     new Mappers(new SnakeCaseDbNameProvider()),
    ///     sp => [("app.tenant_id", sp.GetRequiredService&lt;ITenantAccessor&gt;().TenantId.ToString())]);
    /// </code>
    /// </example>
    public static IServiceCollection AddGnissel<TContext>(
        this IServiceCollection services,
        Func<IServiceProvider, NpgsqlDataSource> dataSourceFactory,
        Cooke.Gnissel.IMapperProvider mappers,
        Func<IServiceProvider, IReadOnlyList<Cooke.Gnissel.SessionVariable>>? sessionVariables =
            null
    )
        where TContext : Cooke.Gnissel.DbContext, Cooke.Gnissel.IDbContext<TContext>
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(dataSourceFactory);
        ArgumentNullException.ThrowIfNull(mappers);

        services.AddSingleton(provider => new RootDbContext<TContext>(
            TContext.Create(
                new Cooke.Gnissel.DbOptions(
                    new NpgsqlDbAdapter(
                        dataSourceFactory(provider),
                        provider.GetService<ILoggerFactory>()?.CreateLogger<NpgsqlDbAdapter>()
                    ),
                    mappers
                )
            )
        ));

        if (sessionVariables is null)
        {
            services.AddSingleton(provider =>
                provider.GetRequiredService<RootDbContext<TContext>>().Context
            );
        }
        else
        {
            services.AddScoped(provider =>
                TContext.Create(
                    provider
                        .GetRequiredService<RootDbContext<TContext>>()
                        .Context.Options.WithSessionVariables(() => sessionVariables(provider))
                )
            );
        }

        return services;
    }

    private sealed class OwnedDataSource<TContext>(NpgsqlDataSource dataSource) : IAsyncDisposable
    {
        public NpgsqlDataSource DataSource { get; } = dataSource;

        public ValueTask DisposeAsync() => DataSource.DisposeAsync();
    }
}

/// <summary>
/// The <typeparamref name="TContext"/> without session variables, registered by <c>AddGnissel</c>. Inject
/// this for work that is not bound to a tenant: migrations at startup and cross-tenant maintenance jobs
/// (which must connect as a role that is allowed to bypass row level security).
/// </summary>
public sealed class RootDbContext<TContext>(TContext context)
    where TContext : Cooke.Gnissel.DbContext
{
    public TContext Context { get; } = context;
}
