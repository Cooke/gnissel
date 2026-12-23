#region

using Cooke.Gnissel.Npgsql;
using Cooke.Gnissel.Queries;
using Npgsql;

#endregion

namespace Cooke.Gnissel.Test;

public partial class MigrationTests : IClassFixture<ClassLifetime<MigrationTests>>, IOneTimeSetup, IAsyncLifetime
{
    private static NpgsqlDataSource _dataSource = null!;
    private static DbContext _db = null!;

    static Task IOneTimeSetup.OneTimeSetUp()
    {
        _dataSource = Fixture.DataSourceBuilder.Build();
        var adapter = new NpgsqlDbAdapter(_dataSource);
        _db = new DbContext(new(adapter, new DbMappers(new SnakeCaseDbNameProvider())));
        return Task.CompletedTask;
    }

    public async ValueTask InitializeAsync() => await Cleanup();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    static async Task IOneTimeSetup.OneTimeTearDown()
    {
        await Cleanup();
    }

    private static async Task Cleanup() =>
        await _dataSource
            .CreateCommand(
                "DROP TABLE IF EXISTS __migration_history, mig_users, mig_a, mig_b, mig_c"
            )
            .ExecuteNonQueryAsync();

    private static FuncMigration CreateTable(string id, string table) =>
        new(
            id,
            async (db, ct) =>
                await db.NonQuery($"CREATE TABLE {Sql.Id(table)} (id integer primary key)")
                    .ExecuteAsync(ct)
        );

    private Task<bool> TableExists(string table) =>
        _db.QuerySingle<bool>($"SELECT to_regclass({table}) IS NOT NULL").ExecuteAsync().AsTask();

    private async Task<string[]> History() =>
        await _db.Query<string>($"SELECT id FROM __migration_history ORDER BY id").ToArrayAsync();

    [Fact]
    public async Task SqlMigrationExecutesSeveralStatements()
    {
        await _db.Migrate([
            new SqlMigration(
                "a",
                $"CREATE TABLE mig_a (id integer primary key); INSERT INTO mig_a VALUES (1), (2);"
            ),
            new SqlMigration("b", $"INSERT INTO {Sql.Id("mig_a")} VALUES (3)"),
        ]);

        Assert.Equal(3, await _db.QuerySingle<int>($"SELECT count(*)::int FROM mig_a"));
        Assert.Equal(new[] { "a", "b" }, await History());
    }

    // The example of docs/migrations.md
    [Fact]
    public async Task FuncMigrationQueriesAndUpdates()
    {
        await _db.Migrate([
            new SqlMigration("create", $"create table mig_users(id integer primary key); insert into mig_users values (7)"),
            new SqlMigration("add name", $"alter table mig_users add column name text"),
            new FuncMigration("fill names", async (db, ct) =>
            {
                var ids = await db.Query<int>($"select id from mig_users").ToArrayAsync(ct);
                await db.NonQuery($"update mig_users set name = 'user ' || id where id = any({ids})").ExecuteAsync(ct);
            }),
        ]);

        Assert.Equal("user 7", await _db.QuerySingle<string>($"SELECT name FROM mig_users"));
    }

    [Fact]
    public async Task CommandTimeoutOfTheContextAppliesToMigrations()
    {
        var connectionString = Fixture.CreateConnectionStringBuilder();
        connectionString.CommandTimeout = 1;
        await using var dataSource = NpgsqlDataSource.Create(connectionString.ConnectionString);
        var db = new DbContext(new NpgsqlDbAdapter(dataSource), _db.Options.MapperProvider);
        var slow = new SqlMigration("slow", $"SELECT pg_sleep(1.5)");

        await Assert.ThrowsAnyAsync<NpgsqlException>(async () => await db.Migrate([slow]));
        await db.WithCommandTimeout(TimeSpan.FromSeconds(20)).Migrate([slow]);

        Assert.Equal(new[] { "slow" }, await History());
    }

    [Fact]
    public async Task WaitingForAnotherMigratorIsNotLimitedByTheCommandTimeout()
    {
        var first = _db.Migrate([new SqlMigration("slow", $"SELECT pg_sleep(2.5)")]).AsTask();
        await Task.Delay(300);
        await _db.WithCommandTimeout(TimeSpan.FromSeconds(1))
            .Migrate([new SqlMigration("slow", $"SELECT 1"), new SqlMigration("next", $"SELECT 1")]);
        await first;

        Assert.Equal(new[] { "next", "slow" }, await History());
    }

    [Fact]
    public async Task Migrate()
    {
        var migrations = new List<FuncMigration>()
        {
            new FuncMigration(
                "create users table",
                async (db, ct) =>
                    await db.NonQuery(
                            $"""
                                create table mig_users
                                (
                                    id   integer primary key generated always as identity
                                );
                            """
                        )
                        .ExecuteAsync(ct)
            ),
        };
        await _db.Migrate(migrations);
        Assert.Null(await Record.ExceptionAsync(async () =>
            await _db.Query<string>($"SELECT id FROM mig_users").ToArrayAsync()));

        await Assert.ThrowsAsync<PostgresException>(async () => await _db.Query<string>($"SELECT name FROM mig_users").ToArrayAsync());

        migrations.Add(
            new FuncMigration(
                "add name to users table",
                async (db, ct) =>
                    await db.NonQuery($"ALTER TABLE mig_users ADD COLUMN name text")
                        .ExecuteAsync(ct)
            )
        );

        await _db.Migrate(migrations);
        Assert.Null(await Record.ExceptionAsync(async () =>
            await _db.Query<string>($"SELECT name FROM mig_users").ToArrayAsync()));
        Assert.Equal(new[] { "add name to users table", "create users table" }, await History());
    }

    [Fact]
    public async Task RerunAppliesEachMigrationOnce()
    {
        var runs = 0;
        var migrations = new List<Migration>
        {
            new FuncMigration(
                "m1",
                async (db, ct) =>
                {
                    runs++;
                    await db.NonQuery($"CREATE TABLE mig_a (id integer primary key)")
                        .ExecuteAsync(ct);
                }
            ),
            new FuncMigration(
                "m2",
                async (db, ct) =>
                {
                    runs++;
                    await db.NonQuery($"CREATE TABLE mig_b (id integer primary key)")
                        .ExecuteAsync(ct);
                }
            ),
        };

        await _db.Migrate(migrations);
        await _db.Migrate(migrations);
        await _db.Migrate(migrations);

        Assert.Equal(2, runs);
        Assert.Equal(new[] { "m1", "m2" }, await History());
    }

    [Fact]
    public async Task MigrateWithNoMigrationsCreatesHistoryOnly()
    {
        await _db.Migrate(new List<Migration>());
        Assert.Empty(await History());
    }

    [Fact]
    public async Task FailingMigrationRollsBackAndIsNotRecorded()
    {
        var failing = new FuncMigration(
            "m2",
            async (db, ct) =>
            {
                await db.NonQuery($"CREATE TABLE mig_b (id integer primary key)").ExecuteAsync(ct);
                throw new InvalidOperationException("migration failed");
            }
        );
        var notReached = new FuncMigration("m3", (_, _) => throw new Xunit.Sdk.XunitException("m3 must not run"));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await _db.Migrate([CreateTable("m1", "mig_a"), failing, notReached])
        );
        Assert.Equal("migration failed", ex!.Message);

        Assert.True(await TableExists("mig_a"), "earlier migration stays applied");
        Assert.False(await TableExists("mig_b"), "failing migration is rolled back");
        Assert.Equal(new[] { "m1" }, await History());

        // The lock was released and the failed migration is retried when fixed
        await _db.Migrate([CreateTable("m1", "mig_a"), CreateTable("m2", "mig_b"), CreateTable("m3", "mig_c")]);
        Assert.Equal(new[] { "m1", "m2", "m3" }, await History());
        Assert.True(await TableExists("mig_b"));
        Assert.True(await TableExists("mig_c"));
    }

    [Fact]
    public async Task ConcurrentMigrateAppliesEachMigrationExactlyOnce()
    {
        var runs = 0;
        var migrations = new List<Migration>
        {
            new FuncMigration(
                "m1",
                async (db, ct) =>
                {
                    Interlocked.Increment(ref runs);
                    await Task.Delay(300, ct); // widen the race window
                    await db.NonQuery($"CREATE TABLE mig_a (id integer primary key)")
                        .ExecuteAsync(ct);
                }
            ),
            new FuncMigration(
                "m2",
                async (db, ct) =>
                {
                    Interlocked.Increment(ref runs);
                    await db.NonQuery($"CREATE TABLE mig_b (id integer primary key)")
                        .ExecuteAsync(ct);
                }
            ),
        };

        var contexts = Enumerable
            .Range(0, 4)
            .Select(_ => new DbContext(new(new NpgsqlDbAdapter(_dataSource), new DbMappers(new SnakeCaseDbNameProvider()))))
            .ToArray();
        await Task.WhenAll(contexts.Select(c => Task.Run(async () => await c.Migrate(migrations))));

        Assert.Equal(2, runs);
        Assert.Equal(new[] { "m1", "m2" }, await History());
    }

    [Fact]
    public async Task PreCancelledTokenThrows()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var runs = 0;
        var migration = new FuncMigration("m1", (_, _) => { runs++; return ValueTask.CompletedTask; });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await _db.Migrate([migration], cts.Token));
        Assert.Equal(0, runs);
    }

    [DbMappers]
    private partial class DbMappers;
}
