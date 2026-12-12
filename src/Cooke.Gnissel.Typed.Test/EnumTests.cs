using Cooke.Gnissel.Npgsql;
using Cooke.Gnissel.Queries;
using Cooke.Gnissel.Typed.Test.Fixtures;

namespace Cooke.Gnissel.Typed.Test;

[Collection("Database collection")]
public partial class EnumTests : IDisposable
{
    private readonly TestDbContext db;

    public EnumTests(DatabaseFixture databaseFixture, ITestOutputHelper testOutputHelper)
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
                    create table users
                    (
                        id   integer primary key,
                        name text,
                        age  integer,
                        role text
                    )
                """
            )
            .GetAwaiter()
            .GetResult();
    }

    public void Dispose()
    {
        db.NonQuery($"DROP TABLE users").GetAwaiter().GetResult();
    }

    [Fact]
    public async Task Insert()
    {
        var bob = new User(1, "Bob", 25, Role.Admin);
        await db.Users.Insert(bob);

        var users = await db.Query<User>($"SELECT * FROM users").ToArrayAsync();

        Assert.Equal([bob], users);
    }

    [Fact]
    public async Task Update()
    {
        var bob = new User(1, "Bob", 25, Role.Admin);
        await db.Users.Insert(bob);

        await db.Users.Set(x => x.Role, Role.User).WithoutWhere();

        var users = await db.Query<User>($"SELECT * FROM users").ToArrayAsync();
        Assert.Equal([bob with { Role = Role.User }], users);
    }

    [Fact]
    public async Task CompareEnumValues()
    {
        var bob = new User(1, "Bob", 30, Role.User);
        var sara = new User(2, "Sara", 20, Role.Admin);
        await db.Users.Insert(bob, sara);

        var users = await db.Users.Where(x => x.Role == Role.Admin).ToArrayAsync();
        Assert.Equal([sara], users);
    }

    [Fact]
    public async Task CompareEnumCapturedVariable()
    {
        var bob = new User(1, "Bob", 30, Role.User);
        var sara = new User(2, "Sara", 20, Role.Admin);
        await db.Users.Insert(bob, sara);

        var role = Role.Admin;
        var query = db.Users.Where(x => x.Role == role);

        Assert.Equal([sara], await query.ToArrayAsync());
        // mapped through the enum writer: the enum is stored (and compared) as text
        Assert.Equal("Admin", query.RenderedSql.Parameters.Single().Value);
    }

    [Fact]
    public async Task CompareEnumNotEqualConstantAndVariable()
    {
        var bob = new User(1, "Bob", 30, Role.User);
        var sara = new User(2, "Sara", 20, Role.Admin);
        await db.Users.Insert(bob, sara);

        var role = Role.Admin;
        Assert.Equal([bob], await db.Users.Where(x => x.Role != Role.Admin).ToArrayAsync());
        Assert.Equal([bob], await db.Users.Where(x => x.Role != role).ToArrayAsync());
    }

    [Fact]
    public async Task CompareEnumConstantParameterIsText()
    {
        var query = db.Users.Where(x => x.Role == Role.User);

        Assert.Equal("User", query.RenderedSql.Parameters.Single().Value);
        Assert.DoesNotContain("User", query.RenderedSql.CommandText);
    }

    [Fact]
    public async Task CompareEnumInsideOrKeepsPrecedence()
    {
        var bob = new User(1, "Bob", 30, Role.User);
        var sara = new User(2, "Sara", 20, Role.Admin);
        await db.Users.Insert(bob, sara);

        var users = await db
            .Users.Where(x => x.Age > 25)
            .Where(x => x.Role == Role.Admin || x.Role == Role.User)
            .ToArrayAsync();

        Assert.Equal([bob], users);
    }

    [Fact]
    public async Task ContainsOfEnums()
    {
        var bob = new User(1, "Bob", 30, Role.User);
        var sara = new User(2, "Sara", 20, Role.Admin);
        await db.Users.Insert(bob, sara);

        var roles = new[] { Role.Admin };
        var query = db.Users.Where(x => roles.Contains(x.Role));

        Assert.Equal([sara], await query.ToArrayAsync());
        // mapped through the enum writer: one text[] parameter, nothing inlined
        Assert.Equal(new[] { "Admin" }, Assert.IsType<string[]>(query.RenderedSql.Parameters.Single().Value));
        Assert.DoesNotContain("Admin", query.RenderedSql.CommandText);

        var both = new List<Role> { Role.Admin, Role.User };
        Assert.Equal(2, (await db.Users.Where(x => both.Contains(x.Role)).ToArrayAsync()).Length);
    }

    [Fact]
    public async Task UpdateEnumFromCapturedVariable()
    {
        var bob = new User(1, "Bob", 25, Role.Admin);
        await db.Users.Insert(bob);

        var role = Role.User;
        await db.Users.Set(x => x.Role, role).Where(x => x.Role == Role.Admin);

        var users = await db.Query<User>($"SELECT * FROM users ORDER BY id").ToArrayAsync();
        Assert.Equal([bob with { Role = Role.User }], users);
    }

    [Fact]
    public async Task UpdateEnumFromExpression()
    {
        var bob = new User(1, "Bob", 25, Role.Admin);
        await db.Users.Insert(bob);

        await db.Users.Set(x => x.Role, x => Role.User).WithoutWhere();

        var role = await db.QuerySingle<string>($"SELECT role FROM users");
        Assert.Equal("User", role);
    }
    private class TestDbContext(DbOptions options) : DbContext(options)
    {
        public Table<User> Users { get; } = new(options);
    }

    private record User(int Id, string Name, int Age, Role Role);

    private enum Role
    {
        Admin,
        User,
    }

    [DbMappers(EnumMappingTechnique = MappingTechnique.AsString)]
    private partial class DbMappers;
}


