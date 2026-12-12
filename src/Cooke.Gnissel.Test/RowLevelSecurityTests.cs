#region

using Cooke.Gnissel.Npgsql;
using Cooke.Gnissel.Queries;
using Cooke.Gnissel.Typed;
using Npgsql;

// ReSharper disable NotAccessedPositionalProperty.Local

#endregion

namespace Cooke.Gnissel.Test;

public partial class RowLevelSecurityTests
{
    private const string Role = "gnissel_rls_user";
    private const string RolePassword = "rls_pw";

    private static readonly Guid TenantA = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid TenantB = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");

    private static readonly AsyncLocal<Guid?> AmbientTenant = new();

    private NpgsqlDataSource _adminDataSource = null!;
    private NpgsqlDataSource _appDataSource = null!;
    private NpgsqlDataSource _singleConnectionDataSource = null!;
    private AppDb _db = null!;
    private AppDb _singleConnectionDb = null!;

    [OneTimeSetUp]
    public async Task Setup()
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

        // Enabled through the library (as a migration would do it) with the admin role
        var adminDb = new DbContext(
            new DbOptions(new NpgsqlDbAdapter(_adminDataSource), CreateMappers())
        );
        await adminDb.EnableTenantIsolationAsync("rls_docs");
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        await _appDataSource.DisposeAsync();
        await _singleConnectionDataSource.DisposeAsync();
        await _adminDataSource.CreateCommand("DROP TABLE IF EXISTS rls_docs").ExecuteNonQueryAsync();
        await _adminDataSource.CreateCommand($"DROP ROLE IF EXISTS {Role}").ExecuteNonQueryAsync();
        await _adminDataSource.DisposeAsync();
    }

    [SetUp]
    public async Task SeedData()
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

    private NpgsqlDataSource CreateRoleDataSource(int maxPoolSize)
    {
        var csb = Fixture.CreateConnectionStringBuilder();
        csb.Username = Role;
        csb.Password = RolePassword;
        csb.MaxPoolSize = maxPoolSize;
        csb.IncludeErrorDetail = true;
        return new NpgsqlDataSourceBuilder(csb.ConnectionString).Build();
    }

    private static Mappers CreateMappers() => new(new SnakeCaseDbNameProvider());

    private static SessionVariable Tenant(Guid tenant) => new("app.tenant_id", tenant.ToString());

    private static async Task<string[]> TitlesAsync(DbContext db) =>
        await db.Query<string>($"SELECT title FROM rls_docs ORDER BY id").ToArrayAsync();

    // ---- isolation ----

    [Test]
    public async Task TenantSeesOnlyOwnRows()
    {
        Assert.That(await TitlesAsync(_db.WithSessionVariables(Tenant(TenantA))), Is.EqualTo(new[] { "a1", "a2" }));
        Assert.That(await TitlesAsync(_db.WithSessionVariables(Tenant(TenantB))), Is.EqualTo(new[] { "b1" }));
    }

    [Test]
    public async Task TupleSyntaxSetsSessionVariable()
    {
        var db = _db.WithSessionVariables(("app.tenant_id", TenantB.ToString()));
        Assert.That(await TitlesAsync(db), Is.EqualTo(new[] { "b1" }));
    }

    [Test]
    public async Task InsertWithoutTenantColumnUsesCurrentTenantAsDefault()
    {
        var db = _db.WithSessionVariables(Tenant(TenantA));
        var affected = await db.NonQuery($"INSERT INTO rls_docs (id, title) VALUES ({10}, {"a-new"})");
        Assert.That(affected, Is.EqualTo(1));

        var tenantId = await _adminDataSource
            .CreateCommand("SELECT tenant_id FROM rls_docs WHERE id = 10")
            .ExecuteScalarAsync();
        Assert.That(tenantId, Is.EqualTo(TenantA));
    }

    [Test]
    public async Task InsertForAnotherTenantIsRejected()
    {
        var db = _db.WithSessionVariables(Tenant(TenantA));
        await Assert.ThrowsAsync<PostgresException>(async () =>
            await db.NonQuery(
                $"INSERT INTO rls_docs (id, tenant_id, title) VALUES ({11}, {TenantB}, {"evil"})"
            )
        );
        Assert.That(await TitlesAsync(_db.WithSessionVariables(Tenant(TenantB))), Is.EqualTo(new[] { "b1" }));
    }

    [Test]
    public async Task UpdateAndDeleteCannotTouchOtherTenantsRows()
    {
        var db = _db.WithSessionVariables(Tenant(TenantA));

        Assert.That(await db.NonQuery($"UPDATE rls_docs SET title = {"hacked"} WHERE id = {3}"), Is.EqualTo(0));
        Assert.That(await db.NonQuery($"DELETE FROM rls_docs WHERE id = {3}"), Is.EqualTo(0));

        Assert.That(await TitlesAsync(_db.WithSessionVariables(Tenant(TenantB))), Is.EqualTo(new[] { "b1" }));
    }

    [Test]
    public async Task UpdateCannotMoveRowToAnotherTenant()
    {
        var db = _db.WithSessionVariables(Tenant(TenantA));
        await Assert.ThrowsAsync<PostgresException>(async () =>
            await db.NonQuery($"UPDATE rls_docs SET tenant_id = {TenantB} WHERE id = {1}")
        );
    }

    [Test]
    public async Task NonQueryReturnsRowsAffectedWithSessionVariables()
    {
        var db = _db.WithSessionVariables(Tenant(TenantA));

        Assert.That(await db.NonQuery($"UPDATE rls_docs SET title = title || '!'"), Is.EqualTo(2));
        Assert.That(await db.NonQuery($"UPDATE rls_docs SET title = {"x"} WHERE id = {1}"), Is.EqualTo(1));
        Assert.That(await db.NonQuery($"DELETE FROM rls_docs WHERE id = {999}"), Is.EqualTo(0));
        Assert.That(await db.NonQuery($"DELETE FROM rls_docs"), Is.EqualTo(2));
    }

    [Test]
    public async Task MultipleSessionVariablesAreAllSet()
    {
        var db = _db.WithSessionVariables(Tenant(TenantA), new SessionVariable("app.user", "alice"));
        var result = await db.QuerySingle<(string Tenant, string User)>(
            $"SELECT current_setting('app.tenant_id'), current_setting('app.user')"
        );
        Assert.That(result, Is.EqualTo((TenantA.ToString(), "alice")));
    }

    [Test]
    public async Task SessionVariableValueIsParameterized()
    {
        var evil = "x'; DROP TABLE rls_docs; --";
        var db = _db.WithSessionVariables(new SessionVariable("app.note", evil));
        Assert.That(await db.QuerySingle<string>($"SELECT current_setting('app.note')"), Is.EqualTo(evil));
        Assert.That(await _adminDataSource.CreateCommand("SELECT count(*) FROM rls_docs").ExecuteScalarAsync(), Is.EqualTo(3L));
    }

    // ---- fail closed ----

    [Test]
    public async Task ContextWithoutSessionVariablesSeesNoRows()
    {
        Assert.That(await TitlesAsync(_db), Is.Empty);
    }

    [Test]
    public async Task ContextWithoutSessionVariablesCannotInsert()
    {
        await Assert.ThrowsAsync<PostgresException>(async () =>
            await _db.NonQuery($"INSERT INTO rls_docs (id, tenant_id, title) VALUES ({12}, {TenantA}, {"x"})")
        );
        await Assert.ThrowsAsync<PostgresException>(async () =>
            await _db.NonQuery($"INSERT INTO rls_docs (id, title) VALUES ({13}, {"x"})")
        );
    }

    [Test]
    public async Task ContextWithoutSessionVariablesCannotUpdateOrDelete()
    {
        Assert.That(await _db.NonQuery($"UPDATE rls_docs SET title = 'x'"), Is.EqualTo(0));
        Assert.That(await _db.NonQuery($"DELETE FROM rls_docs"), Is.EqualTo(0));
        Assert.That(await _adminDataSource.CreateCommand("SELECT count(*) FROM rls_docs").ExecuteScalarAsync(), Is.EqualTo(3L));
    }

    [Test]
    public async Task TenantDoesNotLeakToNextStatementOnReusedPooledConnection()
    {
        // Pool size 1: every statement below runs on the same physical connection
        var tenantDb = _singleConnectionDb.WithSessionVariables(Tenant(TenantA));
        Assert.That(await TitlesAsync(tenantDb), Is.EqualTo(new[] { "a1", "a2" }));

        Assert.That(await TitlesAsync(_singleConnectionDb), Is.Empty);

        var otherTenantDb = _singleConnectionDb.WithSessionVariables(Tenant(TenantB));
        Assert.That(await TitlesAsync(otherTenantDb), Is.EqualTo(new[] { "b1" }));

        Assert.That(await TitlesAsync(_singleConnectionDb), Is.Empty);
        await Assert.ThrowsAsync<PostgresException>(async () =>
            await _singleConnectionDb.NonQuery($"INSERT INTO rls_docs (id, title) VALUES ({20}, {"leak"})")
        );
    }

    [Test]
    public async Task TenantDoesNotLeakAfterTransactionOnReusedPooledConnection()
    {
        await _singleConnectionDb
            .WithSessionVariables(Tenant(TenantA))
            .Transaction(async tx =>
            {
                Assert.That(await TitlesAsync(tx), Is.EqualTo(new[] { "a1", "a2" }));
            });

        Assert.That(await TitlesAsync(_singleConnectionDb), Is.Empty);
    }

    [Test]
    public async Task TenantDoesNotLeakAfterFailedStatementOnReusedPooledConnection()
    {
        var tenantDb = _singleConnectionDb.WithSessionVariables(Tenant(TenantA));
        await Assert.ThrowsAsync<PostgresException>(async () =>
            await tenantDb.NonQuery($"INSERT INTO rls_docs (id, title) VALUES ({1}, {"dup"})")
        );

        Assert.That(await TitlesAsync(_singleConnectionDb), Is.Empty);
    }

    // ---- provider overload / ambient tenant ----

    [Test]
    public async Task ProviderOverloadResolvesTenantForEachStatement()
    {
        var db = _db.WithSessionVariables(() => [Tenant(AmbientTenant.Value!.Value)]);

        AmbientTenant.Value = TenantA;
        Assert.That(await TitlesAsync(db), Is.EqualTo(new[] { "a1", "a2" }));
        AmbientTenant.Value = TenantB;
        Assert.That(await TitlesAsync(db), Is.EqualTo(new[] { "b1" }));
    }

    [Test]
    public async Task ProviderOverloadIsEvaluatedOnEachExecutionOfTheSameQuery()
    {
        var db = _db.WithSessionVariables(() => [Tenant(AmbientTenant.Value!.Value)]);
        var query = db.Query<string>($"SELECT title FROM rls_docs ORDER BY id");

        AmbientTenant.Value = TenantA;
        Assert.That(await query.ToArrayAsync(), Is.EqualTo(new[] { "a1", "a2" }));
        AmbientTenant.Value = TenantB;
        Assert.That(await query.ToArrayAsync(), Is.EqualTo(new[] { "b1" }));
    }

    [Test]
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

        Assert.That(results, Has.Length.EqualTo(120));
        foreach (var (expected, titles) in results)
        {
            Assert.That(
                titles,
                expected == TenantA ? Is.EqualTo(new[] { "a1", "a2" }) : Is.EqualTo(new[] { "b1" })
            );
        }
    }

    [Test]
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
            Assert.That(
                titles,
                expected == TenantA ? Is.EqualTo(new[] { "a1", "a2" }) : Is.EqualTo(new[] { "b1" })
            );
        }
    }

    [Test]
    public async Task ProviderThatThrowsPreventsExecution()
    {
        var db = _db.WithSessionVariables(
            () => AmbientTenant.Value is { } t ? [Tenant(t)] : throw new InvalidOperationException("no tenant")
        );
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () => await TitlesAsync(db));
        Assert.That(ex!.Message, Is.EqualTo("no tenant"));
    }

    [Test]
    public async Task ProviderReturningEmptyListFailsClosed()
    {
        var db = _db.WithSessionVariables(() => []);
        Assert.That(await TitlesAsync(db), Is.Empty);
    }

    [Test]
    public async Task ProviderReturningNullThrows()
    {
        var db = _db.WithSessionVariables(() => null!);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await TitlesAsync(db));
    }

    [Test]
    public async Task ProviderReturningInvalidVariableThrowsArgumentException()
    {
        var db = _db.WithSessionVariables(() => [new SessionVariable("app.tenant_id", null!)]);
        await Assert.ThrowsAsync<ArgumentException>(async () => await TitlesAsync(db));
    }

    // ---- transactions ----

    [Test]
    public async Task TransactionAppliesTenantToEveryStatement()
    {
        var db = _db.WithSessionVariables(Tenant(TenantA));
        await db.Transaction(async tx =>
        {
            Assert.That(await TitlesAsync(tx), Is.EqualTo(new[] { "a1", "a2" }));

            var inserted = await tx.NonQuery($"INSERT INTO rls_docs (id, title) VALUES ({30}, {"a3"})");
            Assert.That(inserted, Is.EqualTo(1));

            var count = await tx.QuerySingle<int>($"SELECT count(*)::int FROM rls_docs");
            Assert.That(count, Is.EqualTo(3));

            Assert.That(await tx.NonQuery($"UPDATE rls_docs SET title = upper(title)"), Is.EqualTo(3));

            await tx.Batch(
                tx.NonQuery($"INSERT INTO rls_docs (id, title) VALUES ({31}, {"a4"})"),
                tx.NonQuery($"INSERT INTO rls_docs (id, title) VALUES ({32}, {"a5"})")
            );
            Assert.That(await tx.QuerySingle<int>($"SELECT count(*)::int FROM rls_docs"), Is.EqualTo(5));
        });

        Assert.That(
            await TitlesAsync(db),
            Is.EqualTo(new[] { "A1", "A2", "A3", "a4", "a5" })
        );
        Assert.That(await TitlesAsync(_db.WithSessionVariables(Tenant(TenantB))), Is.EqualTo(new[] { "b1" }));

        var tenants = await _adminDataSource
            .CreateCommand("SELECT count(*) FROM rls_docs WHERE tenant_id = '" + TenantA + "'")
            .ExecuteScalarAsync();
        Assert.That(tenants, Is.EqualTo(5L));
    }

    [Test]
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
        Assert.That(await TitlesAsync(db), Is.EqualTo(new[] { "a1", "a2" }));
    }

    [Test]
    public async Task TransactionWithoutSessionVariablesFailsClosed()
    {
        await _db.Transaction(async tx => Assert.That(await TitlesAsync(tx), Is.Empty));
    }

    [Test]
    public async Task TransactionInheritsSessionVariablesFromProvider()
    {
        var db = _db.WithSessionVariables(() => [Tenant(AmbientTenant.Value!.Value)]);
        AmbientTenant.Value = TenantB;
        var titles = await db.Transaction(async tx => await TitlesAsync(tx));
        Assert.That(titles, Is.EqualTo(new[] { "b1" }));
    }

    [Test]
    public async Task TransactionOfStatementsRespectsTenant()
    {
        var db = _db.WithSessionVariables(Tenant(TenantA));
        await db.Transaction(
            db.NonQuery($"INSERT INTO rls_docs (id, title) VALUES ({50}, {"t1"})"),
            db.NonQuery($"INSERT INTO rls_docs (id, title) VALUES ({51}, {"t2"})")
        );

        Assert.That(await TitlesAsync(db), Is.EqualTo(new[] { "a1", "a2", "t1", "t2" }));
        Assert.That(await TitlesAsync(_db.WithSessionVariables(Tenant(TenantB))), Is.EqualTo(new[] { "b1" }));
    }

    [Test]
    public async Task TransactionOfStatementsRollsBackWhenOneIsRejectedByPolicy()
    {
        var db = _db.WithSessionVariables(Tenant(TenantA));
        await Assert.ThrowsAsync<PostgresException>(async () =>
            await db.Transaction(
                db.NonQuery($"INSERT INTO rls_docs (id, title) VALUES ({52}, {"ok"})"),
                db.NonQuery($"INSERT INTO rls_docs (id, tenant_id, title) VALUES ({53}, {TenantB}, {"evil"})")
            )
        );
        Assert.That(await TitlesAsync(db), Is.EqualTo(new[] { "a1", "a2" }));
    }

    [Test]
    public async Task BatchRespectsTenant()
    {
        var db = _db.WithSessionVariables(Tenant(TenantB));
        var affected = await db.Batch(
            db.NonQuery($"INSERT INTO rls_docs (id, title) VALUES ({60}, {"b2"})"),
            db.NonQuery($"INSERT INTO rls_docs (id, title) VALUES ({61}, {"b3"})"),
            db.NonQuery($"UPDATE rls_docs SET title = title || '!' WHERE id = {1}") // tenant A's row: untouched
        );
        Assert.That(affected, Is.EqualTo(2));

        Assert.That(await TitlesAsync(db), Is.EqualTo(new[] { "b1", "b2", "b3" }));
        Assert.That(await TitlesAsync(_db.WithSessionVariables(Tenant(TenantA))), Is.EqualTo(new[] { "a1", "a2" }));
    }

    [Test]
    public async Task BatchWithoutSessionVariablesCannotInsert()
    {
        await Assert.ThrowsAsync<PostgresException>(async () =>
            await _db.Batch(_db.NonQuery($"INSERT INTO rls_docs (id, title) VALUES ({70}, {"x"})"))
        );
    }

    [Test]
    public async Task EmptyBatchWithSessionVariablesIsNoOp()
    {
        var db = _db.WithSessionVariables(Tenant(TenantA));
        Assert.That(await db.Batch(), Is.EqualTo(0));
    }

    // ---- context switching and validation ----

    [Test]
    public async Task WithoutSessionVariablesRemovesTenant()
    {
        var tenantDb = _db.WithSessionVariables(Tenant(TenantA));
        Assert.That(tenantDb.Options.HasSessionVariables, Is.True);

        var plain = tenantDb.WithoutSessionVariables();
        Assert.That(plain.Options.HasSessionVariables, Is.False);
        Assert.That(await TitlesAsync(plain), Is.Empty);
        // the original is unchanged
        Assert.That(await TitlesAsync(tenantDb), Is.EqualTo(new[] { "a1", "a2" }));
    }

    [Test]
    public async Task WithSessionVariablesReplacesPreviousVariables()
    {
        var db = _db.WithSessionVariables(Tenant(TenantA)).WithSessionVariables(Tenant(TenantB));
        Assert.That(await TitlesAsync(db), Is.EqualTo(new[] { "b1" }));
    }

    [Test]
    public void EmptyOrNullVariableNameThrows()
    {
        Assert.Throws<ArgumentException>(() => _db.WithSessionVariables(new SessionVariable("", "x")));
        Assert.Throws<ArgumentException>(() => _db.WithSessionVariables(new SessionVariable("  ", "x")));
        Assert.Throws<ArgumentException>(() => _db.WithSessionVariables(new SessionVariable(null!, "x")));
    }

    [Test]
    public void NullVariableValueThrows()
    {
        Assert.Throws<ArgumentException>(() => _db.WithSessionVariables(new SessionVariable("app.tenant_id", null!)));
    }

    [Test]
    public void NullVariablesArrayOrProviderThrows()
    {
        Assert.Throws<ArgumentNullException>(() => _db.Options.WithSessionVariables((SessionVariable[])null!));
        Assert.Throws<ArgumentNullException>(
            () => _db.Options.WithSessionVariables((Func<IReadOnlyList<SessionVariable>>)null!)
        );
    }

    [Test]
    public void VariablesAreCopiedWhenConfigured()
    {
        var variables = new[] { Tenant(TenantA) };
        var db = _db.WithSessionVariables(variables);
        variables[0] = Tenant(TenantB);

        var rendered = db.Options.RenderSessionVariables();
        Assert.That(rendered!.Parameters[1].Value, Is.EqualTo(TenantA.ToString()));
    }

    // ---- typed tables ----

    [Test]
    public async Task TypedTableIsTenantFiltered()
    {
        var a = _db.WithSessionVariables(Tenant(TenantA));
        var b = _db.WithSessionVariables(Tenant(TenantB));

        Assert.That((await a.Docs.ToArrayAsync()).Select(x => x.Title), Is.EquivalentTo(new[] { "a1", "a2" }));
        Assert.That((await b.Docs.ToArrayAsync()).Select(x => x.Title), Is.EquivalentTo(new[] { "b1" }));
        Assert.That(await _db.Docs.ToArrayAsync(), Is.Empty);

        var filtered = await a.Docs.Where(x => x.Title == "a2").ToArrayAsync();
        Assert.That(filtered.Select(x => x.Id), Is.EqualTo(new[] { 2 }));
    }

    [Test]
    public async Task TypedTableInsertUsesTenantScopedContext()
    {
        var a = _db.WithSessionVariables(Tenant(TenantA));
        await a.Docs.Insert(new RlsDoc(80, TenantA, "typed"));
        Assert.That((await a.Docs.ToArrayAsync()).Select(x => x.Title), Does.Contain("typed"));

        await Assert.ThrowsAsync<PostgresException>(async () =>
            await a.Docs.Insert(new RlsDoc(81, TenantB, "evil"))
        );
    }

    [Test]
    public async Task TypedTableInTransactionIsTenantFiltered()
    {
        var a = _db.WithSessionVariables(Tenant(TenantA));
        await a.Transaction(async tx =>
        {
            await tx.Docs.Insert(new RlsDoc(82, TenantA, "in-tx"));
            var docs = await tx.Docs.ToArrayAsync();
            Assert.That(docs.Select(x => x.Title), Is.EquivalentTo(new[] { "a1", "a2", "in-tx" }));
        });
    }

    // ---- statements generated by the library ----

    [Test]
    public void EnableTenantIsolationRejectsUnsafeInput()
    {
        Assert.Throws<ArgumentException>(
            () => RowLevelSecurity.EnableTenantIsolation("t", sessionVariable: "x'; drop table t; --")
        );
        Assert.Throws<ArgumentException>(
            () => RowLevelSecurity.EnableTenantIsolation("t", sessionVariable: "nodot")
        );
        Assert.Throws<ArgumentException>(
            () => RowLevelSecurity.EnableTenantIsolation("t", tenantColumnType: "uuid; drop table t")
        );
    }

    [Test]
    public void EnableTenantIsolationWithoutDefaultGeneratesFewerStatements()
    {
        var withDefault = RowLevelSecurity.EnableTenantIsolation("t");
        var withoutDefault = RowLevelSecurity.EnableTenantIsolation("t", setColumnDefault: false);
        Assert.That(withDefault, Has.Length.EqualTo(withoutDefault.Length + 1));
    }

    [Test]
    public async Task EnableTenantIsolationIsIdempotentAndSupportsIntegerTenants()
    {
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
            for (var i = 0; i < 2; i++)
            {
                await adminDb.EnableTenantIsolationAsync(
                    "rls_int_docs",
                    tenantColumn: "org_id",
                    tenantColumnType: "integer",
                    sessionVariable: "app.org_id",
                    policyName: "org_isolation"
                );
            }

            var db = _db.WithSessionVariables(("app.org_id", "2"));
            Assert.That(
                await db.Query<string>($"SELECT title FROM rls_int_docs").ToArrayAsync(),
                Is.EqualTo(new[] { "two" })
            );
            await db.NonQuery($"INSERT INTO rls_int_docs (id, title) VALUES ({3}, {"three"})");
            Assert.That(
                await _adminDataSource.CreateCommand("SELECT org_id FROM rls_int_docs WHERE id = 3").ExecuteScalarAsync(),
                Is.EqualTo(2)
            );
            Assert.That(await _db.Query<string>($"SELECT title FROM rls_int_docs").ToArrayAsync(), Is.Empty);
        }
        finally
        {
            await _adminDataSource.CreateCommand("DROP TABLE rls_int_docs").ExecuteNonQueryAsync();
        }
    }

    private record RlsDoc(int Id, Guid TenantId, string Title);

    private class AppDb(DbOptions options) : DbContext(options), IDbContext<AppDb>
    {
        public static AppDb Create(DbOptions options) => new(options);

        public Table<RlsDoc> Docs { get; } = new(options);
    }

    [DbMappers]
    private partial class Mappers;
}
