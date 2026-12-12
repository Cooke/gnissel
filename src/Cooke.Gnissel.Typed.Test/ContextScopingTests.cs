using Cooke.Gnissel.Npgsql;
using Cooke.Gnissel.Queries;
using Cooke.Gnissel.Typed.Test.Fixtures;
using Npgsql;
using Xunit.Abstractions;

namespace Cooke.Gnissel.Typed.Test;

[Collection("Database collection")]
public partial class ContextScopingTests : IDisposable
{
    private readonly TestDbContext db;

    public ContextScopingTests(DatabaseFixture databaseFixture, ITestOutputHelper testOutputHelper)
    {
        databaseFixture.SetOutputHelper(testOutputHelper);
        db = new TestDbContext(
            new(
                new NpgsqlDbAdapter(databaseFixture.DataSource),
                new DbMappers(new SnakeCaseDbNameProvider())
            )
        );
        db.NonQuery(
                $"""
                    create table scope_users
                    (
                        id   integer primary key,
                        name text NOT NULL
                    )
                """
            )
            .GetAwaiter()
            .GetResult();
    }

    public void Dispose()
    {
        db.NonQuery($"DROP TABLE scope_users").GetAwaiter().GetResult();
    }

    private async Task<int[]> Ids(TestDbContext context) =>
        (await context.Users.ToArrayAsync()).Select(x => x.Id).Order().ToArray();

    private static async Task<string?> Setting(DbContext context, string name = "app.x") =>
        await context.QuerySingle<string?>($"SELECT current_setting({name}, true)");

    // ---- transactions ----

    [Fact]
    public async Task TransactionCommits()
    {
        await db.Transaction(async tx =>
        {
            await tx.Users.Insert(new User(1, "Bob"));
            await tx.Users.Insert(new User(2, "Sara"));
        });

        Assert.Equal(new[] { 1, 2 }, await Ids(db));
    }

    [Fact]
    public async Task TransactionRollsBackWhenActionThrows()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            async () =>
                await db.Transaction(async tx =>
                {
                    await tx.Users.Insert(new User(1, "Bob"));
                    throw new InvalidOperationException("boom");
                })
        );

        Assert.Equal("boom", ex.Message);
        Assert.Empty(await Ids(db));
    }

    [Fact]
    public async Task TransactionRollsBackWhenStatementFails()
    {
        await db.Users.Insert(new User(1, "Existing"));

        await Assert.ThrowsAsync<PostgresException>(
            async () =>
                await db.Transaction(async tx =>
                {
                    await tx.Users.Insert(new User(2, "New"));
                    await tx.Users.Insert(new User(1, "Duplicate"));
                })
        );

        Assert.Equal(new[] { 1 }, await Ids(db));
    }

    [Fact]
    public async Task TransactionReturnsResult()
    {
        var count = await db.Transaction(async tx =>
        {
            await tx.Users.Insert(new User(1, "Bob"), new User(2, "Sara"));
            return (await tx.Users.ToArrayAsync()).Length;
        });

        Assert.Equal(2, count);
    }

    [Fact]
    public async Task TransactionContextIsTheDerivedType()
    {
        await db.Transaction(async tx =>
        {
            // compile time check: tx is a TestDbContext with typed tables
            TestDbContext typed = tx;
            await typed.Users.Insert(new User(1, "Bob"));
        });

        Assert.Equal(new[] { 1 }, await Ids(db));
    }

    [Fact]
    public async Task UncommittedChangesAreOnlyVisibleInsideTheTransaction()
    {
        await db.Transaction(async tx =>
        {
            await tx.Users.Insert(new User(1, "Bob"));

            Assert.Equal(new[] { 1 }, await Ids(tx));
            Assert.Empty(await Ids(db));
        });

        Assert.Equal(new[] { 1 }, await Ids(db));
    }

    [Fact]
    public async Task TransactionSupportsAllTypedStatements()
    {
        await db.Users.Insert(new User(1, "Bob"), new User(2, "Sara"), new User(3, "Carl"));

        await db.Transaction(async tx =>
        {
            await tx.Users.Set(x => x.Name, "Bobby").Where(x => x.Id == 1);
            await tx.Users.Delete().Where(x => x.Id == 2);
            var first = await tx.Users.First(x => x.Id == 1);
            Assert.Equal("Bobby", first.Name);
            await tx.Batch(tx.Users.Insert(new User(4, "Dan")), tx.Users.Insert(new User(5, "Eve")));
        });

        Assert.Equal(new[] { 1, 3, 4, 5 }, await Ids(db));
        Assert.Equal("Bobby", (await db.Users.First(x => x.Id == 1)).Name);
    }

    [Fact]
    public async Task NestedTransactionJoinsOuterTransaction()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(
            async () =>
                await db.Transaction(async tx =>
                {
                    await tx.Transaction(async inner =>
                    {
                        await inner.Users.Insert(new User(1, "Inner"));
                    });
                    await tx.Users.Insert(new User(2, "Outer"));
                    throw new InvalidOperationException("rollback everything");
                })
        );

        Assert.Empty(await Ids(db));
    }

    [Fact]
    public async Task TransactionOfNonQueries()
    {
        await db.Transaction(db.Users.Insert(new User(1, "Bob")), db.Users.Insert(new User(2, "Sara")));

        Assert.Equal(new[] { 1, 2 }, await Ids(db));
    }

    [Fact]
    public async Task TransactionOfNonQueriesRollsBackOnFailure()
    {
        await Assert.ThrowsAsync<PostgresException>(
            async () =>
                await db.Transaction(
                    db.Users.Insert(new User(1, "Bob")),
                    db.Users.Insert(new User(1, "Duplicate"))
                )
        );

        Assert.Empty(await Ids(db));
    }

    [Fact]
    public async Task ParallelTransactionsAreIsolated()
    {
        var results = await Task.WhenAll(
            Enumerable
                .Range(1, 8)
                .Select(i =>
                    db.Transaction(async tx =>
                    {
                        await tx.Users.Insert(new User(i, "User " + i));
                        if (i % 2 == 0)
                        {
                            throw new InvalidOperationException("even");
                        }

                        return i;
                    })
                    .ContinueWith(t => t.IsCompletedSuccessfully ? t.Result : -1)
                )
        );

        Assert.Equal(new[] { -1, -1, -1, -1, 1, 3, 5, 7 }, results.Order());
        Assert.Equal(new[] { 1, 3, 5, 7 }, await Ids(db));
    }

    // ---- session variables ----

    [Fact]
    public async Task WithSessionVariablesReturnsDerivedTypeAndAppliesVariables()
    {
        TestDbContext scoped = db.WithSessionVariables(("app.x", "hello"));

        Assert.Equal("hello", await Setting(scoped));
    }

    [Fact]
    public async Task WithSessionVariablesDoesNotLeakToOtherContextsOrPooledConnections()
    {
        var scoped = db.WithSessionVariables(("app.x", "tenant-1"));
        Assert.Equal("tenant-1", await Setting(scoped));

        // many statements on the unscoped context: any connection may be the one the scoped statement used
        for (var i = 0; i < 20; i++)
        {
            Assert.True(string.IsNullOrEmpty(await Setting(db)));
        }
    }

    [Fact]
    public async Task TypedQueriesWorkThroughScopedContext()
    {
        var scoped = db.WithSessionVariables(("app.x", "v"));

        await scoped.Users.Insert(new User(1, "Bob"), new User(2, "Sara"));
        await scoped.Users.Set(x => x.Name, "Bobby").Where(x => x.Id == 1);
        var users = await scoped.Users.Where(x => x.Id == 1 || x.Id == 2).ToArrayAsync();
        await scoped.Users.Delete().Where(x => x.Id == 2);

        Assert.Equal(new[] { "Bobby", "Sara" }, users.Select(x => x.Name).Order());
        Assert.Equal(new[] { 1 }, await Ids(db));
        Assert.Equal("Bobby", (await scoped.Users.First()).Name);
    }

    [Fact]
    public async Task SessionVariablesAreVisibleInsideTransactionOfScopedContext()
    {
        var scoped = db.WithSessionVariables(("app.x", "in-tx"));

        var seen = await scoped.Transaction(async tx =>
        {
            await tx.Users.Insert(new User(1, "Bob"));
            return await Setting(tx);
        });

        Assert.Equal("in-tx", seen);
        Assert.Equal(new[] { 1 }, await Ids(db));
    }

    [Fact]
    public async Task SessionVariablesCanBeSetInsideTransaction()
    {
        var seen = await db.Transaction(async tx =>
        {
            var scopedInTx = tx.WithSessionVariables(("app.x", "set-in-tx"));
            await scopedInTx.Users.Insert(new User(1, "Bob"));
            return await Setting(scopedInTx);
        });

        Assert.Equal("set-in-tx", seen);
        Assert.Equal(new[] { 1 }, await Ids(db));
    }

    [Fact]
    public async Task SessionVariablesWithSpecialCharactersAreNotInjected()
    {
        var value = "x'); DROP TABLE scope_users; --";
        var scoped = db.WithSessionVariables(("app.x", value));

        Assert.Equal(value, await Setting(scoped));
        Assert.Empty(await Ids(db)); // table still exists
    }

    [Fact]
    public async Task MultipleSessionVariablesAndOverride()
    {
        var scoped = db.WithSessionVariables(("app.x", "1"), ("app.y", "2"));

        Assert.Equal("1", await Setting(scoped, "app.x"));
        Assert.Equal("2", await Setting(scoped, "app.y"));

        var replaced = scoped.WithSessionVariables(("app.x", "3"));
        Assert.Equal("3", await Setting(replaced, "app.x"));
    }

    [Fact]
    public async Task ConcurrentScopedContextsSeeTheirOwnVariables()
    {
        var results = await Task.WhenAll(
            Enumerable
                .Range(1, 20)
                .Select(async i =>
                {
                    var scoped = db.WithSessionVariables(("app.x", "t" + i));
                    return (i, await Setting(scoped));
                })
        );

        Assert.All(results, r => Assert.Equal("t" + r.i, r.Item2));
    }

    [Fact]
    public async Task ProviderBasedSessionVariablesAreResolvedPerStatement()
    {
        var current = "first";
        var scoped = db.WithSessionVariables(() => [new SessionVariable("app.x", current)]);

        Assert.Equal("first", await Setting(scoped));
        current = "second";
        Assert.Equal("second", await Setting(scoped));
    }

    [Fact]
    public async Task WithoutSessionVariablesRemovesThem()
    {
        var scoped = db.WithSessionVariables(("app.x", "set"));

        var cleared = scoped.WithoutSessionVariables();

        Assert.Equal("set", await Setting(scoped));
        Assert.True(string.IsNullOrEmpty(await Setting(cleared)));
    }

    // ---- context definition ----

    public class TestDbContext(DbOptions options) : DbContext(options), IDbContext<TestDbContext>
    {
        public static TestDbContext Create(DbOptions options) => new(options);

        public Table<User> Users { get; } = new(new TableOptions(options) { Name = "scope_users" });
    }

    public record User(int Id, string Name);

    [DbMappers]
    private partial class DbMappers;
}
