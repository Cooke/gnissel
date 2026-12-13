#region

using Cooke.Gnissel.Npgsql;
using Npgsql;

#endregion

namespace Cooke.Gnissel.Test;

/// <summary>Many rows in one statement with <c>Sql.Unnest(rows)</c>.</summary>
public partial class UnnestTests : IClassFixture<ClassLifetime<UnnestTests>>, IOneTimeSetup, IAsyncLifetime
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
            .CreateCommand(
                """
                create table unnest_users
                (
                    id         integer primary key,
                    name       text not null,
                    email      text,
                    age        integer,
                    status     text not null,
                    created_at timestamptz not null,
                    tenant     text
                );
                create table unnest_ids (id integer primary key);
                create table unnest_wrapped (id uuid primary key, city text, street text);
                """
            )
            .ExecuteNonQueryAsync();
    }

    static async Task IOneTimeSetup.OneTimeTearDown()
    {
        await _dataSource
            .CreateCommand("drop table unnest_users; drop table unnest_ids; drop table unnest_wrapped;")
            .ExecuteNonQueryAsync();
        await _dataSource.DisposeAsync();
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await _dataSource
            .CreateCommand("truncate unnest_users, unnest_ids, unnest_wrapped")
            .ExecuteNonQueryAsync();
    }

    private static readonly DateTimeOffset Created = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

    private static User[] CreateUsers(int count) =>
        Enumerable
            .Range(1, count)
            .Select(i => new User(
                i,
                "User " + i,
                i % 3 == 0 ? null : $"user{i}@example.com",
                i % 2 == 0 ? null : 20 + i % 50,
                i % 2 == 0 ? Status.Active : Status.Inactive,
                Created
            ))
            .ToArray();

    private static async Task<User[]> ReadUsers() =>
        await _db
            .Query<User>($"SELECT id, name, email, age, status, created_at FROM unnest_users ORDER BY id")
            .ToArrayAsync();

    [Fact]
    public async Task InsertsRows()
    {
        var users = CreateUsers(5);

        var affected = await _db.NonQuery(
            $"INSERT INTO unnest_users (id, name, email, age, status, created_at) SELECT * FROM {Sql.Unnest(users)}"
        );

        Assert.Equal(5, affected);
        Assert.Equal(users, await ReadUsers());
    }

    [Fact]
    public async Task InsertsManyRows()
    {
        var users = CreateUsers(20_000);

        await _db.NonQuery(
            $"INSERT INTO unnest_users (id, name, email, age, status, created_at) SELECT * FROM {Sql.Unnest(users)}"
        );

        Assert.Equal(users, await ReadUsers());
    }

    [Fact]
    public async Task ColumnsAreNamedByTheNameProvider()
    {
        await _db.NonQuery(
            $"""
            INSERT INTO unnest_users (id, name, email, age, status, created_at, tenant)
            SELECT u.id, u.name, u.email, u.age, u.status, u.created_at, {"t1"}
            FROM {Sql.Unnest(CreateUsers(2), "u")}
            WHERE u.id > {1}
            """
        );

        Assert.Equal(
            new[] { (2, "t1") },
            await _db.Query<(int, string)>($"SELECT id, tenant FROM unnest_users").ToArrayAsync()
        );
    }

    [Fact]
    public async Task WorksWithOnConflictAndReturning()
    {
        await _db.NonQuery(
            $"INSERT INTO unnest_users (id, name, email, age, status, created_at) SELECT * FROM {Sql.Unnest(CreateUsers(2))}"
        );

        var changed = CreateUsers(3).Select(u => u with { Name = u.Name + "!" }).ToArray();
        var ids = await _db.Query<int>(
                $"""
                INSERT INTO unnest_users (id, name, email, age, status, created_at)
                SELECT * FROM {Sql.Unnest(changed)}
                ON CONFLICT (id) DO UPDATE SET name = excluded.name
                RETURNING id
                """
            )
            .ToArrayAsync();

        Assert.Equal(new[] { 1, 2, 3 }, ids.Order());
        Assert.Equal(changed, await ReadUsers());
    }

    [Fact]
    public async Task EmptyRowsInsertNothing()
    {
        Assert.Equal(
            0,
            await _db.NonQuery(
                $"INSERT INTO unnest_users (id, name, email, age, status, created_at) SELECT * FROM {Sql.Unnest(Array.Empty<User>())}"
            )
        );
    }

    [Fact]
    public async Task SingleValues()
    {
        await _db.NonQuery($"INSERT INTO unnest_ids SELECT * FROM {Sql.Unnest(new[] { 3, 1, 2 })}");
        Assert.Equal(
            new[] { 1, 2, 3 },
            await _db.Query<int>($"SELECT id FROM unnest_ids ORDER BY id").ToArrayAsync()
        );

        // The column of a single value is named value
        Assert.Equal(
            new[] { 4, 5 },
            await _db.Query<int>($"SELECT ids.value FROM {Sql.Unnest(new[] { 4, 5 }, "ids")} ORDER BY 1")
                .ToArrayAsync()
        );
    }

    [Fact]
    public async Task NestedAndWrappedMembers()
    {
        var places = new[]
        {
            new Place(new PlaceId(Guid.NewGuid()), new Address("Sundsvall", "Storgatan 1")),
            new Place(new PlaceId(Guid.NewGuid()), new Address("Umeå", null)),
        };

        await _db.NonQuery($"INSERT INTO unnest_wrapped (id, city, street) SELECT * FROM {Sql.Unnest(places)}");

        Assert.Equal(
            places.OrderBy(p => p.Id.Value),
            await _db.Query<Place>($"SELECT id, city, street FROM unnest_wrapped ORDER BY id")
                .ToArrayAsync()
        );
    }

    [Fact]
    public async Task CanBeBatched()
    {
        await _db.Batch(
            _db.NonQuery($"INSERT INTO unnest_ids SELECT * FROM {Sql.Unnest(new[] { 1, 2 })}"),
            _db.NonQuery($"INSERT INTO unnest_ids SELECT * FROM {Sql.Unnest(new[] { 3 })}")
        );

        Assert.Equal(3, await _db.QuerySingle<int>($"SELECT count(*)::int FROM unnest_ids"));
    }

    [Fact]
    public async Task WhenChoosesSql()
    {
        await _db.NonQuery($"INSERT INTO unnest_ids SELECT * FROM {Sql.Unnest(new[] { 1, 2, 3 })}");

        Task<int[]> Ids(bool onlyLarge) =>
            _db.Query<int>(
                    $"SELECT id FROM unnest_ids WHERE {Sql.When(onlyLarge, $"id > {1}", $"true")} {Sql.When(onlyLarge, $"AND id < {3}")} ORDER BY id"
                )
                .ToArrayAsync()
                .AsTask();

        Assert.Equal(new[] { 2 }, await Ids(true));
        Assert.Equal(new[] { 1, 2, 3 }, await Ids(false));
    }

    private enum Status
    {
        Active,
        Inactive,
    }

    private record User(
        int Id,
        string Name,
        string? Email,
        int? Age,
        Status Status,
        DateTimeOffset CreatedAt
    );

    private record PlaceId(Guid Value);

    private record Address(string City, string? Street);

    private record Place(PlaceId Id, Address Address);

    [DbMappers(EnumMappingTechnique = MappingTechnique.AsString)]
    private partial class DbMappers;
}
