using Cooke.Gnissel.Npgsql;
using Cooke.Gnissel.Queries;
using Npgsql;

namespace Cooke.Gnissel.Test;

/// <summary><c>db.Batch(query, query, ...)</c>: several results in one round trip.</summary>
public partial class BatchResultTests : IClassFixture<ClassLifetime<BatchResultTests>>, IOneTimeSetup
{
    private static DbContext _db = null!;

    static async Task IOneTimeSetup.OneTimeSetUp()
    {
        _db = new DbContext(
            new NpgsqlDbAdapter(Fixture.DataSourceBuilder.Build()),
            new Mappers(new SnakeCaseDbNameProvider())
        );
        await _db.NonQuery($"CREATE TABLE batch_items (id integer PRIMARY KEY, name text)");
    }

    static async Task IOneTimeSetup.OneTimeTearDown() =>
        await _db.NonQuery($"DROP TABLE batch_items");

    private static async Task Reset() =>
        await _db.Batch(
            _db.NonQuery($"DELETE FROM batch_items"),
            _db.NonQuery($"INSERT INTO batch_items VALUES (1, 'a'), (2, 'b'), (3, 'c')")
        );

    [Fact]
    public async Task ReturnsRowsAndSingleValues()
    {
        await Reset();
        var max = 2;

        var (items, count, missing) = await _db.Batch(
            _db.Query<Item>($"SELECT * FROM batch_items WHERE id <= {max} ORDER BY id"),
            _db.QuerySingle<int>($"SELECT count(*)::int FROM batch_items"),
            _db.QuerySingleOrDefault<Item>($"SELECT * FROM batch_items WHERE id = {99}")
        );

        Assert.Equal(new[] { new Item(1, "a"), new Item(2, "b") }, items);
        Assert.Equal(3, count);
        Assert.Null(missing);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MixesStatementsAndQueries(bool sessionVariables)
    {
        await Reset();
        var db = sessionVariables ? _db.WithSessionVariables(("app.batch", "x")) : _db;

        var (updated, items, deleted, setting) = await db.Batch(
            db.NonQuery($"UPDATE batch_items SET name = name || '!' WHERE id > {1}"),
            db.Query<Item>($"SELECT * FROM batch_items ORDER BY id"),
            db.NonQuery($"DELETE FROM batch_items WHERE id = {1}"),
            db.QuerySingle<string?>($"SELECT nullif(current_setting('app.batch', true), '')")
        );

        Assert.Equal(2, updated);
        Assert.Equal(new[] { "a", "b!", "c!" }, items.Select(x => x.Name));
        Assert.Equal(1, deleted);
        Assert.Equal(sessionVariables ? "x" : null, setting);
    }

    [Fact]
    public async Task ExecutesManyQueriesOfTheSameKind()
    {
        await Reset();

        var names = await _db.Batch(
            Enumerable
                .Range(1, 3)
                .Select(id => _db.QuerySingle<string>($"SELECT name FROM batch_items WHERE id = {id}"))
        );
        Assert.Equal(new[] { "a", "b", "c" }, names);

        Assert.Empty(await _db.Batch(new List<SingleQuery<string>>()));
    }

    [Fact]
    public async Task OnlyStatementsReturnTheTotal()
    {
        await Reset();

        int affected = await _db.Batch(
            _db.NonQuery($"DELETE FROM batch_items WHERE id = 1"),
            _db.NonQuery($"DELETE FROM batch_items WHERE id > 1")
        );

        Assert.Equal(3, affected);
    }

    [Fact]
    public async Task WorksInTransactionAndRollsBackWhenAResultIsWrong()
    {
        await Reset();

        await Assert.ThrowsAsync<InvalidOperationException>(
            () =>
                _db.Transaction(async tx =>
                    await tx.Batch(
                        tx.NonQuery($"DELETE FROM batch_items"),
                        tx.QuerySingle<Item>($"SELECT * FROM batch_items")
                    )
                )
        );

        Assert.Equal(3, await _db.QuerySingle<int>($"SELECT count(*)::int FROM batch_items"));
    }

    [Fact]
    public async Task FailingStatementUndoesTheOthers()
    {
        await Reset();

        await Assert.ThrowsAsync<PostgresException>(async () =>
            await _db.Batch(
                _db.NonQuery($"DELETE FROM batch_items"),
                _db.QuerySingle<int>($"SELECT 1 / 0")
            )
        );

        Assert.Equal(3, await _db.QuerySingle<int>($"SELECT count(*)::int FROM batch_items"));
    }

    [Fact]
    public async Task MismatchedResultSetsAreReported()
    {
        var extra = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await _db.Batch(_db.NonQuery($"SELECT 1"), _db.QuerySingle<int>($"SELECT 2"))
        );
        Assert.Contains("more result sets", extra.Message);

        var missing = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await _db.Batch(
                _db.QuerySingle<int>($"SELECT 1"),
                _db.Query<int>($"DELETE FROM batch_items WHERE id = 99")
            )
        );
        Assert.Contains("no result set", missing.Message);
    }

    [Fact]
    public async Task TheSameStatementCanOccurTwiceAndBeExecutedAgain()
    {
        var query = _db.QuerySingle<int>($"SELECT {5}::int");

        Assert.Equal((5, 5), await _db.Batch(query, query));
        Assert.Equal(5, await query);
    }

    private record Item(int Id, string? Name);

    [DbMappers]
    private partial class Mappers;
}
