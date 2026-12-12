using Cooke.Gnissel.Npgsql;
using Npgsql;

namespace Cooke.Gnissel.Test;

/// <summary>Keeps the examples in README.md and docs/AGENTS.md honest.</summary>
public partial class DocumentedExamplesTests : IClassFixture<ClassLifetime<DocumentedExamplesTests>>, IOneTimeSetup
{
    private static NpgsqlDataSource _dataSource = null!;
    private static DbContext _db = null!;

    static Task IOneTimeSetup.OneTimeSetUp()
    {
        _dataSource = Fixture.DataSourceBuilder.Build();
        _db = new DbContext(
            new(new NpgsqlDbAdapter(_dataSource), new DbMappers(new SnakeCaseDbNameProvider()))
        );
        return Task.CompletedTask;
    }

    [Fact]
    public async Task ArrayParameterWithAny()
    {
        int[] ids = [1, 3];

        var result = await _db.Query<int>(
                $"SELECT x FROM generate_series(1, 5) AS x WHERE x = ANY({ids}) ORDER BY x"
            )
            .ToArrayAsync();

        Assert.Equal(new[] { 1, 3 }, result);
    }

    [Fact]
    public async Task ComposedSqlFilter()
    {
        var min = 3;
        Sql filter = $"x > {min}";

        var result = await _db.Query<int>(
                $"SELECT x FROM generate_series(1, 5) AS x WHERE {filter} ORDER BY x"
            )
            .ToArrayAsync();

        Assert.Equal(new[] { 4, 5 }, result);
    }

    [Fact]
    public async Task SessionVariableProviderWithTupleSyntax()
    {
        var tenant = "tenant-a";
        var tenantDb = _db.WithSessionVariables(() => [("app.tenant_id", tenant)]);

        var first = await tenantDb.QuerySingle<string>(
            $"SELECT current_setting('app.tenant_id', true)"
        );
        tenant = "tenant-b";
        var second = await tenantDb.QuerySingle<string>(
            $"SELECT current_setting('app.tenant_id', true)"
        );

        Assert.Equal(("tenant-a", "tenant-b"), (first, second));
    }

    [Fact]
    public void TenantIsolationInFuncMigrationCompiles()
    {
        var migration = new FuncMigration(
            "users tenant isolation",
            (db, ct) =>
                db.EnableTenantIsolationAsync(
                    "users",
                    tenantColumn: "tenant_id",
                    tenantColumnType: "uuid",
                    cancellationToken: ct
                )
        );

        Assert.Equal("users tenant isolation", migration.Id);
    }

    [DbMappers]
    private partial class DbMappers;
}
