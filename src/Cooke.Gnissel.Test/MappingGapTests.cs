#region

using Cooke.Gnissel.AsyncEnumerable;
using Cooke.Gnissel.Npgsql;
using Cooke.Gnissel.Queries;
using Cooke.Gnissel.Typed;
using Npgsql;

// ReSharper disable NotAccessedPositionalProperty.Local
// ReSharper disable UnusedMember.Local

#endregion

namespace Cooke.Gnissel.Test;

public partial class MappingGapTests : IClassFixture<ClassLifetime<MappingGapTests>>, IOneTimeSetup, IAsyncLifetime
{
    private static NpgsqlDataSource _dataSource = null!;
    private static DbContext _db = null!;
    private static DbContext _prefixedDb = null!;
    private static DbContext _stringDb = null!;
    private static DbContext _integerDb = null!;

    static async Task IOneTimeSetup.OneTimeSetUp()
    {
        _dataSource = Fixture.DataSourceBuilder.Build();
        var adapter = new NpgsqlDbAdapter(_dataSource);
        _db = new DbContext(new DbOptions(adapter, new Mappers(new SnakeCaseDbNameProvider())));
        _prefixedDb = new DbContext(new DbOptions(adapter, new Mappers(new PrefixingNameProvider())));
        _stringDb = new DbContext(new DbOptions(adapter, new StringMappers(new SnakeCaseDbNameProvider())));
        _integerDb = new DbContext(new DbOptions(adapter, new IntegerMappers(new SnakeCaseDbNameProvider())));

        await _dataSource
            .CreateCommand(
                """
                CREATE TABLE gap_enums
                (
                    id integer primary key,
                    as_string text,
                    as_integer integer,
                    nullable_string text,
                    nullable_integer integer
                );
                CREATE TABLE gap_people
                (
                    id integer primary key,
                    full_name text,
                    age integer,
                    born timestamp with time zone
                );
                """
            )
            .ExecuteNonQueryAsync();
    }

    static async Task IOneTimeSetup.OneTimeTearDown()
    {
        await _dataSource.CreateCommand("DROP TABLE gap_enums, gap_people").ExecuteNonQueryAsync();
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await _dataSource.CreateCommand("TRUNCATE gap_enums, gap_people").ExecuteNonQueryAsync();
    }

    // ---- [DbName] ----

    [Fact]
    public async Task DbNameOnConstructorParameter()
    {
        var result = await _db.QuerySingle<RenamedRecord>($"SELECT 1 AS id, 'Bob' AS full_name");
        Assert.Equal(new RenamedRecord(1, "Bob"), result);
    }

    [Fact]
    public async Task DbNameOnProperty()
    {
        var result = await _db.QuerySingle<RenamedClass>($"SELECT 1 AS id, 'Bob' AS full_name");
        Assert.Equal(1, result.Id);
        Assert.Equal("Bob", result.Name);
    }

    [Fact]
    public async Task DbNameIsUsedWhenWriting()
    {
        await _db.NonQuery($"INSERT INTO gap_people (id, full_name) VALUES ({1}, {"Bob"})");
        var people = new Table<Person>(new TableOptions(_db.Options) { Name = "gap_people" });
        await people.Insert(new Person(2, "Alice", 30, null));

        var names = await _db.Query<string>($"SELECT full_name FROM gap_people ORDER BY id").ToArrayAsync();
        Assert.Equal(new[] { "Bob", "Alice" }, names);
    }

    // ---- nested complex types ----

    [Fact]
    public async Task NestedComplexTypeUsesChildColumnNamesWithSnakeCase()
    {
        var result = await _db.QuerySingle<Customer>(
            $"SELECT 1 AS id, 'Queenstreet' AS street_name, 'New York' AS city"
        );
        Assert.Equal(new Customer(1, new Address("Queenstreet", "New York")), result);
    }

    [Fact]
    public async Task NestedComplexTypeCombinesParentAndChildColumnNames()
    {
        var result = await _prefixedDb.QuerySingle<Customer>(
            $"SELECT 1 AS id, 'Queenstreet' AS address_street_name, 'New York' AS address_city"
        );
        Assert.Equal(new Customer(1, new Address("Queenstreet", "New York")), result);
    }

    [Fact]
    public async Task NullableNestedComplexTypeIsNullWhenAllColumnsAreNull()
    {
        var result = await _db.QuerySingle<CustomerWithOptionalAddress>(
            $"SELECT 1 AS id, NULL::text AS street_name, NULL::text AS city"
        );
        Assert.Equal(new CustomerWithOptionalAddress(1, null), result);

        result = await _db.QuerySingle<CustomerWithOptionalAddress>(
            $"SELECT 1 AS id, 'Street' AS street_name, 'City' AS city"
        );
        Assert.Equal(new CustomerWithOptionalAddress(1, new Address("Street", "City")), result);
    }

    [Fact]
    public async Task TupleWithNullableComplexMemberAllNullIsNull()
    {
        var results = await _db.Query<(int Id, Address? Address)>(
                $"SELECT 1, 'S' AS street_name, 'C' AS city UNION ALL SELECT 2, NULL, NULL"
            )
            .ToArrayAsync();
        Assert.Equal(new (int, Address?)[] { (1, new Address("S", "C")), (2, null) }, results);
    }

    // ---- nullable value types ----

    [Fact]
    public async Task NullableValueTypeColumns()
    {
        var values = await _db.Query<int?>($"SELECT 1 UNION ALL SELECT NULL ORDER BY 1").ToArrayAsync();
        Assert.Equal(new int?[] { 1, null }, values);

        var dates = await _db.Query<DateTime?>($"SELECT NULL::timestamptz").ToArrayAsync();
        Assert.Equal(new DateTime?[] { null }, dates);

        var guid = await _db.QuerySingle<Guid?>($"SELECT NULL::uuid");
        Assert.Null(guid);
    }

    [Fact]
    public async Task NullableValueTypeMembersRoundTrip()
    {
        var born = new DateTime(2000, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        var people = new Table<Person>(new TableOptions(_db.Options) { Name = "gap_people" });
        await people.Insert(new Person(1, "With", 30, born));
        await people.Insert(new Person(2, "Without", null, null));

        var read = await people.ToArrayAsync();
        Assert.Equal(new[] { new Person(1, "With", 30, born), new Person(2, "Without", null, null) }, read.OrderBy(x => x.Id));
    }

    [Fact]
    public async Task NullableValueTypesInTuple()
    {
        var result = await _db.QuerySingle<(int?, string?, DateTime?)>($"SELECT NULL::int, NULL::text, NULL::timestamptz");
        Assert.Equal(((int?)null, (string?)null, (DateTime?)null), result);
    }

    [Fact]
    public async Task NullableValueTypeParameters()
    {
        int? age = null;
        int? other = 5;
        var result = await _db.QuerySingle<(bool, int?)>($"SELECT {age}::int IS NULL, {other}::int");
        Assert.Equal((true, (int?)5), result);
    }

    // ---- enums ----

    [Fact]
    public async Task EnumAsStringRoundTrip()
    {
        await _stringDb.NonQuery($"INSERT INTO gap_enums (id, as_string) VALUES ({1}, {StringLevel.High})");

        Assert.Equal("High", await _stringDb.QuerySingle<string>($"SELECT as_string FROM gap_enums"));
        Assert.Equal(StringLevel.High, await _stringDb.QuerySingle<StringLevel>($"SELECT as_string FROM gap_enums"));
    }

    [Fact]
    public async Task EnumAsIntegerRoundTrip()
    {
        await _integerDb.NonQuery($"INSERT INTO gap_enums (id, as_integer) VALUES ({1}, {IntegerLevel.High})");

        Assert.Equal((int)IntegerLevel.High, await _integerDb.QuerySingle<int>($"SELECT as_integer FROM gap_enums"));
        Assert.Equal(IntegerLevel.High, await _integerDb.QuerySingle<IntegerLevel>($"SELECT as_integer FROM gap_enums"));
    }

    [Fact]
    public async Task EnumValuesOfAllMembersRoundTrip()
    {
        foreach (var level in Enum.GetValues<StringLevel>())
        {
            Assert.Equal(level, await _stringDb.QuerySingle<StringLevel>($"SELECT {level}::text"));
        }

        foreach (var level in Enum.GetValues<IntegerLevel>())
        {
            Assert.Equal(level, await _integerDb.QuerySingle<IntegerLevel>($"SELECT {level}::int"));
        }
    }

    [Fact]
    public async Task EnumInRecordRoundTrip()
    {
        await _stringDb.NonQuery($"INSERT INTO gap_enums (id, as_string) VALUES ({1}, {StringLevel.Low})");
        await _integerDb.NonQuery($"UPDATE gap_enums SET as_integer = {IntegerLevel.Medium}");

        Assert.Equal(new StringRow(1, StringLevel.Low), await _stringDb.QuerySingle<StringRow>($"SELECT id, as_string AS level FROM gap_enums"));
        Assert.Equal(new IntegerRow(1, IntegerLevel.Medium), await _integerDb.QuerySingle<IntegerRow>($"SELECT id, as_integer AS level FROM gap_enums"));
    }

    [Fact]
    public async Task NullableEnumAsStringWritesNull()
    {
        StringLevel? level = null;
        await _stringDb.NonQuery($"INSERT INTO gap_enums (id, nullable_string) VALUES ({1}, {level})");

        Assert.True(await _stringDb.QuerySingle<bool>($"SELECT nullable_string IS NULL FROM gap_enums"), "a null enum must be written as SQL NULL");
        Assert.Null(await _stringDb.QuerySingle<StringLevel?>($"SELECT nullable_string FROM gap_enums"));
    }

    [Fact]
    public async Task NullableEnumAsIntegerWritesNull()
    {
        IntegerLevel? level = null;
        await _integerDb.NonQuery($"INSERT INTO gap_enums (id, nullable_integer) VALUES ({1}, {level})");

        Assert.True(await _integerDb.QuerySingle<bool>($"SELECT nullable_integer IS NULL FROM gap_enums"), "a null enum must be written as SQL NULL");
        Assert.Null(await _integerDb.QuerySingle<IntegerLevel?>($"SELECT nullable_integer FROM gap_enums"));
    }

    [Fact]
    public async Task NullableEnumWithValueRoundTrip()
    {
        StringLevel? stringLevel = StringLevel.Medium;
        IntegerLevel? integerLevel = IntegerLevel.High;
        await _stringDb.NonQuery($"INSERT INTO gap_enums (id, nullable_string) VALUES ({1}, {stringLevel})");
        await _integerDb.NonQuery($"UPDATE gap_enums SET nullable_integer = {integerLevel}");

        Assert.Equal(StringLevel.Medium, await _stringDb.QuerySingle<StringLevel?>($"SELECT nullable_string FROM gap_enums"));
        Assert.Equal(IntegerLevel.High, await _integerDb.QuerySingle<IntegerLevel?>($"SELECT nullable_integer FROM gap_enums"));
    }

    [Fact]
    public async Task NullableEnumMembersInRecordReadAsNullAndValue()
    {
        var withNull = await _stringDb.QuerySingle<NullableStringRow>($"SELECT 1 AS id, NULL::text AS level");
        Assert.Equal(new NullableStringRow(1, null), withNull);
        var withValue = await _stringDb.QuerySingle<NullableStringRow>($"SELECT 1 AS id, 'High' AS level");
        Assert.Equal(new NullableStringRow(1, StringLevel.High), withValue);

        var intNull = await _integerDb.QuerySingle<NullableIntegerRow>($"SELECT 1 AS id, NULL::int AS level");
        Assert.Equal(new NullableIntegerRow(1, null), intNull);
        var intValue = await _integerDb.QuerySingle<NullableIntegerRow>($"SELECT 1 AS id, 20 AS level");
        Assert.Equal(new NullableIntegerRow(1, IntegerLevel.Medium), intValue);
    }

    // ---- async enumerable group by (in memory) ----

    [Fact]
    public async Task GroupByTwoTuplePreservesFirstSeenOrder()
    {
        var groups = await Source(("b", 1), ("a", 2), ("b", 3), ("a", 4), ("c", 5))
            .GroupBy((key, _) => key, (_, value) => value, (key, values) => (key, values.ToArray()))
            .ToListAsync();

        Assert.Equal(new[] { "b", "a", "c" }, groups.Select(x => x.key));
        Assert.Equal(new[] { 1, 3 }, groups[0].Item2);
        Assert.Equal(new[] { 2, 4 }, groups[1].Item2);
        Assert.Equal(new[] { 5 }, groups[2].Item2);
    }

    [Fact]
    public async Task GroupByTwoTupleOfEmptySourceIsEmpty()
    {
        var groups = await Source<(string, int)>()
            .GroupBy((key, _) => key, (_, value) => value, (key, values) => (key, values.ToArray()))
            .ToListAsync();
        Assert.Empty(groups);
    }

    [Fact]
    public async Task GroupByThreeTuple()
    {
        var groups = await Source((1, "a", 10), (2, "b", 20), (1, "c", 30))
            .GroupBy(
                (k, _, _) => k,
                (_, s, n) => s + n,
                (key, values) => (key, values.ToArray())
            )
            .ToListAsync();

        Assert.Equal(new[] { 1, 2 }, groups.Select(x => x.key));
        Assert.Equal(new[] { "a10", "c30" }, groups[0].Item2);
        Assert.Equal(new[] { "b20" }, groups[1].Item2);
    }

    [Fact]
    public async Task GroupByThreeTupleWithoutElementSelectorReturnsTuples()
    {
        var groups = await Source((1, "a", 10), (1, "b", 20), (2, "c", 30))
            .GroupBy((k, _, _) => k, (key, items) => (key, items.ToArray()))
            .ToListAsync();

        Assert.Equal(2, groups.Count);
        Assert.Equal(new[] { (1, "a", 10), (1, "b", 20) }, groups[0].Item2);
    }

    [Fact]
    public async Task GroupByThreeTupleWithCustomComparer()
    {
        var groups = await Source(("A", 1, 1), ("a", 2, 2), ("B", 3, 3))
            .GroupBy(
                (k, _, _) => k,
                (_, n, _) => n,
                (key, values) => (key, values.ToArray()),
                StringComparer.OrdinalIgnoreCase
            )
            .ToListAsync();

        Assert.Equal(2, groups.Count);
        Assert.Equal(new[] { 1, 2 }, groups[0].Item2);
    }

    [Fact]
    public async Task GroupByRespectsCancellation()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            {
                await foreach (
                    var _ in CancellableSource((1, "a", 1))
                        .GroupBy((k, _, _) => k, (_, s, _) => s, (key, values) => key, cancellationToken: cts.Token)
                ) { }
            });
    }

    [Fact]
    public async Task GroupByQueryResult()
    {
        var groups = await _db.Query<(int, string)>(
                $"SELECT n % 2, 'v' || n FROM generate_series(1, 5) n ORDER BY n"
            )
            .ToAsyncEnumerable()
            .GroupBy((k, _) => k, (_, v) => v, (k, vs) => (k, vs.ToArray()))
            .ToListAsync();

        Assert.Equal(new[] { 1, 0 }, groups.Select(x => x.k));
        Assert.Equal(new[] { "v1", "v3", "v5" }, groups[0].Item2);
    }

    private static async IAsyncEnumerable<T> CancellableSource<T>(
        T item,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        await Task.Yield();
        yield return item;
    }

    private static async IAsyncEnumerable<T> Source<T>(params T[] items)
    {
        foreach (var item in items)
        {
            await Task.Yield();
            yield return item;
        }
    }

    private record RenamedRecord(int Id, [DbName("full_name")] string Name);

    private class RenamedClass
    {
        public int Id { get; set; }

        [DbName("full_name")]
        public string Name { get; set; } = "";
    }

    private record Person(int Id, [DbName("full_name")] string Name, int? Age, DateTime? Born);

    private record Address(string StreetName, string City);

    private record Customer(int Id, Address Address);

    private record CustomerWithOptionalAddress(int Id, Address? Address);

    // NOTE: [DbMap(Technique = ...)] on these enums is avoided: combined with a nullable enum member in a
    // record and direct use of the enum the source generator emits a duplicate hint name.
    private enum StringLevel
    {
        Low,
        Medium,
        High,
    }

    private enum IntegerLevel
    {
        Low = 10,
        Medium = 20,
        High = 30,
    }

    private record StringRow(int Id, StringLevel Level);

    private record IntegerRow(int Id, IntegerLevel Level);

    private record NullableStringRow(int Id, StringLevel? Level);

    private record NullableIntegerRow(int Id, IntegerLevel? Level);

    private class PrefixingNameProvider : SnakeCaseDbNameProvider, IDbNameProvider
    {
        string IDbNameProvider.CombineColumnNames(string parent, string child) => parent + "_" + child;
    }

    [DbMappers]
    private partial class Mappers;

    [DbMappers(EnumMappingTechnique = MappingTechnique.AsString)]
    private partial class StringMappers;

    [DbMappers(EnumMappingTechnique = MappingTechnique.AsInteger)]
    private partial class IntegerMappers;
}
