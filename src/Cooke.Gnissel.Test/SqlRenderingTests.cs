#region

using Cooke.Gnissel.Npgsql;
using Npgsql;

#endregion

namespace Cooke.Gnissel.Test;

/// <summary>SQL rendering without a database.</summary>
public partial class SqlRenderingTests : IClassFixture<ClassLifetime<SqlRenderingTests>>, IOneTimeSetup
{
    private static DbOptions _options = null!;

    static Task IOneTimeSetup.OneTimeSetUp()
    {
        var adapter = new NpgsqlDbAdapter(null!);
        _options = new DbOptions(adapter, new DbMappers(new SnakeCaseDbNameProvider()));
        return Task.CompletedTask;
    }

    private RenderedSql Render(Sql sql) => _options.RenderSql(sql);

    private static object?[] Values(RenderedSql rendered) =>
        rendered.Parameters.Select(x => x.Value).ToArray();

    [Fact]
    public void SqlWithoutParametersIsRenderedAsIs()
    {
        var rendered = Render($"SELECT 1");
        Assert.Equal("SELECT 1", rendered.CommandText);
        Assert.Empty(rendered.Parameters);
    }

    [Fact]
    public void ParametersAreNumberedFromOne()
    {
        var name = "Bob";
        var age = 25;
        var id = Guid.Empty;
        var rendered = Render($"SELECT * FROM users WHERE name = {name} AND age > {age} AND id <> {id}");

        Assert.Equal("SELECT * FROM users WHERE name = $1 AND age > $2 AND id <> $3", rendered.CommandText);
        Assert.Equal(new object[] { "Bob", 25, Guid.Empty }, Values(rendered));
    }

    [Fact]
    public void UnnestRendersOneArrayParameterPerColumn()
    {
        var rows = new[] { new UnnestRow(1, "a"), new UnnestRow(2, null) };
        var rendered = Render($"INSERT INTO t (id, name) SELECT * FROM {Sql.Unnest(rows)} WHERE rows.id > {0}");

        Assert.Equal(
            "INSERT INTO t (id, name) SELECT * FROM unnest($1, $2) AS \"rows\" (\"id\", \"display_name\") WHERE rows.id > $3",
            rendered.CommandText
        );
        Assert.Equal(new object?[] { new[] { 1, 2 }, new[] { "a", null }, 0 }, Values(rendered));
    }

    [Fact]
    public void UnnestTakesAnAlias()
    {
        var rendered = Render($"SELECT * FROM {Sql.Unnest(new[] { 1 }, "ids")}");
        Assert.Equal("SELECT * FROM unnest($1) AS \"ids\" (\"value\")", rendered.CommandText);
    }

    [Fact]
    public void ManyParametersAreNumberedPastNine()
    {
        var rendered = Render($"VALUES ({1},{2},{3},{4},{5},{6},{7},{8},{9},{10},{11},{12})");
        Assert.Equal("VALUES ($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12)", rendered.CommandText);
        Assert.Equal(Enumerable.Range(1, 12).Cast<object>().ToArray(), Values(rendered));
    }

    [Fact]
    public void SameValueUsedTwiceBecomesTwoParameters()
    {
        var x = 5;
        var rendered = Render($"SELECT {x}, {x}");
        Assert.Equal("SELECT $1, $2", rendered.CommandText);
        Assert.Equal(2, rendered.Parameters.Length);
    }

    [Fact]
    public void NullParameterIsRendered()
    {
        string? value = null;
        var rendered = Render($"SELECT {value}");
        Assert.Equal("SELECT $1", rendered.CommandText);
        Assert.Single(rendered.Parameters);
    }

    [Fact]
    public void IdentifiersAreAlwaysQuoted()
    {
        var rendered = Render($"SELECT {Sql.Id("name")} FROM {Sql.Id("users")}");
        Assert.Equal("SELECT \"name\" FROM \"users\"", rendered.CommandText);
        Assert.Empty(rendered.Parameters);
    }

    [Fact]
    public void IdentifierWithEmbeddedDoubleQuoteIsEscaped()
    {
        var rendered = Render($"SELECT 1 FROM {Sql.Id("we\"ird")}");
        Assert.Equal("SELECT 1 FROM \"we\"\"ird\"", rendered.CommandText);

        rendered = Render($"SELECT 1 FROM {Sql.Id("\"; DROP TABLE users; --")}");
        Assert.Equal("SELECT 1 FROM \"\"\"; DROP TABLE users; --\"", rendered.CommandText);
    }

    [Fact]
    public void UpperCaseAndReservedWordIdentifiersArePreserved()
    {
        Assert.Equal("\"UserName\"", Render($"{Sql.Id("UserName")}").CommandText);
        Assert.Equal("SELECT * FROM \"user\"", Render($"SELECT * FROM {Sql.Id("user")}").CommandText);
        Assert.Equal("\"order\"", Render($"{Sql.Id("order")}").CommandText);
        Assert.Equal("\"with space\"", Render($"{Sql.Id("with space")}").CommandText);
    }

    [Fact]
    public void IdentifierWithNullCharacterThrows()
    {
        Assert.Throws<ArgumentException>(() => Render($"{Sql.Id("a\0b")}"));
    }

    [Fact]
    public void IdentifiersDoNotConsumeParameterNumbers()
    {
        var rendered = Render($"SELECT {1} FROM {Sql.Id("t")} WHERE {Sql.Id("c")} = {2}");
        Assert.Equal("SELECT $1 FROM \"t\" WHERE \"c\" = $2", rendered.CommandText);
    }

    [Fact]
    public void InjectedTextIsNotQuotedOrParameterized()
    {
        var rendered = Render($"SELECT {Sql.Inject("1 + 1")}, {5}, {Sql.Inject("now()")}, {6}");
        Assert.Equal("SELECT 1 + 1, $1, now(), $2", rendered.CommandText);
        Assert.Equal(new object[] { 5, 6 }, Values(rendered));
    }

    [Fact]
    public void NestedSqlIsComposedAndParametersAreRenumbered()
    {
        Sql inner = $"age > {18} AND name = {"Bob"}";
        var rendered = Render($"SELECT * FROM users WHERE id = {1} AND {inner} AND city = {"Oslo"}");

        Assert.Equal("SELECT * FROM users WHERE id = $1 AND age > $2 AND name = $3 AND city = $4", rendered.CommandText);
        Assert.Equal(new object[] { 1, 18, "Bob", "Oslo" }, Values(rendered));
    }

    [Fact]
    public void DeeplyNestedSqlIsComposed()
    {
        Sql leaf = $"c = {3}";
        Sql middle = $"b = {2} AND {leaf}";
        var rendered = Render($"SELECT {0} WHERE a = {1} AND {middle} AND d = {4}");

        Assert.Equal("SELECT $1 WHERE a = $2 AND b = $3 AND c = $4 AND d = $5", rendered.CommandText);
        Assert.Equal(new object[] { 0, 1, 2, 3, 4 }, Values(rendered));
    }

    [Fact]
    public void AndAndOrParenthesizeConditionsAndSkipEmptyOnes()
    {
        List<Sql> filters = [$"name = {"Bob"} OR admin", $"", $" "];
        Sql? missing = null;
        filters.Add(Sql.Or($"a = {1}", missing, $"b = {2}"));

        var rendered = Render($"SELECT 1 WHERE {Sql.And(filters)} AND c = {3}");

        Assert.Equal(
            "SELECT 1 WHERE (name = $1 OR admin) AND ((a = $2) OR (b = $3)) AND c = $4",
            rendered.CommandText
        );
        Assert.Equal(new object[] { "Bob", 1, 2, 3 }, Values(rendered));
    }

    [Fact]
    public void AndWithoutConditionsIsTrueAndOrIsFalse()
    {
        Assert.Equal("WHERE TRUE", Render($"WHERE {Sql.And()}").CommandText);
        Assert.Equal("WHERE TRUE", Render($"WHERE {Sql.And(null, Sql.Empty)}").CommandText);
        Assert.Equal("WHERE FALSE", Render($"WHERE {Sql.Or(new List<Sql>())}").CommandText);
    }

    [Fact]
    public void JoinSeparatesPartsAndSkipsEmptyOnes()
    {
        var rendered = Render(
            $"UPDATE t SET {Sql.Join(", ", $"a = {1}", null, Sql.Empty, $"{Sql.Id("b")} = {"x"}")} WHERE id = {2}"
        );

        Assert.Equal("UPDATE t SET a = $1, \"b\" = $2 WHERE id = $3", rendered.CommandText);
        Assert.Equal(new object[] { 1, "x", 2 }, Values(rendered));
        Assert.Equal("SELECT ", Render($"SELECT {Sql.Join(", ")}").CommandText);
    }

    [Fact]
    public void NullAndEmptySqlAddNothing()
    {
        Sql? missing = null;
        var limit = 5;
        var on = false;

        Assert.Equal("SELECT 1 ", Render($"SELECT 1 {missing}").CommandText);
        Assert.Equal(
            "SELECT 1 ",
            Render($"SELECT 1 {(on ? $"LIMIT {limit}" : Sql.Empty)}").CommandText
        );
    }

    [Fact]
    public void EmptyIsNotShared()
    {
        Sql.Empty.AppendLiteral("x");
        Assert.Empty(Sql.Empty.Fragments);
    }

    [Fact]
    public void SameNestedSqlCanBeUsedTwice()
    {
        Sql condition = $"x = {7}";
        var rendered = Render($"SELECT 1 WHERE {condition} OR {condition}");

        Assert.Equal("SELECT 1 WHERE x = $1 OR x = $2", rendered.CommandText);
        Assert.Equal(new object[] { 7, 7 }, Values(rendered));
    }

    [Fact]
    public void NestedSqlKeepsIdentifiersAndInjectedText()
    {
        Sql inner = $"{Sql.Id("Col")} = {1} {Sql.Inject("--")}";
        var rendered = Render($"SELECT * FROM t WHERE {inner}");
        Assert.Equal("SELECT * FROM t WHERE \"Col\" = $1 --", rendered.CommandText);
    }

    [Fact]
    public void StringWithSingleQuoteStaysAParameter()
    {
        var name = "O'Brien'; DROP TABLE users; --";
        var rendered = Render($"SELECT * FROM users WHERE name = {name}");

        Assert.Equal("SELECT * FROM users WHERE name = $1", rendered.CommandText);
        Assert.DoesNotContain("Brien", rendered.CommandText);
        Assert.Equal(new object[] { name }, Values(rendered));
    }

    [Fact]
    public void FormatSetsParameterDataTypeName()
    {
        var json = """{"a": 1}""";
        var rendered = Render($"INSERT INTO t (data) VALUES ({json:jsonb})");

        Assert.Equal("INSERT INTO t (data) VALUES ($1)", rendered.CommandText);
        var parameter = (NpgsqlParameter)rendered.Parameters.Single();
        Assert.Equal("jsonb", parameter.DataTypeName);
        Assert.Equal(json, parameter.Value);
    }

    [Fact]
    public void FormatOnlyAffectsItsOwnParameter()
    {
        var json = "{}";
        var rendered = Render($"SELECT {1}, {json:jsonb}, {2}");

        var parameters = rendered.Parameters.Cast<NpgsqlParameter>().ToArray();
        Assert.Equal(3, parameters.Length);
        Assert.NotEqual("jsonb", parameters[0].DataTypeName);
        Assert.Equal("jsonb", parameters[1].DataTypeName);
        Assert.NotEqual("jsonb", parameters[2].DataTypeName);
    }

    [Fact]
    public void ParametersWithoutFormatHaveNoExplicitDataTypeName()
    {
        var rendered = Render($"SELECT {"x"}");
        Assert.NotEqual("jsonb", ((NpgsqlParameter)rendered.Parameters[0]).DataTypeName);
    }

    // ---- session variables ----

    [Fact]
    public void RenderSessionVariablesIsNullWithoutVariables()
    {
        Assert.Null(_options.RenderSessionVariables());
        Assert.Null(_options.WithSessionVariables(() => []).RenderSessionVariables());
        Assert.Null(_options.WithSessionVariables(("a.b", "c")).WithoutSessionVariables().RenderSessionVariables());
    }

    [Fact]
    public void RenderSessionVariablesWithOneVariable()
    {
        var rendered = _options.WithSessionVariables(("app.tenant_id", "t1")).RenderSessionVariables();

        Assert.NotNull(rendered);
        Assert.Equal("SELECT set_config($1, $2, true)", rendered!.CommandText);
        Assert.Equal(new object[] { "app.tenant_id", "t1" }, Values(rendered));
    }

    [Fact]
    public void RenderSessionVariablesWithTwoVariables()
    {
        var rendered = _options
            .WithSessionVariables(("app.tenant_id", "t1"), ("app.user_id", "u1"))
            .RenderSessionVariables();

        Assert.Equal("SELECT set_config($1, $2, true), set_config($3, $4, true)", rendered!.CommandText);
        Assert.Equal(new object[] { "app.tenant_id", "t1", "app.user_id", "u1" }, Values(rendered));
    }

    [Fact]
    public void SessionVariableValuesAreNeverInlined()
    {
        var rendered = _options.WithSessionVariables(("app.x", "'; DROP TABLE t; --")).RenderSessionVariables();
        Assert.DoesNotContain("DROP", rendered!.CommandText);
        Assert.Equal("'; DROP TABLE t; --", rendered.Parameters[1].Value);
    }

    [Fact]
    public void RenderSessionVariablesCallsProviderEachTime()
    {
        var calls = 0;
        var options = _options.WithSessionVariables(() => [new SessionVariable("a.b", (++calls).ToString())]);

        Assert.Equal("1", options.RenderSessionVariables()!.Parameters[1].Value);
        Assert.Equal("2", options.RenderSessionVariables()!.Parameters[1].Value);
    }

    [Fact]
    public void RenderedSessionVariablesDoNotShareParameterInstances()
    {
        var options = _options.WithSessionVariables(("a.b", "c"));
        var first = options.RenderSessionVariables()!;
        var second = options.RenderSessionVariables()!;
        Assert.NotSame(second.Parameters[0], first.Parameters[0]);
    }

    [Fact]
    public void SessionVariablesDoNotAffectRenderedStatement()
    {
        var options = _options.WithSessionVariables(("a.b", "c"));
        var rendered = options.RenderSql($"SELECT {1}");
        Assert.Equal("SELECT $1", rendered.CommandText);
    }

    [DbMappers]
    private partial class DbMappers;

    private record UnnestRow(int Id, string? DisplayName);
}
