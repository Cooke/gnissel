#region

using Cooke.Gnissel.Typed.Test.Utils;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit.Abstractions;

#endregion

namespace Cooke.Gnissel.Typed.Test.Fixtures;

public class DatabaseFixture : IDisposable
{
    public readonly NpgsqlDataSourceBuilder _dataSourceBuilder;

    private readonly PostgreSqlContainer _postgres;
    private ITestOutputHelper? _testOutputHelper;

    public DatabaseFixture(IMessageSink messageSink)
    {
        var services = new ServiceCollection();

        services.AddLogging(
            c =>
                c.AddConsole().AddProvider(new TestOutputHelperLogProvider(() => _testOutputHelper))
        );
        var sp = services.BuildServiceProvider();

        _postgres = new PostgreSqlBuilder("postgres:18-alpine").Build();
        _postgres.StartAsync().Wait();
        _dataSourceBuilder = new NpgsqlDataSourceBuilder(
            new NpgsqlConnectionStringBuilder(_postgres.GetConnectionString())
            {
                IncludeErrorDetail = true,
            }.ConnectionString
        ).UseLoggerFactory(sp.GetRequiredService<ILoggerFactory>());
    }

    public NpgsqlDataSourceBuilder DataSourceBuilder => _dataSourceBuilder;

    private NpgsqlDataSource? _dataSource;

    /// <summary>One shared data source (and connection pool) for all tests; building one per test exhausts max_connections.</summary>
    public NpgsqlDataSource DataSource => _dataSource ??= _dataSourceBuilder.Build();

    public void Dispose()
    {
        _dataSource?.Dispose();
        _postgres.DisposeAsync().GetAwaiter().GetResult();
    }

    public void SetOutputHelper(ITestOutputHelper testOutputHelper)
    {
        _testOutputHelper = testOutputHelper;
    }
}

