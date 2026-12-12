using Cooke.Gnissel.Npgsql;
using Cooke.Gnissel.Queries;
using Cooke.Gnissel.Typed;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Cooke.Gnissel.Test;

public partial class DependencyInjectionTests
{
    private sealed class Tenant
    {
        public string? Id { get; set; }
    }

    [Fact]
    public async Task WithoutSessionVariablesTheContextIsASingleton()
    {
        var services = new ServiceCollection();
        services.AddGnissel<AppDb>(
            Fixture.CreateConnectionStringBuilder().ConnectionString,
            new Mappers()
        );
        await using var provider = services.BuildServiceProvider(validateScopes: true);

        var db = provider.GetRequiredService<AppDb>();
        await using var scope = provider.CreateAsyncScope();

        Assert.Same(db, scope.ServiceProvider.GetRequiredService<AppDb>());
        Assert.Same(db, provider.GetRequiredService<RootDbContext<AppDb>>().Context);
        Assert.False(db.Options.HasSessionVariables);
        Assert.Equal(1, await db.QuerySingle<int>($"SELECT 1"));
    }

    [Fact]
    public async Task WithSessionVariablesTheContextIsScopedAndRunsAsTheScopesTenant()
    {
        var services = new ServiceCollection();
        services.AddScoped<Tenant>();
        await using var dataSource = Fixture.DataSourceBuilder.Build();
        services.AddGnissel<AppDb>(
            _ => dataSource,
            new Mappers(),
            sp =>
                [
                    (
                        "app.tenant_id",
                        sp.GetRequiredService<Tenant>().Id
                            ?? throw new InvalidOperationException("No tenant")
                    ),
                ]
        );
        await using var provider = services.BuildServiceProvider(validateScopes: true);

        await using var scopeA = provider.CreateAsyncScope();
        await using var scopeB = provider.CreateAsyncScope();
        scopeA.ServiceProvider.GetRequiredService<Tenant>().Id = "tenant-a";
        scopeB.ServiceProvider.GetRequiredService<Tenant>().Id = "tenant-b";
        var dbA = scopeA.ServiceProvider.GetRequiredService<AppDb>();
        var dbB = scopeB.ServiceProvider.GetRequiredService<AppDb>();

        Assert.NotSame(dbA, dbB);
        Assert.Same(dbA, scopeA.ServiceProvider.GetRequiredService<AppDb>());
        var results = await Task.WhenAll(
            Enumerable
                .Range(0, 20)
                .Select(async i =>
                    (
                        Expected: i % 2 == 0 ? "tenant-a" : "tenant-b",
                        Actual: await (i % 2 == 0 ? dbA : dbB).QuerySingle<string>(
                            $"SELECT current_setting('app.tenant_id', true)"
                        )
                    )
                )
        );
        Assert.All(results, x => Assert.Equal(x.Expected, x.Actual));

        // The tenant is resolved for every statement, so a change within the scope is picked up
        scopeA.ServiceProvider.GetRequiredService<Tenant>().Id = "tenant-c";
        Assert.Equal(
            "tenant-c",
            await dbA.QuerySingle<string>($"SELECT current_setting('app.tenant_id', true)")
        );

        // The root context has no tenant
        var root = provider.GetRequiredService<RootDbContext<AppDb>>().Context;
        Assert.False(root.Options.HasSessionVariables);
        Assert.Equal(
            "",
            await root.QuerySingle<string>(
                $"SELECT coalesce(current_setting('app.tenant_id', true), '')"
            )
        );
    }

    [Fact]
    public async Task StatementsFailWhenTheTenantCallbackThrows()
    {
        var services = new ServiceCollection();
        services.AddScoped<Tenant>();
        services.AddGnissel<AppDb>(
            Fixture.CreateConnectionStringBuilder().ConnectionString,
            new Mappers(),
            sp =>
                [
                    (
                        "app.tenant_id",
                        sp.GetRequiredService<Tenant>().Id
                            ?? throw new InvalidOperationException("No tenant")
                    ),
                ]
        );
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        await using var scope = provider.CreateAsyncScope();

        // Resolving does not need a tenant, executing does
        var db = scope.ServiceProvider.GetRequiredService<AppDb>();
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await db.QuerySingle<int>($"SELECT 1")
        );
        Assert.Equal("No tenant", exception.Message);

        // The scoped context cannot be resolved from the root provider (it would never see a tenant)
        Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<AppDb>());
    }

    [Fact]
    public async Task NestedColumnsCanBePrefixedWithTheParentColumn()
    {
        await using var dataSource = Fixture.DataSourceBuilder.Build();
        var db = new AppDb(
            new DbOptions(
                new NpgsqlDbAdapter(dataSource),
                new Mappers(new SnakeCaseDbNameProvider { PrefixNestedColumns = true })
            )
        );
        await db.NonQuery(
            $"CREATE TABLE IF NOT EXISTS di_customers (id integer, home_address_street text, home_address_city text)"
        );
        try
        {
            var customer = new DiCustomer(1, new DiAddress("Main St 1", "Stockholm"));
            await db.Customers.Insert(customer);

            Assert.Equal(
                "Main St 1",
                await db.QuerySingle<string>($"SELECT home_address_street FROM di_customers")
            );
            Assert.Equal(customer, await db.Customers.First(x => x.HomeAddress.City == "Stockholm"));
            Assert.Equal(
                customer,
                await db.QuerySingle<DiCustomer>($"SELECT * FROM di_customers")
            );
        }
        finally
        {
            await db.NonQuery($"DROP TABLE di_customers");
        }
    }

    [DbName("di_customers")]
    private record DiCustomer(int Id, DiAddress HomeAddress);

    private record DiAddress(string Street, string City);

    private class AppDb(DbOptions options) : DbContext(options), IDbContext<AppDb>
    {
        public static AppDb Create(DbOptions options) => new(options);

        public Table<DiCustomer> Customers { get; } = new(options);
    }

    [DbMappers]
    private partial class Mappers;
}
