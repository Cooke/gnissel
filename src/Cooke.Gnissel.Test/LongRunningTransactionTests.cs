#region

using System.Data;
using Cooke.Gnissel.Npgsql;
using Cooke.Gnissel.Queries;
using Cooke.Gnissel.Typed;
using Npgsql;

#endregion

namespace Cooke.Gnissel.Test;

/// <summary>Transactions made with <c>db.Transaction(async tx => ...)</c>.</summary>
public partial class LongRunningTransactionTests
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
                    create table long_users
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
        await _dataSource.CreateCommand("TRUNCATE long_users").ExecuteNonQueryAsync();
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        await _dataSource.CreateCommand("DROP TABLE long_users").ExecuteNonQueryAsync();
    }

    private async Task<User[]> AllUsers() =>
        await _db.Query<User>($"SELECT * FROM long_users ORDER BY id").ToArrayAsync();

    [Test]
    public async Task Transaction()
    {
        await _db.Transaction(async trans => await trans.Users.Insert(new User(1, "Bob", 25)));

        Assert.That(await AllUsers(), Is.EqualTo(new[] { new User(1, "Bob", 25) }));
    }

    [Test]
    public async Task TransactionReturningResult()
    {
        var count = await _db.Transaction(async tx =>
        {
            await tx.Users.Insert(new User(1, "Bob", 25));
            await tx.Users.Insert(new User(2, "Alice", 30));
            return await tx.QuerySingle<int>($"SELECT count(*)::int FROM long_users");
        });

        Assert.That(count, Is.EqualTo(2));
        Assert.That(await AllUsers(), Has.Length.EqualTo(2));
    }

    [Test]
    public async Task TransactionCanReadItsOwnWritesBeforeCommit()
    {
        await _db.Transaction(async tx =>
        {
            await tx.Users.Insert(new User(1, "Bob", 25));

            Assert.That(
                await tx.Query<User>($"SELECT * FROM long_users").ToArrayAsync(),
                Is.EqualTo(new[] { new User(1, "Bob", 25) })
            );
            // another connection does not see uncommitted data
            Assert.That(await AllUsers(), Is.Empty);
        });

        Assert.That(await AllUsers(), Has.Length.EqualTo(1));
    }

    [Test]
    public async Task TransactionRollsBackWhenActionThrows()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await _db.Transaction(async tx =>
            {
                await tx.Users.Insert(new User(1, "Bob", 25));
                throw new InvalidOperationException("boom");
            })
        );
        Assert.That(ex!.Message, Is.EqualTo("boom"));

        Assert.That(await AllUsers(), Is.Empty);
    }

    [Test]
    public async Task ResultReturningTransactionRollsBackWhenActionThrows()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await _db.Transaction<TestDbContext, int>(async tx =>
            {
                await tx.Users.Insert(new User(1, "Bob", 25));
                throw new InvalidOperationException("boom");
            })
        );

        Assert.That(await AllUsers(), Is.Empty);
    }

    [Test]
    public async Task TransactionRollsBackOnDatabaseError()
    {
        await Assert.ThrowsAsync<PostgresException>(async () =>
            await _db.Transaction(async trans =>
            {
                await trans.Users.Insert(new User(1, "Bob", 25));
                await trans.Users.Insert(new User(1, "Bob", 25));
            })
        );

        Assert.That(await AllUsers(), Is.Empty);
    }

    [Test]
    public async Task TransactionConnectionIsReusableAfterRollback()
    {
        // pool size 1 would deadlock if the connection was not returned
        var csb = Fixture.CreateConnectionStringBuilder();
        csb.MaxPoolSize = 1;
        csb.Timeout = 5;
        await using var singleConnection = new NpgsqlDataSourceBuilder(csb.ConnectionString).Build();
        var db = new TestDbContext(
            new(new NpgsqlDbAdapter(singleConnection), new DbMappers(new SnakeCaseDbNameProvider()))
        );

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await db.Transaction(async tx =>
            {
                await tx.Users.Insert(new User(1, "Bob", 25));
                throw new InvalidOperationException("boom");
            })
        );
        Assert.That(await db.Query<User>($"SELECT * FROM long_users").ToArrayAsync(), Is.Empty);

        await db.Transaction(async tx => await tx.Users.Insert(new User(1, "Bob", 25)));
        Assert.That(await db.Query<User>($"SELECT * FROM long_users").ToArrayAsync(), Has.Length.EqualTo(1));
    }

    [Test]
    public async Task NestedTransactionJoinsOuterTransaction()
    {
        await _db.Transaction(async outer =>
        {
            await outer.Users.Insert(new User(1, "Bob", 25));
            await outer.Transaction(async inner =>
            {
                await inner.Users.Insert(new User(2, "Alice", 30));
            });

            // inner work is visible to the outer transaction but nothing is committed yet
            Assert.That(await outer.Query<int>($"SELECT count(*)::int FROM long_users").ToArrayAsync(), Is.EqualTo(new[] { 2 }));
            Assert.That(await AllUsers(), Is.Empty);
        });

        Assert.That(await AllUsers(), Has.Length.EqualTo(2));
    }

    [Test]
    public async Task OuterRollbackUndoesNestedWork()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await _db.Transaction(async outer =>
            {
                await outer.Transaction(async inner => await inner.Users.Insert(new User(2, "Alice", 30)));
                await outer.Users.Insert(new User(1, "Bob", 25));
                throw new InvalidOperationException("outer failed");
            })
        );

        Assert.That(await AllUsers(), Is.Empty);
    }

    [Test]
    public async Task NestedTransactionFailureRollsBackOuterWhenPropagated()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await _db.Transaction(async outer =>
            {
                await outer.Users.Insert(new User(1, "Bob", 25));
                await outer.Transaction(async inner =>
                {
                    await inner.Users.Insert(new User(2, "Alice", 30));
                    throw new InvalidOperationException("inner failed");
                });
            })
        );

        Assert.That(await AllUsers(), Is.Empty);
    }

    [Test]
    public async Task NestedTransactionReturnsResult()
    {
        var result = await _db.Transaction(async outer =>
        {
            var inner = await outer.Transaction(async tx =>
            {
                await tx.Users.Insert(new User(1, "Bob", 25));
                return await tx.QuerySingle<string>($"SELECT name FROM long_users");
            });
            return inner + "!";
        });

        Assert.That(result, Is.EqualTo("Bob!"));
    }

    [TestCase(IsolationLevel.Unspecified, "read committed")]
    [TestCase(IsolationLevel.ReadCommitted, "read committed")]
    [TestCase(IsolationLevel.RepeatableRead, "repeatable read")]
    [TestCase(IsolationLevel.Serializable, "serializable")]
    public async Task IsolationLevelIsApplied(IsolationLevel level, string expected)
    {
        var actual = await _db.Transaction(
            async tx => await tx.QuerySingle<string>($"SHOW transaction_isolation"),
            level
        );
        Assert.That(actual, Is.EqualTo(expected));
    }

    [Test]
    public async Task IsolationLevelOverloadWithoutResultCommits()
    {
        await _db.Transaction(
            async tx => await tx.Users.Insert(new User(1, "Bob", 25)),
            IsolationLevel.Serializable
        );
        Assert.That(await AllUsers(), Has.Length.EqualTo(1));
    }

    [Test]
    public async Task PreCancelledTokenThrowsOperationCanceled()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThatAsync(
            async () =>
                await _db.Transaction(
                    async tx => await tx.Users.Insert(new User(1, "Bob", 25)),
                    cancellationToken: cts.Token
                ),
            Throws.InstanceOf<OperationCanceledException>()
        );
        Assert.That(await AllUsers(), Is.Empty);
    }

    [Test]
    public async Task CancellationDuringTransactionRollsBack()
    {
        using var cts = new CancellationTokenSource();

        await Assert.ThatAsync(
            async () =>
                await _db.Transaction(
                    async tx =>
                    {
                        await tx.Users.Insert(new User(1, "Bob", 25));
                        await cts.CancelAsync();
                        await tx.Query<int>($"SELECT 1").ToArrayAsync(cts.Token);
                    },
                    cancellationToken: cts.Token
                ),
            Throws.InstanceOf<OperationCanceledException>()
        );
        Assert.That(await AllUsers(), Is.Empty);
    }

    [Test]
    public async Task NullActionThrows()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(async () =>
            await _db.Transaction((Func<TestDbContext, Task>)null!)
        );
    }

    [Test]
    public async Task BatchInTransaction()
    {
        await _db.Transaction(async trans =>
        {
            await trans.Batch(
                trans.Users.Insert(new User(1, "Bob", 25)),
                trans.Users.Insert(new User(2, "Alice", 30)),
                trans.Users.Insert(new User(3, "Slurf", 35))
            );
        });

        Assert.That(
            await AllUsers(),
            Is.EqualTo(new[] { new User(1, "Bob", 25), new User(2, "Alice", 30), new User(3, "Slurf", 35) })
        );
    }

    [Test]
    public async Task BatchInTransactionReturnsAffectedRows()
    {
        var affected = await _db.Transaction(async tx =>
            await tx.Batch(
                tx.Users.Insert(new User(1, "Bob", 25)),
                tx.Users.Insert(new User(2, "Alice", 30))
            )
        );
        Assert.That(affected, Is.EqualTo(2));
    }

    [Test]
    public async Task BatchInTransactionAbort()
    {
        await Assert.ThrowsAsync<PostgresException>(async () =>
            await _db.Transaction(async trans =>
            {
                await trans.Batch(
                    trans.Users.Insert(new User(1, "Bob", 25)),
                    trans.Users.Insert(new User(2, "Alice", 30)),
                    trans.Users.Insert(new User(3, "Slurf", 35))
                );

                await trans.Users.Insert(new User(3, "Slurf", 35)); // Throws on colliding id
            })
        );

        Assert.That(await AllUsers(), Is.Empty);
    }

    [Test]
    public async Task TransactionAbort()
    {
        await Assert.ThrowsAsync<PostgresException>(async () =>
            await _db.Transaction(async trans =>
            {
                await trans.Users.Insert(new User(1, "Bob", 25));
                await trans.Users.Insert(new User(1, "Bob", 25));
            })
        );

        Assert.That(await AllUsers(), Is.Empty);
    }

    [Test]
    public async Task ConcurrentTransactionsAreIndependent()
    {
        await Task.WhenAll(
            Enumerable
                .Range(1, 20)
                .Select(i =>
                    _db.Transaction(async tx =>
                    {
                        await tx.Users.Insert(new User(i, "u" + i, i));
                        if (i % 2 == 0)
                        {
                            throw new InvalidOperationException("even");
                        }
                    }).ContinueWith(_ => { })
                )
        );

        var ids = (await AllUsers()).Select(x => x.Id);
        Assert.That(ids, Is.EqualTo(Enumerable.Range(1, 20).Where(i => i % 2 == 1)));
    }

    private class TestDbContext(DbOptions options) : DbContext(options), IDbContext<TestDbContext>
    {
        public static TestDbContext Create(DbOptions options) => new(options);

        public Table<User> Users { get; } = new(new TableOptions(options) { Name = "long_users" });
    }

    public record User(int Id, string Name, int Age);

    [DbMappers]
    private partial class DbMappers;
}
