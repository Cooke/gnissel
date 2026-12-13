#region

using System.Data;
using Cooke.Gnissel.Npgsql;
using Npgsql;

#endregion

namespace Cooke.Gnissel.Test;

/// <summary><c>WithCommandTimeout</c>, and transactions with an isolation level on any context.</summary>
public partial class CommandTimeoutAndIsolationTests
    : IClassFixture<ClassLifetime<CommandTimeoutAndIsolationTests>>,
        IOneTimeSetup
{
    private static NpgsqlDataSource _dataSource = null!;
    private static DbContext _db = null!;

    static async Task IOneTimeSetup.OneTimeSetUp()
    {
        _dataSource = Fixture.DataSourceBuilder.Build();
        _db = new DbContext(new(new NpgsqlDbAdapter(_dataSource), new DbMappers(new SnakeCaseDbNameProvider())));
        await _db.NonQuery($"CREATE TABLE timeout_items (id integer primary key)");
    }

    static async Task IOneTimeSetup.OneTimeTearDown()
    {
        await _db.NonQuery($"DROP TABLE timeout_items");
        await _dataSource.DisposeAsync();
    }

    private static bool IsTimeout(Exception e) => e is NpgsqlException { InnerException: TimeoutException };

    [Fact]
    public async Task CommandTimeoutAppliesToStatements()
    {
        var db = _db.WithCommandTimeout(TimeSpan.FromSeconds(1));

        var exception = await Assert.ThrowsAnyAsync<NpgsqlException>(async () =>
            await db.NonQuery($"SELECT pg_sleep(3)")
        );
        Assert.True(IsTimeout(exception), exception.ToString());

        exception = await Assert.ThrowsAnyAsync<NpgsqlException>(async () =>
            await db.QuerySingle<int>($"SELECT 1 FROM pg_sleep(3)")
        );
        Assert.True(IsTimeout(exception), exception.ToString());
    }

    [Fact]
    public async Task CommandTimeoutAppliesToBatches()
    {
        var db = _db.WithCommandTimeout(TimeSpan.FromSeconds(1));

        var exception = await Assert.ThrowsAnyAsync<NpgsqlException>(async () =>
            await db.Batch(db.NonQuery($"SELECT pg_sleep(0.6)"), db.NonQuery($"SELECT pg_sleep(0.6)"))
        );
        Assert.True(IsTimeout(exception), exception.ToString());
    }

    [Fact]
    public async Task LongerCommandTimeoutAllowsLongBatch()
    {
        // The connection's default here is 1 s; the context waits longer
        var csb = Fixture.CreateConnectionStringBuilder();
        csb.CommandTimeout = 1;
        await using var dataSource = new NpgsqlDataSourceBuilder(csb.ConnectionString).Build();
        var db = new DbContext(new(new NpgsqlDbAdapter(dataSource), new DbMappers(new SnakeCaseDbNameProvider())));

        await Assert.ThrowsAnyAsync<NpgsqlException>(async () =>
            await db.Batch(db.NonQuery($"SELECT pg_sleep(0.7)"), db.NonQuery($"SELECT pg_sleep(0.7)"))
        );

        var patient = db.WithCommandTimeout(TimeSpan.FromSeconds(10));
        await patient.Batch(patient.NonQuery($"SELECT pg_sleep(0.7)"), patient.NonQuery($"SELECT pg_sleep(0.7)"));
    }

    [Fact]
    public async Task CommandTimeoutIsKeptInTransactionsAndWithSessionVariables()
    {
        var db = _db.WithCommandTimeout(TimeSpan.FromSeconds(1)).WithSessionVariables(("app.x", "1"));
        Assert.Equal(1, db.Options.CommandTimeoutSeconds);

        int? seconds = null;
        Exception? caught = null;
        try
        {
            await db.Transaction(async tx =>
            {
                seconds = tx.Options.CommandTimeoutSeconds;
                try
                {
                    await tx.NonQuery($"SELECT pg_sleep(3)");
                }
                catch (Exception e)
                {
                    caught = e;
                }
            });
        }
        catch (Exception) when (caught is not null)
        {
            // The transaction cannot commit after the timeout
        }

        Assert.Equal(1, seconds);
        Assert.NotNull(caught);
        Assert.True(IsTimeout(caught), caught.ToString());

        Assert.Null(db.Options.WithoutCommandTimeout().CommandTimeoutSeconds);
    }

    [Fact]
    public void CommandTimeoutIsRoundedUpAndValidated()
    {
        Assert.Equal(2, _db.WithCommandTimeout(TimeSpan.FromMilliseconds(1500)).Options.CommandTimeoutSeconds);
        Assert.Equal(0, _db.WithCommandTimeout(Timeout.InfiniteTimeSpan).Options.CommandTimeoutSeconds);
        Assert.Throws<ArgumentOutOfRangeException>(() => _db.WithCommandTimeout(TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => _db.WithCommandTimeout(TimeSpan.FromSeconds(-1)));
    }

    [Fact]
    public async Task TransactionWithIsolationLevelOnContextWithoutIDbContext()
    {
        var db = new PlainContext(_db.Options);

        var (isolation, readOnly) = await db.Transaction(
            async tx =>
            {
                return (
                    await tx.QuerySingle<string>($"SELECT current_setting('transaction_isolation')"),
                    await tx.QuerySingle<string>($"SELECT current_setting('transaction_read_only')")
                );
            },
            TransactionOptions.ReadOnlyRepeatableRead
        );

        Assert.Equal("repeatable read", isolation);
        Assert.Equal("on", readOnly);
    }

    [Fact]
    public async Task TransactionOnContextWithoutIDbContextCommitsAndRollsBack()
    {
        var db = new PlainContext(_db.Options);

        await db.Transaction(async tx => await tx.NonQuery($"INSERT INTO timeout_items VALUES (1)"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            db.Transaction(async tx =>
            {
                await tx.NonQuery($"INSERT INTO timeout_items VALUES (2)");
                throw new InvalidOperationException();
            })
        );

        Assert.Equal(
            new[] { 1 },
            await _db.Query<int>($"SELECT id FROM timeout_items").ToArrayAsync()
        );
        await _db.NonQuery($"DELETE FROM timeout_items");
    }

    [Fact]
    public async Task SnapshotSeesOneStateWhileOthersWrite()
    {
        await _db.NonQuery($"INSERT INTO timeout_items VALUES (1)");

        var counts = await _db.Transaction(
            async tx =>
            {
                var before = await tx.QuerySingle<int>($"SELECT count(*)::int FROM timeout_items");
                await _db.NonQuery($"INSERT INTO timeout_items VALUES (2)"); // another connection
                var after = await tx.QuerySingle<int>($"SELECT count(*)::int FROM timeout_items");
                return (before, after);
            },
            IsolationLevel.RepeatableRead
        );

        Assert.Equal((1, 1), counts);
        await _db.NonQuery($"DELETE FROM timeout_items");
    }

    public static TheoryData<string, string, string, string> Presets =>
        new()
        {
            { nameof(TransactionOptions.ReadCommitted), "read committed", "off", "off" },
            { nameof(TransactionOptions.RepeatableRead), "repeatable read", "off", "off" },
            { nameof(TransactionOptions.Serializable), "serializable", "off", "off" },
            { nameof(TransactionOptions.ReadOnlyReadCommitted), "read committed", "on", "off" },
            { nameof(TransactionOptions.ReadOnlyRepeatableRead), "repeatable read", "on", "off" },
            { nameof(TransactionOptions.ReadOnlySerializable), "serializable", "on", "off" },
            { nameof(TransactionOptions.ReadOnlySerializableDeferrable), "serializable", "on", "on" },
        };

    private static TransactionOptions Preset(string name) =>
        name switch
        {
            nameof(TransactionOptions.ReadCommitted) => TransactionOptions.ReadCommitted,
            nameof(TransactionOptions.RepeatableRead) => TransactionOptions.RepeatableRead,
            nameof(TransactionOptions.Serializable) => TransactionOptions.Serializable,
            nameof(TransactionOptions.ReadOnlyReadCommitted) => TransactionOptions.ReadOnlyReadCommitted,
            nameof(TransactionOptions.ReadOnlyRepeatableRead) => TransactionOptions.ReadOnlyRepeatableRead,
            nameof(TransactionOptions.ReadOnlySerializable) => TransactionOptions.ReadOnlySerializable,
            nameof(TransactionOptions.ReadOnlySerializableDeferrable) =>
                TransactionOptions.ReadOnlySerializableDeferrable,
            _ => throw new ArgumentOutOfRangeException(nameof(name)),
        };

    [Theory]
    [MemberData(nameof(Presets))]
    public async Task PresetsStartTheTransactionWithTheirMode(
        string preset,
        string isolation,
        string readOnly,
        string deferrable
    )
    {
        // Session variables are sent in front of every statement: the mode must still come first
        var db = _db.WithSessionVariables(("app.preset", preset));

        var settings = await db.Transaction(
            async tx =>
                await tx.QuerySingle<(string, string, string, string)>(
                    $"SELECT current_setting('transaction_isolation'), current_setting('transaction_read_only'), current_setting('transaction_deferrable'), current_setting('app.preset')"
                ),
            Preset(preset)
        );

        Assert.Equal((isolation, readOnly, deferrable, preset), settings);
    }

    [Fact]
    public async Task ReadOnlyTransactionRejectsWrites()
    {
        var exception = await Assert.ThrowsAsync<PostgresException>(() =>
            _db.Transaction(
                async tx => await tx.NonQuery($"INSERT INTO timeout_items VALUES (1)"),
                new TransactionOptions { ReadOnly = true }
            )
        );

        Assert.Equal(PostgresErrorCodes.ReadOnlySqlTransaction, exception.SqlState);
        Assert.Equal(0, await _db.QuerySingle<int>($"SELECT count(*)::int FROM timeout_items"));
    }

    [Fact]
    public async Task IsolationLevelConvertsToOptions()
    {
        TransactionOptions options = IsolationLevel.Serializable;

        Assert.Equal(TransactionOptions.Serializable, options);
        Assert.Equal(IsolationLevel.Unspecified, default(TransactionOptions).IsolationLevel);
        Assert.Equal(new TransactionOptions(), (TransactionOptions)IsolationLevel.Unspecified);
        Assert.False(options.HasTransactionMode);
        Assert.Equal(
            "serializable",
            await _db.Transaction(
                async tx => await tx.QuerySingle<string>($"SELECT current_setting('transaction_isolation')"),
                IsolationLevel.Serializable
            )
        );
    }

    /// <summary>A derived context that does not implement IDbContext&lt;TSelf&gt;.</summary>
    private class PlainContext(DbOptions options) : DbContext(options);

    [DbMappers]
    private partial class DbMappers;
}
