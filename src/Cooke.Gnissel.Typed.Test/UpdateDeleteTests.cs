using Cooke.Gnissel.Npgsql;
using Cooke.Gnissel.Queries;
using Cooke.Gnissel.Typed.Queries;
using Cooke.Gnissel.Typed.Test.Fixtures;

namespace Cooke.Gnissel.Typed.Test;

[Collection("Database collection")]
public partial class UpdateDeleteTests : IDisposable
{
    private readonly TestDbContext db;

    public UpdateDeleteTests(DatabaseFixture databaseFixture, ITestOutputHelper testOutputHelper)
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
                    create table update_delete_people
                    (
                        id        integer primary key,
                        tenant_id integer NOT NULL,
                        name      text NOT NULL,
                        age       integer NOT NULL,
                        weight    integer,
                        nick      text
                    )
                """
            )
            .GetAwaiter()
            .GetResult();
    }

    public void Dispose()
    {
        db.NonQuery($"DROP TABLE update_delete_people").GetAwaiter().GetResult();
    }

    private async Task Seed()
    {
        await db.People.Insert(
            new Person(1, 1, "Bob", 20, 70, "bobby"),
            new Person(2, 1, "Sara", 30, null, null),
            new Person(3, 2, "Alice", 40, 60, "al"),
            new Person(4, 2, "Carl", 50, null, "c")
        );
    }

    private async Task<Person[]> All() => await db.People.OrderBy(x => x.Id).ToArrayAsync();

    [Fact]
    public async Task SetFromExpressionReferencingOtherColumn()
    {
        await Seed();

        var affected = await db.People.Set(x => x.Age, x => x.Age + 1).Where(x => x.Id == 1);

        Assert.Equal(1, affected);
        Assert.Equal(new[] { 21, 30, 40, 50 }, (await All()).Select(x => x.Age));
    }

    [Fact]
    public async Task SetFromColumnToColumn()
    {
        await Seed();

        await db.People.Set(x => x.Age, x => x.TenantId * 100).WithoutWhere();

        Assert.Equal(new[] { 100, 100, 200, 200 }, (await All()).Select(x => x.Age));
    }

    [Fact]
    public async Task SetStringConcatenationExpression()
    {
        await Seed();

        await db.People.Set(x => x.Name, x => x.Name + "!").Where(x => x.Id == 2);

        Assert.Equal(
            new[] { "Bob", "Sara!", "Alice", "Carl" },
            (await All()).Select(x => x.Name)
        );
    }

    [Fact]
    public async Task MultipleSet()
    {
        await Seed();

        var affected = await db
            .People.Set(x => x.Name, "Bubba")
            .Set(x => x.Age, 99)
            .Set(x => x.Weight, x => x.Age)
            .Where(x => x.Id == 1);

        Assert.Equal(1, affected);
        var bob = (await All())[0];
        Assert.Equal("Bubba", bob.Name);
        Assert.Equal(99, bob.Age);
        // the expression is evaluated by the database against the old row values
        Assert.Equal(20, bob.Weight);
    }

    [Fact]
    public async Task SetWhereSetKeepsCondition()
    {
        await Seed();

        var affected = await db
            .People.Set(x => x.Name, "Changed")
            .Where(x => x.Id == 1)
            .Set(x => x.Age, 99);

        Assert.Equal(1, affected);
        var all = await All();
        Assert.Equal(new Person(1, 1, "Changed", 99, 70, "bobby"), all[0]);
        Assert.Equal(new Person(2, 1, "Sara", 30, null, null), all[1]);
        Assert.Equal(new Person(3, 2, "Alice", 40, 60, "al"), all[2]);
        Assert.Equal(new Person(4, 2, "Carl", 50, null, "c"), all[3]);
    }

    [Fact]
    public async Task SetWhereSetSqlStillHasWhere()
    {
        var query = db.People.Set(x => x.Name, "n").Where(x => x.Id == 1).Set(x => x.Age, 1);

        Assert.Contains("WHERE", query.RenderedSql.CommandText);
        Assert.Equal(2, query.Setters.Count);
        Assert.NotNull(query.Condition);
    }

    [Fact]
    public async Task WhereWhereAndsBothConditions()
    {
        await Seed();

        var affected = await db
            .People.Set(x => x.Name, "X")
            .Where(x => x.TenantId == 1)
            .Where(x => x.Age > 25);

        Assert.Equal(1, affected);
        Assert.Equal(new[] { "Bob", "X", "Alice", "Carl" }, (await All()).Select(x => x.Name));
    }

    [Fact]
    public async Task WhereWhereWithOrInSecondDoesNotLeakOtherTenants()
    {
        await Seed();

        var tenant = 1;
        var affected = await db
            .People.Set(x => x.Name, "X")
            .Where(x => x.TenantId == tenant)
            .Where(x => x.Id == 1 || x.Id == 3);

        Assert.Equal(1, affected);
        Assert.Equal(new[] { "X", "Sara", "Alice", "Carl" }, (await All()).Select(x => x.Name));
    }

    [Fact]
    public async Task WhereWhereWithOrInFirstKeepsPrecedence()
    {
        await Seed();

        var affected = await db
            .People.Set(x => x.Name, "X")
            .Where(x => x.Id == 1 || x.Id == 3)
            .Where(x => x.TenantId == 2);

        Assert.Equal(1, affected);
        Assert.Equal(new[] { "Bob", "Sara", "X", "Carl" }, (await All()).Select(x => x.Name));
    }

    [Fact]
    public async Task UpdateWithoutWhereUpdatesAllRows()
    {
        await Seed();

        var affected = await db.People.Set(x => x.Name, "Everyone").WithoutWhere();

        Assert.Equal(4, affected);
        Assert.All(await All(), p => Assert.Equal("Everyone", p.Name));
    }

    [Fact]
    public async Task UpdateWithoutWhereAfterSet()
    {
        await Seed();

        var affected = await db.People.Set(x => x.Name, "A").Set(x => x.Age, 1).WithoutWhere();

        Assert.Equal(4, affected);
        Assert.All(await All(), p => Assert.Equal(("A", 1), (p.Name, p.Age)));
    }

    [Fact]
    public async Task UpdateReturnsZeroWhenNothingMatches()
    {
        await Seed();

        Assert.Equal(0, await db.People.Set(x => x.Name, "Z").Where(x => x.Id == 99));
        Assert.Equal(0, await db.People.Delete().Where(x => x.Id == 99));
    }

    [Fact]
    public async Task UpdateReturnsNumberOfAffectedRows()
    {
        await Seed();

        Assert.Equal(2, await db.People.Set(x => x.Age, 1).Where(x => x.TenantId == 2));
    }

    [Fact]
    public async Task SetNullableColumnToNull()
    {
        await Seed();

        await db.People.Set(x => x.Weight, (int?)null).Where(x => x.Id == 1);
        await db.People.Set(x => x.Nick, (string?)null).Where(x => x.Id == 3);

        var all = await All();
        Assert.Null(all[0].Weight);
        Assert.Null(all[2].Nick);
        Assert.Equal(60, all[2].Weight);
        Assert.Equal("bobby", all[0].Nick);
    }

    [Fact]
    public async Task SetNullableColumnToNullViaVariableAndFromNull()
    {
        await Seed();

        int? none = null;
        await db.People.Set(x => x.Weight, none).Where(x => x.Id == 1);
        await db.People.Set(x => x.Weight, 55).Where(x => x.Id == 2);

        var all = await All();
        Assert.Null(all[0].Weight);
        Assert.Equal(55, all[1].Weight);
    }

    [Fact]
    public async Task SetNullableToNullByExpression()
    {
        await Seed();

        await db.People.Set(x => x.Weight, x => null).Where(x => x.Id == 1);

        Assert.Null((await All())[0].Weight);
    }

    [Fact]
    public async Task SetCoalesceExpression()
    {
        await Seed();

        await db.People.Set(x => x.Weight, x => x.Weight ?? 0).WithoutWhere();

        Assert.Equal(new int?[] { 70, 0, 60, 0 }, (await All()).Select(x => x.Weight));
    }

    [Fact]
    public async Task SetValueWithQuoteIsNotInjected()
    {
        await Seed();

        var name = "x'; DROP TABLE update_delete_people; --";
        await db.People.Set(x => x.Name, name).Where(x => x.Id == 1);
        await db.People.Set(x => x.Name, "O'Brien").Where(x => x.Id == 2);

        var all = await All();
        Assert.Equal(name, all[0].Name);
        Assert.Equal("O'Brien", all[1].Name);
        Assert.Equal(4, all.Length);
    }

    [Fact]
    public async Task SetSqlUsesParametersForValues()
    {
        var q = db.People.Set(x => x.Name, "secret-value").Set(x => x.Age, 4242).Where(x => x.Id == 7);

        var sql = q.RenderedSql;
        Assert.DoesNotContain("secret-value", sql.CommandText);
        Assert.DoesNotContain("4242", sql.CommandText);
        Assert.Equal(3, sql.Parameters.Length);
        Assert.StartsWith("UPDATE \"update_delete_people\" SET \"name\" = $1, \"age\" = $2 WHERE", sql.CommandText);
    }

    [Fact]
    public async Task UpdateInTransactionBatch()
    {
        await Seed();

        await db.Transaction(
            db.People.Set(x => x.Name, "T").Where(x => x.Id == 1),
            db.People.Delete().Where(x => x.Id == 2)
        );

        var all = await All();
        Assert.Equal(3, all.Length);
        Assert.Equal("T", all[0].Name);
    }

    // ---- delete ----

    [Fact]
    public async Task DeleteWhere()
    {
        await Seed();

        var deleted = await db.People.Delete().Where(x => x.TenantId == 1);

        Assert.Equal(2, deleted);
        Assert.Equal(new[] { 3, 4 }, (await All()).Select(x => x.Id));
    }

    [Fact]
    public async Task DeleteWhereAndsBoth()
    {
        await Seed();

        var deleted = await db.People.Delete().Where(x => x.TenantId == 1 && x.Age > 25);

        Assert.Equal(1, deleted);
        Assert.Equal(new[] { 1, 3, 4 }, (await All()).Select(x => x.Id));
    }

    [Fact]
    public async Task DeleteWithoutWhereDeletesAll()
    {
        await Seed();

        var deleted = await db.People.Delete().WithoutWhere();

        Assert.Equal(4, deleted);
        Assert.Empty(await All());
    }

    [Fact]
    public async Task DeleteWithOrInsideDoesNotLeak()
    {
        await Seed();

        var tenant = 1;
        var deleted = await db.People.Delete().Where(x => x.TenantId == tenant && (x.Id == 1 || x.Id == 3));

        Assert.Equal(1, deleted);
        Assert.Equal(new[] { 2, 3, 4 }, (await All()).Select(x => x.Id));
    }

    [Fact]
    public async Task DeleteSql()
    {
        var q = db.People.Delete().Where(x => x.Id == 1);

        Assert.Equal(
            "DELETE FROM \"update_delete_people\" WHERE (\"id\" = $1)",
            q.RenderedSql.CommandText
        );
        Assert.Equal("DELETE FROM \"update_delete_people\"", db.People.Delete().WithoutWhere().RenderedSql.CommandText);
    }

    [Fact]
    public async Task DeleteWhereWhereAndsBothConditions()
    {
        await Seed();

        var deleted = await db.People.Delete().Where(x => x.TenantId == 1).Where(x => x.Age > 25);

        Assert.Equal(1, deleted);
        Assert.Equal(new[] { 1, 3, 4 }, (await All()).Select(x => x.Id));
    }

    [Fact]
    public async Task DeleteWhereWhereWithOrInSecondDoesNotLeakOtherTenants()
    {
        await Seed();

        var tenant = 1;
        var query = db.People.Delete().Where(x => x.TenantId == tenant).Where(x => x.Id == 1 || x.Id == 3);

        Assert.Equal(
            "DELETE FROM \"update_delete_people\" WHERE ((\"tenant_id\" = $1) AND ((\"id\" = $2) OR (\"id\" = $3)))",
            query.RenderedSql.CommandText
        );
        Assert.Equal(1, await query);
        Assert.Equal(new[] { 2, 3, 4 }, (await All()).Select(x => x.Id));
    }

    [Fact]
    public async Task DeleteWithoutWhereThenWhereRestrictsRows()
    {
        await Seed();

        var deleted = await db.People.Delete().WithoutWhere().Where(x => x.Id == 4);

        Assert.Equal(1, deleted);
        Assert.Equal(new[] { 1, 2, 3 }, (await All()).Select(x => x.Id));
    }

    [Fact]
    public async Task DeleteWithNullCheck()
    {
        await Seed();

        var deleted = await db.People.Delete().Where(x => x.Nick == null);

        Assert.Equal(1, deleted);
        Assert.Equal(new[] { 1, 3, 4 }, (await All()).Select(x => x.Id));
    }

    private class TestDbContext(DbOptions options) : DbContext(options)
    {
        public Table<Person> People { get; } =
            new(new TableOptions(options) { Name = "update_delete_people" });
    }

    private record Person(int Id, int TenantId, string Name, int Age, int? Weight, string? Nick);

    [DbMappers]
    private partial class DbMappers;
}



