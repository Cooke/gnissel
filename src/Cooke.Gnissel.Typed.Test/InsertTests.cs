using Cooke.Gnissel.Npgsql;
using Cooke.Gnissel.Queries;
using Cooke.Gnissel.Typed.Queries;
using Cooke.Gnissel.Typed.Test.Fixtures;
using Npgsql;
using Xunit.Abstractions;

namespace Cooke.Gnissel.Typed.Test;

[Collection("Database collection")]
public partial class InsertTests : IDisposable
{
    private readonly TestDbContext db;
    private readonly DbOptions options;

    public InsertTests(DatabaseFixture databaseFixture, ITestOutputHelper testOutputHelper)
    {
        databaseFixture.SetOutputHelper(testOutputHelper);
        options = new DbOptions(
            new NpgsqlDbAdapter(databaseFixture.DataSource),
            new DbMappers(new SnakeCaseDbNameProvider())
        );
        db = new TestDbContext(options);
        db.NonQuery(
                $"""
                    create table insert_items
                    (
                        id             integer primary key,
                        name           text NOT NULL,
                        note           text,
                        weight         integer,
                        street         text NOT NULL,
                        city           text
                    );

                    create table insert_log
                    (
                        message text NOT NULL,
                        level   integer NOT NULL
                    );
                """
            )
            .GetAwaiter()
            .GetResult();
    }

    public void Dispose()
    {
        db.NonQuery($"DROP TABLE insert_items, insert_log").GetAwaiter().GetResult();
    }

    private static Item MakeItem(int id, string name = "n", string? note = null, int? weight = null) =>
        new(id, name, note, weight, new Address("street " + id, id % 2 == 0 ? "city" : null));

    private async Task<Item[]> AllItems() => await db.Items.OrderBy(x => x.Id).ToArrayAsync();

    [Fact]
    public async Task InsertSingle()
    {
        var item = MakeItem(1, "Bob");

        var affected = await db.Items.Insert(item);

        Assert.Equal(1, affected);
        Assert.Equal(new[] { item }, await AllItems());
    }

    [Fact]
    public async Task InsertParams()
    {
        var affected = await db.Items.Insert(MakeItem(1), MakeItem(2), MakeItem(3));

        Assert.Equal(3, affected);
        Assert.Equal(new[] { 1, 2, 3 }, (await AllItems()).Select(x => x.Id));
    }

    [Fact]
    public async Task InsertArray()
    {
        Item[] items = [MakeItem(1), MakeItem(2)];

        Assert.Equal(2, await db.Items.Insert(items));
        Assert.Equal(items, await AllItems());
    }

    [Fact]
    public async Task InsertEnumerable()
    {
        IEnumerable<Item> items = Enumerable.Range(1, 4).Select(x => MakeItem(x));

        Assert.Equal(4, await db.Items.Insert(items));
        Assert.Equal(new[] { 1, 2, 3, 4 }, (await AllItems()).Select(x => x.Id));
    }

    [Fact]
    public async Task InsertList()
    {
        var items = new List<Item> { MakeItem(1), MakeItem(2) };

        Assert.Equal(2, await db.Items.Insert(items));
    }

    [Fact]
    public async Task InsertEmptyCollection()
    {
        // Either a no-op returning 0 or a descriptive exception is acceptable; a syntax error from the database is not.
        try
        {
            var affected = await db.Items.Insert(Array.Empty<Item>());
            Assert.Equal(0, affected);
        }
        catch (PostgresException e)
        {
            Assert.Fail(
                $"Inserting an empty collection sent invalid SQL to the database: {e.MessageText}"
            );
        }
        catch (Exception)
        {
            // descriptive client side exception
        }
    }

    [Fact]
    public async Task SameInsertQueryExecutedTwiceInsertsAgainOrFailsOnPrimaryKeyOnly()
    {
        var insert = db.Items.Insert(MakeItem(1));

        Assert.Equal(1, await insert);

        var ex = await Record.ExceptionAsync(async () => await insert);

        // The rows' parameters must not be reused in a way that throws "parameter already belongs to a collection".
        var pg = Assert.IsType<PostgresException>(ex);
        Assert.Equal(PostgresErrorCodes.UniqueViolation, pg.SqlState);
        Assert.Single(await AllItems());
    }

    [Fact]
    public async Task SameInsertQueryExecutedTwiceWithoutKey()
    {
        var insert = db.Logs.Insert(new LogEntry("hello", 1), new LogEntry("world", 2));

        Assert.Equal(2, await insert);
        Assert.Equal(2, await insert);
        Assert.Equal(2, await insert.ExecuteAsync());

        var all = await db.Logs.ToArrayAsync();
        Assert.Equal(6, all.Length);
    }

    [Fact]
    public async Task SameInsertQueryInBatchAndAlone()
    {
        var insert = db.Logs.Insert(new LogEntry("x", 3));

        await db.Batch(insert, insert);
        await insert;

        Assert.Equal(3, (await db.Logs.ToArrayAsync()).Length);
    }

    [Fact]
    public async Task RenderedSqlCanBeReadRepeatedly()
    {
        var insert = db.Items.Insert(MakeItem(1, "secret-name"));

        var first = insert.RenderedSql;
        var second = insert.RenderedSql;

        Assert.Equal(first.CommandText, second.CommandText);
        Assert.DoesNotContain("secret-name", first.CommandText);
        Assert.StartsWith(
            "INSERT INTO \"insert_items\" (\"id\", \"name\", \"note\", \"weight\", \"street\", \"city\") VALUES ($1, $2, $3, $4, $5, $6)",
            first.CommandText
        );
        Assert.Equal(6, first.Parameters.Length);
    }

    [Fact]
    public async Task InsertNullableColumns()
    {
        var withNulls = MakeItem(1, note: null, weight: null);
        var withValues = MakeItem(2, note: "a note", weight: 42);

        await db.Items.Insert(withNulls, withValues);

        var all = await AllItems();
        Assert.Equal(new[] { withNulls, withValues }, all);
        Assert.Null(all[0].Note);
        Assert.Null(all[0].Weight);
        Assert.Equal(42, all[1].Weight);
    }

    [Fact]
    public async Task InsertNestedComplexTypeUsesLeafColumnNames()
    {
        var item = new Item(1, "Bob", null, null, new Address("Main St 1", "Stockholm"));

        await db.Items.Insert(item);

        var street = await db.QuerySingle<string>($"SELECT street FROM insert_items");
        var city = await db.QuerySingle<string>($"SELECT city FROM insert_items");
        Assert.Equal("Main St 1", street);
        Assert.Equal("Stockholm", city);
        Assert.Equal(item, await db.Items.First());
    }

    [Fact]
    public async Task NestedMemberCanBeUsedInPredicateAndUpdate()
    {
        await db.Items.Insert(
            new Item(1, "Bob", null, null, new Address("Main St 1", "Stockholm")),
            new Item(2, "Sara", null, null, new Address("Side St 2", null))
        );

        var street = "Side St 2";
        Assert.Equal(2, (await db.Items.Where(x => x.Address.Street == street).First()).Id);
        Assert.Equal(1, (await db.Items.Where(x => x.Address.City != null).First()).Id);
        Assert.Equal(
            1,
            (await db.Items.Where(x => x.Address.Street.StartsWith("Main")).First()).Id
        );

        await db.Items.Set(x => x.Address.City, "Gothenburg").Where(x => x.Address.City == null);

        Assert.Equal("Gothenburg", (await db.Items.First(x => x.Id == 2)).Address.City);
        Assert.Equal(
            new[] { 1, 2 },
            (await db.Items.OrderByDesc(x => x.Address.Street).ThenBy(x => x.Id).ToArrayAsync())
                .Select(x => x.Id)
                .Order()
        );
    }

    [Fact]
    public async Task InsertStringsWithQuotesAndInjection()
    {
        var evil = MakeItem(1, "'); DROP TABLE insert_items; --", note: "O'Brien");

        await db.Items.Insert(evil);

        Assert.Equal(new[] { evil }, await AllItems());
    }

    [Fact]
    public async Task InsertViolatingConstraintThrowsAndInsertsNothing()
    {
        await Assert.ThrowsAsync<PostgresException>(
            async () => await db.Items.Insert(MakeItem(1), MakeItem(1))
        );

        Assert.Empty(await AllItems());
    }

    [Fact]
    public async Task InsertThenTransactionBatch()
    {
        await db.Transaction(
            db.Items.Insert(MakeItem(1)),
            db.Items.Set(x => x.Name, "renamed").Where(x => x.Id == 1)
        );

        Assert.Equal("renamed", (await AllItems())[0].Name);
    }

    // ---- table construction ----

    [Fact]
    public void TableConstructionIsLazyAndDoesNotTouchTheDatabase()
    {
        var table = new Table<Item>(new TableOptions(options) { Name = "does_not_exist" });

        Assert.Equal("does_not_exist", table.Name);
        // nothing has been executed; building the query text does not need the table to exist
        Assert.Contains("\"does_not_exist\"", table.RenderedSql.CommandText);
    }

    [Fact]
    public void TableNameFallsBackToNameProvider()
    {
        var table = new Table<LogEntry>(options);

        Assert.Equal("log_entrys", table.Name);
    }

    [Fact]
    public async Task TableCopyWithOptionsWorks()
    {
        var copy = new Table<Item>(db.Items, options);

        await copy.Insert(MakeItem(5));

        Assert.Equal("insert_items", copy.Name);
        Assert.Equal(5, (await copy.First()).Id);
        Assert.Equal(5, (await db.Items.First()).Id);
    }

    private class TestDbContext(DbOptions options) : DbContext(options)
    {
        public Table<Item> Items { get; } = new(new TableOptions(options) { Name = "insert_items" });

        public Table<LogEntry> Logs { get; } = new(new TableOptions(options) { Name = "insert_log" });
    }

    private record Item(int Id, string Name, string? Note, int? Weight, Address Address);

    private record Address(string Street, string? City);

    private record LogEntry(string Message, int Level);

    [DbMappers]
    private partial class DbMappers;
}


