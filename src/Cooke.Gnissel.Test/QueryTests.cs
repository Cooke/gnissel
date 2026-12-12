#region

using Cooke.Gnissel.Npgsql;
using Cooke.Gnissel.Queries;
using Npgsql;

// ReSharper disable NotAccessedPositionalProperty.Local

#endregion

namespace Cooke.Gnissel.Test;

public partial class QueryTests : IClassFixture<ClassLifetime<QueryTests>>, IOneTimeSetup, IAsyncLifetime
{
    private static NpgsqlDataSource _dataSource = null!;
    private static DbContext _db = null!;

    static async Task IOneTimeSetup.OneTimeSetUp()
    {
        _dataSource = Fixture.DataSourceBuilder.Build();
        _db = new DbContext(
            new(new NpgsqlDbAdapter(_dataSource), new DbMappers(new SnakeCaseDbNameProvider()))
        );
        await _dataSource
            .CreateCommand("CREATE TABLE query_items (id integer generated always as identity primary key, name text)")
            .ExecuteNonQueryAsync();
    }

    static async Task IOneTimeSetup.OneTimeTearDown()
    {
        await _dataSource.CreateCommand("DROP TABLE query_items").ExecuteNonQueryAsync();
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await _dataSource.CreateCommand("TRUNCATE query_items RESTART IDENTITY").ExecuteNonQueryAsync();
    }

    private static readonly Func<System.Data.Common.DbDataReader, Item> ItemMapper = r =>
        new Item(r.GetInt32(0), r.GetString(1));

    // ---- QuerySingle ----

    [Fact]
    public async Task QuerySingleWithOneRowReturnsRow()
    {
        var item = await _db.QuerySingle<Item>($"SELECT 1 AS id, 'a' AS name");
        Assert.Equal(new Item(1, "a"), item);
    }

    [Fact]
    public async Task QuerySingleWithNoRowsThrows()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await _db.QuerySingle<Item>($"SELECT 1 AS id, 'a' AS name WHERE false")
        );
        Assert.Contains("no rows", ex!.Message);
    }

    [Fact]
    public async Task QuerySingleWithTwoRowsThrows()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await _db.QuerySingle<int>($"SELECT generate_series(1, 2)")
        );
        Assert.Contains("more than one", ex!.Message);
    }

    [Fact]
    public async Task QuerySingleWithManyRowsThrows()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await _db.QuerySingle<int>($"SELECT generate_series(1, 5000)")
        );
    }

    [Fact]
    public async Task QuerySingleWithCustomMapper()
    {
        var item = await _db.QuerySingle($"SELECT 7, 'x'", ItemMapper);
        Assert.Equal(new Item(7, "x"), item);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await _db.QuerySingle($"SELECT 7, 'x' WHERE false", ItemMapper)
        );
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await _db.QuerySingle($"SELECT n, 'x' FROM generate_series(1, 2) n", ItemMapper)
        );
    }

    [Fact]
    public async Task QuerySingleCanBeExecutedWithExecuteAsync()
    {
        var query = _db.QuerySingle<int>($"SELECT {42}");
        Assert.Equal(42, await query.ExecuteAsync());
        Assert.Equal(42, await query.ExecuteAsync());
    }

    // ---- QuerySingleOrDefault ----

    [Fact]
    public async Task QuerySingleOrDefaultWithNoRowsReturnsDefault()
    {
        Assert.Null(await _db.QuerySingleOrDefault<Item>($"SELECT 1 AS id, 'a' AS name WHERE false"));
        Assert.Equal(0, await _db.QuerySingleOrDefault<int>($"SELECT 1 WHERE false"));
        Assert.Null(await _db.QuerySingleOrDefault<string>($"SELECT 'a' WHERE false"));
    }

    [Fact]
    public async Task QuerySingleOrDefaultWithOneRowReturnsRow()
    {
        Assert.Equal(new Item(1, "a"), await _db.QuerySingleOrDefault<Item>($"SELECT 1 AS id, 'a' AS name"));
    }

    [Fact]
    public async Task QuerySingleOrDefaultWithTwoRowsThrows()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await _db.QuerySingleOrDefault<int>($"SELECT generate_series(1, 2)")
        );
        Assert.Contains("more than one", ex!.Message);
    }

    [Fact]
    public async Task QuerySingleOrDefaultWithCustomMapper()
    {
        Assert.Equal(new Item(7, "x"), await _db.QuerySingleOrDefault($"SELECT 7, 'x'", ItemMapper));
        Assert.Null(await _db.QuerySingleOrDefault($"SELECT 7, 'x' WHERE false", ItemMapper));
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await _db.QuerySingleOrDefault($"SELECT n, 'x' FROM generate_series(1, 2) n", ItemMapper)
        );
    }

    // ---- custom mapper ----

    [Fact]
    public async Task QueryWithCustomMapper()
    {
        var items = await _db.Query($"SELECT n, 'n' || n FROM generate_series(1, 3) n", ItemMapper).ToArrayAsync();
        Assert.Equal(new[] { new Item(1, "n1"), new Item(2, "n2"), new Item(3, "n3") }, items);
    }

    // ---- executing the same object repeatedly ----

    [Fact]
    public async Task SameQueryObjectCanBeExecutedRepeatedly()
    {
        var query = _db.Query<Item>($"SELECT id, name FROM query_items WHERE name = {"x"} ORDER BY id");
        Assert.Empty(await query.ToArrayAsync());

        await _db.NonQuery($"INSERT INTO query_items (name) VALUES ({"x"})");
        Assert.Equal(new[] { new Item(1, "x") }, await query.ToArrayAsync());

        await _db.NonQuery($"INSERT INTO query_items (name) VALUES ({"x"})");
        Assert.Equal(2, (await query.ToListAsync()).Count);
        await foreach (var _ in query) { }
        Assert.Equal(2, (await query.ToArrayAsync()).Length);
    }

    [Fact]
    public async Task SameNonQueryObjectCanBeExecutedRepeatedly()
    {
        var insert = _db.NonQuery($"INSERT INTO query_items (name) VALUES ({"x"})");

        Assert.Equal(1, await insert);
        Assert.Equal(1, await insert);
        Assert.Equal(1, await insert.ExecuteAsync());

        Assert.Equal(3, await _db.QuerySingle<int>($"SELECT count(*)::int FROM query_items"));
    }

    [Fact]
    public async Task SameSingleQueryObjectCanBeExecutedRepeatedly()
    {
        var query = _db.QuerySingleOrDefault<int>($"SELECT count(*)::int FROM query_items WHERE name = {"x"}");
        Assert.Equal(0, await query);
        await _db.NonQuery($"INSERT INTO query_items (name) VALUES ({"x"})");
        Assert.Equal(1, await query);
    }

    [Fact]
    public async Task SameStatementCanBeReusedInSeparateBatches()
    {
        var insert = _db.NonQuery($"INSERT INTO query_items (name) VALUES ({"x"})");
        Assert.Equal(1, await _db.Batch(insert));
        Assert.Equal(3, await _db.Batch(insert, _db.NonQuery($"DELETE FROM query_items"))); // 1 insert + 2 deleted
        Assert.Equal(1, await _db.Batch(insert));
    }

    [Fact]
    public async Task SameStatementTwiceInOneBatch()
    {
        var insert = _db.NonQuery($"INSERT INTO query_items (name) VALUES ({"x"})");
        Assert.Equal(2, await _db.Batch(insert, insert));
    }

    // ---- cancellation and disposal ----

    [Fact]
    public async Task PreCancelledTokenThrows()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var query = _db.Query<int>($"SELECT 1");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await query.ToArrayAsync(cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await query.ToListAsync(cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            {
                await foreach (var _ in query.ToAsyncEnumerable(cts.Token)) { }
            });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await _db.QuerySingle<int>($"SELECT 1").ExecuteAsync(cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await _db.NonQuery($"INSERT INTO query_items (name) VALUES ('x')").ExecuteAsync(cts.Token));
        Assert.Equal(0, await _db.QuerySingle<int>($"SELECT count(*)::int FROM query_items"));

        // The query object is still usable with a live token
        Assert.Equal(new[] { 1 }, await query.ToArrayAsync());
    }

    [Fact]
    public async Task CancellingWhileEnumeratingThrows()
    {
        using var cts = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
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
            });
    }

    [Fact]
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
        Assert.Equal(1, first);

        Assert.Equal(2, await db.QuerySingle<int>($"SELECT 2"));

        // and again with session variables (executed as a batch)
        var withVariables = db.Options.WithSessionVariables(("app.x", "1"));
        var db2 = new DbContext(withVariables);
        await foreach (var _ in db2.Query<int>($"SELECT generate_series(1, 100000)"))
        {
            break;
        }

        Assert.Equal(3, await db.QuerySingle<int>($"SELECT 3"));
    }

    [Fact]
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
        Assert.Equal(1, await db.QuerySingle<int>($"SELECT 1"));
    }

    // ---- materialization ----

    [Fact]
    public async Task ToListAsyncAndToArrayAsync()
    {
        var query = _db.Query<int>($"SELECT generate_series(1, 3)");
        Assert.Equal(new List<int> { 1, 2, 3 }, await query.ToListAsync());
        Assert.Equal(new[] { 1, 2, 3 }, await query.ToArrayAsync());
        Assert.Empty(await _db.Query<int>($"SELECT 1 WHERE false").ToListAsync());
    }

    [Fact]
    public async Task ToHashSetAsyncRemovesDuplicates()
    {
        var set = await _db.Query<int>($"SELECT n % 3 FROM generate_series(1, 9) n").ToHashSetAsync();
        Assert.Equal(new[] { 0, 1, 2 }.Order(), (set).Order());
    }

    [Fact]
    public async Task ToDictionaryAsync()
    {
        var dict = await _db.Query<Item>($"SELECT n AS id, 'n' || n AS name FROM generate_series(1, 3) n")
            .ToDictionaryAsync(x => x.Id);
        Assert.Equal(new[] { 1, 2, 3 }.Order(), (dict.Keys).Order());
        Assert.Equal(new Item(2, "n2"), dict[2]);

        var names = await _db.Query<Item>($"SELECT n AS id, 'n' || n AS name FROM generate_series(1, 3) n")
            .ToDictionaryAsync(x => x.Id, x => x.Name);
        Assert.Equal("n3", names[3]);
    }

    [Fact]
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

    [Fact]
    public async Task AwaitForeachStreamsRowsInOrder()
    {
        var seen = new List<int>();
        await foreach (var n in _db.Query<int>($"SELECT generate_series(1, 2000)"))
        {
            seen.Add(n);
        }

        Assert.Equal(Enumerable.Range(1, 2000), seen);
    }

    // ---- mapping errors ----

    [Fact]
    public async Task ColumnNotFoundMessageListsMissingAndAvailableColumns()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await _db.Query<Item>($"SELECT 1 AS id, 'x' AS other_column").ToArrayAsync()
        );

        Assert.Contains("\"name\"", ex!.Message);
        Assert.Contains("id", ex.Message);
        Assert.Contains("other_column", ex.Message);
    }

    [Fact]
    public async Task TooFewColumnsForPositionalMappingThrowsDescriptiveException()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await _db.Query<(int, string)>($"SELECT 1").ToArrayAsync()
        );
        Assert.Contains("column", ex!.Message);
    }

    [Fact]
    public async Task MissingReaderMentionsDbMap()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await QueryUndiscovered<Undiscovered>()
        );
        Assert.Contains("[DbMap", ex!.Message);
        Assert.Contains(nameof(Undiscovered), ex.Message);
    }

    private async Task<Undiscovered[]> QueryUndiscovered<T>() =>
        (await _db.Query<T>($"SELECT 1 AS id").ToArrayAsync()).Cast<Undiscovered>().ToArray();

    [Fact]
    public async Task SqlErrorsSurfaceAsPostgresException()
    {
        var ex = await Assert.ThrowsAsync<PostgresException>(async () =>
            await _db.Query<int>($"SELECT * FROM table_that_does_not_exist").ToArrayAsync()
        );
        Assert.Equal("42P01", ex!.SqlState);
    }

    private record Item(int Id, string Name);

    private record Undiscovered(int Id);

    [DbMappers]
    private partial class DbMappers;
}
