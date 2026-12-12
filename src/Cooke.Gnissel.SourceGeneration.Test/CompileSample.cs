using Cooke.Gnissel;
using Cooke.Gnissel.Npgsql;
using Cooke.Gnissel.Queries;

// Not a test: this code only has to compile. It exercises the generator, as a real analyzer reference,
// on the shapes below.
public static class CompileSample
{
    public static void Run()
    {
        var adapter = new NpgsqlDbAdapter(null!);
        var dbContext = new MyDbContext(new DbOptions(adapter, new Mappers(new SnakeCaseDbNameProvider())));
        _ = dbContext.Query<User>($"");
        _ = dbContext.Query<User?>($"");
        _ = dbContext.Query<(User, Device)>($"");
        _ = dbContext.Query<(User, User, User)>($"");
        _ = dbContext.Query<(User, User, User?)>($"");
        _ = dbContext.Query<Address?>($"");
        _ = dbContext.Query<(int, string, int)>($"");
        _ = dbContext.Query<(int, string?, int)>($"");
        _ = dbContext.Query<string>($"");
        _ = dbContext.Query<int>(
            $"SELECT count(*) FROM users WHERE type={"Hello"} AND created_at > {DateTime.Now}"
        );
        _ = dbContext.Query<int?>($"");

        _ = dbContext.Query<DateTime>($"");
        _ = dbContext.Query<DateTime?>($"");
        _ = dbContext.Query<TimeSpan>($"");
        _ = dbContext.Query<TimeSpan?>($"");

        _ = dbContext.Query<(TimeSpan?, DateTime)>($"");
        _ = dbContext.Query<(TimeSpan, DateTime)>($"");

        Query<T> Test<T>()
        {
            return dbContext.Query<T>($"");
        }

        _ = dbContext.Query<Session>($"SELECT * FROM sessions WHERE settings = {new Settings()}");
        _ = dbContext.NonQuery($"UPDATE users SET role = {Role.Admin} WHERE name = ANY({new[] { "a" }})");
    }
}

public record User(
    string Name,
    int Age,
    int? Size,
    Role role,
    DateTime CreatedAt,
    DateTime? UpdatedAt,
    TimeSpan PlayTime,
    TimeSpan? IdleTime,
    Address address
);

public class Device(string Name, string? Model);

public class Address(string Street, string City, string? ZipCode);

public enum Role
{
    Admin,
    User,
}

[DbMap(Technique = MappingTechnique.AsIs, DbTypeName = "jsonb")]
public class Settings
{
    public string Theme { get; set; } = "";
}

public record Account(int Id, string Name);

public record Challenge(int Id, int AccountId);

public record AccountRole(int AccountId, string Role);

public record Session(string Id, Settings Settings);

public class MyDbContext(DbOptions dbOptions) : DbContext(dbOptions);

[DbMappers]
[DbMap(typeof(TimeSpan))]
public partial class Mappers;
