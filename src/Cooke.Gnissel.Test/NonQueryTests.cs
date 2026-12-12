#region

using Cooke.Gnissel.Npgsql;
using Dapper;
using Npgsql;

#endregion

namespace Cooke.Gnissel.Test;

public partial class NonQueryTests : IClassFixture<ClassLifetime<NonQueryTests>>, IOneTimeSetup, IAsyncLifetime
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
                    create table users
                    (
                        id   integer primary key generated always as identity,
                        name text,
                        age  integer
                    );
                """
            )
            .ExecuteNonQueryAsync();
    }

    static async Task IOneTimeSetup.OneTimeTearDown()
    {
        await _dataSource.CreateCommand("drop table users;").ExecuteNonQueryAsync();
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync()
    {
        _dataSource.CreateCommand("TRUNCATE users RESTART IDENTITY CASCADE").ExecuteNonQuery();
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task InsertOne()
    {
        var name = "Bob";
        var result = await _db.NonQuery($"INSERT INTO users(name, age) VALUES({name}, 25)");
        Assert.Equal(1, result);

        var fetched = _dataSource.OpenConnection().QuerySingle<User>("SELECT * FROM users");
        Assert.Equal(new User(1, "Bob", 25), fetched);
    }

    private record User(int Id, string Name, int Age);

    [DbMappers]
    private partial class DbMappers;
}
