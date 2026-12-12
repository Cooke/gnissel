using Cooke.Gnissel.Npgsql;
using Cooke.Gnissel.Queries;
using Cooke.Gnissel.Typed.Test.Fixtures;

namespace Cooke.Gnissel.Typed.Test;

/// <summary>Enums stored as integers (MappingTechnique.AsInteger; the default AsIs fails in Npgsql), including nullable enum columns.</summary>
[Collection("Database collection")]
public partial class EnumIntTests : IDisposable
{
    private readonly TestDbContext db;

    public EnumIntTests(DatabaseFixture databaseFixture, ITestOutputHelper testOutputHelper)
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
                    create table enum_int_users
                    (
                        id     integer primary key,
                        name   text NOT NULL,
                        role   integer NOT NULL
                    )
                """
            )
            .GetAwaiter()
            .GetResult();
    }

    public void Dispose()
    {
        db.NonQuery($"DROP TABLE enum_int_users").GetAwaiter().GetResult();
    }

    private async Task Seed()
    {
        await db.Users.Insert(
            new User(1, "Guest", Role.Guest),
            new User(2, "User", Role.User),
            new User(3, "Admin", Role.Admin)
        );
    }

    private static async Task<int[]> Ids(IQuery<User> query) =>
        (await query.ToArrayAsync()).Select(x => x.Id).Order().ToArray();

    [Fact]
    public async Task CompareWithConstant()
    {
        await Seed();

        var query = db.Users.Where(x => x.Role == Role.Admin);

        Assert.Equal(new[] { 3 }, await Ids(query));
        Assert.Equal(5, query.RenderedSql.Parameters.Single().Value);
    }

    [Fact]
    public async Task CompareWithCapturedVariable()
    {
        await Seed();

        var role = Role.User;
        var query = db.Users.Where(x => x.Role == role);

        Assert.Equal(new[] { 2 }, await Ids(query));
        Assert.Equal(1, query.RenderedSql.Parameters.Single().Value);
    }

    [Fact]
    public async Task CompareNotEqual()
    {
        await Seed();

        var role = Role.Admin;
        Assert.Equal(new[] { 1, 2 }, await Ids(db.Users.Where(x => x.Role != role)));
        Assert.Equal(new[] { 1, 3 }, await Ids(db.Users.Where(x => x.Role != Role.User)));
    }

    [Fact]
    public async Task CompareOrdering()
    {
        await Seed();

        Assert.Equal(new[] { 3 }, await Ids(db.Users.Where(x => x.Role > Role.User)));
        Assert.Equal(new[] { 2, 3 }, await Ids(db.Users.Where(x => x.Role >= Role.User)));
        Assert.Equal(new[] { 1 }, await Ids(db.Users.Where(x => x.Role < Role.User)));
    }

    [Fact]
    public async Task CompareWithCastConstant()
    {
        await Seed();

        Assert.Equal(new[] { 3 }, await Ids(db.Users.Where(x => x.Role == (Role)5)));
    }

    [Fact]
    public async Task SelectEnumColumn()
    {
        await Seed();

        var roles = await db.Users.Select(x => x.Role).ToArrayAsync();

        Assert.Equal(new[] { Role.Guest, Role.User, Role.Admin }, roles.Order());
    }

    [Fact]
    public async Task ContainsOfEnumArray()
    {
        await Seed();

        var roles = new[] { Role.Guest, Role.Admin };
        var query = db.Users.Where(x => roles.Contains(x.Role));

        Assert.Equal(new[] { 1, 3 }, await Ids(query));
        // mapped through the enum writer: one integer[] parameter, nothing inlined
        Assert.Equal(new[] { 0, 5 }, Assert.IsType<int[]>(query.RenderedSql.Parameters.Single().Value));
        Assert.Contains("= ANY($1)", query.RenderedSql.CommandText);
    }

    [Fact]
    public async Task ContainsOfEnumList()
    {
        await Seed();

        var roles = new List<Role> { Role.User };

        Assert.Equal(new[] { 2 }, await Ids(db.Users.Where(x => roles.Contains(x.Role))));
        Assert.Equal(new[] { 1, 3 }, await Ids(db.Users.Where(x => !roles.Contains(x.Role))));
    }

    [Fact]
    public async Task ContainsOfEmptyEnumCollection()
    {
        await Seed();

        var roles = Array.Empty<Role>();

        Assert.Empty(await Ids(db.Users.Where(x => roles.Contains(x.Role))));
    }

    [Fact]
    public async Task ContainsOfEnumsCombinedWithOr()
    {
        await Seed();

        var roles = new[] { Role.Admin };

        Assert.Equal(
            new[] { 1, 3 },
            await Ids(db.Users.Where(x => x.Id != 2).Where(x => roles.Contains(x.Role) || x.Name == "Guest"))
        );
    }

    [Fact]
    public async Task InsertStoresIntegerValues()
    {
        await Seed();

        var roles = await db.Query<int>($"SELECT role FROM enum_int_users ORDER BY id").ToArrayAsync();

        Assert.Equal(new[] { 0, 1, 5 }, roles);
    }

    [Fact]
    public async Task EnumPredicateWithOrDoesNotLeak()
    {
        await Seed();

        var ids = await Ids(
            db.Users.Where(x => x.Id != 3).Where(x => x.Role == Role.Admin || x.Role == Role.User)
        );

        Assert.Equal(new[] { 2 }, ids);
    }

    [Fact]
    public async Task UpdateFromConstantVariableAndExpression()
    {
        await Seed();

        var role = Role.Admin;
        await db.Users.Set(x => x.Role, role).Where(x => x.Id == 1);
        await db.Users.Set(x => x.Role, Role.Guest).Where(x => x.Id == 2);
        await db.Users.Set(x => x.Role, x => Role.User).Where(x => x.Id == 3);

        var all = await db.Users.OrderBy(x => x.Id).ToArrayAsync();
        Assert.Equal(new[] { Role.Admin, Role.Guest, Role.User }, all.Select(x => x.Role));
        Assert.Equal(
            new[] { 5, 0, 1 },
            await db.Query<int>($"SELECT role FROM enum_int_users ORDER BY id").ToArrayAsync()
        );
    }
    private class TestDbContext(DbOptions options) : DbContext(options)
    {
        public Table<User> Users { get; } = new(new TableOptions(options) { Name = "enum_int_users" });
    }

    private record User(int Id, string Name, Role Role);

    private enum Role
    {
        Guest = 0,
        User = 1,
        Admin = 5,
    }

    [DbMappers(EnumMappingTechnique = MappingTechnique.AsInteger)]
    private partial class DbMappers;
}






