using Cooke.Gnissel.Npgsql;
using Cooke.Gnissel.Queries;
using Cooke.Gnissel.Typed.Test.Fixtures;
using Npgsql;

namespace Cooke.Gnissel.Typed.Test;

/// <summary>Enums passed to Npgsql unchanged (MappingTechnique.AsIs) and stored in a PostgreSQL enum type.</summary>
[Collection("Database collection")]
public partial class EnumAsIsTests : IDisposable
{
    private readonly NpgsqlDataSource dataSource;
    private readonly TestDbContext db;
    private readonly TestDbContext setupDb;

    public EnumAsIsTests(DatabaseFixture databaseFixture, ITestOutputHelper testOutputHelper)
    {
        databaseFixture.SetOutputHelper(testOutputHelper);
        setupDb = new TestDbContext(
            new(
                new NpgsqlDbAdapter(databaseFixture.DataSource),
                new DbMappers(new SnakeCaseDbNameProvider())
            )
        );
        setupDb
            .NonQuery(
                $"""
                    create type as_is_mood as enum ('happy', 'sad', 'angry');

                    create table as_is_people
                    (
                        id       integer primary key,
                        name     text NOT NULL,
                        mood     as_is_mood NOT NULL
                    )
                """
            )
            .GetAwaiter()
            .GetResult();

        // The enum type must exist before the data source loads its types
        var builder = new NpgsqlDataSourceBuilder(databaseFixture.DataSourceBuilder.ConnectionString);
        builder.MapEnum<Mood>("as_is_mood");
        dataSource = builder.Build();
        db = new TestDbContext(
            new(new NpgsqlDbAdapter(dataSource), new DbMappers(new SnakeCaseDbNameProvider()))
        );
    }

    public void Dispose()
    {
        dataSource.Dispose();
        setupDb
            .NonQuery($"DROP TABLE as_is_people; DROP TYPE as_is_mood")
            .GetAwaiter()
            .GetResult();
    }

    private async Task Seed()
    {
        await db.People.Insert(
            new Person(1, "Bob", Mood.Happy),
            new Person(2, "Sara", Mood.Sad),
            new Person(3, "Alice", Mood.Angry)
        );
    }

    private static async Task<int[]> Ids(IQuery<Person> query) =>
        (await query.ToArrayAsync()).Select(x => x.Id).Order().ToArray();

    [Fact]
    public async Task CompareWithCapturedVariable()
    {
        await Seed();

        var mood = Mood.Sad;

        Assert.Equal(new[] { 2 }, await Ids(db.People.Where(x => x.Mood == mood)));
    }

    [Fact]
    public async Task ContainsOfEnums()
    {
        await Seed();

        var moods = new[] { Mood.Happy, Mood.Angry };
        var query = db.People.Where(x => moods.Contains(x.Mood));

        Assert.Equal(new[] { 1, 3 }, await Ids(query));
        // the enum values are passed unchanged, as an array of the mapped enum type
        Assert.Equal(moods, Assert.IsType<Mood[]>(query.RenderedSql.Parameters.Single().Value));
    }

    [Fact]
    public async Task ContainsOfEmptyEnumCollection()
    {
        await Seed();

        var moods = new List<Mood>();

        Assert.Empty(await Ids(db.People.Where(x => moods.Contains(x.Mood))));
    }

    private class TestDbContext(DbOptions options) : DbContext(options)
    {
        public Table<Person> People { get; } =
            new(new TableOptions(options) { Name = "as_is_people" });
    }

    private record Person(int Id, string Name, Mood Mood);

    private enum Mood
    {
        Happy,
        Sad,
        Angry,
    }

    [DbMappers(EnumMappingTechnique = MappingTechnique.AsIs)]
    private partial class DbMappers;
}
