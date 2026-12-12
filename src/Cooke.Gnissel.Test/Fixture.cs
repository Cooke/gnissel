#region

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Testcontainers.PostgreSql;

#endregion

[assembly: AssemblyFixture(typeof(Cooke.Gnissel.Test.Fixture))]
// The test classes share one database (and some of them the same table names): run them one at a time
[assembly: Xunit.v3.Parallelization(Mode = Xunit.Sdk.ParallelMode.None)]

namespace Cooke.Gnissel.Test;

/// <summary>Assembly fixture: starts one postgres container used by all tests.</summary>
public class Fixture : IAsyncLifetime
{
    public static NpgsqlDataSourceBuilder DataSourceBuilder = null!;

    private PostgreSqlContainer _postgres = null!;

    /// <summary>A copy of the (superuser) connection string that can be modified without affecting other fixtures.</summary>
    public static NpgsqlConnectionStringBuilder CreateConnectionStringBuilder() =>
        new(DataSourceBuilder.ConnectionStringBuilder.ConnectionString);

    public async ValueTask InitializeAsync()
    {
        var services = new ServiceCollection();
        services.AddLogging(x => x.AddSimpleConsole().SetMinimumLevel(LogLevel.Warning));
        var sp = services.BuildServiceProvider();

        _postgres = new PostgreSqlBuilder("postgres:18-alpine").Build();
        await _postgres.StartAsync();
        DataSourceBuilder = new NpgsqlDataSourceBuilder(
            new NpgsqlConnectionStringBuilder(_postgres.GetConnectionString())
            {
                IncludeErrorDetail = true,
            }.ConnectionString
        ).UseLoggerFactory(sp.GetRequiredService<ILoggerFactory>());
    }

    public async ValueTask DisposeAsync()
    {
        await _postgres.DisposeAsync();
    }
}

/// <summary>
/// Implemented by test classes that need setup and teardown once per class.
/// The state lives in static fields of the test class since xunit creates a new instance for every test.
/// Use together with <c>IClassFixture&lt;ClassLifetime&lt;TestClass&gt;&gt;</c>.
/// </summary>
public interface IOneTimeSetup
{
    static abstract Task OneTimeSetUp();

    static virtual Task OneTimeTearDown() => Task.CompletedTask;
}

/// <summary>Class fixture that runs <see cref="IOneTimeSetup"/> of <typeparamref name="T"/> once for the test class.</summary>
public sealed class ClassLifetime<T> : IAsyncLifetime
    where T : IOneTimeSetup
{
    public async ValueTask InitializeAsync() => await T.OneTimeSetUp();

    public async ValueTask DisposeAsync() => await T.OneTimeTearDown();
}
