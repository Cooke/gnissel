#region

using Cooke.Gnissel.Npgsql;

#endregion

namespace Cooke.Gnissel.Test;

public partial class NamingConventionTests : IClassFixture<ClassLifetime<NamingConventionTests>>, IOneTimeSetup
{
    private static NpgsqlDbAdapter _adapter = null!;

    static Task IOneTimeSetup.OneTimeSetUp()
    {
        _adapter = new NpgsqlDbAdapter(Fixture.DataSourceBuilder.Build());
        return Task.CompletedTask;
    }

    [Theory]
    [InlineData("UserName", "user_name")]
    [InlineData("userName", "user_name")]
    [InlineData("UserID", "user_id")]
    [InlineData("HTTPServer", "http_server")]
    [InlineData("IBAN", "iban")]
    [InlineData("Address1", "address1")]
    [InlineData("Address1Line", "address1_line")]
    [InlineData("User_Name", "user_name")]
    [InlineData("X", "x")]
    public void SnakeCaseTreatsAcronymsAsOneWord(string member, string column) =>
        Assert.Equal(column, new SnakeCaseDbNameProvider().ToColumnName(member));

    [Fact]
    public void SnakeCaseDoesNotDependOnTheCulture()
    {
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new("tr-TR");
            Assert.Equal("user_id", new SnakeCaseDbNameProvider().ToColumnName("UserId"));
            Assert.Equal("id", new SnakeCaseDbNameProvider().ToColumnName("Id"));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = culture;
        }
    }

    [Fact]
    public async Task ReadAsIs()
    {
        var db = new DbContext(new(_adapter, new Mapper(new DefaultDbNameProvider())));
        var user = await db.QuerySingle<User>(
            $"SELECT '1' as \"Id\", 'Joe' as \"FirstName\", 25 as \"Age\", 'Queenstreet' as \"StreetName\", 'New York' as \"City\""
        );
        Assert.Multiple(() =>
        {
            Assert.Equal("1", user.Id);
            Assert.Equal("Joe", user.FirstName);
            Assert.Equal(25, user.Age);
            Assert.Equal("Queenstreet", user.Address.StreetName);
            Assert.Equal("New York", user.Address.City);
        });
    }

    [Fact]
    public async Task ReadSnakeCase()
    {
        var db = new DbContext(new(_adapter, new Mapper(new SnakeCaseDbNameProvider())));
        var user = await db.QuerySingle<User>(
            $"SELECT '1' as \"id\", 'Joe' as \"first_name\", 25 as \"age\", 'Queenstreet' as \"street_name\", 'New York' as \"city\""
        );
        Assert.Multiple(() =>
        {
            Assert.Equal("1", user.Id);
            Assert.Equal("Joe", user.FirstName);
            Assert.Equal(25, user.Age);
            Assert.Equal("Queenstreet", user.Address.StreetName);
            Assert.Equal("New York", user.Address.City);
        });
    }

    [Fact]
    public async Task ReadAsIsAndPrioritizePropertyCasing()
    {
        var db = new DbContext(new(_adapter, new Mapper(new DefaultDbNameProvider())));
        var user = await db.QuerySingle<UserClass>(
            $"SELECT '1' as \"Id\", 'Joe' as \"FirstName\", 25 as \"Age\", 'Queenstreet' as \"StreetName\", 'New York' as \"City\""
        );
        Assert.Multiple(() =>
        {
            Assert.Equal("1", user.Id);
            Assert.Equal("Joe", user.FirstName);
            Assert.Equal(25, user.Age);
            Assert.Equal("Queenstreet", user.Address.StreetName);
            Assert.Equal("New York", user.Address.City);
        });
    }

    private record User(string Id, string FirstName, int Age, UserAddress Address);

    private record UserAddress(string StreetName, string City);

    private class UserClass(string id, string firstName, int age, UserAddress address)
    {
        public string Id => id;

        public string FirstName => firstName;

        public int Age => age;

        public UserAddress Address => address;
    }

    [DbMappers]
    private partial class Mapper;
}
