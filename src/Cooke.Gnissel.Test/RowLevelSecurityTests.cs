#region

using Cooke.Gnissel.Npgsql;
using Cooke.Gnissel.Queries;
using Npgsql;

// ReSharper disable NotAccessedPositionalProperty.Local

#endregion

namespace Cooke.Gnissel.Test;

public partial class RowLevelSecurityTests : IClassFixture<ClassLifetime<RowLevelSecurityTests>>, IOneTimeSetup, IAsyncLifetime
{
    private const string Role = "gnissel_rls_user";
    private const string RolePassword = "rls_pw";

    private static readonly Guid TenantA = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid TenantB = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");

    private static readonly AsyncLocal<Guid?> AmbientTenant = new();

    private static NpgsqlDataSource _adminDataSource = null!;
    private static NpgsqlDataSource _appDataSource = null!;
    private static NpgsqlDataSource _singleConnectionDataSource = null!;
    private static AppDb _db = null!;
    private static AppDb _singleConnectionDb = null!;

    static async Task IOneTimeSetup.OneTimeSetUp()
    {
        _adminDataSource = Fixture.DataSourceBuilder.Build();

        // RLS does not apply to superusers: the application connects as a plain role
        await _adminDataSource
            .CreateCommand(
                $"""
                DO $$
                BEGIN
                    IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname = '{Role}') THEN
                        CREATE ROLE {Role} LOGIN PASSWORD '{RolePassword}';
                    END IF;
                END
                $$;
                """
            )
            .ExecuteNonQueryAsync();

        await _adminDataSource
            .CreateCommand(
                $"""
                CREATE TABLE rls_docs
                (
                    id integer primary key,
                    tenant_id uuid,
                    title text NOT NULL
                );
                GRANT SELECT, INSERT, UPDATE, DELETE ON rls_docs TO {Role};
                """
            )
            .ExecuteNonQueryAsync();

        _appDataSource = CreateRoleDataSource(maxPoolSize: 20);
        _singleConnectionDataSource = CreateRoleDataSource(maxPoolSize: 1);

        _db = new AppDb(new DbOptions(new NpgsqlDbAdapter(_appDataSource), CreateMappers()));
        _singleConnectionDb = new AppDb(
            new DbOptions(new NpgsqlDbAdapter(_singleConnectionDataSource), CreateMappers())
        );

        // Plain DDL (as a migration would do it) with the admin role; the variable is read through TenantId.Current
        var adminDb = new DbContext(
            new DbOptions(new NpgsqlDbAdapter(_adminDataSource), CreateMappers())
        );
        await adminDb.Batch(
            adminDb.NonQuery($"ALTER TABLE rls_docs ENABLE ROW LEVEL SECURITY"),
            adminDb.NonQuery($"ALTER TABLE rls_docs FORCE ROW LEVEL SECURITY"),
            adminDb.NonQuery(
                $"CREATE POLICY tenant_isolation ON rls_docs USING (tenant_id = {TenantId.Current}) WITH CHECK (tenant_id = {TenantId.Current})"
            ),
            adminDb.NonQuery(
                $"ALTER TABLE rls_docs ALTER COLUMN tenant_id SET DEFAULT {TenantId.Current}"
            )
        );
    }

    static async Task IOneTimeSetup.OneTimeTearDown()
    {
        await _appDataSource.DisposeAsync();
        await _singleConnectionDataSource.DisposeAsync();
        await _adminDataSource.CreateCommand("DROP TABLE IF EXISTS rls_docs").ExecuteNonQueryAsync();
        await _adminDataSource.CreateCommand($"DROP ROLE IF EXISTS {Role}").ExecuteNonQueryAsync();
        await _adminDataSource.DisposeAsync();
    }

    public async ValueTask InitializeAsync()
    {
        // The admin is a superuser and bypasses RLS: seed both tenants explicitly
        await _adminDataSource.CreateCommand("TRUNCATE rls_docs").ExecuteNonQueryAsync();
        await _adminDataSource
            .CreateCommand(
                $"""
                INSERT INTO rls_docs (id, tenant_id, title) VALUES
                    (1, '{TenantA}', 'a1'),
                    (2, '{TenantA}', 'a2'),
                    (3, '{TenantB}', 'b1');
                """
            )
            .ExecuteNonQueryAsync();
        AmbientTenant.Value = null;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static NpgsqlDataSource CreateRoleDataSource(int maxPoolSize)
    {
        var csb = Fixture.CreateConnectionStringBuilder();
        csb.Username = Role;
        csb.Password = RolePassword;
        csb.MaxPoolSize = maxPoolSize;
        csb.IncludeErrorDetail = true;
        return new NpgsqlDataSourceBuilder(csb.ConnectionString).Build();
    }

    private static Mappers CreateMappers() => new(new SnakeCaseDbNameProvider());

    private static readonly SessionVariable<Guid> TenantId = new("app.tenant_id", "uuid");

    private static SessionVariable Tenant(Guid tenant) => TenantId.Set(tenant);

    private static async Task<string[]> TitlesAsync(DbContext db) =>
        await db.Query<string>($"SELECT title FROM rls_docs ORDER BY id").ToArrayAsync();

    // ---- isolation ----

    [Fact]
    public async Task TenantSeesOnlyOwnRows()
    {
        Assert.Equal(new[] { "a1", "a2" }, await TitlesAsync(_db.WithSessionVariables(Tenant(TenantA))));
        Assert.Equal(new[] { "b1" }, await TitlesAsync(_db.WithSessionVariables(Tenant(TenantB))));
    }

    [Fact]
    public async Task TupleSyntaxSetsSessionVariable()
    {
        var db = _db.WithSessionVariables(("app.tenant_id", TenantB.ToString()));
        Assert.Equal(new[] { "b1" }, await TitlesAsync(db));
    }

    [Fact]
    public async Task InsertWithoutTenantColumnUsesCurrentTenantAsDefault()
    {
        var db = _db.WithSessionVariables(Tenant(TenantA));
        var affected = await db.NonQuery($"INSERT INTO rls_docs (id, title) VALUES ({10}, {"a-new"})");
        Assert.Equal(1, affected);

        var tenantId = await _adminDataSource
            .CreateCommand("SELECT tenant_id FROM rls_docs WHERE id = 10")
            .ExecuteScalarAsync();
        Assert.Equal(TenantA, tenantId);
    }

    [Fact]
    public async Task InsertForAnotherTenantIsRejected()
    {
        var db = _db.WithSessionVariables(Tenant(TenantA));
        await Assert.ThrowsAsync<PostgresException>(async () =>
            await db.NonQuery(
                $"INSERT INTO rls_docs (id, tenant_id, title) VALUES ({11}, {TenantB}, {"evil"})"
            )
        );
        Assert.Equal(new[] { "b1" }, await TitlesAsync(_db.WithSessionVariables(Tenant(TenantB))));
    }

    [Fact]
    public async Task UpdateAndDeleteCannotTouchOtherTenantsRows()
    {
        var db = _db.WithSessionVariables(Tenant(TenantA));

        Assert.Equal(0, await db.NonQuery($"UPDATE rls_docs SET title = {"hacked"} WHERE id = {3}"));
        Assert.Equal(0, await db.NonQuery($"DELETE FROM rls_docs WHERE id = {3}"));

        Assert.Equal(new[] { "b1" }, await TitlesAsync(_db.WithSessionVariables(Tenant(TenantB))));
    }

    [Fact]
    public async Task UpdateCannotMoveRowToAnotherTenant()
    {
        var db = _db.WithSessionVariables(Tenant(TenantA));
        await Assert.ThrowsAsync<PostgresException>(async () =>
            await db.NonQuery($"UPDATE rls_docs SET tenant_id = {TenantB} WHERE id = {1}")
        );
    }

    [Fact]
    public async Task NonQueryReturnsRowsAffectedWithSessionVariables()
    {
        var db = _db.WithSessionVariables(Tenant(TenantA));

        Assert.Equal(2, await db.NonQuery($"UPDATE rls_docs SET title = title || '!'"));
        Assert.Equal(1, await db.NonQuery($"UPDATE rls_docs SET title = {"x"} WHERE id = {1}"));
        Assert.Equal(0, await db.NonQuery($"DELETE FROM rls_docs WHERE id = {999}"));
        Assert.Equal(2, await db.NonQuery($"DELETE FROM rls_docs"));
    }

    [Fact]
    public async Task MultipleSessionVariablesAreAllSet()
    {
        var db = _db.WithSessionVariables(Tenant(TenantA), new SessionVariable("app.user", "alice"));
        var result = await db.QuerySingle<(string Tenant, string User)>(
            $"SELECT current_setting('app.tenant_id'), current_setting('app.user')"
        );
        Assert.Equal((TenantA.ToString(), "alice"), result);
    }

    [Fact]
    public async Task SessionVariablesAreAddedToTheExistingOnes()
    {
        var db = _db.WithSessionVariables(Tenant(TenantA), new SessionVariable("app.user", "alice"))
            .WithSessionVariables(new SessionVariable("app.user", "bob"))
            .WithSessionVariables(() => [new SessionVariable("app.note", "n")]);
        var result = await db.QuerySingle<(string Tenant, string User, string Note)>(
            $"SELECT current_setting('app.tenant_id'), current_setting('app.user'), current_setting('app.note')"
        );
        Assert.Equal((TenantA.ToString(), "bob", "n"), result);
        Assert.Equal(new[] { "a1", "a2" }, await TitlesAsync(db));
    }

    [Fact]
    public async Task WithoutSessionVariablesStartsFromNone()
    {
        var db = _db.WithSessionVariables(Tenant(TenantA))
            .WithoutSessionVariables()
            .WithSessionVariables(new SessionVariable("app.user", "alice"));
        Assert.Empty(await TitlesAsync(db));
    }

    [Fact]
    public async Task SessionVariableValueIsParameterized()
    {
        var evil = "x'; DROP TABLE rls_docs; --";
        var db = _db.WithSessionVariables(new SessionVariable("app.note", evil));
        Assert.Equal(evil, await db.QuerySingle<string>($"SELECT current_setting('app.note')"));
        Assert.Equal(3L, await _adminDataSource.CreateCommand("SELECT count(*) FROM rls_docs").ExecuteScalarAsync());
    }

    // ---- fail closed ----

    [Fact]
    public async Task ContextWithoutSessionVariablesSeesNoRows()
    {
        Assert.Empty(await TitlesAsync(_db));
    }

    [Fact]
    public async Task ContextWithoutSessionVariablesCannotInsert()
    {
        await Assert.ThrowsAsync<PostgresException>(async () =>
            await _db.NonQuery($"INSERT INTO rls_docs (id, tenant_id, title) VALUES ({12}, {TenantA}, {"x"})")
        );
        await Assert.ThrowsAsync<PostgresException>(async () =>
            await _db.NonQuery($"INSERT INTO rls_docs (id, title) VALUES ({13}, {"x"})")
        );
    }

    [Fact]
    public async Task ContextWithoutSessionVariablesCannotUpdateOrDelete()
    {
        Assert.Equal(0, await _db.NonQuery($"UPDATE rls_docs SET title = 'x'"));
        Assert.Equal(0, await _db.NonQuery($"DELETE FROM rls_docs"));
        Assert.Equal(3L, await _adminDataSource.CreateCommand("SELECT count(*) FROM rls_docs").ExecuteScalarAsync());
    }

    [Fact]
    public async Task TenantDoesNotLeakToNextStatementOnReusedPooledConnection()
    {
        // Pool size 1: every statement below runs on the same physical connection
        var tenantDb = _singleConnectionDb.WithSessionVariables(Tenant(TenantA));
        Assert.Equal(new[] { "a1", "a2" }, await TitlesAsync(tenantDb));

        Assert.Empty(await TitlesAsync(_singleConnectionDb));

        var otherTenantDb = _singleConnectionDb.WithSessionVariables(Tenant(TenantB));
        Assert.Equal(new[] { "b1" }, await TitlesAsync(otherTenantDb));

        Assert.Empty(await TitlesAsync(_singleConnectionDb));
        await Assert.ThrowsAsync<PostgresException>(async () =>
            await _singleConnectionDb.NonQuery($"INSERT INTO rls_docs (id, title) VALUES ({20}, {"leak"})")
        );
    }

    [Fact]
    public async Task TenantDoesNotLeakAfterTransactionOnReusedPooledConnection()
    {
        await _singleConnectionDb
            .WithSessionVariables(Tenant(TenantA))
            .Transaction(async tx =>
            {
                Assert.Equal(new[] { "a1", "a2" }, await TitlesAsync(tx));
            });

        Assert.Empty(await TitlesAsync(_singleConnectionDb));
    }

    [Fact]
    public async Task TenantDoesNotLeakAfterFailedStatementOnReusedPooledConnection()
    {
        var tenantDb = _singleConnectionDb.WithSessionVariables(Tenant(TenantA));
        await Assert.ThrowsAsync<PostgresException>(async () =>
            await tenantDb.NonQuery($"INSERT INTO rls_docs (id, title) VALUES ({1}, {"dup"})")
        );

        Assert.Empty(await TitlesAsync(_singleConnectionDb));
    }

    // ---- provider overload / ambient tenant ----

    [Fact]
    public async Task ProviderOverloadResolvesTenantForEachStatement()
    {
        var db = _db.WithSessionVariables(() => [Tenant(AmbientTenant.Value!.Value)]);

        AmbientTenant.Value = TenantA;
        Assert.Equal(new[] { "a1", "a2" }, await TitlesAsync(db));
        AmbientTenant.Value = TenantB;
        Assert.Equal(new[] { "b1" }, await TitlesAsync(db));
    }

    [Fact]
    public async Task ProviderOverloadIsEvaluatedOnEachExecutionOfTheSameQuery()
    {
        var db = _db.WithSessionVariables(() => [Tenant(AmbientTenant.Value!.Value)]);
        var query = db.Query<string>($"SELECT title FROM rls_docs ORDER BY id");

        AmbientTenant.Value = TenantA;
        Assert.Equal(new[] { "a1", "a2" }, await query.ToArrayAsync());
        AmbientTenant.Value = TenantB;
        Assert.Equal(new[] { "b1" }, await query.ToArrayAsync());
    }

    [Fact]
    public async Task ParallelQueriesOnSingletonContextNeverMixTenants()
    {
        var db = _db.WithSessionVariables(() => [Tenant(AmbientTenant.Value!.Value)]);

        async Task<(Guid Expected, string[] Titles)> Run(Guid tenant)
        {
            AmbientTenant.Value = tenant;
            await Task.Yield();
            var titles = await db.Query<string>($"SELECT title FROM rls_docs ORDER BY id").ToArrayAsync();
            return (tenant, titles);
        }

        var tasks = Enumerable
            .Range(0, 60)
            .SelectMany(_ => new[] { Task.Run(() => Run(TenantA)), Task.Run(() => Run(TenantB)) })
            .ToArray();
        var results = await Task.WhenAll(tasks);

        Assert.Equal(120, results.Length);
        foreach (var (expected, titles) in results)
        {
            Assert.Equal(expected == TenantA ? new[] { "a1", "a2" } : new[] { "b1" }, titles);
        }
    }

    [Fact]
    public async Task ParallelQueriesOnSinglePooledConnectionNeverMixTenants()
    {
        // Pool size 1 serializes the queries over one physical connection
        var db = _singleConnectionDb.WithSessionVariables(() => [Tenant(AmbientTenant.Value!.Value)]);

        async Task<(Guid Expected, string[] Titles)> Run(Guid tenant)
        {
            AmbientTenant.Value = tenant;
            await Task.Yield();
            return (tenant, await db.Query<string>($"SELECT title FROM rls_docs ORDER BY id").ToArrayAsync());
        }

        var results = await Task.WhenAll(
            Enumerable.Range(0, 30).SelectMany(_ => new[] { Task.Run(() => Run(TenantA)), Task.Run(() => Run(TenantB)) })
        );
        foreach (var (expected, titles) in results)
        {
            Assert.Equal(expected == TenantA ? new[] { "a1", "a2" } : new[] { "b1" }, titles);
        }
    }

    [Fact]
    public async Task ProviderThatThrowsPreventsExecution()
    {
        var db = _db.WithSessionVariables(
            () => AmbientTenant.Value is { } t ? [Tenant(t)] : throw new InvalidOperationException("no tenant")
        );
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () => await TitlesAsync(db));
        Assert.Equal("no tenant", ex!.Message);
    }

    [Fact]
    public async Task ProviderReturningEmptyListFailsClosed()
    {
        var db = _db.WithSessionVariables(() => []);
        Assert.Empty(await TitlesAsync(db));
    }

    [Fact]
    public async Task ProviderReturningNullThrows()
    {
        var db = _db.WithSessionVariables(() => null!);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await TitlesAsync(db));
    }

    [Fact]
    public async Task ProviderReturningInvalidVariableThrowsArgumentException()
    {
        var db = _db.WithSessionVariables(() => [new SessionVariable("app.tenant_id", null!)]);
        await Assert.ThrowsAsync<ArgumentException>(async () => await TitlesAsync(db));
    }

    // ---- transactions ----

    [Fact]
    public async Task TransactionAppliesTenantToEveryStatement()
    {
        var db = _db.WithSessionVariables(Tenant(TenantA));
        await db.Transaction(async tx =>
        {
            Assert.Equal(new[] { "a1", "a2" }, await TitlesAsync(tx));

            var inserted = await tx.NonQuery($"INSERT INTO rls_docs (id, title) VALUES ({30}, {"a3"})");
            Assert.Equal(1, inserted);

            var count = await tx.QuerySingle<int>($"SELECT count(*)::int FROM rls_docs");
            Assert.Equal(3, count);

            Assert.Equal(3, await tx.NonQuery($"UPDATE rls_docs SET title = upper(title)"));

            await tx.Batch(
                tx.NonQuery($"INSERT INTO rls_docs (id, title) VALUES ({31}, {"a4"})"),
                tx.NonQuery($"INSERT INTO rls_docs (id, title) VALUES ({32}, {"a5"})")
            );
            Assert.Equal(5, await tx.QuerySingle<int>($"SELECT count(*)::int FROM rls_docs"));
        });

        Assert.Equal(new[] { "A1", "A2", "A3", "a4", "a5" }, await TitlesAsync(db));
        Assert.Equal(new[] { "b1" }, await TitlesAsync(_db.WithSessionVariables(Tenant(TenantB))));

        var tenants = await _adminDataSource
            .CreateCommand("SELECT count(*) FROM rls_docs WHERE tenant_id = '" + TenantA + "'")
            .ExecuteScalarAsync();
        Assert.Equal(5L, tenants);
    }

    [Fact]
    public async Task TransactionRollsBackTenantScopedWork()
    {
        var db = _db.WithSessionVariables(Tenant(TenantA));
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await db.Transaction(async tx =>
            {
                await tx.NonQuery($"INSERT INTO rls_docs (id, title) VALUES ({40}, {"gone"})");
                throw new InvalidOperationException("boom");
            })
        );
        Assert.Equal(new[] { "a1", "a2" }, await TitlesAsync(db));
    }

    [Fact]
    public async Task TransactionWithoutSessionVariablesFailsClosed()
    {
        await _db.Transaction(async tx => Assert.Empty(await TitlesAsync(tx)));
    }

    [Fact]
    public async Task TransactionInheritsSessionVariablesFromProvider()
    {
        var db = _db.WithSessionVariables(() => [Tenant(AmbientTenant.Value!.Value)]);
        AmbientTenant.Value = TenantB;
        var titles = await db.Transaction(async tx => await TitlesAsync(tx));
        Assert.Equal(new[] { "b1" }, titles);
    }

    [Fact]
    public async Task TransactionOfStatementsRespectsTenant()
    {
        var db = _db.WithSessionVariables(Tenant(TenantA));
        await db.Transaction(
            db.NonQuery($"INSERT INTO rls_docs (id, title) VALUES ({50}, {"t1"})"),
            db.NonQuery($"INSERT INTO rls_docs (id, title) VALUES ({51}, {"t2"})")
        );

        Assert.Equal(new[] { "a1", "a2", "t1", "t2" }, await TitlesAsync(db));
        Assert.Equal(new[] { "b1" }, await TitlesAsync(_db.WithSessionVariables(Tenant(TenantB))));
    }

    [Fact]
    public async Task TransactionOfStatementsRollsBackWhenOneIsRejectedByPolicy()
    {
        var db = _db.WithSessionVariables(Tenant(TenantA));
        await Assert.ThrowsAsync<PostgresException>(async () =>
            await db.Transaction(
                db.NonQuery($"INSERT INTO rls_docs (id, title) VALUES ({52}, {"ok"})"),
                db.NonQuery($"INSERT INTO rls_docs (id, tenant_id, title) VALUES ({53}, {TenantB}, {"evil"})")
            )
        );
        Assert.Equal(new[] { "a1", "a2" }, await TitlesAsync(db));
    }

    [Fact]
    public async Task BatchRespectsTenant()
    {
        var db = _db.WithSessionVariables(Tenant(TenantB));
        var affected = await db.Batch(
            db.NonQuery($"INSERT INTO rls_docs (id, title) VALUES ({60}, {"b2"})"),
            db.NonQuery($"INSERT INTO rls_docs (id, title) VALUES ({61}, {"b3"})"),
            db.NonQuery($"UPDATE rls_docs SET title = title || '!' WHERE id = {1}") // tenant A's row: untouched
        );
        Assert.Equal(2, affected);

        Assert.Equal(new[] { "b1", "b2", "b3" }, await TitlesAsync(db));
        Assert.Equal(new[] { "a1", "a2" }, await TitlesAsync(_db.WithSessionVariables(Tenant(TenantA))));
    }

    [Fact]
    public async Task BatchWithoutSessionVariablesCannotInsert()
    {
        await Assert.ThrowsAsync<PostgresException>(async () =>
            await _db.Batch(_db.NonQuery($"INSERT INTO rls_docs (id, title) VALUES ({70}, {"x"})"))
        );
    }

    [Fact]
    public async Task EmptyBatchWithSessionVariablesIsNoOp()
    {
        var db = _db.WithSessionVariables(Tenant(TenantA));
        Assert.Equal(0, await db.Batch());
    }

    // ---- context switching and validation ----

    [Fact]
    public async Task WithoutSessionVariablesRemovesTenant()
    {
        var tenantDb = _db.WithSessionVariables(Tenant(TenantA));
        Assert.True(tenantDb.Options.HasSessionVariables);

        var plain = tenantDb.WithoutSessionVariables();
        Assert.False(plain.Options.HasSessionVariables);
        Assert.Empty(await TitlesAsync(plain));
        // the original is unchanged
        Assert.Equal(new[] { "a1", "a2" }, await TitlesAsync(tenantDb));
    }

    [Fact]
    public async Task WithSessionVariablesReplacesPreviousVariables()
    {
        var db = _db.WithSessionVariables(Tenant(TenantA)).WithSessionVariables(Tenant(TenantB));
        Assert.Equal(new[] { "b1" }, await TitlesAsync(db));
    }

    [Fact]
    public void EmptyOrNullVariableNameThrows()
    {
        Assert.Throws<ArgumentException>(() => _db.WithSessionVariables(new SessionVariable("", "x")));
        Assert.Throws<ArgumentException>(() => _db.WithSessionVariables(new SessionVariable("  ", "x")));
        Assert.Throws<ArgumentException>(() => _db.WithSessionVariables(new SessionVariable(null!, "x")));
    }

    [Fact]
    public void NullVariableValueThrows()
    {
        Assert.Throws<ArgumentException>(() => _db.WithSessionVariables(new SessionVariable("app.tenant_id", null!)));
    }

    [Fact]
    public void NullVariablesArrayOrProviderThrows()
    {
        Assert.Throws<ArgumentNullException>(() => _db.Options.WithSessionVariables((SessionVariable[])null!));
        Assert.Throws<ArgumentNullException>(
            () => _db.Options.WithSessionVariables((Func<IReadOnlyList<SessionVariable>>)null!)
        );
    }

    [Fact]
    public void VariablesAreCopiedWhenConfigured()
    {
        var variables = new[] { Tenant(TenantA) };
        var db = _db.WithSessionVariables(variables);
        variables[0] = Tenant(TenantB);

        var rendered = db.Options.RenderSessionVariables();
        Assert.Equal(TenantA.ToString(), rendered!.Parameters[1].Value);
    }

    // ---- typed session variable ----

    [Fact]
    public void SessionVariableRejectsUnsafeNameAndType()
    {
        Assert.Throws<ArgumentException>(
            () => new SessionVariable<Guid>("x'; drop table t; --", "uuid")
        );
        Assert.Throws<ArgumentException>(() => new SessionVariable<Guid>("nodot", "uuid"));
        Assert.Throws<ArgumentException>(
            () => new SessionVariable<Guid>("app.tenant_id", "uuid; drop table t")
        );
    }

    [Fact]
    public void SessionVariableSetFormatsValuesCultureInvariant()
    {
        var previous = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo.CurrentCulture = new("sv-SE");
        try
        {
            Assert.Equal(
                new SessionVariable("app.tenant_id", TenantA.ToString()),
                TenantId.Set(TenantA)
            );
            Assert.Equal(
                new SessionVariable("app.limit", "-1.5"),
                new SessionVariable<decimal>("app.limit", "numeric").Set(-1.5m)
            );
            Assert.Equal(
                new SessionVariable("app.name", "x"),
                new SessionVariable<string>("app.name", "text").Set("x")
            );
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public async Task SessionVariableCurrentIsNullWhenUnsetAndTypedWhenSet()
    {
        Assert.Null(await _db.QuerySingle<Guid?>($"SELECT {TenantId.Current}"));
        Assert.Equal(
            TenantA,
            await _db.WithSessionVariables(TenantId.Set(TenantA))
                .QuerySingle<Guid?>($"SELECT {TenantId.Current}")
        );

        // A pooled connection that has had the variable set reports '' afterwards: still NULL
        await _singleConnectionDb
            .WithSessionVariables(TenantId.Set(TenantA))
            .QuerySingle<Guid?>($"SELECT {TenantId.Current}");
        Assert.Null(await _singleConnectionDb.QuerySingle<Guid?>($"SELECT {TenantId.Current}"));
    }

    [Fact]
    public async Task IntegerVariableWithSeparatePoliciesPerCommand()
    {
        var orgId = new SessionVariable<int>("app.org_id", "integer");
        await _adminDataSource
            .CreateCommand(
                $"""
                CREATE TABLE rls_int_docs (id integer primary key, org_id integer, title text);
                GRANT SELECT, INSERT, UPDATE, DELETE ON rls_int_docs TO {Role};
                INSERT INTO rls_int_docs VALUES (1, 1, 'one'), (2, 2, 'two');
                """
            )
            .ExecuteNonQueryAsync();
        try
        {
            var adminDb = new DbContext(new DbOptions(new NpgsqlDbAdapter(_adminDataSource), CreateMappers()));
            // The policies are ordinary SQL, so they can be shaped freely: here everyone may read, only the owner may write
            await adminDb.Batch(
                adminDb.NonQuery($"ALTER TABLE rls_int_docs ENABLE ROW LEVEL SECURITY"),
                adminDb.NonQuery($"ALTER TABLE rls_int_docs FORCE ROW LEVEL SECURITY"),
                adminDb.NonQuery($"CREATE POLICY read_all ON rls_int_docs FOR SELECT USING ({orgId.Current} IS NOT NULL)"),
                adminDb.NonQuery($"CREATE POLICY insert_own ON rls_int_docs FOR INSERT WITH CHECK (org_id = {orgId.Current})"),
                adminDb.NonQuery($"ALTER TABLE rls_int_docs ALTER COLUMN org_id SET DEFAULT {orgId.Current}")
            );

            var db = _db.WithSessionVariables(orgId.Set(2));
            Assert.Equal(new[] { "one", "two" }, await db.Query<string>($"SELECT title FROM rls_int_docs ORDER BY id").ToArrayAsync());
            await db.NonQuery($"INSERT INTO rls_int_docs (id, title) VALUES ({3}, {"three"})");
            Assert.Equal(2, await _adminDataSource.CreateCommand("SELECT org_id FROM rls_int_docs WHERE id = 3").ExecuteScalarAsync());
            await Assert.ThrowsAsync<PostgresException>(async () =>
                await db.NonQuery($"INSERT INTO rls_int_docs (id, org_id, title) VALUES ({4}, {1}, {"other org"})")
            );
            Assert.Empty(await _db.Query<string>($"SELECT title FROM rls_int_docs").ToArrayAsync());
        }
        finally
        {
            await _adminDataSource.CreateCommand("DROP TABLE rls_int_docs").ExecuteNonQueryAsync();
        }
    }

    // ---- COPY ----

    [Fact]
    public async Task CopyIntoATableWithPoliciesIsRefused()
    {
        var exception = await Assert.ThrowsAsync<PostgresException>(async () =>
            await _db.WithSessionVariables(Tenant(TenantA))
                .Copy($"COPY rls_docs (id, title) FROM STDIN (FORMAT BINARY)", [new NewDoc(10, "x")])
        );

        Assert.Equal(PostgresErrorCodes.FeatureNotSupported, exception.SqlState);
    }

    [Fact]
    public async Task CopyThroughATemporaryTableAppliesThePolicies()
    {
        // As in docs/postgresql-row-level-security.md: COPY into a temporary table without policies, then one
        // INSERT ... SELECT, which the policies check, in the same transaction
        var rows = Enumerable.Range(10, 1000).Select(i => new NewDoc(i, $"imported {i}")).ToArray();
        var inserted = await _db.WithSessionVariables(Tenant(TenantA))
            .Transaction(async tx =>
            {
                await tx.NonQuery($"CREATE TEMP TABLE new_docs (LIKE rls_docs) ON COMMIT DROP");
                await tx.Copy($"COPY new_docs (id, title) FROM STDIN (FORMAT BINARY)", rows);
                return await tx.NonQuery($"INSERT INTO rls_docs (id, title) SELECT id, title FROM new_docs");
            });

        Assert.Equal(1000, inserted);
        Assert.Equal(
            1000L,
            await _adminDataSource
                .CreateCommand($"SELECT count(*) FROM rls_docs WHERE tenant_id = '{TenantA}' AND title LIKE 'imported %'")
                .ExecuteScalarAsync()
        );

        // The policy's WITH CHECK still applies: another tenant's rows are rejected
        await Assert.ThrowsAsync<PostgresException>(async () =>
            await _db.WithSessionVariables(Tenant(TenantB))
                .Transaction(async tx =>
                {
                    await tx.NonQuery($"CREATE TEMP TABLE new_docs (id integer, tenant_id uuid, title text) ON COMMIT DROP");
                    await tx.Copy(
                        $"COPY new_docs (id, tenant_id, title) FROM STDIN (FORMAT BINARY)",
                        [new RlsDoc(5000, TenantA, "smuggled")]
                    );
                    await tx.NonQuery($"INSERT INTO rls_docs SELECT * FROM new_docs");
                })
        );
    }

    private record NewDoc(int Id, string Title);

    private record RlsDoc(int Id, Guid TenantId, string Title);

    private class AppDb(DbOptions options) : DbContext(options), IDbContext<AppDb>
    {
        public static AppDb Create(DbOptions options) => new(options);
    }

    [DbMappers]
    private partial class Mappers;
}
