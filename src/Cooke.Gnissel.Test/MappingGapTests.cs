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

public partial class MappingGapTests
{
    private readonly NpgsqlDataSource _dataSource = Fixture.DataSourceBuilder.Build();
    private DbContext _db = null!;
    private DbContext _prefixedDb = null!;
    private DbContext _stringDb = null!;
    private DbContext _integerDb = null!;

    [OneTimeSetUp]
    public async Task Setup()
    {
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

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        await _dataSource.CreateCommand("DROP TABLE gap_enums, gap_people").ExecuteNonQueryAsync();
    }

    [TearDown]
    public async Task TearDown()
    {
        await _dataSource.CreateCommand("TRUNCATE gap_enums, gap_people").ExecuteNonQueryAsync();
    }

    // ---- [DbName] ----

    [Test]
    public async Task DbNameOnConstructorParameter()
    {
        var result = await _db.QuerySingle<RenamedRecord>($"SELECT 1 AS id, 'Bob' AS full_name");
        Assert.That(result, Is.EqualTo(new RenamedRecord(1, "Bob")));
    }

    [Test]
    public async Task DbNameOnProperty()
    {
        var result = await _db.QuerySingle<RenamedClass>($"SELECT 1 AS id, 'Bob' AS full_name");
        Assert.That(result.Id, Is.EqualTo(1));
        Assert.That(result.Name, Is.EqualTo("Bob"));
    }

    [Test]
    public async Task DbNameIsUsedWhenWriting()
    {
        await _db.NonQuery($"INSERT INTO gap_people (id, full_name) VALUES ({1}, {"Bob"})");
        var people = new Table<Person>(new TableOptions(_db.Options) { Name = "gap_people" });
        await people.Insert(new Person(2, "Alice", 30, null));

        var names = await _db.Query<string>($"SELECT full_name FROM gap_people ORDER BY id").ToArrayAsync();
        Assert.That(names, Is.EqualTo(new[] { "Bob", "Alice" }));
    }

    // ---- nested complex types ----

    [Test]
    public async Task NestedComplexTypeUsesChildColumnNamesWithSnakeCase()
    {
        var result = await _db.QuerySingle<Customer>(
            $"SELECT 1 AS id, 'Queenstreet' AS street_name, 'New York' AS city"
        );
        Assert.That(result, Is.EqualTo(new Customer(1, new Address("Queenstreet", "New York"))));
    }

    [Test]
    public async Task NestedComplexTypeCombinesParentAndChildColumnNames()
    {
        var result = await _prefixedDb.QuerySingle<Customer>(
            $"SELECT 1 AS id, 'Queenstreet' AS address_street_name, 'New York' AS address_city"
        );
        Assert.That(result, Is.EqualTo(new Customer(1, new Address("Queenstreet", "New York"))));
    }

    [Test]
    public async Task NullableNestedComplexTypeIsNullWhenAllColumnsAreNull()
    {
        var result = await _db.QuerySingle<CustomerWithOptionalAddress>(
            $"SELECT 1 AS id, NULL::text AS street_name, NULL::text AS city"
        );
        Assert.That(result, Is.EqualTo(new CustomerWithOptionalAddress(1, null)));

        result = await _db.QuerySingle<CustomerWithOptionalAddress>(
            $"SELECT 1 AS id, 'Street' AS street_name, 'City' AS city"
        );
        Assert.That(result, Is.EqualTo(new CustomerWithOptionalAddress(1, new Address("Street", "City"))));
    }

    [Test]
    public async Task TupleWithNullableComplexMemberAllNullIsNull()
    {
        var results = await _db.Query<(int Id, Address? Address)>(
                $"SELECT 1, 'S' AS street_name, 'C' AS city UNION ALL SELECT 2, NULL, NULL"
            )
            .ToArrayAsync();
        Assert.That(results, Is.EqualTo(new (int, Address?)[] { (1, new Address("S", "C")), (2, null) }));
    }

    // ---- nullable value types ----

    [Test]
    public async Task NullableValueTypeColumns()
    {
        var values = await _db.Query<int?>($"SELECT 1 UNION ALL SELECT NULL ORDER BY 1").ToArrayAsync();
        Assert.That(values, Is.EqualTo(new int?[] { 1, null }));

        var dates = await _db.Query<DateTime?>($"SELECT NULL::timestamptz").ToArrayAsync();
        Assert.That(dates, Is.EqualTo(new DateTime?[] { null }));

        var guid = await _db.QuerySingle<Guid?>($"SELECT NULL::uuid");
        Assert.That(guid, Is.Null);
    }

    [Test]
    public async Task NullableValueTypeMembersRoundTrip()
    {
        var born = new DateTime(2000, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        var people = new Table<Person>(new TableOptions(_db.Options) { Name = "gap_people" });
        await people.Insert(new Person(1, "With", 30, born));
        await people.Insert(new Person(2, "Without", null, null));

        var read = await people.ToArrayAsync();
        Assert.That(
            read.OrderBy(x => x.Id),
            Is.EqualTo(new[] { new Person(1, "With", 30, born), new Person(2, "Without", null, null) })
        );
    }

    [Test]
    public async Task NullableValueTypesInTuple()
    {
        var result = await _db.QuerySingle<(int?, string?, DateTime?)>($"SELECT NULL::int, NULL::text, NULL::timestamptz");
        Assert.That(result, Is.EqualTo(((int?)null, (string?)null, (DateTime?)null)));
    }

    [Test]
    public async Task NullableValueTypeParameters()
    {
        int? age = null;
        int? other = 5;
        var result = await _db.QuerySingle<(bool, int?)>($"SELECT {age}::int IS NULL, {other}::int");
        Assert.That(result, Is.EqualTo((true, (int?)5)));
    }

    // ---- enums ----

    [Test]
    public async Task EnumAsStringRoundTrip()
    {
        await _stringDb.NonQuery($"INSERT INTO gap_enums (id, as_string) VALUES ({1}, {StringLevel.High})");

        Assert.That(await _stringDb.QuerySingle<string>($"SELECT as_string FROM gap_enums"), Is.EqualTo("High"));
        Assert.That(await _stringDb.QuerySingle<StringLevel>($"SELECT as_string FROM gap_enums"), Is.EqualTo(StringLevel.High));
    }

    [Test]
    public async Task EnumAsIntegerRoundTrip()
    {
        await _integerDb.NonQuery($"INSERT INTO gap_enums (id, as_integer) VALUES ({1}, {IntegerLevel.High})");

        Assert.That(await _integerDb.QuerySingle<int>($"SELECT as_integer FROM gap_enums"), Is.EqualTo((int)IntegerLevel.High));
        Assert.That(await _integerDb.QuerySingle<IntegerLevel>($"SELECT as_integer FROM gap_enums"), Is.EqualTo(IntegerLevel.High));
    }

    [Test]
    public async Task EnumValuesOfAllMembersRoundTrip()
    {
        foreach (var level in Enum.GetValues<StringLevel>())
        {
            Assert.That(await _stringDb.QuerySingle<StringLevel>($"SELECT {level}::text"), Is.EqualTo(level));
        }

        foreach (var level in Enum.GetValues<IntegerLevel>())
        {
            Assert.That(await _integerDb.QuerySingle<IntegerLevel>($"SELECT {level}::int"), Is.EqualTo(level));
        }
    }

    [Test]
    public async Task EnumInRecordRoundTrip()
    {
        await _stringDb.NonQuery($"INSERT INTO gap_enums (id, as_string) VALUES ({1}, {StringLevel.Low})");
        await _integerDb.NonQuery($"UPDATE gap_enums SET as_integer = {IntegerLevel.Medium}");

        Assert.That(
            await _stringDb.QuerySingle<StringRow>($"SELECT id, as_string AS level FROM gap_enums"),
            Is.EqualTo(new StringRow(1, StringLevel.Low))
        );
        Assert.That(
            await _integerDb.QuerySingle<IntegerRow>($"SELECT id, as_integer AS level FROM gap_enums"),
            Is.EqualTo(new IntegerRow(1, IntegerLevel.Medium))
        );
    }

    [Test]
    public async Task NullableEnumAsStringWritesNull()
    {
        StringLevel? level = null;
        await _stringDb.NonQuery($"INSERT INTO gap_enums (id, nullable_string) VALUES ({1}, {level})");

        Assert.That(
            await _stringDb.QuerySingle<bool>($"SELECT nullable_string IS NULL FROM gap_enums"),
            Is.True,
            "a null enum must be written as SQL NULL"
        );
        Assert.That(await _stringDb.QuerySingle<StringLevel?>($"SELECT nullable_string FROM gap_enums"), Is.Null);
    }

    [Test]
    public async Task NullableEnumAsIntegerWritesNull()
    {
        IntegerLevel? level = null;
        await _integerDb.NonQuery($"INSERT INTO gap_enums (id, nullable_integer) VALUES ({1}, {level})");

        Assert.That(
            await _integerDb.QuerySingle<bool>($"SELECT nullable_integer IS NULL FROM gap_enums"),
            Is.True,
            "a null enum must be written as SQL NULL"
        );
        Assert.That(await _integerDb.QuerySingle<IntegerLevel?>($"SELECT nullable_integer FROM gap_enums"), Is.Null);
    }

    [Test]
    public async Task NullableEnumWithValueRoundTrip()
    {
        StringLevel? stringLevel = StringLevel.Medium;
        IntegerLevel? integerLevel = IntegerLevel.High;
        await _stringDb.NonQuery($"INSERT INTO gap_enums (id, nullable_string) VALUES ({1}, {stringLevel})");
        await _integerDb.NonQuery($"UPDATE gap_enums SET nullable_integer = {integerLevel}");

        Assert.That(await _stringDb.QuerySingle<StringLevel?>($"SELECT nullable_string FROM gap_enums"), Is.EqualTo(StringLevel.Medium));
        Assert.That(await _integerDb.QuerySingle<IntegerLevel?>($"SELECT nullable_integer FROM gap_enums"), Is.EqualTo(IntegerLevel.High));
    }

    [Test]
    public async Task NullableEnumMembersInRecordReadAsNullAndValue()
    {
        var withNull = await _stringDb.QuerySingle<NullableStringRow>($"SELECT 1 AS id, NULL::text AS level");
        Assert.That(withNull, Is.EqualTo(new NullableStringRow(1, null)));
        var withValue = await _stringDb.QuerySingle<NullableStringRow>($"SELECT 1 AS id, 'High' AS level");
        Assert.That(withValue, Is.EqualTo(new NullableStringRow(1, StringLevel.High)));

        var intNull = await _integerDb.QuerySingle<NullableIntegerRow>($"SELECT 1 AS id, NULL::int AS level");
        Assert.That(intNull, Is.EqualTo(new NullableIntegerRow(1, null)));
        var intValue = await _integerDb.QuerySingle<NullableIntegerRow>($"SELECT 1 AS id, 20 AS level");
        Assert.That(intValue, Is.EqualTo(new NullableIntegerRow(1, IntegerLevel.Medium)));
    }

    // ---- async enumerable group by (in memory) ----

    [Test]
    public async Task GroupByTwoTuplePreservesFirstSeenOrder()
    {
        var groups = await Source(("b", 1), ("a", 2), ("b", 3), ("a", 4), ("c", 5))
            .GroupBy((key, _) => key, (_, value) => value, (key, values) => (key, values.ToArray()))
            .ToListAsync();

        Assert.That(groups.Select(x => x.key), Is.EqualTo(new[] { "b", "a", "c" }));
        Assert.That(groups[0].Item2, Is.EqualTo(new[] { 1, 3 }));
        Assert.That(groups[1].Item2, Is.EqualTo(new[] { 2, 4 }));
        Assert.That(groups[2].Item2, Is.EqualTo(new[] { 5 }));
    }

    [Test]
    public async Task GroupByTwoTupleOfEmptySourceIsEmpty()
    {
        var groups = await Source<(string, int)>()
            .GroupBy((key, _) => key, (_, value) => value, (key, values) => (key, values.ToArray()))
            .ToListAsync();
        Assert.That(groups, Is.Empty);
    }

    [Test]
    public async Task GroupByThreeTuple()
    {
        var groups = await Source((1, "a", 10), (2, "b", 20), (1, "c", 30))
            .GroupBy(
                (k, _, _) => k,
                (_, s, n) => s + n,
                (key, values) => (key, values.ToArray())
            )
            .ToListAsync();

        Assert.That(groups.Select(x => x.key), Is.EqualTo(new[] { 1, 2 }));
        Assert.That(groups[0].Item2, Is.EqualTo(new[] { "a10", "c30" }));
        Assert.That(groups[1].Item2, Is.EqualTo(new[] { "b20" }));
    }

    [Test]
    public async Task GroupByThreeTupleWithoutElementSelectorReturnsTuples()
    {
        var groups = await Source((1, "a", 10), (1, "b", 20), (2, "c", 30))
            .GroupBy((k, _, _) => k, (key, items) => (key, items.ToArray()))
            .ToListAsync();

        Assert.That(groups, Has.Count.EqualTo(2));
        Assert.That(groups[0].Item2, Is.EqualTo(new[] { (1, "a", 10), (1, "b", 20) }));
    }

    [Test]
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

        Assert.That(groups, Has.Count.EqualTo(2));
        Assert.That(groups[0].Item2, Is.EqualTo(new[] { 1, 2 }));
    }

    [Test]
    public async Task GroupByRespectsCancellation()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThatAsync(
            async () =>
            {
                await foreach (
                    var _ in CancellableSource((1, "a", 1))
                        .GroupBy((k, _, _) => k, (_, s, _) => s, (key, values) => key, cancellationToken: cts.Token)
                ) { }
            },
            Throws.InstanceOf<OperationCanceledException>()
        );
    }

    [Test]
    public async Task GroupByQueryResult()
    {
        var groups = await _db.Query<(int, string)>(
                $"SELECT n % 2, 'v' || n FROM generate_series(1, 5) n ORDER BY n"
            )
            .ToAsyncEnumerable()
            .GroupBy((k, _) => k, (_, v) => v, (k, vs) => (k, vs.ToArray()))
            .ToListAsync();

        Assert.That(groups.Select(x => x.k), Is.EqualTo(new[] { 1, 0 }));
        Assert.That(groups[0].Item2, Is.EqualTo(new[] { "v1", "v3", "v5" }));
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
