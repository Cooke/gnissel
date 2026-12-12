#region

using Cooke.Gnissel.Npgsql;
using Cooke.Gnissel.Queries;
using Npgsql;

// ReSharper disable NotAccessedPositionalProperty.Local

#endregion

namespace Cooke.Gnissel.Test;

public partial class QueryTests
{
    private readonly NpgsqlDataSource _dataSource = Fixture.DataSourceBuilder.Build();
    private DbContext _db = null!;

    [OneTimeSetUp]
    public async Task Setup()
    {
        _db = new DbContext(
            new(new NpgsqlDbAdapter(_dataSource), new DbMappers(new SnakeCaseDbNameProvider()))
        );
        await _dataSource
            .CreateCommand("CREATE TABLE query_items (id integer generated always as identity primary key, name text)")
            .ExecuteNonQueryAsync();
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        await _dataSource.CreateCommand("DROP TABLE query_items").ExecuteNonQueryAsync();
    }

    [TearDown]
    public async Task TearDown()
    {
        await _dataSource.CreateCommand("TRUNCATE query_items RESTART IDENTITY").ExecuteNonQueryAsync();
    }

    private static readonly Func<System.Data.Common.DbDataReader, Item> ItemMapper = r =>
        new Item(r.GetInt32(0), r.GetString(1));

    // ---- QuerySingle ----

    [Test]
    public async Task QuerySingleWithOneRowReturnsRow()
    {
        var item = await _db.QuerySingle<Item>($"SELECT 1 AS id, 'a' AS name");
        Assert.That(item, Is.EqualTo(new Item(1, "a")));
    }

    [Test]
    public async Task QuerySingleWithNoRowsThrows()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await _db.QuerySingle<Item>($"SELECT 1 AS id, 'a' AS name WHERE false")
        );
        Assert.That(ex!.Message, Does.Contain("no rows"));
    }

    [Test]
    public async Task QuerySingleWithTwoRowsThrows()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await _db.QuerySingle<int>($"SELECT generate_series(1, 2)")
        );
        Assert.That(ex!.Message, Does.Contain("more than one"));
    }

    [Test]
    public async Task QuerySingleWithManyRowsThrows()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await _db.QuerySingle<int>($"SELECT generate_series(1, 5000)")
        );
    }

    [Test]
    public async Task QuerySingleWithCustomMapper()
    {
        var item = await _db.QuerySingle($"SELECT 7, 'x'", ItemMapper);
        Assert.That(item, Is.EqualTo(new Item(7, "x")));

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await _db.QuerySingle($"SELECT 7, 'x' WHERE false", ItemMapper)
        );
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await _db.QuerySingle($"SELECT n, 'x' FROM generate_series(1, 2) n", ItemMapper)
        );
    }

    [Test]
    public async Task QuerySingleCanBeExecutedWithExecuteAsync()
    {
        var query = _db.QuerySingle<int>($"SELECT {42}");
        Assert.That(await query.ExecuteAsync(), Is.EqualTo(42));
        Assert.That(await query.ExecuteAsync(), Is.EqualTo(42));
    }

    // ---- QuerySingleOrDefault ----

    [Test]
    public async Task QuerySingleOrDefaultWithNoRowsReturnsDefault()
    {
        Assert.That(await _db.QuerySingleOrDefault<Item>($"SELECT 1 AS id, 'a' AS name WHERE false"), Is.Null);
        Assert.That(await _db.QuerySingleOrDefault<int>($"SELECT 1 WHERE false"), Is.EqualTo(0));
        Assert.That(await _db.QuerySingleOrDefault<string>($"SELECT 'a' WHERE false"), Is.Null);
    }

    [Test]
    public async Task QuerySingleOrDefaultWithOneRowReturnsRow()
    {
        Assert.That(await _db.QuerySingleOrDefault<Item>($"SELECT 1 AS id, 'a' AS name"), Is.EqualTo(new Item(1, "a")));
    }

    [Test]
    public async Task QuerySingleOrDefaultWithTwoRowsThrows()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await _db.QuerySingleOrDefault<int>($"SELECT generate_series(1, 2)")
        );
        Assert.That(ex!.Message, Does.Contain("more than one"));
    }

    [Test]
    public async Task QuerySingleOrDefaultWithCustomMapper()
    {
        Assert.That(await _db.QuerySingleOrDefault($"SELECT 7, 'x'", ItemMapper), Is.EqualTo(new Item(7, "x")));
        Assert.That(await _db.QuerySingleOrDefault($"SELECT 7, 'x' WHERE false", ItemMapper), Is.Null);
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await _db.QuerySingleOrDefault($"SELECT n, 'x' FROM generate_series(1, 2) n", ItemMapper)
        );
    }

    // ---- custom mapper ----

    [Test]
    public async Task QueryWithCustomMapper()
    {
        var items = await _db.Query($"SELECT n, 'n' || n FROM generate_series(1, 3) n", ItemMapper).ToArrayAsync();
        Assert.That(items, Is.EqualTo(new[] { new Item(1, "n1"), new Item(2, "n2"), new Item(3, "n3") }));
    }

    // ---- executing the same object repeatedly ----

    [Test]
    public async Task SameQueryObjectCanBeExecutedRepeatedly()
    {
        var query = _db.Query<Item>($"SELECT id, name FROM query_items WHERE name = {"x"} ORDER BY id");
        Assert.That(await query.ToArrayAsync(), Is.Empty);

        await _db.NonQuery($"INSERT INTO query_items (name) VALUES ({"x"})");
        Assert.That(await query.ToArrayAsync(), Is.EqualTo(new[] { new Item(1, "x") }));

        await _db.NonQuery($"INSERT INTO query_items (name) VALUES ({"x"})");
        Assert.That(await query.ToListAsync(), Has.Count.EqualTo(2));
        await foreach (var _ in query) { }
        Assert.That(await query.ToArrayAsync(), Has.Length.EqualTo(2));
    }

    [Test]
    public async Task SameNonQueryObjectCanBeExecutedRepeatedly()
    {
        var insert = _db.NonQuery($"INSERT INTO query_items (name) VALUES ({"x"})");

        Assert.That(await insert, Is.EqualTo(1));
        Assert.That(await insert, Is.EqualTo(1));
        Assert.That(await insert.ExecuteAsync(), Is.EqualTo(1));

        Assert.That(await _db.QuerySingle<int>($"SELECT count(*)::int FROM query_items"), Is.EqualTo(3));
    }

    [Test]
    public async Task SameSingleQueryObjectCanBeExecutedRepeatedly()
    {
        var query = _db.QuerySingleOrDefault<int>($"SELECT count(*)::int FROM query_items WHERE name = {"x"}");
        Assert.That(await query, Is.EqualTo(0));
        await _db.NonQuery($"INSERT INTO query_items (name) VALUES ({"x"})");
        Assert.That(await query, Is.EqualTo(1));
    }

    [Test]
    public async Task SameStatementCanBeReusedInSeparateBatches()
    {
        var insert = _db.NonQuery($"INSERT INTO query_items (name) VALUES ({"x"})");
        Assert.That(await _db.Batch(insert), Is.EqualTo(1));
        Assert.That(await _db.Batch(insert, _db.NonQuery($"DELETE FROM query_items")), Is.EqualTo(3)); // 1 insert + 2 deleted
        Assert.That(await _db.Batch(insert), Is.EqualTo(1));
    }

    [Test]
    public async Task SameStatementTwiceInOneBatch()
    {
        var insert = _db.NonQuery($"INSERT INTO query_items (name) VALUES ({"x"})");
        Assert.That(await _db.Batch(insert, insert), Is.EqualTo(2));
    }

    // ---- cancellation and disposal ----

    [Test]
    public async Task PreCancelledTokenThrows()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var query = _db.Query<int>($"SELECT 1");
        await Assert.ThatAsync(async () => await query.ToArrayAsync(cts.Token), Throws.InstanceOf<OperationCanceledException>());
        await Assert.ThatAsync(async () => await query.ToListAsync(cts.Token), Throws.InstanceOf<OperationCanceledException>());
        await Assert.ThatAsync(
            async () =>
            {
                await foreach (var _ in query.ToAsyncEnumerable(cts.Token)) { }
            },
            Throws.InstanceOf<OperationCanceledException>()
        );
        await Assert.ThatAsync(
            async () => await _db.QuerySingle<int>($"SELECT 1").ExecuteAsync(cts.Token),
            Throws.InstanceOf<OperationCanceledException>()
        );
        await Assert.ThatAsync(
            async () => await _db.NonQuery($"INSERT INTO query_items (name) VALUES ('x')").ExecuteAsync(cts.Token),
            Throws.InstanceOf<OperationCanceledException>()
        );
        Assert.That(await _db.QuerySingle<int>($"SELECT count(*)::int FROM query_items"), Is.EqualTo(0));

        // The query object is still usable with a live token
        Assert.That(await query.ToArrayAsync(), Is.EqualTo(new[] { 1 }));
    }

    [Test]
    public async Task CancellingWhileEnumeratingThrows()
    {
        using var cts = new CancellationTokenSource();
        await Assert.ThatAsync(
            async () =>
            {
                await foreach (
                    var n in _db.Query<int>($"SELECT generate_series(1, 100000)").ToAsyncEnumerable(cts.Token)
                )
                {
                    if (n == 10)
                    {
                        await cts.CancelAsync();
                    }
                }
            },
            Throws.InstanceOf<OperationCanceledException>()
        );
    }

    [Test]
    public async Task EarlyBreakOutOfAwaitForeachReleasesConnection()
    {
        // With a single pooled connection the second query would time out if the first reader was not disposed
        var csb = Fixture.CreateConnectionStringBuilder();
        csb.MaxPoolSize = 1;
        csb.Timeout = 5;
        await using var singleConnection = new NpgsqlDataSourceBuilder(csb.ConnectionString).Build();
        var db = new DbContext(
            new(new NpgsqlDbAdapter(singleConnection), new DbMappers(new SnakeCaseDbNameProvider()))
        );

        var first = -1;
        await foreach (var n in db.Query<int>($"SELECT generate_series(1, 100000)"))
        {
            first = n;
            break;
        }
        Assert.That(first, Is.EqualTo(1));

        Assert.That(await db.QuerySingle<int>($"SELECT 2"), Is.EqualTo(2));

        // and again with session variables (executed as a batch)
        var withVariables = db.Options.WithSessionVariables(("app.x", "1"));
        var db2 = new DbContext(withVariables);
        await foreach (var _ in db2.Query<int>($"SELECT generate_series(1, 100000)"))
        {
            break;
        }

        Assert.That(await db.QuerySingle<int>($"SELECT 3"), Is.EqualTo(3));
    }

    [Test]
    public async Task ExceptionWhileMappingReleasesConnection()
    {
        var csb = Fixture.CreateConnectionStringBuilder();
        csb.MaxPoolSize = 1;
        csb.Timeout = 5;
        await using var singleConnection = new NpgsqlDataSourceBuilder(csb.ConnectionString).Build();
        var db = new DbContext(
            new(new NpgsqlDbAdapter(singleConnection), new DbMappers(new SnakeCaseDbNameProvider()))
        );

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await db.Query<int>($"SELECT n FROM generate_series(1, 3) n", _ => throw new InvalidOperationException("map"))
                .ToArrayAsync()
        );
        Assert.That(await db.QuerySingle<int>($"SELECT 1"), Is.EqualTo(1));
    }

    // ---- materialization ----

    [Test]
    public async Task ToListAsyncAndToArrayAsync()
    {
        var query = _db.Query<int>($"SELECT generate_series(1, 3)");
        Assert.That(await query.ToListAsync(), Is.EqualTo(new List<int> { 1, 2, 3 }));
        Assert.That(await query.ToArrayAsync(), Is.EqualTo(new[] { 1, 2, 3 }));
        Assert.That(await _db.Query<int>($"SELECT 1 WHERE false").ToListAsync(), Is.Empty);
    }

    [Test]
    public async Task ToHashSetAsyncRemovesDuplicates()
    {
        var set = await _db.Query<int>($"SELECT n % 3 FROM generate_series(1, 9) n").ToHashSetAsync();
        Assert.That(set, Is.EquivalentTo(new[] { 0, 1, 2 }));
    }

    [Test]
    public async Task ToDictionaryAsync()
    {
        var dict = await _db.Query<Item>($"SELECT n AS id, 'n' || n AS name FROM generate_series(1, 3) n")
            .ToDictionaryAsync(x => x.Id);
        Assert.That(dict.Keys, Is.EquivalentTo(new[] { 1, 2, 3 }));
        Assert.That(dict[2], Is.EqualTo(new Item(2, "n2")));

        var names = await _db.Query<Item>($"SELECT n AS id, 'n' || n AS name FROM generate_series(1, 3) n")
            .ToDictionaryAsync(x => x.Id, x => x.Name);
        Assert.That(names[3], Is.EqualTo("n3"));
    }

    [Test]
    public async Task ToDictionaryAsyncWithDuplicateKeyThrows()
    {
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await _db.Query<Item>($"SELECT 1 AS id, 'a' AS name UNION ALL SELECT 1, 'b'")
                .ToDictionaryAsync(x => x.Id)
        );
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await _db.Query<Item>($"SELECT 1 AS id, 'a' AS name UNION ALL SELECT 1, 'b'")
                .ToDictionaryAsync(x => x.Id, x => x.Name)
        );
    }

    [Test]
    public async Task AwaitForeachStreamsRowsInOrder()
    {
        var seen = new List<int>();
        await foreach (var n in _db.Query<int>($"SELECT generate_series(1, 2000)"))
        {
            seen.Add(n);
        }

        Assert.That(seen, Is.EqualTo(Enumerable.Range(1, 2000)));
    }

    // ---- mapping errors ----

    [Test]
    public async Task ColumnNotFoundMessageListsMissingAndAvailableColumns()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await _db.Query<Item>($"SELECT 1 AS id, 'x' AS other_column").ToArrayAsync()
        );

        Assert.That(ex!.Message, Does.Contain("\"name\""));
        Assert.That(ex.Message, Does.Contain("id"));
        Assert.That(ex.Message, Does.Contain("other_column"));
    }

    [Test]
    public async Task TooFewColumnsForPositionalMappingThrowsDescriptiveException()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await _db.Query<(int, string)>($"SELECT 1").ToArrayAsync()
        );
        Assert.That(ex!.Message, Does.Contain("column"));
    }

    [Test]
    public async Task MissingReaderMentionsDbMap()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await QueryUndiscovered<Undiscovered>()
        );
        Assert.That(ex!.Message, Does.Contain("[DbMap"));
        Assert.That(ex.Message, Does.Contain(nameof(Undiscovered)));
    }

    private async Task<Undiscovered[]> QueryUndiscovered<T>() =>
        (await _db.Query<T>($"SELECT 1 AS id").ToArrayAsync()).Cast<Undiscovered>().ToArray();

    [Test]
    public async Task SqlErrorsSurfaceAsPostgresException()
    {
        var ex = await Assert.ThrowsAsync<PostgresException>(async () =>
            await _db.Query<int>($"SELECT * FROM table_that_does_not_exist").ToArrayAsync()
        );
        Assert.That(ex!.SqlState, Is.EqualTo("42P01"));
    }

    private record Item(int Id, string Name);

    private record Undiscovered(int Id);

    [DbMappers]
    private partial class DbMappers;
}
