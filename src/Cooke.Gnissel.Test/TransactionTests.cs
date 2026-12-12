#region

using Cooke.Gnissel.Npgsql;
using Cooke.Gnissel.Queries;
using Cooke.Gnissel.Typed;
using Npgsql;

#endregion

namespace Cooke.Gnissel.Test;

/// <summary>Transactions made of statements (<c>db.Transaction(params INonQuery[])</c>) and batches.</summary>
public partial class TransactionTests
{
    private readonly NpgsqlDataSource _dataSource = Fixture.DataSourceBuilder.Build();
    private TestDbContext _db = null!;

    [OneTimeSetUp]
    public async Task Setup()
    {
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

    [TearDown]
    public async Task TearDown()
    {
        await _dataSource.CreateCommand("TRUNCATE stmt_users").ExecuteNonQueryAsync();
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        await _dataSource.CreateCommand("DROP TABLE stmt_users").ExecuteNonQueryAsync();
    }

    private async Task<User[]> AllUsers() =>
        await _db.Query<User>($"SELECT * FROM stmt_users ORDER BY id").ToArrayAsync();

    [Test]
    public async Task Transaction()
    {
        await _db.Transaction(_db.Users.Insert(new User(1, "Bob", 25)));

        Assert.That(await AllUsers(), Is.EqualTo(new[] { new User(1, "Bob", 25) }));
    }

    [Test]
    public async Task TransactionWithMultipleStatements()
    {
        await _db.Transaction(
            _db.Users.Insert(new User(1, "Bob", 25)),
            _db.NonQuery($"INSERT INTO stmt_users (id, name, age) VALUES ({2}, {"Alice"}, {30})"),
            _db.NonQuery($"UPDATE stmt_users SET age = age + 1")
        );

        Assert.That(
            await AllUsers(),
            Is.EqualTo(new[] { new User(1, "Bob", 26), new User(2, "Alice", 31) })
        );
    }

    [Test]
    public async Task TransactionFromEnumerable()
    {
        var statements = Enumerable
            .Range(1, 5)
            .Select(i => _db.NonQuery($"INSERT INTO stmt_users (id, name, age) VALUES ({i}, {"u" + i}, {i})"));

        await _db.Transaction(statements);

        Assert.That(await AllUsers(), Has.Length.EqualTo(5));
    }

    [Test]
    public async Task TransactionAbort()
    {
        await Assert.ThatAsync(
            async () =>
                await _db.Transaction(
                    _db.Users.Insert(new User(1, "Bob", 25)),
                    _db.Users.Insert(new User(1, "Bob", 25))
                ),
            Throws.InstanceOf<PostgresException>()
        );

        Assert.That(await AllUsers(), Is.Empty);
    }

    [Test]
    public async Task TransactionAbortDoesNotUndoEarlierCommittedWork()
    {
        await _db.Transaction(_db.Users.Insert(new User(1, "Bob", 25)));

        await Assert.ThatAsync(
            async () =>
                await _db.Transaction(
                    _db.Users.Insert(new User(2, "Alice", 30)),
                    _db.Users.Insert(new User(1, "Dup", 1))
                ),
            Throws.InstanceOf<PostgresException>()
        );

        Assert.That(await AllUsers(), Is.EqualTo(new[] { new User(1, "Bob", 25) }));
    }

    [Test]
    public async Task EmptyTransactionIsNoOp()
    {
        await _db.Transaction();
        await _db.Transaction(Array.Empty<INonQuery>());
        Assert.That(await AllUsers(), Is.Empty);
    }

    [Test]
    public async Task TransactionWithPreCancelledTokenThrowsAndDoesNothing()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThatAsync(
            async () =>
                await _db.Transaction([_db.Users.Insert(new User(1, "Bob", 25))], cts.Token),
            Throws.InstanceOf<OperationCanceledException>()
        );
        Assert.That(await AllUsers(), Is.Empty);
    }

    [Test]
    public async Task BatchExecutesAllStatements()
    {
        await _db.Batch(
            _db.Users.Insert(new User(1, "Bob", 25)),
            _db.Users.Insert(new User(2, "Alice", 30)),
            _db.Users.Insert(new User(3, "Slurf", 35))
        );

        Assert.That(await AllUsers(), Has.Length.EqualTo(3));
    }

    [Test]
    public async Task BatchReturnsTotalAffectedRows()
    {
        var affected = await _db.Batch(
            _db.Users.Insert(new User(1, "Bob", 25)),
            _db.Users.Insert(new User(2, "Alice", 30)),
            _db.Users.Insert(new User(3, "Slurf", 35))
        );
        Assert.That(affected, Is.EqualTo(3));

        affected = await _db.Batch(
            _db.NonQuery($"UPDATE stmt_users SET age = 1 WHERE id < {3}"), // 2
            _db.NonQuery($"DELETE FROM stmt_users WHERE id = {3}"), // 1
            _db.NonQuery($"DELETE FROM stmt_users WHERE id = {99}") // 0
        );
        Assert.That(affected, Is.EqualTo(3));
    }

    [Test]
    public async Task BatchFromEnumerable()
    {
        var affected = await _db.Batch(
            new INonQuery[]
            {
                _db.Users.Insert(new User(1, "Bob", 25)),
                _db.Users.Insert(new User(2, "Alice", 30)),
            }.AsEnumerable()
        );
        Assert.That(affected, Is.EqualTo(2));
    }

    [Test]
    public async Task EmptyBatchIsNoOpReturningZero()
    {
        Assert.That(await _db.Batch(), Is.EqualTo(0));
        Assert.That(await _db.Batch(Array.Empty<INonQuery>().AsEnumerable()), Is.EqualTo(0));
        Assert.That(await _db.Batch(new List<INonQuery>()), Is.EqualTo(0));
    }

    [Test]
    public async Task BatchIsAtomic()
    {
        await Assert.ThatAsync(
            async () =>
                await _db.Batch(
                    _db.Users.Insert(new User(1, "Bob", 25)),
                    _db.Users.Insert(new User(1, "Dup", 25))
                ),
            Throws.InstanceOf<PostgresException>()
        );

        Assert.That(await AllUsers(), Is.Empty);
    }

    [Test]
    public async Task BatchWithPreCancelledTokenThrows()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThatAsync(
            async () => await _db.Batch([_db.Users.Insert(new User(1, "Bob", 25))], cts.Token),
            Throws.InstanceOf<OperationCanceledException>()
        );
        Assert.That(await AllUsers(), Is.Empty);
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
