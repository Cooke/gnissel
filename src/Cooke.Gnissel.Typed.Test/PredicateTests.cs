using System.Globalization;
using Cooke.Gnissel.Npgsql;
using Cooke.Gnissel.Queries;
using Cooke.Gnissel.Typed.Queries;
using Cooke.Gnissel.Typed.Test.Fixtures;
using Xunit.Abstractions;

namespace Cooke.Gnissel.Typed.Test;

[Collection("Database collection")]
public partial class PredicateTests : IDisposable
{
    private static readonly int StaticTenant = 2;
    private static int TimesTwo(int x) => x * 2;

    private readonly TestDbContext db;

    public PredicateTests(DatabaseFixture databaseFixture, ITestOutputHelper testOutputHelper)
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
                    create table predicate_rows
                    (
                        id        integer primary key,
                        tenant_id integer NOT NULL,
                        a         integer NOT NULL,
                        b         integer NOT NULL,
                        c         integer NOT NULL,
                        name      text NOT NULL,
                        nick      text,
                        flag      boolean NOT NULL,
                        opt       integer,
                        dbl       double precision NOT NULL,
                        dec       numeric NOT NULL,
                        uid       uuid NOT NULL,
                        ts        timestamptz NOT NULL
                    )
                """
            )
            .GetAwaiter()
            .GetResult();
    }

    public void Dispose()
    {
        db.NonQuery($"DROP TABLE predicate_rows").GetAwaiter().GetResult();
    }

    private static readonly Guid Guid1 = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid Guid2 = Guid.Parse("00000000-0000-0000-0000-000000000002");
    private static readonly Guid Guid3 = Guid.Parse("00000000-0000-0000-0000-000000000003");
    private static readonly DateTime Now = new(2024, 6, 1, 12, 0, 0, DateTimeKind.Utc);

    private static Row Mk(
        int id,
        int tenantId = 1,
        int a = 0,
        int b = 0,
        int c = 0,
        string name = "x",
        string? nick = null,
        bool flag = false,
        int? opt = null,
        double dbl = 0,
        decimal dec = 0,
        Guid? uid = null,
        DateTime? ts = null
    ) => new(id, tenantId, a, b, c, name, nick, flag, opt, dbl, dec, uid ?? Guid1, ts ?? Now);

    private async Task Seed(params Row[] rows) => await db.Rows.Insert(rows);

    private static async Task<int[]> Ids(IQuery<Row> query) =>
        (await query.ToArrayAsync()).Select(x => x.Id).Order().ToArray();

    // ---- boolean precedence ----

    [Fact]
    public async Task OrInsideAndKeepsPrecedence()
    {
        // (a==1 || b==1) && c==1
        await Seed(
            Mk(1, a: 1, c: 1), // match
            Mk(2, b: 1, c: 1), // match
            Mk(3, a: 1, c: 0), // a true, c false -> no
            Mk(4, a: 0, b: 0, c: 1), // no
            Mk(5, a: 1, b: 1, c: 0) // no
        );

        var q = db.Rows.Where(x => (x.A == 1 || x.B == 1) && x.C == 1);

        Assert.Equal(new[] { 1, 2 }, await Ids(q));
        Assert.Contains(" OR ", q.RenderedSql.CommandText);
        Assert.Contains("((", q.RenderedSql.CommandText);
    }

    [Fact]
    public async Task AndInsideOrKeepsPrecedence()
    {
        // a==1 || (b==1 && c==1)
        await Seed(
            Mk(1, a: 1), // match via a
            Mk(2, b: 1, c: 1), // match via b&&c
            Mk(3, b: 1, c: 0), // no
            Mk(4, c: 1), // no
            Mk(5) // no
        );

        var q = db.Rows.Where(x => x.A == 1 || (x.B == 1 && x.C == 1));
        Assert.Equal(new[] { 1, 2 }, await Ids(q));

        // and the grouping really differs from (a || b) && c
        var other = db.Rows.Where(x => (x.A == 1 || x.B == 1) && x.C == 1);
        Assert.Equal(new[] { 2 }, await Ids(other));
    }

    [Fact]
    public async Task ChainedWhereWithOrDoesNotLeakOtherTenants()
    {
        await Seed(
            Mk(1, tenantId: 1, a: 1),
            Mk(2, tenantId: 1, b: 2),
            Mk(3, tenantId: 1, a: 5, b: 5),
            Mk(4, tenantId: 2, a: 1), // other tenant, would leak without grouping
            Mk(5, tenantId: 2, b: 2) // other tenant
        );

        var tenant = 1;
        var q = db.Rows.Where(x => x.TenantId == tenant).Where(x => x.A == 1 || x.B == 2);

        Assert.Equal(new[] { 1, 2 }, await Ids(q));
    }

    [Fact]
    public async Task ChainedWhereOnJoinWithOrDoesNotLeak()
    {
        await Seed(Mk(1, tenantId: 1, a: 1), Mk(2, tenantId: 2, a: 1), Mk(3, tenantId: 1, b: 9));

        var q = db
            .Rows.Join(db.Rows, (l, r) => l.Id == r.Id)
            .Where((l, r) => l.TenantId == 1)
            .Where((l, r) => l.A == 1 || r.B == 2);

        var result = await q.ToArrayAsync();
        Assert.Equal(new[] { 1 }, result.Select(x => x.Item1.Id));
    }

    [Fact]
    public async Task NotExpression()
    {
        await Seed(Mk(1, a: 1), Mk(2, a: 2), Mk(3, a: 3));

        var q = db.Rows.Where(x => !(x.A == 1 || x.A == 2));

        Assert.Equal(new[] { 3 }, await Ids(q));
        Assert.Contains("NOT (", q.RenderedSql.CommandText);
    }

    [Fact]
    public async Task NotBoolColumn()
    {
        await Seed(Mk(1, flag: true), Mk(2, flag: false));

        Assert.Equal(new[] { 2 }, await Ids(db.Rows.Where(x => !x.Flag)));
    }

    [Fact]
    public async Task BoolColumnAlone()
    {
        await Seed(Mk(1, flag: true), Mk(2, flag: false));

        Assert.Equal(new[] { 1 }, await Ids(db.Rows.Where(x => x.Flag)));
    }

    [Fact]
    public async Task BoolColumnCombined()
    {
        await Seed(Mk(1, flag: true, a: 1), Mk(2, flag: true, a: 2), Mk(3, flag: false, a: 1));

        Assert.Equal(new[] { 1 }, await Ids(db.Rows.Where(x => x.Flag && x.A == 1)));
        Assert.Equal(new[] { 1, 2, 3 }, await Ids(db.Rows.Where(x => x.Flag || x.A == 1)));
    }

    [Fact]
    public async Task BoolEqualsTrue()
    {
        await Seed(Mk(1, flag: true), Mk(2, flag: false));

        Assert.Equal(new[] { 1 }, await Ids(db.Rows.Where(x => x.Flag == true)));
        Assert.Equal(new[] { 2 }, await Ids(db.Rows.Where(x => x.Flag == false)));
        Assert.Equal(new[] { 2 }, await Ids(db.Rows.Where(x => x.Flag != true)));
    }

    [Fact]
    public async Task NonShortCircuitBoolOperators()
    {
        await Seed(Mk(1, a: 1, b: 1), Mk(2, a: 1, b: 0), Mk(3, a: 0, b: 1), Mk(4));

        var and = db.Rows.Where(x => (x.A == 1) & (x.B == 1));
        var or = db.Rows.Where(x => (x.A == 1) | (x.B == 1));

        Assert.Equal(new[] { 1 }, await Ids(and));
        Assert.Equal(new[] { 1, 2, 3 }, await Ids(or));
        Assert.Contains(" AND ", and.RenderedSql.CommandText);
        Assert.Contains(" OR ", or.RenderedSql.CommandText);
    }

    // ---- strings, injection ----

    [Theory]
    [InlineData("O'Brien")]
    [InlineData("' OR 1=1 --")]
    [InlineData("'; DROP TABLE predicate_rows; --")]
    [InlineData("back\\slash")]
    [InlineData("\"quoted\"")]
    public async Task StringWithSpecialCharactersAsCapturedVariable(string name)
    {
        await Seed(Mk(1, name: name), Mk(2, name: "other"), Mk(3, name: "Bob"));

        var q = db.Rows.Where(x => x.Name == name);

        Assert.Equal(new[] { 1 }, await Ids(q));
        Assert.DoesNotContain(name, q.RenderedSql.CommandText);
        Assert.Contains(q.RenderedSql.Parameters, p => Equals(p.Value, name));
    }

    [Fact]
    public async Task StringWithSingleQuoteAsConstant()
    {
        await Seed(Mk(1, name: "O'Brien"), Mk(2, name: "other"));

        var q = db.Rows.Where(x => x.Name == "O'Brien");

        Assert.Equal(new[] { 1 }, await Ids(q));
        Assert.DoesNotContain("Brien", q.RenderedSql.CommandText);
    }

    [Fact]
    public async Task InjectionStringAsConstant()
    {
        await Seed(Mk(1, name: "' OR 1=1 --"), Mk(2, name: "other"), Mk(3, name: "third"));

        var q = db.Rows.Where(x => x.Name == "' OR 1=1 --");

        Assert.Equal(new[] { 1 }, await Ids(q));
        Assert.DoesNotContain("1=1", q.RenderedSql.CommandText);
    }

    [Fact]
    public async Task InjectionStringDoesNotReturnEveryRow()
    {
        await Seed(Mk(1, name: "a"), Mk(2, name: "b"));

        var evil = "x' OR '1'='1";
        Assert.Empty(await Ids(db.Rows.Where(x => x.Name == evil)));
        Assert.Empty(await Ids(db.Rows.Where(x => x.Name == "x' OR '1'='1")));
    }

    [Fact]
    public async Task ConstantsAreSentAsParameters()
    {
        var q = db.Rows.Where(x => x.A == 42 && x.Name == "Bob" && x.Dbl > 1.5);

        var sql = q.RenderedSql;
        Assert.DoesNotContain("42", sql.CommandText);
        Assert.DoesNotContain("Bob", sql.CommandText);
        Assert.DoesNotContain("1.5", sql.CommandText);
        Assert.Equal(3, sql.Parameters.Length);
        Assert.Contains("$1", sql.CommandText);
        Assert.Contains("$3", sql.CommandText);
        Assert.Equal(new object?[] { 42, "Bob", 1.5 }, sql.Parameters.Select(p => p.Value).ToArray());
    }

    // ---- null ----

    [Fact]
    public async Task EqualsNullConstant()
    {
        await Seed(Mk(1, nick: null), Mk(2, nick: "n"));

        var q = db.Rows.Where(x => x.Nick == null);

        Assert.Equal(new[] { 1 }, await Ids(q));
        Assert.Contains("IS NULL", q.RenderedSql.CommandText);
    }

    [Fact]
    public async Task NotEqualsNullConstant()
    {
        await Seed(Mk(1, nick: null), Mk(2, nick: "n"));

        var q = db.Rows.Where(x => x.Nick != null);

        Assert.Equal(new[] { 2 }, await Ids(q));
        Assert.Contains("IS NOT NULL", q.RenderedSql.CommandText);
    }

    [Fact]
    public async Task EqualsNullCapturedVariable()
    {
        await Seed(Mk(1, nick: null), Mk(2, nick: "n"));

        string? nick = null;
        var q = db.Rows.Where(x => x.Nick == nick);

        Assert.Equal(new[] { 1 }, await Ids(q));
        Assert.Contains("IS NULL", q.RenderedSql.CommandText);
    }

    [Fact]
    public async Task NotEqualsNullCapturedVariable()
    {
        await Seed(Mk(1, nick: null), Mk(2, nick: "n"));

        string? nick = null;
        var q = db.Rows.Where(x => x.Nick != nick);

        Assert.Equal(new[] { 2 }, await Ids(q));
        Assert.Contains("IS NOT NULL", q.RenderedSql.CommandText);
    }

    [Fact]
    public async Task EqualsNonNullCapturedNullableVariable()
    {
        await Seed(Mk(1, nick: null), Mk(2, nick: "n"));

        string? nick = "n";
        Assert.Equal(new[] { 2 }, await Ids(db.Rows.Where(x => x.Nick == nick)));
    }

    [Fact]
    public async Task NullableColumnEqualsNull()
    {
        await Seed(Mk(1, opt: null), Mk(2, opt: 5));

        Assert.Equal(new[] { 1 }, await Ids(db.Rows.Where(x => x.Opt == null)));
        Assert.Equal(new[] { 2 }, await Ids(db.Rows.Where(x => x.Opt != null)));
    }

    [Fact]
    public async Task NullableColumnEqualsNullableVariable()
    {
        await Seed(Mk(1, opt: null), Mk(2, opt: 5));

        int? none = null;
        int? five = 5;
        Assert.Equal(new[] { 1 }, await Ids(db.Rows.Where(x => x.Opt == none)));
        Assert.Equal(new[] { 2 }, await Ids(db.Rows.Where(x => x.Opt == five)));
        Assert.Equal(new[] { 2 }, await Ids(db.Rows.Where(x => x.Opt == 5)));
    }

    [Fact]
    public async Task NullableHasValue()
    {
        await Seed(Mk(1, opt: null), Mk(2, opt: 5));

        var has = db.Rows.Where(x => x.Opt.HasValue);
        var hasNot = db.Rows.Where(x => !x.Opt.HasValue);

        Assert.Equal(new[] { 2 }, await Ids(has));
        Assert.Equal(new[] { 1 }, await Ids(hasNot));
        Assert.Contains("IS NOT NULL", has.RenderedSql.CommandText);
    }

    [Fact]
    public async Task NullableValue()
    {
        await Seed(Mk(1, opt: null), Mk(2, opt: 5), Mk(3, opt: 9));

        var q = db.Rows.Where(x => x.Opt.HasValue && x.Opt.Value > 6);

        Assert.Equal(new[] { 3 }, await Ids(q));
    }

    [Fact]
    public async Task NullableComparison()
    {
        await Seed(Mk(1, opt: null), Mk(2, opt: 5), Mk(3, opt: 9));

        Assert.Equal(new[] { 3 }, await Ids(db.Rows.Where(x => x.Opt > 6)));
    }

    [Fact]
    public async Task Coalesce()
    {
        await Seed(Mk(1, opt: null), Mk(2, opt: 5), Mk(3, opt: 0));

        var q = db.Rows.Where(x => (x.Opt ?? 7) == 7);

        Assert.Equal(new[] { 1 }, await Ids(q));
        Assert.Contains("COALESCE(", q.RenderedSql.CommandText);
    }

    [Fact]
    public async Task CoalesceString()
    {
        await Seed(Mk(1, nick: null, name: "N1"), Mk(2, nick: "k", name: "N2"));

        Assert.Equal(new[] { 1 }, await Ids(db.Rows.Where(x => (x.Nick ?? x.Name) == "N1")));
        Assert.Equal(new[] { 2 }, await Ids(db.Rows.Where(x => (x.Nick ?? x.Name) == "k")));
    }

    // ---- arithmetic ----

    [Fact]
    public async Task ArithmeticPrecedence()
    {
        // (a + 1) * 2 == 10 -> a == 4;  a + 1 * 2 would give a == 8
        await Seed(Mk(1, a: 4), Mk(2, a: 8), Mk(3, a: 9));

        var y = 10;
        Assert.Equal(new[] { 1 }, await Ids(db.Rows.Where(x => (x.A + 1) * 2 == y)));
        Assert.Equal(new[] { 2 }, await Ids(db.Rows.Where(x => x.A + 1 * 2 == y)));
    }

    [Fact]
    public async Task SubtractionIsLeftAssociative()
    {
        await Seed(Mk(1, a: 10, b: 3, c: 2), Mk(2, a: 10, b: 3, c: 8));

        // (a - b) - c == 5  vs  a - (b - c)
        Assert.Equal(new[] { 1 }, await Ids(db.Rows.Where(x => x.A - x.B - x.C == 5)));
        Assert.Equal(new[] { 2 }, await Ids(db.Rows.Where(x => x.A - (x.B - x.C) == 15)));
    }

    [Fact]
    public async Task DivisionAndModulo()
    {
        await Seed(Mk(1, a: 10), Mk(2, a: 11), Mk(3, a: 20), Mk(4, a: 7));

        Assert.Equal(new[] { 1 }, await Ids(db.Rows.Where(x => x.A / 2 == 5 && x.A % 2 == 0)));
        Assert.Equal(new[] { 1, 3 }, await Ids(db.Rows.Where(x => x.A % 10 == 0)));
        Assert.Equal(new[] { 2 }, await Ids(db.Rows.Where(x => x.A / 2 == 5 && x.A % 2 == 1)));
    }

    [Fact]
    public async Task ArithmeticBetweenColumns()
    {
        await Seed(Mk(1, a: 2, b: 3, c: 6), Mk(2, a: 2, b: 3, c: 5));

        Assert.Equal(new[] { 1 }, await Ids(db.Rows.Where(x => x.A * x.B == x.C)));
    }

    [Fact]
    public async Task StringConcatenation()
    {
        await Seed(Mk(1, name: "foo", nick: "bar"), Mk(2, name: "foo", nick: "baz"));

        var q = db.Rows.Where(x => x.Name + x.Nick == "foobar");

        Assert.Equal(new[] { 1 }, await Ids(q));
        Assert.Contains("||", q.RenderedSql.CommandText);
    }

    // ---- LIKE ----

    [Fact]
    public async Task StartsWithEndsWithContains()
    {
        await Seed(Mk(1, name: "Alexander"), Mk(2, name: "Bob"), Mk(3, name: "Alexandra"));

        Assert.Equal(new[] { 1, 3 }, await Ids(db.Rows.Where(x => x.Name.StartsWith("Alex"))));
        Assert.Equal(new[] { 1 }, await Ids(db.Rows.Where(x => x.Name.EndsWith("der"))));
        Assert.Equal(new[] { 1, 3 }, await Ids(db.Rows.Where(x => x.Name.Contains("xand"))));
        Assert.Empty(await Ids(db.Rows.Where(x => x.Name.Contains("zzz"))));
    }

    [Fact]
    public async Task LikeWithCapturedVariable()
    {
        await Seed(Mk(1, name: "Alexander"), Mk(2, name: "Bob"));

        var prefix = "Al";
        Assert.Equal(new[] { 1 }, await Ids(db.Rows.Where(x => x.Name.StartsWith(prefix))));
    }

    [Fact]
    public async Task LikePercentIsMatchedLiterally()
    {
        await Seed(Mk(1, name: "100% sure"), Mk(2, name: "100 sure"), Mk(3, name: "abc"));

        var q = db.Rows.Where(x => x.Name.Contains("0%"));
        Assert.Equal(new[] { 1 }, await Ids(q));

        // a lone % must not match everything
        Assert.Equal(new[] { 1 }, await Ids(db.Rows.Where(x => x.Name.Contains("%"))));
        var pct = "%";
        Assert.Empty(await Ids(db.Rows.Where(x => x.Name.StartsWith(pct))));
    }

    [Fact]
    public async Task LikeUnderscoreIsMatchedLiterally()
    {
        await Seed(Mk(1, name: "a_c"), Mk(2, name: "abc"));

        Assert.Equal(new[] { 1 }, await Ids(db.Rows.Where(x => x.Name.Contains("a_c"))));
        var under = "_";
        Assert.Equal(new[] { 1 }, await Ids(db.Rows.Where(x => x.Name.Contains(under))));
    }

    [Fact]
    public async Task LikeBackslashIsMatchedLiterally()
    {
        await Seed(Mk(1, name: "a\\b"), Mk(2, name: "ab"), Mk(3, name: "a\\%b"));

        Assert.Equal(new[] { 1, 3 }, await Ids(db.Rows.Where(x => x.Name.Contains("\\"))));
        Assert.Equal(new[] { 3 }, await Ids(db.Rows.Where(x => x.Name.Contains("\\%"))));
        Assert.Equal(new[] { 1 }, await Ids(db.Rows.Where(x => x.Name.EndsWith("\\b"))));
    }

    [Fact]
    public async Task LikeWithQuoteAndInjection()
    {
        await Seed(Mk(1, name: "it's"), Mk(2, name: "x"));

        Assert.Equal(new[] { 1 }, await Ids(db.Rows.Where(x => x.Name.Contains("'"))));
        Assert.Empty(await Ids(db.Rows.Where(x => x.Name.Contains("' OR 1=1 --"))));
    }

    [Fact]
    public async Task LikeNegated()
    {
        await Seed(Mk(1, name: "Alexander"), Mk(2, name: "Bob"));

        Assert.Equal(new[] { 2 }, await Ids(db.Rows.Where(x => !x.Name.StartsWith("Al"))));
    }

    // ---- collection Contains ----

    [Fact]
    public async Task ContainsIntArray()
    {
        await Seed(Mk(1), Mk(2), Mk(3), Mk(4));

        var ids = new[] { 2, 4, 99 };
        var q = db.Rows.Where(x => ids.Contains(x.Id));

        Assert.Equal(new[] { 2, 4 }, await Ids(q));
        Assert.Contains("ANY(", q.RenderedSql.CommandText);
    }

    [Fact]
    public async Task ContainsIntArrayConstructedInline()
    {
        await Seed(Mk(1), Mk(2), Mk(3), Mk(4));

        Assert.Equal(new[] { 1, 3 }, await Ids(db.Rows.Where(x => new[] { 1, 3 }.Contains(x.Id))));
    }

    [Fact]
    public async Task ContainsIntList()
    {
        await Seed(Mk(1), Mk(2), Mk(3), Mk(4));

        var ids = new List<int> { 1, 2 };
        Assert.Equal(new[] { 1, 2 }, await Ids(db.Rows.Where(x => ids.Contains(x.Id))));
    }

    [Fact]
    public async Task ContainsIEnumerable()
    {
        await Seed(Mk(1), Mk(2), Mk(3), Mk(4));

        IEnumerable<int> ids = new List<int> { 3, 4 }.Select(x => x);
        Assert.Equal(new[] { 3, 4 }, await Ids(db.Rows.Where(x => ids.Contains(x.Id))));
    }

    [Fact]
    public async Task ContainsHashSet()
    {
        await Seed(Mk(1), Mk(2), Mk(3), Mk(4));

        var ids = new HashSet<int> { 3, 4 };
        Assert.Equal(new[] { 3, 4 }, await Ids(db.Rows.Where(x => ids.Contains(x.Id))));
    }

    [Fact]
    public async Task ContainsIReadOnlyListAndICollection()
    {
        await Seed(Mk(1), Mk(2), Mk(3), Mk(4));

        IReadOnlyList<int> readOnly = new List<int> { 1, 4 };
        ICollection<int> collection = new List<int> { 2, 3 };
        Assert.Equal(new[] { 1, 4 }, await Ids(db.Rows.Where(x => readOnly.Contains(x.Id))));
        Assert.Equal(new[] { 2, 3 }, await Ids(db.Rows.Where(x => collection.Contains(x.Id))));
    }

    [Fact]
    public async Task ContainsStringArray()
    {
        await Seed(Mk(1, name: "a"), Mk(2, name: "b"), Mk(3, name: "c'd"));

        var names = new[] { "a", "c'd" };
        Assert.Equal(new[] { 1, 3 }, await Ids(db.Rows.Where(x => names.Contains(x.Name))));
    }

    [Fact]
    public async Task ContainsGuidList()
    {
        await Seed(Mk(1, uid: Guid1), Mk(2, uid: Guid2), Mk(3, uid: Guid3));

        var uids = new List<Guid> { Guid1, Guid3 };
        Assert.Equal(new[] { 1, 3 }, await Ids(db.Rows.Where(x => uids.Contains(x.Uid))));
    }

    [Fact]
    public async Task ContainsEmptyCollectionReturnsNoRows()
    {
        await Seed(Mk(1), Mk(2));

        var none = new List<int>();
        var noneArray = Array.Empty<int>();
        Assert.Empty(await Ids(db.Rows.Where(x => none.Contains(x.Id))));
        Assert.Empty(await Ids(db.Rows.Where(x => noneArray.Contains(x.Id))));
        Assert.Equal(new[] { 1, 2 }, await Ids(db.Rows.Where(x => !none.Contains(x.Id))));
    }

    [Fact]
    public async Task ContainsCombinedWithOtherConditions()
    {
        await Seed(Mk(1, a: 1), Mk(2, a: 2), Mk(3, a: 1));

        var ids = new[] { 1, 2 };
        Assert.Equal(new[] { 1 }, await Ids(db.Rows.Where(x => ids.Contains(x.Id) && x.A == 1)));
        Assert.Equal(new[] { 1, 2, 3 }, await Ids(db.Rows.Where(x => ids.Contains(x.Id) || x.A == 1)));
    }

    [Fact]
    public async Task ContainsNullableColumn()
    {
        await Seed(Mk(1, opt: 1), Mk(2, opt: null), Mk(3, opt: 3));

        var values = new int[] { 1, 3 };
        Assert.Equal(new[] { 1, 3 }, await Ids(db.Rows.Where(x => values.Contains(x.Opt!.Value))));
    }

    [Fact]
    public async Task ContainsNegated()
    {
        await Seed(Mk(1), Mk(2), Mk(3));

        var ids = new[] { 1, 2 };
        Assert.Equal(new[] { 3 }, await Ids(db.Rows.Where(x => !ids.Contains(x.Id))));
    }

    [Fact]
    public async Task ContainsViaCapturedObjectProperty()
    {
        await Seed(Mk(1), Mk(2), Mk(3));

        var filter = new Filter { Ids = [1, 3] };
        Assert.Equal(new[] { 1, 3 }, await Ids(db.Rows.Where(x => filter.Ids.Contains(x.Id))));
    }

    [Fact]
    public async Task ContainsInDelete()
    {
        await Seed(Mk(1), Mk(2), Mk(3));

        var ids = new[] { 1, 2 };
        var deleted = await db.Rows.Delete().Where(x => ids.Contains(x.Id));

        Assert.Equal(2, deleted);
        Assert.Equal(new[] { 3 }, await Ids(db.Rows));
    }

    // ---- values that do not depend on the row ----

    [Fact]
    public async Task CapturedLocal()
    {
        await Seed(Mk(1, a: 5), Mk(2, a: 6));

        var wanted = 5;
        var q = db.Rows.Where(x => x.A == wanted);
        Assert.Equal(new[] { 1 }, await Ids(q));
        Assert.DoesNotContain("5", q.RenderedSql.CommandText.Replace("$", ""));
    }

    [Fact]
    public async Task CapturedObjectProperty()
    {
        await Seed(Mk(1, a: 5), Mk(2, a: 6));

        var filter = new Filter { Wanted = 6, Name = "x" };
        Assert.Equal(new[] { 2 }, await Ids(db.Rows.Where(x => x.A == filter.Wanted)));
        Assert.Equal(new[] { 1, 2 }, await Ids(db.Rows.Where(x => x.Name == filter.Name)));
    }

    [Fact]
    public async Task NestedCapturedObjectProperty()
    {
        await Seed(Mk(1, a: 5), Mk(2, a: 6));

        var outer = new Outer { Inner = new Filter { Wanted = 5 } };
        Assert.Equal(new[] { 1 }, await Ids(db.Rows.Where(x => x.A == outer.Inner.Wanted)));
    }

    [Fact]
    public async Task StaticField()
    {
        await Seed(Mk(1, tenantId: 1), Mk(2, tenantId: 2));

        Assert.Equal(new[] { 2 }, await Ids(db.Rows.Where(x => x.TenantId == StaticTenant)));
    }

    [Fact]
    public async Task StaticProperty()
    {
        await Seed(Mk(1, a: 1), Mk(2, a: int.MaxValue));

        Assert.Equal(new[] { 2 }, await Ids(db.Rows.Where(x => x.A == int.MaxValue)));
        Assert.Equal(new[] { 1 }, await Ids(db.Rows.Where(x => x.Name == string.Empty || x.A == 1)));
    }

    [Fact]
    public async Task MethodCallResult()
    {
        await Seed(Mk(1, a: 4), Mk(2, a: 5));

        var half = 2;
        Assert.Equal(new[] { 1 }, await Ids(db.Rows.Where(x => x.A == TimesTwo(half))));
        Assert.Equal(new[] { 1 }, await Ids(db.Rows.Where(x => x.A == TimesTwo(half + 0))));
        Assert.Equal(new[] { 2 }, await Ids(db.Rows.Where(x => x.Name == "x" && x.A == int.Parse("5"))));
    }

    [Fact]
    public async Task InstanceMethodCallOnCapturedObject()
    {
        await Seed(Mk(1, name: "Bob"), Mk(2, name: "Sara"));

        var name = "  Bob ";
        Assert.Equal(new[] { 1 }, await Ids(db.Rows.Where(x => x.Name == name.Trim())));
    }

    [Fact]
    public async Task DateTimeValues()
    {
        await Seed(
            Mk(1, ts: Now.AddDays(-10)),
            Mk(2, ts: Now.AddDays(1)),
            Mk(3, ts: DateTime.UtcNow.AddYears(5))
        );

        var cutoff = Now;
        Assert.Equal(new[] { 2, 3 }, await Ids(db.Rows.Where(x => x.Ts > cutoff)));
        Assert.Equal(new[] { 1 }, await Ids(db.Rows.Where(x => x.Ts < Now)));
        Assert.Equal(new[] { 3 }, await Ids(db.Rows.Where(x => x.Ts > DateTime.UtcNow)));
        Assert.Equal(new[] { 1 }, await Ids(db.Rows.Where(x => x.Ts < Now.AddDays(-5))));
    }

    [Fact]
    public async Task NewExpressionThatDoesNotDependOnRow()
    {
        await Seed(Mk(1, ts: Now), Mk(2, ts: new DateTime(2024, 6, 2, 12, 0, 0, DateTimeKind.Utc)));

        Assert.Equal(
            new[] { 2 },
            await Ids(
                db.Rows.Where(x => x.Ts == new DateTime(2024, 6, 2, 12, 0, 0, DateTimeKind.Utc))
            )
        );
    }

    [Fact]
    public async Task DoubleAndDecimalConstants()
    {
        await Seed(
            Mk(1, dbl: 1.5, dec: 2.25m),
            Mk(2, dbl: 2.5, dec: 3.75m),
            Mk(3, dbl: 1.25, dec: 1.5m)
        );

        Assert.Equal(new[] { 2 }, await Ids(db.Rows.Where(x => x.Dbl > 1.5)));
        Assert.Equal(new[] { 1 }, await Ids(db.Rows.Where(x => x.Dbl == 1.5)));
        Assert.Equal(new[] { 2 }, await Ids(db.Rows.Where(x => x.Dec > 2.25m)));
        Assert.Equal(new[] { 1 }, await Ids(db.Rows.Where(x => x.Dec == 2.25m)));
        Assert.Equal(new[] { 1, 3 }, await Ids(db.Rows.Where(x => x.Dbl < 2.0 && x.Dec < 2.5m)));
        Assert.Equal(new[] { 2, 3 }, await Ids(db.Rows.Where(x => x.Dbl * 2 != 3.0)));
    }

    [Fact]
    public async Task DoubleAndDecimalAreCultureIndependent()
    {
        await Seed(Mk(1, dbl: 1.5, dec: 2.25m), Mk(2, dbl: 2.5, dec: 3.75m));

        var original = CultureInfo.CurrentCulture;
        var originalUi = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("sv-SE");
            CultureInfo.CurrentUICulture = new CultureInfo("sv-SE");
            Assert.Equal("1,5", 1.5.ToString()); // sanity: the culture really uses a decimal comma

            var d = 1.5;
            var m = 2.25m;
            var q = db.Rows.Where(x => x.Dbl > 2.0 && x.Dec > 3.5m);
            Assert.Equal(new[] { 2 }, await Ids(q));
            Assert.Equal(new[] { 1 }, await Ids(db.Rows.Where(x => x.Dbl == d)));
            Assert.Equal(new[] { 1 }, await Ids(db.Rows.Where(x => x.Dec == m)));
            Assert.Equal(new[] { 1 }, await Ids(db.Rows.Where(x => x.Dbl * 2 == 3.0)));
            Assert.Equal(new[] { 1 }, await Ids(db.Rows.Where(x => x.Dbl > 1.0).Limit(1)));
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
            CultureInfo.CurrentUICulture = originalUi;
        }
    }

    [Fact]
    public async Task GuidEquality()
    {
        await Seed(Mk(1, uid: Guid1), Mk(2, uid: Guid2));

        var g = Guid2;
        Assert.Equal(new[] { 2 }, await Ids(db.Rows.Where(x => x.Uid == g)));
        Assert.Equal(new[] { 1 }, await Ids(db.Rows.Where(x => x.Uid == Guid1)));
    }

    // ---- unsupported ----

    [Fact]
    public void RowDependentMethodThrowsNotSupported()
    {
        var q = db.Rows.Where(x => x.Name.ToUpper() == "A");

        var ex = Assert.Throws<NotSupportedException>(() => q.RenderedSql);
        Assert.Contains("ToUpper", ex.Message);
    }

    [Fact]
    public void RowDependentCustomMethodThrowsNotSupported()
    {
        var q = db.Rows.Where(x => TimesTwo(x.A) == 4);

        Assert.Throws<NotSupportedException>(() => q.RenderedSql);
    }

    [Fact]
    public async Task RowDependentMethodInDeleteThrowsAndDoesNotDelete()
    {
        await Seed(Mk(1));

        await Assert.ThrowsAsync<NotSupportedException>(
            async () => await db.Rows.Delete().Where(x => x.Name.ToUpper() == "A")
        );
        Assert.Equal(new[] { 1 }, await Ids(db.Rows));
    }

    [Fact]
    public async Task ColumnComparedToColumn()
    {
        await Seed(Mk(1, a: 1, b: 1), Mk(2, a: 1, b: 2));

        Assert.Equal(new[] { 1 }, await Ids(db.Rows.Where(x => x.A == x.B)));
        Assert.Equal(new[] { 2 }, await Ids(db.Rows.Where(x => x.A != x.B)));
        Assert.Equal(new[] { 2 }, await Ids(db.Rows.Where(x => x.A < x.B)));
    }

    [Fact]
    public async Task ConstantOnLeftSide()
    {
        await Seed(Mk(1, a: 1), Mk(2, a: 5));

        Assert.Equal(new[] { 2 }, await Ids(db.Rows.Where(x => 3 < x.A)));
        Assert.Equal(new[] { 1 }, await Ids(db.Rows.Where(x => null == x.Nick && 1 == x.A)));
    }

    [Fact]
    public async Task WhereTrueConstantAndRowIndependentBool()
    {
        await Seed(Mk(1), Mk(2));

        var enabled = true;
        Assert.Equal(new[] { 1, 2 }, await Ids(db.Rows.Where(x => enabled)));
        var disabled = false;
        Assert.Empty(await Ids(db.Rows.Where(x => disabled || x.Id == 99)));
    }

    private class Filter
    {
        public int Wanted { get; set; }
        public string Name { get; set; } = "";
        public int[] Ids { get; set; } = [];
    }

    private class Outer
    {
        public Filter Inner { get; set; } = new();
    }

    private class TestDbContext(DbOptions options) : DbContext(options)
    {
        public Table<Row> Rows { get; } = new(new TableOptions(options) { Name = "predicate_rows" });
    }

    private record Row(
        int Id,
        int TenantId,
        int A,
        int B,
        int C,
        string Name,
        string? Nick,
        bool Flag,
        int? Opt,
        double Dbl,
        decimal Dec,
        Guid Uid,
        DateTime Ts
    );

    [DbMappers]
    private partial class DbMappers;
}





