#region

using Cooke.Gnissel.Npgsql;
using Cooke.Gnissel.Queries;
using Cooke.Gnissel.Typed;
using Npgsql;

#endregion

namespace Cooke.Gnissel.Test;

/// <summary>Transactions made of statements (<c>db.Transaction(params INonQuery[])</c>) and batches.</summary>
public partial class TransactionTests : IClassFixture<ClassLifetime<TransactionTests>>, IOneTimeSetup, IAsyncLifetime
{
    private static NpgsqlDataSource _dataSource = null!;
    private static TestDbContext _db = null!;

    static async Task IOneTimeSetup.OneTimeSetUp()
    {
        _dataSource = Fixture.DataSourceBuilder.Build();
        var adapter = new NpgsqlDbAdapter(_dataSource);
        _db = new TestDbContext(new(adapter, new DbMappers(new SnakeCaseDbNameProvider())));

        await _dataSource
            .CreateCommand(
                """
                    create table stmt_users
                    (
                        id   integer primary key,
                        name text,
                        age  integer
                    );
                """
            )
            .ExecuteNonQueryAsync();
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await _dataSource.CreateCommand("TRUNCATE stmt_users").ExecuteNonQueryAsync();
    }

    static async Task IOneTimeSetup.OneTimeTearDown()
    {
        await _dataSource.CreateCommand("DROP TABLE stmt_users").ExecuteNonQueryAsync();
    }

    private async Task<User[]> AllUsers() =>
        await _db.Query<User>($"SELECT * FROM stmt_users ORDER BY id").ToArrayAsync();

    [Fact]
    public async Task Transaction()
    {
        await _db.Transaction(_db.Users.Insert(new User(1, "Bob", 25)));

        Assert.Equal(new[] { new User(1, "Bob", 25) }, await AllUsers());
    }

    [Fact]
    public async Task TransactionWithMultipleStatements()
    {
        await _db.Transaction(
            _db.Users.Insert(new User(1, "Bob", 25)),
            _db.NonQuery($"INSERT INTO stmt_users (id, name, age) VALUES ({2}, {"Alice"}, {30})"),
            _db.NonQuery($"UPDATE stmt_users SET age = age + 1")
        );

        Assert.Equal(new[] { new User(1, "Bob", 26), new User(2, "Alice", 31) }, await AllUsers());
    }

    [Fact]
    public async Task TransactionFromEnumerable()
    {
        var statements = Enumerable
            .Range(1, 5)
            .Select(i => _db.NonQuery($"INSERT INTO stmt_users (id, name, age) VALUES ({i}, {"u" + i}, {i})"));

        await _db.Transaction(statements);

        Assert.Equal(5, (await AllUsers()).Length);
    }

    [Fact]
    public async Task TransactionAbort()
    {
        await Assert.ThrowsAnyAsync<PostgresException>(async () =>
                await _db.Transaction(
                    _db.Users.Insert(new User(1, "Bob", 25)),
                    _db.Users.Insert(new User(1, "Bob", 25))
                ));

        Assert.Empty(await AllUsers());
    }

    [Fact]
    public async Task TransactionAbortDoesNotUndoEarlierCommittedWork()
    {
        await _db.Transaction(_db.Users.Insert(new User(1, "Bob", 25)));

        await Assert.ThrowsAnyAsync<PostgresException>(async () =>
                await _db.Transaction(
                    _db.Users.Insert(new User(2, "Alice", 30)),
                    _db.Users.Insert(new User(1, "Dup", 1))
                ));

        Assert.Equal(new[] { new User(1, "Bob", 25) }, await AllUsers());
    }

    [Fact]
    public async Task EmptyTransactionIsNoOp()
    {
        await _db.Transaction();
        await _db.Transaction(Array.Empty<INonQuery>());
        Assert.Empty(await AllUsers());
    }

    [Fact]
    public async Task TransactionWithPreCancelledTokenThrowsAndDoesNothing()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await _db.Transaction([_db.Users.Insert(new User(1, "Bob", 25))], cts.Token));
        Assert.Empty(await AllUsers());
    }

    [Fact]
    public async Task BatchExecutesAllStatements()
    {
        await _db.Batch(
            _db.Users.Insert(new User(1, "Bob", 25)),
            _db.Users.Insert(new User(2, "Alice", 30)),
            _db.Users.Insert(new User(3, "Slurf", 35))
        );

        Assert.Equal(3, (await AllUsers()).Length);
    }

    [Fact]
    public async Task BatchReturnsTotalAffectedRows()
    {
        var affected = await _db.Batch(
            _db.Users.Insert(new User(1, "Bob", 25)),
            _db.Users.Insert(new User(2, "Alice", 30)),
            _db.Users.Insert(new User(3, "Slurf", 35))
        );
        Assert.Equal(3, affected);

        affected = await _db.Batch(
            _db.NonQuery($"UPDATE stmt_users SET age = 1 WHERE id < {3}"), // 2
            _db.NonQuery($"DELETE FROM stmt_users WHERE id = {3}"), // 1
            _db.NonQuery($"DELETE FROM stmt_users WHERE id = {99}") // 0
        );
        Assert.Equal(3, affected);
    }

    [Fact]
    public async Task BatchFromEnumerable()
    {
        var affected = await _db.Batch(
            new INonQuery[]
            {
                _db.Users.Insert(new User(1, "Bob", 25)),
                _db.Users.Insert(new User(2, "Alice", 30)),
            }.AsEnumerable()
        );
        Assert.Equal(2, affected);
    }

    [Fact]
    public async Task EmptyBatchIsNoOpReturningZero()
    {
        Assert.Equal(0, await _db.Batch());
        Assert.Equal(0, await _db.Batch(Array.Empty<INonQuery>().AsEnumerable()));
        Assert.Equal(0, await _db.Batch(new List<INonQuery>()));
    }

    [Fact]
    public async Task BatchIsAtomic()
    {
        await Assert.ThrowsAnyAsync<PostgresException>(async () =>
                await _db.Batch(
                    _db.Users.Insert(new User(1, "Bob", 25)),
                    _db.Users.Insert(new User(1, "Dup", 25))
                ));

        Assert.Empty(await AllUsers());
    }

    [Fact]
    public async Task BatchWithPreCancelledTokenThrows()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await _db.Batch([_db.Users.Insert(new User(1, "Bob", 25))], cts.Token));
        Assert.Empty(await AllUsers());
    }

    private class TestDbContext(DbOptions options) : DbContext(options), IDbContext<TestDbContext>
    {
        public static TestDbContext Create(DbOptions options) => new(options);

        public Table<User> Users { get; } = new(new TableOptions(options) { Name = "stmt_users" });
    }

    public record User(int Id, string Name, int Age);

    [DbMappers]
    public partial class DbMappers;
}
