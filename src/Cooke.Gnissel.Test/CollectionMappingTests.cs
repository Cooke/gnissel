using System.Collections.Immutable;
using Cooke.Gnissel.Npgsql;

namespace Cooke.Gnissel.Test;

/// <summary>Collections of single values as parameters and columns.</summary>
public partial class CollectionMappingTests
    : IClassFixture<ClassLifetime<CollectionMappingTests>>,
        IOneTimeSetup
{
    private static DbContext _db = null!;

    static Task IOneTimeSetup.OneTimeSetUp()
    {
        _db = new DbContext(
            new NpgsqlDbAdapter(Fixture.DataSourceBuilder.EnableDynamicJson().Build()),
            new Mappers(new SnakeCaseDbNameProvider())
        );
        return Task.CompletedTask;
    }

    [Fact]
    public async Task WritesCollectionsOfWrappers()
    {
        UserId[] array = [new(1), new(3)];
        List<UserId> list = [.. array];
        IEnumerable<UserId> lazy = array.Where(_ => true);
        UserId?[] withNull = [new(1), null, new(3)];
        Key[] structs = [new(1), new(3)];
        Key?[] nullableStructs = [new(1), null, new(3)];
        Name[] names = [new("1"), new("3")];
        Settable[] settable = [new() { Value = 1 }, new() { Value = 3 }];

        var expected = new[] { 1, 3 };
        Assert.Equal(expected, await _db.Query<int>($"SELECT x FROM generate_series(1, 4) x WHERE x = ANY({array})").ToArrayAsync());
        Assert.Equal(expected, await _db.Query<int>($"SELECT x FROM generate_series(1, 4) x WHERE x = ANY({list})").ToArrayAsync());
        Assert.Equal(expected, await _db.Query<int>($"SELECT x FROM generate_series(1, 4) x WHERE x = ANY({lazy})").ToArrayAsync());
        Assert.Equal(expected, await _db.Query<int>($"SELECT x FROM generate_series(1, 4) x WHERE x = ANY({withNull})").ToArrayAsync());
        Assert.Equal(expected, await _db.Query<int>($"SELECT x FROM generate_series(1, 4) x WHERE x = ANY({structs})").ToArrayAsync());
        Assert.Equal(expected, await _db.Query<int>($"SELECT x FROM generate_series(1, 4) x WHERE x = ANY({nullableStructs})").ToArrayAsync());
        Assert.Equal(expected, await _db.Query<int>($"SELECT x FROM generate_series(1, 4) x WHERE x::text = ANY({names})").ToArrayAsync());
        Assert.Equal(expected, await _db.Query<int>($"SELECT x FROM generate_series(1, 4) x WHERE x = ANY({settable})").ToArrayAsync());
    }

    [Fact]
    public async Task WritesCollectionTypesOfBuiltInValues()
    {
        IEnumerable<int> enumerable = [1, 2];
        IReadOnlyList<int> readOnly = [1, 2];
        HashSet<int> set = [1, 2];
        ImmutableArray<int> immutable = [1, 2];
        ImmutableArray<int>? noArray = null;
        IReadOnlyList<int>? none = null;
        IReadOnlyList<int> empty = [];

        Assert.Equal("{1,2}", await _db.QuerySingle<string>($"SELECT {enumerable}::text"));
        Assert.Equal("{1,2}", await _db.QuerySingle<string>($"SELECT {readOnly}::text"));
        Assert.Equal("{1,2}", await _db.QuerySingle<string>($"SELECT {set}::text"));
        Assert.Equal("{1,2}", await _db.QuerySingle<string>($"SELECT {immutable}::text"));
        Assert.Equal("{}", await _db.QuerySingle<string>($"SELECT {empty}::text"));
        Assert.Null(await _db.QuerySingle<string?>($"SELECT {none}::text"));
        Assert.Null(await _db.QuerySingle<string?>($"SELECT {noArray}::text"));
    }

    [Fact]
    public async Task WritesCollectionsOfEnumsAndMappedTypes()
    {
        Role[] roles = [Role.Admin, Role.Member];
        List<Role?> nullable = [Role.Admin, null];
        Level[] levels = [Level.Low, Level.High];
        Big[] big = [Big.Huge];
        Setting[] settings = [new("a", 1), new("b", 2)];

        Assert.Equal("{Admin,Member}", await _db.QuerySingle<string>($"SELECT {roles}::text"));
        Assert.Equal("{Admin,NULL}", await _db.QuerySingle<string>($"SELECT {nullable}::text"));
        Assert.Equal("{1,9}", await _db.QuerySingle<string>($"SELECT {levels}::text"));
        Assert.Equal("{5000000000}", await _db.QuerySingle<string>($"SELECT {big}::text"));
        Assert.Equal("jsonb[]", await _db.QuerySingle<string>($"SELECT pg_typeof({settings})::text"));
        Assert.Equal("b", await _db.QuerySingle<string>($"SELECT ({settings})[2]->>'Name'"));
    }

    [Fact]
    public async Task CollectionOfObjectsWithSeveralMembersCanBeJson()
    {
        Setting2[] settings = [new("a", 1)];

        Assert.Equal("a", await _db.QuerySingle<string>($"SELECT {settings:jsonb}->0->>'Name'"));
    }

    [Fact]
    public async Task CollectionOfWrappersAsJsonIsAnArrayOfValues()
    {
        UserId[] ids = [new(1), new(2)];

        Assert.Equal("[1, 2]", await _db.QuerySingle<string>($"SELECT {ids:jsonb}::text"));
    }

    [Fact]
    public async Task ReadsCollections()
    {
        var row = await _db.QuerySingle<Row>(
            $"""
            SELECT ARRAY[1, 2] AS ids, ARRAY[3, NULL] AS keys, ARRAY['x', 'y'] AS names, ARRAY['Admin'] AS roles,
                ARRAY[1, 9] AS levels, ARRAY[1, 2] AS numbers, ARRAY['p', 'p', 'q'] AS tags, ARRAY[4] AS immutable,
                ARRAY[7] AS settable, NULL::int[] AS missing
            """
        );

        Assert.Equal(new UserId[] { new(1), new(2) }, row.Ids);
        Assert.Equal(new Key?[] { new Key(3), null }, row.Keys);
        Assert.Equal(new Name[] { new("x"), new("y") }, row.Names);
        Assert.Equal(new Role[] { Role.Admin }, row.Roles);
        Assert.Equal(new Level[] { Level.Low, Level.High }, row.Levels);
        Assert.Equal(new[] { 1, 2 }, row.Numbers);
        Assert.Equal(new[] { "p", "q" }, row.Tags.Order());
        Assert.Equal(new[] { 4 }, row.Immutable);
        Assert.Equal(7, Assert.Single(row.Settable).Value);
        Assert.Null(row.Missing);

        Assert.Equal(
            new UserId[] { new(1), new(2) },
            await _db.QuerySingle<UserId[]>($"SELECT ARRAY[1, 2]")
        );
    }

    [Fact]
    public async Task LongEnumIsNotTruncated()
    {
        Assert.Equal(5_000_000_000, await _db.QuerySingle<long>($"SELECT {Big.Huge}"));
        Assert.Equal(Big.Huge, await _db.QuerySingle<Big>($"SELECT {Big.Huge}"));
    }

    [Fact]
    public async Task StructCanBeMappedAsOneValue()
    {
        Assert.Equal(new Flags(true), await _db.QuerySingle<Flags>($"SELECT {new Flags(true)}"));
    }

    public record UserId(int Value);

    public readonly record struct Key(int Value);

    public record Name(string Value);

    public class Settable
    {
        public int Value { get; set; }
    }

    [DbMap(Technique = MappingTechnique.AsString)]
    public enum Role
    {
        Admin,
        Member,
    }

    [DbMap(Technique = MappingTechnique.AsInteger)]
    public enum Level
    {
        Low = 1,
        High = 9,
    }

    [DbMap(Technique = MappingTechnique.AsInteger)]
    public enum Big : long
    {
        Huge = 5_000_000_000,
    }

    [DbMap(Technique = MappingTechnique.AsIs, DbTypeName = "jsonb")]
    public record Setting(string Name, int Value);

    public record Setting2(string Name, int Value);

    [DbMap(Technique = MappingTechnique.AsIs, DbTypeName = "jsonb")]
    public readonly record struct Flags(bool On);

    public record Row(
        UserId[] Ids,
        List<Key?> Keys,
        IReadOnlyList<Name> Names,
        IEnumerable<Role> Roles,
        ImmutableArray<Level> Levels,
        IReadOnlyCollection<int> Numbers,
        HashSet<string> Tags,
        ImmutableArray<int> Immutable,
        IReadOnlyList<Settable> Settable,
        UserId[]? Missing
    );

    [DbMappers]
    private partial class Mappers;
}
