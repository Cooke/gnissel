#region

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Testcontainers.PostgreSql;

#endregion

namespace Cooke.Gnissel.Test;

[SetUpFixture]
public class Fixture
{
    public static NpgsqlDataSourceBuilder DataSourceBuilder = null!;

    private PostgreSqlContainer _postgres = null!;

    /// <summary>A copy of the (superuser) connection string that can be modified without affecting other fixtures.</summary>
    public static NpgsqlConnectionStringBuilder CreateConnectionStringBuilder() =>
        new(DataSourceBuilder.ConnectionStringBuilder.ConnectionString);

    [OneTimeSetUp]
    public async Task Setup()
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

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        await _postgres.DisposeAsync();
    }
}
