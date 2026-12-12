#region

using Cooke.Gnissel.Npgsql;
using Cooke.Gnissel.Queries;
using Npgsql;

#endregion

namespace Cooke.Gnissel.Test;

public partial class MigrationTests
{
    private readonly NpgsqlDataSource _dataSource = Fixture.DataSourceBuilder.Build();
    private DbContext _db = null!;

    [OneTimeSetUp]
    public void Setup()
    {
        var adapter = new NpgsqlDbAdapter(_dataSource);
        _db = new DbContext(new(adapter, new DbMappers(new SnakeCaseDbNameProvider())));
    }

    [SetUp]
    public Task SetUp() => Cleanup();

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        await Cleanup();
    }

    private async Task Cleanup() =>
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

    [Test]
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
        await Assert.DoesNotThrowAsync(async () =>
            await _db.Query<string>($"SELECT id FROM mig_users").ToArrayAsync()
        );

        await Assert.ThatAsync(
            async () => await _db.Query<string>($"SELECT name FROM mig_users").ToArrayAsync(),
            Throws.TypeOf<PostgresException>()
        );

        migrations.Add(
            new FuncMigration(
                "add name to users table",
                async (db, ct) =>
                    await db.NonQuery($"ALTER TABLE mig_users ADD COLUMN name text")
                        .ExecuteAsync(ct)
            )
        );

        await _db.Migrate(migrations);
        await Assert.DoesNotThrowAsync(async () =>
            await _db.Query<string>($"SELECT name FROM mig_users").ToArrayAsync()
        );
        Assert.That(
            await History(),
            Is.EqualTo(new[] { "add name to users table", "create users table" })
        );
    }

    [Test]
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

        Assert.That(runs, Is.EqualTo(2));
        Assert.That(await History(), Is.EqualTo(new[] { "m1", "m2" }));
    }

    [Test]
    public async Task MigrateWithNoMigrationsCreatesHistoryOnly()
    {
        await _db.Migrate(new List<Migration>());
        Assert.That(await History(), Is.Empty);
    }

    [Test]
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
        var notReached = new FuncMigration("m3", (_, _) => throw new AssertionException("m3 must not run"));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await _db.Migrate([CreateTable("m1", "mig_a"), failing, notReached])
        );
        Assert.That(ex!.Message, Is.EqualTo("migration failed"));

        Assert.That(await TableExists("mig_a"), Is.True, "earlier migration stays applied");
        Assert.That(await TableExists("mig_b"), Is.False, "failing migration is rolled back");
        Assert.That(await History(), Is.EqualTo(new[] { "m1" }));

        // The lock was released and the failed migration is retried when fixed
        await _db.Migrate([CreateTable("m1", "mig_a"), CreateTable("m2", "mig_b"), CreateTable("m3", "mig_c")]);
        Assert.That(await History(), Is.EqualTo(new[] { "m1", "m2", "m3" }));
        Assert.That(await TableExists("mig_b"), Is.True);
        Assert.That(await TableExists("mig_c"), Is.True);
    }

    [Test]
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

        Assert.That(runs, Is.EqualTo(2));
        Assert.That(await History(), Is.EqualTo(new[] { "m1", "m2" }));
    }

    [Test]
    public async Task PreCancelledTokenThrows()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var runs = 0;
        var migration = new FuncMigration("m1", (_, _) => { runs++; return ValueTask.CompletedTask; });

        await Assert.ThatAsync(
            async () => await _db.Migrate([migration], cts.Token),
            Throws.InstanceOf<OperationCanceledException>()
        );
        Assert.That(runs, Is.EqualTo(0));
    }

    [DbMappers]
    private partial class DbMappers;
}
