using Cooke.Gnissel.Npgsql;
using Cooke.Gnissel.Queries;
using Cooke.Gnissel.Typed.Test.Fixtures;

namespace Cooke.Gnissel.Typed.Test;

[Collection("Database collection")]
public partial class QueryShapeTests : IDisposable
{
    private readonly TestDbContext db;

    public QueryShapeTests(DatabaseFixture databaseFixture, ITestOutputHelper testOutputHelper)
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
                    create table shape_people
                    (
                        id        integer primary key,
                        team      text NOT NULL,
                        age       integer NOT NULL,
                        score     double precision NOT NULL
                    );

                    create table shape_pets
                    (
                        id        integer primary key,
                        person_id integer NOT NULL,
                        name      text NOT NULL
                    );

                    create table shape_toys
                    (
                        id        integer primary key,
                        pet_id    integer NOT NULL,
                        name      text NOT NULL
                    );

                    create table shape_boxes
                    (
                        id        integer primary key,
                        toy_id    integer NOT NULL,
                        label     text NOT NULL
                    );

                    create table "user"
                    (
                        id        integer primary key,
                        "order"   integer NOT NULL,
                        name      text NOT NULL
                    );

                    create table "order"
                    (
                        id        integer primary key,
                        user_id   integer NOT NULL,
                        total     integer NOT NULL
                    );
                """
            )
            .GetAwaiter()
            .GetResult();
    }

    public void Dispose()
    {
        db.NonQuery(
                $"""DROP TABLE shape_boxes, shape_toys, shape_pets, shape_people, "user", "order" """
            )
            .GetAwaiter()
            .GetResult();
    }

    private async Task SeedPeople()
    {
        await db.People.Insert(
            new Person(1, "red", 30, 1.5),
            new Person(2, "red", 20, 2.5),
            new Person(3, "blue", 20, 4.0),
            new Person(4, "blue", 40, 6.0),
            new Person(5, "green", 30, 10.0)
        );
    }

    // ---- limit / order ----

    [Fact]
    public async Task Limit()
    {
        await SeedPeople();

        var q = db.People.OrderBy(x => x.Id).Limit(2);

        Assert.Equal(new[] { 1, 2 }, (await q.ToArrayAsync()).Select(x => x.Id));
        Assert.EndsWith("LIMIT 2", q.RenderedSql.CommandText);
    }

    [Fact]
    public async Task LimitOnTableAndOnWhere()
    {
        await SeedPeople();

        Assert.Equal(3, (await db.People.Limit(3).ToArrayAsync()).Length);
        Assert.Equal(
            new[] { 1, 2 },
            (await db.People.Where(x => x.Team == "red").Limit(10).ToArrayAsync())
                .Select(x => x.Id)
                .Order()
        );
        Assert.Empty(await db.People.Limit(0).ToArrayAsync());
    }

    [Fact]
    public async Task OrderByDescending()
    {
        await SeedPeople();

        var people = await db.People.OrderByDesc(x => x.Id).ToArrayAsync();

        Assert.Equal(new[] { 5, 4, 3, 2, 1 }, people.Select(x => x.Id));
    }

    [Fact]
    public async Task OrderByThenByAndThenByDesc()
    {
        await SeedPeople();

        var asc = await db.People.OrderBy(x => x.Age).ThenBy(x => x.Id).ToArrayAsync();
        var mixed = await db.People.OrderBy(x => x.Age).ThenByDesc(x => x.Id).ToArrayAsync();
        var descAsc = await db.People.OrderByDesc(x => x.Age).ThenBy(x => x.Id).ToArrayAsync();
        var descDesc = await db.People.OrderByDesc(x => x.Age).ThenByDesc(x => x.Id).ToArrayAsync();

        Assert.Equal(new[] { 2, 3, 1, 5, 4 }, asc.Select(x => x.Id));
        Assert.Equal(new[] { 3, 2, 5, 1, 4 }, mixed.Select(x => x.Id));
        Assert.Equal(new[] { 4, 1, 5, 2, 3 }, descAsc.Select(x => x.Id));
        Assert.Equal(new[] { 4, 5, 1, 3, 2 }, descDesc.Select(x => x.Id));
    }

    [Fact]
    public async Task OrderByWithThreeKeys()
    {
        await SeedPeople();

        var people = await db
            .People.OrderBy(x => x.Team)
            .ThenByDesc(x => x.Age)
            .ThenBy(x => x.Id)
            .ToArrayAsync();

        Assert.Equal(new[] { 4, 3, 5, 1, 2 }, people.Select(x => x.Id));
    }

    [Fact]
    public async Task WhereOrderByLimit()
    {
        await SeedPeople();

        var people = await db
            .People.Where(x => x.Age >= 30)
            .OrderByDesc(x => x.Score)
            .Limit(2)
            .ToArrayAsync();

        Assert.Equal(new[] { 5, 4 }, people.Select(x => x.Id));
    }

    [Fact]
    public async Task OrderByExpression()
    {
        await SeedPeople();

        var people = await db.People.OrderBy(x => x.Age * -1).ThenBy(x => x.Id).ToArrayAsync();

        Assert.Equal(new[] { 4, 1, 5, 2, 3 }, people.Select(x => x.Id));
    }

    // ---- first ----

    [Fact]
    public async Task FirstAfterWhereAndFirstOrDefault()
    {
        await SeedPeople();

        Assert.Equal(3, (await db.People.Where(x => x.Team == "blue").First(x => x.Age == 20)).Id);
        Assert.Equal(
            4,
            (await db.People.Where(x => x.Team == "blue").First(x => x.Age == 40)).Id
        );
        Assert.Null(await db.People.Where(x => x.Team == "blue").FirstOrDefault(x => x.Age == 99));
        Assert.Equal(
            5,
            (await db.People.Where(x => x.Team == "green").FirstOrDefault())!.Id
        );
        await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await db.People.Where(x => x.Team == "none").First()
        );
        Assert.Null(await db.People.Where(x => x.Team == "none").FirstOrDefault());
    }

    [Fact]
    public async Task FirstWithOrInPredicateDoesNotLeakThroughWhere()
    {
        await SeedPeople();

        // Where(team == green).First(age == 20 || age == 40) must not find the blue people
        await Assert.ThrowsAsync<InvalidOperationException>(
            async () =>
                await db.People.Where(x => x.Team == "green").First(x => x.Age == 20 || x.Age == 40)
        );
        Assert.Null(
            await db.People.Where(x => x.Team == "green").FirstOrDefault(x => x.Age == 20 || x.Age == 40)
        );
    }

    [Fact]
    public async Task FirstUsesLimitOne()
    {
        await SeedPeople();

        var single = db.People.Where(x => x.Id == 1).First();

        Assert.Contains("LIMIT 1", single.RenderedSql.CommandText);
    }

    // ---- group by ----

    [Fact]
    public async Task GroupByWithAllAggregates()
    {
        await SeedPeople();

        var rows = await db
            .People.GroupBy(x => x.Team)
            .Select(x => new TeamStats(
                x.Team,
                Db.Count(x.Id),
                Db.Sum(x.Score),
                Db.Avg(x.Score),
                Db.Min(x.Age),
                Db.Max(x.Age)
            ))
            .ToArrayAsync();

        var ordered = rows.OrderBy(x => x.Team).ToArray();
        Assert.Equal(3, ordered.Length);
        Assert.Equal(new TeamStats("blue", 2, 10.0, 5.0, 20, 40), ordered[0]);
        Assert.Equal(new TeamStats("green", 1, 10.0, 10.0, 30, 30), ordered[1]);
        Assert.Equal(new TeamStats("red", 2, 4.0, 2.0, 20, 30), ordered[2]);
    }

    [Fact]
    public async Task GroupByWithIntegerSum()
    {
        await SeedPeople();

        var rows = await db
            .People.GroupBy(x => x.Team)
            .Select(x => new { x.Team, TotalAge = Db.Sum(x.Age) })
            .ToArrayAsync();

        Assert.Equal(
            new[] { ("blue", 60), ("green", 30), ("red", 50) },
            rows.OrderBy(x => x.Team).Select(x => (x.Team, x.TotalAge))
        );
    }

    [Fact]
    public async Task GroupByCountStar()
    {
        await SeedPeople();

        var rows = await db
            .People.GroupBy(x => x.Team)
            .Select(x => new { x.Team, Total = Db.Count() })
            .ToArrayAsync();

        Assert.Equal(
            new[] { ("blue", 2), ("green", 1), ("red", 2) },
            rows.OrderBy(x => x.Team).Select(x => (x.Team, x.Total))
        );
    }

    [Fact]
    public async Task GroupByMultipleKeys()
    {
        await SeedPeople();

        var rows = await db
            .People.GroupBy(x => x.Team)
            .ThenBy(x => x.Age)
            .Select(x => new { x.Team, x.Age, Count = Db.Count(x.Id) })
            .ToArrayAsync();

        Assert.Equal(
            new[]
            {
                ("blue", 20, 1),
                ("blue", 40, 1),
                ("green", 30, 1),
                ("red", 20, 1),
                ("red", 30, 1),
            },
            rows.OrderBy(x => x.Team).ThenBy(x => x.Age).Select(x => (x.Team, x.Age, x.Count))
        );
    }

    [Fact]
    public async Task GroupByWithWhere()
    {
        await SeedPeople();

        var rows = await db
            .People.Where(x => x.Age >= 30 || x.Team == "blue")
            .Where(x => x.Id != 4)
            .GroupBy(x => x.Team)
            .Select(x => new { x.Team, Count = Db.Count(x.Id) })
            .ToArrayAsync();

        Assert.Equal(
            new[] { ("blue", 1), ("green", 1), ("red", 1) },
            rows.OrderBy(x => x.Team).Select(x => (x.Team, x.Count))
        );
    }

    // ---- select shapes ----

    [Fact]
    public async Task SelectAnonymousWithExpression()
    {
        await SeedPeople();

        var rows = await db
            .People.Where(x => x.Id <= 2)
            .Select(x => new { x.Id, NextAge = x.Age + 1 })
            .ToArrayAsync();

        Assert.Equal(
            new[] { (1, 31), (2, 21) },
            rows.OrderBy(x => x.Id).Select(x => (x.Id, x.NextAge))
        );
    }

    [Fact]
    public async Task SelectSingleColumn()
    {
        await SeedPeople();

        var teams = await db.People.Where(x => x.Age == 20).Select(x => x.Team).ToArrayAsync();

        Assert.Equal(new[] { "blue", "red" }, teams.Order());
    }

    [Fact]
    public async Task SelectTuple()
    {
        await SeedPeople();

        var rows = await db.People.Where(x => x.Id <= 2).Select(x => new ValueTuple<int, string>(x.Id, x.Team)).ToArrayAsync();

        Assert.Equal(new[] { (1, "red"), (2, "red") }, rows.OrderBy(x => x.Item1));
    }

    [Fact]
    public async Task SelectFirst()
    {
        await SeedPeople();

        var name = await db.People.Where(x => x.Id == 3).Select(x => x.Team).First();

        Assert.Equal("blue", name);
    }

    // ---- joins ----

    private async Task SeedPets()
    {
        await db.People.Insert(new Person(1, "red", 30, 1), new Person(2, "blue", 20, 2));
        await db.Pets.Insert(
            new Pet(1, 1, "Rex"),
            new Pet(2, 1, "Tom"),
            new Pet(3, 2, "Fido")
        );
        await db.Toys.Insert(new Toy(1, 1, "Ball"), new Toy(2, 2, "Bone"), new Toy(3, 3, "Rope"));
        await db.Boxes.Insert(new Box(1, 1, "Red box"), new Box(2, 3, "Blue box"));
    }

    [Fact]
    public async Task ThreeTableJoinWhereOrderByLimit()
    {
        await SeedPets();

        var rows = await db
            .People.Join(db.Pets, (p, pet) => p.Id == pet.PersonId)
            .Join(db.Toys, (p, pet, toy) => pet.Id == toy.PetId)
            .Where((p, pet, toy) => p.Team == "red" || toy.Name == "Rope")
            .OrderBy((p, pet, toy) => toy.Name)
            .ToArrayAsync();

        Assert.Equal(
            new[] { "Ball", "Bone", "Rope" },
            rows.Select(x => x.Item3.Name)
        );

        var limited = await db
            .People.Join(db.Pets, (p, pet) => p.Id == pet.PersonId)
            .Join(db.Toys, (p, pet, toy) => pet.Id == toy.PetId)
            .OrderByDesc((p, pet, toy) => toy.Name)
            .Limit(1)
            .ToArrayAsync();
        Assert.Equal("Rope", Assert.Single(limited).Item3.Name);
    }

    [Fact]
    public async Task ThreeTableJoinWhereWithOrDoesNotLeak()
    {
        await SeedPets();

        var rows = await db
            .People.Join(db.Pets, (p, pet) => p.Id == pet.PersonId)
            .Join(db.Toys, (p, pet, toy) => pet.Id == toy.PetId)
            .Where((p, pet, toy) => p.Id == 1)
            .Where((p, pet, toy) => toy.Name == "Rope" || toy.Name == "Ball")
            .ToArrayAsync();

        Assert.Equal("Ball", Assert.Single(rows).Item3.Name);
    }

    [Fact]
    public async Task ThreeTableGroupBySelect()
    {
        await SeedPets();

        var rows = await db
            .People.Join(db.Pets, (p, pet) => p.Id == pet.PersonId)
            .Join(db.Toys, (p, pet, toy) => pet.Id == toy.PetId)
            .GroupBy((p, pet, toy) => p.Id)
            .Select((p, pet, toy) => new { p.Id, Toys = Db.Count(toy.Id) })
            .ToArrayAsync();

        Assert.Equal(
            new[] { (1, 2), (2, 1) },
            rows.OrderBy(x => x.Id).Select(x => (x.Id, x.Toys))
        );
    }

    [Fact]
    public async Task FourTableJoinWhereOrderBy()
    {
        await SeedPets();

        var rows = await db
            .People.Join(db.Pets, (p, pet) => p.Id == pet.PersonId)
            .Join(db.Toys, (p, pet, toy) => pet.Id == toy.PetId)
            .Join(db.Boxes, (p, pet, toy, box) => toy.Id == box.ToyId)
            .Where((p, pet, toy, box) => box.Label != "nothing")
            .OrderByDesc((p, pet, toy, box) => box.Id)
            .ToArrayAsync();

        Assert.Equal(new[] { "Blue box", "Red box" }, rows.Select(x => x.Item4.Label));
        Assert.Equal(new[] { "Fido", "Rex" }, rows.Select(x => x.Item2.Name));
    }

    [Fact]
    public async Task FourTableJoinFirst()
    {
        await SeedPets();

        var row = await db
            .People.Join(db.Pets, (p, pet) => p.Id == pet.PersonId)
            .Join(db.Toys, (p, pet, toy) => pet.Id == toy.PetId)
            .Join(db.Boxes, (p, pet, toy, box) => toy.Id == box.ToyId)
            .Where((p, pet, toy, box) => box.Label == "Blue box")
            .First();

        Assert.Equal("Rope", row.Item3.Name);
        Assert.Equal(2, row.Item1.Id);
    }

    // ---- two table query API (order by, group by, select) ----

    [Fact]
    public async Task TwoTableOrderByThenBy()
    {
        await SeedPets();

        var query = db
            .People.Join(db.Pets, (p, pet) => p.Id == pet.PersonId)
            .OrderBy((p, pet) => p.Team)
            .ThenByDesc((p, pet) => pet.Name);
        var rows = await query.ToArrayAsync();

        Assert.Equal(new[] { "Fido", "Tom", "Rex" }, rows.Select(x => x.Item2.Name));
        Assert.EndsWith(
            "ORDER BY \"shape_people\".\"team\", \"shape_pets\".\"name\" DESC",
            query.RenderedSql.CommandText
        );

        var ascending = await db
            .People.Join(db.Pets, (p, pet) => p.Id == pet.PersonId)
            .OrderByDesc((p, pet) => p.Team)
            .ThenBy((p, pet) => pet.Name)
            .ToArrayAsync();
        Assert.Equal(new[] { "Rex", "Tom", "Fido" }, ascending.Select(x => x.Item2.Name));
    }

    [Fact]
    public async Task TwoTableOrderByLimitAndFirst()
    {
        await SeedPets();

        var limited = await db
            .People.Join(db.Pets, (p, pet) => p.Id == pet.PersonId)
            .OrderBy((p, pet) => pet.Name)
            .Limit(2)
            .ToArrayAsync();
        Assert.Equal(new[] { "Fido", "Rex" }, limited.Select(x => x.Item2.Name));

        var first = await db
            .People.Join(db.Pets, (p, pet) => p.Id == pet.PersonId)
            .OrderByDesc((p, pet) => pet.Name)
            .First();
        Assert.Equal("Tom", first.Item2.Name);

        var none = await db
            .People.Join(db.Pets, (p, pet) => p.Id == pet.PersonId)
            .Where((p, pet) => pet.Name == "nobody")
            .OrderBy((p, pet) => pet.Name)
            .FirstOrDefault();
        Assert.Equal(default, none);
    }

    [Fact]
    public async Task TwoTableSelect()
    {
        await SeedPets();

        var rows = await db
            .People.Join(db.Pets, (p, pet) => p.Id == pet.PersonId)
            .Where((p, pet) => p.Team == "red")
            .Select((p, pet) => new { PersonId = p.Id, PetName = pet.Name })
            .ToArrayAsync();

        Assert.Equal(
            new[] { (1, "Rex"), (1, "Tom") },
            rows.Select(x => (x.PersonId, x.PetName)).Order()
        );

        var names = await db
            .People.Join(db.Pets, (p, pet) => p.Id == pet.PersonId)
            .Select((p, pet) => pet.Name)
            .ToArrayAsync();
        Assert.Equal(new[] { "Fido", "Rex", "Tom" }, names.Order());
    }

    [Fact]
    public async Task TwoTableSelectUsesParametersForValues()
    {
        await SeedPets();

        var query = db
            .People.Join(db.Pets, (p, pet) => p.Id == pet.PersonId)
            .Select((p, pet) => new { pet.Id, Older = p.Age + 1000 });
        var rows = await query.ToArrayAsync();

        Assert.Equal(new[] { 1020, 1030, 1030 }, rows.Select(x => x.Older).Order());
        Assert.DoesNotContain("1000", query.RenderedSql.CommandText);
        Assert.Equal(1000, query.RenderedSql.Parameters.Single().Value);
    }

    [Fact]
    public async Task TwoTableOrderBySelect()
    {
        await SeedPets();

        var names = await db
            .People.Join(db.Pets, (p, pet) => p.Id == pet.PersonId)
            .OrderByDesc((p, pet) => pet.Name)
            .Select((p, pet) => pet.Name)
            .ToArrayAsync();

        Assert.Equal(new[] { "Tom", "Rex", "Fido" }, names);
    }

    [Fact]
    public async Task TwoTableGroupByAggregates()
    {
        await SeedPets();

        var rows = await db
            .People.Join(db.Pets, (p, pet) => p.Id == pet.PersonId)
            .GroupBy((p, pet) => p.Team)
            .Select(
                (p, pet) =>
                    new
                    {
                        p.Team,
                        Pets = Db.Count(pet.Id),
                        MaxPetId = Db.Max(pet.Id),
                    }
            )
            .ToArrayAsync();

        Assert.Equal(
            new[] { ("blue", 1, 3), ("red", 2, 2) },
            rows.Select(x => (x.Team, x.Pets, x.MaxPetId)).OrderBy(x => x.Team)
        );
    }

    [Fact]
    public async Task TwoTableGroupByMultipleKeys()
    {
        await SeedPets();

        var rows = await db
            .People.Join(db.Pets, (p, pet) => p.Id == pet.PersonId)
            .GroupBy((p, pet) => p.Team)
            .ThenBy((p, pet) => p.Id)
            .Select((p, pet) => new { p.Team, p.Id, Pets = Db.Count() })
            .ToArrayAsync();

        Assert.Equal(
            new[] { ("blue", 2, 1), ("red", 1, 2) },
            rows.Select(x => (x.Team, x.Id, x.Pets)).OrderBy(x => x.Team)
        );
    }

    // ---- three and four table query API ----

    [Fact]
    public async Task ThreeTableSelect()
    {
        await SeedPets();

        var rows = await db
            .People.Join(db.Pets, (p, pet) => p.Id == pet.PersonId)
            .Join(db.Toys, (p, pet, toy) => pet.Id == toy.PetId)
            .Select((p, pet, toy) => new { p.Team, Toy = toy.Name })
            .ToArrayAsync();

        Assert.Equal(
            new[] { ("blue", "Rope"), ("red", "Ball"), ("red", "Bone") },
            rows.Select(x => (x.Team, x.Toy)).Order()
        );
    }

    [Fact]
    public async Task ThreeTableFirstWithPredicates()
    {
        await SeedPets();

        var query = db
            .People.Join(db.Pets, (p, pet) => p.Id == pet.PersonId)
            .Join(db.Toys, (p, pet, toy) => pet.Id == toy.PetId);

        Assert.Equal("Rope", (await query.First((p, pet, toy) => toy.Name == "Rope")).Item3.Name);
        Assert.Equal("Fido", (await query.First(p => p.Team == "blue")).Item2.Name);
        Assert.Equal("Bone", (await query.First((p, pet) => pet.Name == "Tom")).Item3.Name);
        Assert.Equal(
            default,
            await query.FirstOrDefault((p, pet, toy) => toy.Name == "nothing")
        );
    }

    [Fact]
    public async Task FourTableSelect()
    {
        await SeedPets();

        var rows = await db
            .People.Join(db.Pets, (p, pet) => p.Id == pet.PersonId)
            .Join(db.Toys, (p, pet, toy) => pet.Id == toy.PetId)
            .Join(db.Boxes, (p, pet, toy, box) => toy.Id == box.ToyId)
            .Select((p, pet, toy, box) => new { Pet = pet.Name, box.Label })
            .ToArrayAsync();

        Assert.Equal(
            new[] { ("Fido", "Blue box"), ("Rex", "Red box") },
            rows.Select(x => (x.Pet, x.Label)).Order()
        );
    }

    [Fact]
    public async Task FourTableFirstAndWhereWithPredicates()
    {
        await SeedPets();

        var query = db
            .People.Join(db.Pets, (p, pet) => p.Id == pet.PersonId)
            .Join(db.Toys, (p, pet, toy) => pet.Id == toy.PetId)
            .Join(db.Boxes, (p, pet, toy, box) => toy.Id == box.ToyId);

        Assert.Equal(
            "Red box",
            (await query.First((p, pet, toy, box) => box.Label == "Red box")).Item4.Label
        );
        Assert.Equal("Blue box", (await query.First((p, pet, toy) => toy.Name == "Rope")).Item4.Label);
        Assert.Equal(
            "Rex",
            Assert.Single(await query.Where((p, pet, toy) => toy.Name == "Ball").ToArrayAsync()).Item2.Name
        );
        Assert.Equal(
            default,
            await query.FirstOrDefault((p, pet, toy) => toy.Name == "nothing")
        );
    }

    [Fact]
    public async Task FourTableGroupByOrderBySelect()
    {
        await SeedPets();

        var rows = await db
            .People.Join(db.Pets, (p, pet) => p.Id == pet.PersonId)
            .Join(db.Toys, (p, pet, toy) => pet.Id == toy.PetId)
            .Join(db.Boxes, (p, pet, toy, box) => toy.Id == box.ToyId)
            .GroupBy((p, pet, toy, box) => p.Team)
            .Select((p, pet, toy, box) => new { p.Team, Boxes = Db.Count(box.Id) })
            .ToArrayAsync();

        Assert.Equal(
            new[] { ("blue", 1), ("red", 1) },
            rows.Select(x => (x.Team, x.Boxes)).OrderBy(x => x.Team)
        );

        var labels = await db
            .People.Join(db.Pets, (p, pet) => p.Id == pet.PersonId)
            .Join(db.Toys, (p, pet, toy) => pet.Id == toy.PetId)
            .Join(db.Boxes, (p, pet, toy, box) => toy.Id == box.ToyId)
            .OrderBy((p, pet, toy, box) => box.Label)
            .ThenByDesc((p, pet, toy, box) => p.Id)
            .Select((p, pet, toy, box) => box.Label)
            .ToArrayAsync();
        Assert.Equal(new[] { "Blue box", "Red box" }, labels);
    }

    [Fact]
    public async Task OneTableOrderBySelectAndFirst()
    {
        await SeedPeople();

        var teams = await db
            .People.OrderByDesc(x => x.Age)
            .ThenBy(x => x.Id)
            .Select(x => x.Id)
            .ToArrayAsync();
        Assert.Equal(new[] { 4, 1, 5, 2, 3 }, teams);

        Assert.Equal(4, (await db.People.OrderByDesc(x => x.Age).First()).Id);
        Assert.Equal(
            2,
            (await db.People.Where(x => x.Age == 20).OrderBy(x => x.Id).FirstOrDefault())?.Id
        );
    }

    [Fact]
    public async Task SelfJoinAliasing()
    {
        await db.People.Insert(
            new Person(1, "red", 30, 1),
            new Person(2, "red", 20, 1),
            new Person(3, "blue", 20, 1)
        );

        // pairs of different people in the same team where the left is older
        var rows = await db
            .People.Join(db.People, (a, b) => a.Team == b.Team && a.Id != b.Id)
            .Where((a, b) => a.Age > b.Age)
            .ToArrayAsync();

        var pair = Assert.Single(rows);
        Assert.Equal((1, 2), (pair.Item1.Id, pair.Item2.Id));
    }

    [Fact]
    public async Task SelfJoinTwiceUsesDistinctAliases()
    {
        await db.People.Insert(
            new Person(1, "red", 30, 1),
            new Person(2, "red", 20, 1),
            new Person(3, "red", 10, 1)
        );

        var query = db
            .People.Join(db.People, (a, b) => a.Age == b.Age + 10)
            .Join(db.People, (a, b, c) => b.Age == c.Age + 10);
        var rows = await query.ToArrayAsync();

        var row = Assert.Single(rows);
        Assert.Equal((1, 2, 3), (row.Item1.Id, row.Item2.Id, row.Item3.Id));
        // the aliases are quoted too
        Assert.Contains("AS \"shape_peoplej1\"", query.RenderedSql.CommandText);
        Assert.Contains("AS \"shape_peoplej2\"", query.RenderedSql.CommandText);
    }

    [Fact]
    public async Task SelfJoinWithOrWhereOnSecondSide()
    {
        await db.People.Insert(new Person(1, "red", 30, 1), new Person(2, "red", 20, 1));

        var rows = await db
            .People.Join(db.People, (a, b) => a.Id == b.Id)
            .Where((a, b) => a.Id == 1)
            .Where((a, b) => b.Age == 99 || b.Age == 30)
            .ToArrayAsync();

        Assert.Equal(1, Assert.Single(rows).Item1.Id);
    }

    // ---- reserved word names ----

    [Fact]
    public async Task ReservedWordTableAndColumnNames()
    {
        await db.Users.Insert(new UserRow(1, 5, "Bob"), new UserRow(2, 7, "Sara"));

        Assert.Equal(
            new[] { "Bob", "Sara" },
            (await db.Users.OrderBy(x => x.Order).ToArrayAsync()).Select(x => x.Name)
        );
        Assert.Equal(1, (await db.Users.First(x => x.Order == 5)).Id);

        Assert.Equal(1, await db.Users.Set(x => x.Order, x => x.Order + 1).Where(x => x.Id == 1));
        Assert.Equal(6, (await db.Users.First(x => x.Id == 1)).Order);

        Assert.Equal(1, await db.Users.Delete().Where(x => x.Order == 7));
        Assert.Single(await db.Users.ToArrayAsync());
    }

    [Fact]
    public async Task ReservedWordTablesJoined()
    {
        await db.Users.Insert(new UserRow(1, 5, "Bob"), new UserRow(2, 7, "Sara"));
        await db.Orders.Insert(new OrderRow(1, 1, 100), new OrderRow(2, 1, 200), new OrderRow(3, 2, 50));

        var rows = await db
            .Users.Join(db.Orders, (u, o) => u.Id == o.UserId)
            .Where((u, o) => o.Total > 60)
            .ToArrayAsync();

        Assert.Equal(new[] { 1, 2 }, rows.Select(x => x.Item2.Id).Order());
        Assert.All(rows, r => Assert.Equal("Bob", r.Item1.Name));
    }

    [Fact]
    public async Task ReservedWordTableAndColumnInSql()
    {
        var q = db.Users.Where(x => x.Order == 1);

        Assert.Contains("FROM \"user\"", q.RenderedSql.CommandText);
        Assert.Contains("\"order\"", q.RenderedSql.CommandText);
    }

    private class TestDbContext(DbOptions options) : DbContext(options)
    {
        public Table<Person> People { get; } = new(new TableOptions(options) { Name = "shape_people" });

        public Table<Pet> Pets { get; } = new(new TableOptions(options) { Name = "shape_pets" });

        public Table<Toy> Toys { get; } = new(new TableOptions(options) { Name = "shape_toys" });

        public Table<Box> Boxes { get; } = new(new TableOptions(options) { Name = "shape_boxes" });

        public Table<UserRow> Users { get; } = new(new TableOptions(options) { Name = "user" });

        public Table<OrderRow> Orders { get; } = new(new TableOptions(options) { Name = "order" });
    }

    private record Person(int Id, string Team, int Age, double Score);

    private record TeamStats(
        string Team,
        int Count,
        double SumScore,
        double AvgScore,
        int MinAge,
        int MaxAge
    );

    private record Pet(int Id, int PersonId, string Name);

    private record Toy(int Id, int PetId, string Name);

    private record Box(int Id, int ToyId, string Label);

    private record UserRow(int Id, int Order, string Name);

    private record OrderRow(int Id, int UserId, int Total);

    [DbMappers]
    private partial class DbMappers;
}



