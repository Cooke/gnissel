using Cooke.Gnissel.Npgsql;
using Npgsql;

namespace Cooke.Gnissel.Test;

/// <summary>Keeps the examples in README.md and docs/ honest.</summary>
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
    public async Task OptionalFilters()
    {
        // DateOnly is only used in a fragment: its writer must be discovered there
        async Task<int[]> Search(DateOnly? from, int? max)
        {
            List<Sql> filters = [];
            if (from is not null)
                filters.Add($"day >= {from}");
            if (max is not null)
                filters.Add($"x <= {max}");

            return await _db.Query<int>(
                    $"""
                    SELECT x FROM (SELECT x, DATE '2026-01-01' + x AS day FROM generate_series(1, 5) AS x) AS t
                    WHERE {Sql.And(filters)} ORDER BY x
                    """
                )
                .ToArrayAsync();
        }

        Assert.Equal(new[] { 1, 2, 3, 4, 5 }, await Search(null, null));
        Assert.Equal(new[] { 3, 4, 5 }, await Search(new DateOnly(2026, 1, 4), null));
        Assert.Equal(new[] { 3, 4 }, await Search(new DateOnly(2026, 1, 4), 4));
    }

    [Theory]
    [InlineData(null, null, new[] { 1, 2, 3, 4, 5 })]
    [InlineData(2, null, new[] { 2, 3, 4, 5 })]
    [InlineData(2, 3, new[] { 2, 3 })]
    public async Task OptionalFiltersWithFixedText(int? min, int? max, int[] expected)
    {
        var result = await _db.Query<int>(
                $"""
                SELECT x FROM generate_series(1, 5) AS x
                WHERE ({min} IS NULL OR x >= {min}) AND ({max} IS NULL OR x <= {max}) ORDER BY x
                """
            )
            .ToArrayAsync();

        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData(null, 2)]
    [InlineData("a", 1)]
    public async Task OptionalStringFilterWithFixedText(string? name, int expected)
    {
        Assert.Equal(
            expected,
            await _db.QuerySingle<int>(
                $"SELECT count(*)::int FROM (VALUES ('a'), ('b')) AS t(name) WHERE ({name} IS NULL OR name = {name})"
            )
        );
    }

    // The prepared statement section of docs/dynamic-sql.md
    [Fact]
    public async Task EachCombinationOfFiltersIsItsOwnPreparedStatement()
    {
        var connectionString = Fixture.CreateConnectionStringBuilder();
        connectionString.MaxAutoPrepare = 4;
        connectionString.AutoPrepareMinUsages = 2;
        connectionString.MaxPoolSize = 1;
        await using var dataSource = NpgsqlDataSource.Create(connectionString.ConnectionString);
        var db = new DbContext(_db.Options.WithConnector(new NpgsqlDbAdapter(dataSource).CreateConnector()));

        async Task<string[]> Prepared() =>
            await db.Query<string>($"SELECT statement FROM pg_prepared_statements WHERE NOT from_sql")
                .ToArrayAsync();

        var value = 1;
        for (var i = 0; i < 2; i++)
        {
            await db.QuerySingle<int>($"SELECT 1 AS hot WHERE {value} = 1");
        }

        Assert.Contains(await Prepared(), x => x.Contains("AS hot"));

        // Different values: one text
        for (var i = 0; i < 20; i++)
        {
            await db.QuerySingle<int>($"SELECT 1 AS fixed WHERE {i} >= 0");
        }

        Assert.Single(await Prepared(), x => x.Contains("AS fixed"));

        // Different combinations of conditions: one text each, which push out the others
        for (var combination = 0; combination < 8; combination++)
        {
            for (var i = 0; i < 2; i++)
            {
                List<Sql> filters = [];
                for (var bit = 0; bit < 3; bit++)
                {
                    if ((combination & (1 << bit)) != 0)
                        filters.Add($"{Sql.Inject(bit.ToString())} <> {value} + 10");
                }

                await db.QuerySingle<int>($"SELECT 1 AS dynamic WHERE {Sql.And(filters)}");
            }
        }

        var prepared = await Prepared();
        Assert.True(prepared.Count(x => x.Contains("AS dynamic")) > 1);
        Assert.DoesNotContain(prepared, x => x.Contains("AS hot"));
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

    private static readonly SessionVariable<Guid> TenantId = new("app.tenant_id", "uuid");

    [Fact]
    public void TenantIsolationInFuncMigrationCompiles()
    {
        var migration = new FuncMigration(
            "users tenant isolation",
            async (db, ct) =>
                await db.Batch(
                    [
                        db.NonQuery($"ALTER TABLE users ENABLE ROW LEVEL SECURITY"),
                        db.NonQuery($"ALTER TABLE users FORCE ROW LEVEL SECURITY"),
                        db.NonQuery(
                            $"""
                            CREATE POLICY tenant_isolation ON users
                            USING (tenant_id = {TenantId.Current})
                            WITH CHECK (tenant_id = {TenantId.Current})
                            """
                        ),
                        db.NonQuery(
                            $"ALTER TABLE users ALTER COLUMN tenant_id SET DEFAULT {TenantId.Current}"
                        ),
                    ],
                    ct
                )
        );

        Assert.Equal("users tenant isolation", migration.Id);
        Assert.Equal(
            "NULLIF(current_setting('app.tenant_id', true), '')::uuid",
            new NpgsqlDbAdapter(null!).RenderSql(TenantId.Current, null!).CommandText
        );
        var tenant = Guid.NewGuid();
        Assert.Equal(new SessionVariable("app.tenant_id", tenant.ToString()), TenantId.Set(tenant));
    }

    private record DocAccount(int Id, decimal Balance, int Version);

    private record DocUserId(int Value);

    [DbMap(Technique = MappingTechnique.AsString)]
    private enum DocRole
    {
        Admin,
        Member,
    }

    [DbMap(Technique = MappingTechnique.AsIs, DbTypeName = "jsonb")]
    private record DocSettings(string Theme);

    private record DocUser(DocUserId Id, [DbName("full_name")] string Name, DocRole Role, DocSettings Settings);

    [Fact]
    public async Task OptimisticConcurrencyAndBatch()
    {
        await _db.NonQuery(
            $"CREATE TABLE doc_accounts (id integer primary key, balance numeric, version integer)"
        );
        try
        {
            await _db.NonQuery($"INSERT INTO doc_accounts VALUES (1, 100, 1), (2, 0, 1)");
            var id = 1;
            var amount = 30m;

            // docs/transactions.md: one statement that checks what the decision was based on
            var account = await _db.QuerySingle<DocAccount>($"SELECT * FROM doc_accounts WHERE id = {id}");
            var newBalance = account.Balance - amount;
            Sql update =
                $"""
                UPDATE doc_accounts SET balance = {newBalance}, version = version + 1
                WHERE id = {id} AND version = {account.Version}
                """;
            Assert.Equal(1, await _db.NonQuery(update));
            // The same read version is stale now
            Assert.Equal(0, await _db.NonQuery(update));

            // README: a batch is all or nothing and reports the affected rows
            int from = 1,
                to = 2;
            var moved = await _db.Batch(
                _db.NonQuery(
                    $"UPDATE doc_accounts SET balance = balance - {amount} WHERE id = {from} AND balance >= {amount}"
                ),
                _db.NonQuery($"UPDATE doc_accounts SET balance = balance + {amount} WHERE id = {to}")
            );
            Assert.Equal(2, moved);
            Assert.Equal(
                new[] { 40m, 30m },
                await _db.Query<decimal>($"SELECT balance FROM doc_accounts ORDER BY id").ToArrayAsync()
            );
        }
        finally
        {
            await _db.NonQuery($"DROP TABLE doc_accounts");
        }
    }

    [Fact]
    public async Task MappingExampleRoundTrips()
    {
        await using var dataSource = Fixture
            .DataSourceBuilder.EnableDynamicJson()
            .Build();
        var db = new DbContext(
            new(new NpgsqlDbAdapter(dataSource), new DbMappers(new SnakeCaseDbNameProvider()))
        );
        await db.NonQuery(
            $"CREATE TABLE doc_users (id integer primary key, full_name text, role text, settings jsonb)"
        );
        try
        {
            var user = new DocUser(new DocUserId(1), "Bob", DocRole.Member, new DocSettings("dark"));
            await db.NonQuery(
                $"INSERT INTO doc_users VALUES ({user.Id}, {user.Name}, {user.Role}, {user.Settings})"
            );

            Assert.Equal("Member", await db.QuerySingle<string>($"SELECT role FROM doc_users"));
            Assert.Equal(
                user,
                await db.QuerySingle<DocUser>($"SELECT * FROM doc_users WHERE id = {new DocUserId(1)}")
            );
        }
        finally
        {
            await db.NonQuery($"DROP TABLE doc_users");
        }
    }

    [DbMappers]
    private partial class DbMappers;
}
