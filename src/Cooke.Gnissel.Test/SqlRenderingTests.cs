#region

using Cooke.Gnissel.Npgsql;
using Npgsql;

#endregion

namespace Cooke.Gnissel.Test;

/// <summary>SQL rendering without a database.</summary>
public partial class SqlRenderingTests
{
    private DbOptions _options = null!;

    [OneTimeSetUp]
    public void Setup()
    {
        var adapter = new NpgsqlDbAdapter(null!);
        _options = new DbOptions(adapter, new DbMappers(new SnakeCaseDbNameProvider()));
    }

    private RenderedSql Render(Sql sql) => _options.RenderSql(sql);

    private static object?[] Values(RenderedSql rendered) =>
        rendered.Parameters.Select(x => x.Value).ToArray();

    [Test]
    public void SqlWithoutParametersIsRenderedAsIs()
    {
        var rendered = Render($"SELECT 1");
        Assert.That(rendered.CommandText, Is.EqualTo("SELECT 1"));
        Assert.That(rendered.Parameters, Is.Empty);
    }

    [Test]
    public void ParametersAreNumberedFromOne()
    {
        var name = "Bob";
        var age = 25;
        var id = Guid.Empty;
        var rendered = Render($"SELECT * FROM users WHERE name = {name} AND age > {age} AND id <> {id}");

        Assert.That(
            rendered.CommandText,
            Is.EqualTo("SELECT * FROM users WHERE name = $1 AND age > $2 AND id <> $3")
        );
        Assert.That(Values(rendered), Is.EqualTo(new object[] { "Bob", 25, Guid.Empty }));
    }

    [Test]
    public void ManyParametersAreNumberedPastNine()
    {
        var rendered = Render($"VALUES ({1},{2},{3},{4},{5},{6},{7},{8},{9},{10},{11},{12})");
        Assert.That(
            rendered.CommandText,
            Is.EqualTo("VALUES ($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12)")
        );
        Assert.That(Values(rendered), Is.EqualTo(Enumerable.Range(1, 12).Cast<object>().ToArray()));
    }

    [Test]
    public void SameValueUsedTwiceBecomesTwoParameters()
    {
        var x = 5;
        var rendered = Render($"SELECT {x}, {x}");
        Assert.That(rendered.CommandText, Is.EqualTo("SELECT $1, $2"));
        Assert.That(rendered.Parameters, Has.Length.EqualTo(2));
    }

    [Test]
    public void NullParameterIsRendered()
    {
        string? value = null;
        var rendered = Render($"SELECT {value}");
        Assert.That(rendered.CommandText, Is.EqualTo("SELECT $1"));
        Assert.That(rendered.Parameters, Has.Length.EqualTo(1));
    }

    [Test]
    public void IdentifiersAreAlwaysQuoted()
    {
        var rendered = Render($"SELECT {Sql.Id("name")} FROM {Sql.Id("users")}");
        Assert.That(rendered.CommandText, Is.EqualTo("SELECT \"name\" FROM \"users\""));
        Assert.That(rendered.Parameters, Is.Empty);
    }

    [Test]
    public void IdentifierWithEmbeddedDoubleQuoteIsEscaped()
    {
        var rendered = Render($"SELECT 1 FROM {Sql.Id("we\"ird")}");
        Assert.That(rendered.CommandText, Is.EqualTo("SELECT 1 FROM \"we\"\"ird\""));

        rendered = Render($"SELECT 1 FROM {Sql.Id("\"; DROP TABLE users; --")}");
        Assert.That(rendered.CommandText, Is.EqualTo("SELECT 1 FROM \"\"\"; DROP TABLE users; --\""));
    }

    [Test]
    public void UpperCaseAndReservedWordIdentifiersArePreserved()
    {
        Assert.That(Render($"{Sql.Id("UserName")}").CommandText, Is.EqualTo("\"UserName\""));
        Assert.That(Render($"SELECT * FROM {Sql.Id("user")}").CommandText, Is.EqualTo("SELECT * FROM \"user\""));
        Assert.That(Render($"{Sql.Id("order")}").CommandText, Is.EqualTo("\"order\""));
        Assert.That(Render($"{Sql.Id("with space")}").CommandText, Is.EqualTo("\"with space\""));
    }

    [Test]
    public void IdentifierWithNullCharacterThrows()
    {
        Assert.Throws<ArgumentException>(() => Render($"{Sql.Id("a\0b")}"));
    }

    [Test]
    public void IdentifiersDoNotConsumeParameterNumbers()
    {
        var rendered = Render($"SELECT {1} FROM {Sql.Id("t")} WHERE {Sql.Id("c")} = {2}");
        Assert.That(rendered.CommandText, Is.EqualTo("SELECT $1 FROM \"t\" WHERE \"c\" = $2"));
    }

    [Test]
    public void InjectedTextIsNotQuotedOrParameterized()
    {
        var rendered = Render($"SELECT {Sql.Inject("1 + 1")}, {5}, {Sql.Inject("now()")}, {6}");
        Assert.That(rendered.CommandText, Is.EqualTo("SELECT 1 + 1, $1, now(), $2"));
        Assert.That(Values(rendered), Is.EqualTo(new object[] { 5, 6 }));
    }

    [Test]
    public void NestedSqlIsComposedAndParametersAreRenumbered()
    {
        Sql inner = $"age > {18} AND name = {"Bob"}";
        var rendered = Render($"SELECT * FROM users WHERE id = {1} AND {inner} AND city = {"Oslo"}");

        Assert.That(
            rendered.CommandText,
            Is.EqualTo("SELECT * FROM users WHERE id = $1 AND age > $2 AND name = $3 AND city = $4")
        );
        Assert.That(Values(rendered), Is.EqualTo(new object[] { 1, 18, "Bob", "Oslo" }));
    }

    [Test]
    public void DeeplyNestedSqlIsComposed()
    {
        Sql leaf = $"c = {3}";
        Sql middle = $"b = {2} AND {leaf}";
        var rendered = Render($"SELECT {0} WHERE a = {1} AND {middle} AND d = {4}");

        Assert.That(rendered.CommandText, Is.EqualTo("SELECT $1 WHERE a = $2 AND b = $3 AND c = $4 AND d = $5"));
        Assert.That(Values(rendered), Is.EqualTo(new object[] { 0, 1, 2, 3, 4 }));
    }

    [Test]
    public void SameNestedSqlCanBeUsedTwice()
    {
        Sql condition = $"x = {7}";
        var rendered = Render($"SELECT 1 WHERE {condition} OR {condition}");

        Assert.That(rendered.CommandText, Is.EqualTo("SELECT 1 WHERE x = $1 OR x = $2"));
        Assert.That(Values(rendered), Is.EqualTo(new object[] { 7, 7 }));
    }

    [Test]
    public void NestedSqlKeepsIdentifiersAndInjectedText()
    {
        Sql inner = $"{Sql.Id("Col")} = {1} {Sql.Inject("--")}";
        var rendered = Render($"SELECT * FROM t WHERE {inner}");
        Assert.That(rendered.CommandText, Is.EqualTo("SELECT * FROM t WHERE \"Col\" = $1 --"));
    }

    [Test]
    public void StringWithSingleQuoteStaysAParameter()
    {
        var name = "O'Brien'; DROP TABLE users; --";
        var rendered = Render($"SELECT * FROM users WHERE name = {name}");

        Assert.That(rendered.CommandText, Is.EqualTo("SELECT * FROM users WHERE name = $1"));
        Assert.That(rendered.CommandText, Does.Not.Contain("Brien"));
        Assert.That(Values(rendered), Is.EqualTo(new object[] { name }));
    }

    [Test]
    public void FormatSetsParameterDataTypeName()
    {
        var json = """{"a": 1}""";
        var rendered = Render($"INSERT INTO t (data) VALUES ({json:jsonb})");

        Assert.That(rendered.CommandText, Is.EqualTo("INSERT INTO t (data) VALUES ($1)"));
        var parameter = (NpgsqlParameter)rendered.Parameters.Single();
        Assert.That(parameter.DataTypeName, Is.EqualTo("jsonb"));
        Assert.That(parameter.Value, Is.EqualTo(json));
    }

    [Test]
    public void FormatOnlyAffectsItsOwnParameter()
    {
        var json = "{}";
        var rendered = Render($"SELECT {1}, {json:jsonb}, {2}");

        var parameters = rendered.Parameters.Cast<NpgsqlParameter>().ToArray();
        Assert.That(parameters, Has.Length.EqualTo(3));
        Assert.That(parameters[0].DataTypeName, Is.Not.EqualTo("jsonb"));
        Assert.That(parameters[1].DataTypeName, Is.EqualTo("jsonb"));
        Assert.That(parameters[2].DataTypeName, Is.Not.EqualTo("jsonb"));
    }

    [Test]
    public void ParametersWithoutFormatHaveNoExplicitDataTypeName()
    {
        var rendered = Render($"SELECT {"x"}");
        Assert.That(((NpgsqlParameter)rendered.Parameters[0]).DataTypeName, Is.Not.EqualTo("jsonb"));
    }

    // ---- session variables ----

    [Test]
    public void RenderSessionVariablesIsNullWithoutVariables()
    {
        Assert.That(_options.RenderSessionVariables(), Is.Null);
        Assert.That(_options.WithSessionVariables(() => []).RenderSessionVariables(), Is.Null);
        Assert.That(
            _options.WithSessionVariables(("a.b", "c")).WithoutSessionVariables().RenderSessionVariables(),
            Is.Null
        );
    }

    [Test]
    public void RenderSessionVariablesWithOneVariable()
    {
        var rendered = _options.WithSessionVariables(("app.tenant_id", "t1")).RenderSessionVariables();

        Assert.That(rendered, Is.Not.Null);
        Assert.That(rendered!.CommandText, Is.EqualTo("SELECT set_config($1, $2, true)"));
        Assert.That(Values(rendered), Is.EqualTo(new object[] { "app.tenant_id", "t1" }));
    }

    [Test]
    public void RenderSessionVariablesWithTwoVariables()
    {
        var rendered = _options
            .WithSessionVariables(("app.tenant_id", "t1"), ("app.user_id", "u1"))
            .RenderSessionVariables();

        Assert.That(
            rendered!.CommandText,
            Is.EqualTo("SELECT set_config($1, $2, true), set_config($3, $4, true)")
        );
        Assert.That(Values(rendered), Is.EqualTo(new object[] { "app.tenant_id", "t1", "app.user_id", "u1" }));
    }

    [Test]
    public void SessionVariableValuesAreNeverInlined()
    {
        var rendered = _options.WithSessionVariables(("app.x", "'; DROP TABLE t; --")).RenderSessionVariables();
        Assert.That(rendered!.CommandText, Does.Not.Contain("DROP"));
        Assert.That(rendered.Parameters[1].Value, Is.EqualTo("'; DROP TABLE t; --"));
    }

    [Test]
    public void RenderSessionVariablesCallsProviderEachTime()
    {
        var calls = 0;
        var options = _options.WithSessionVariables(() => [new SessionVariable("a.b", (++calls).ToString())]);

        Assert.That(options.RenderSessionVariables()!.Parameters[1].Value, Is.EqualTo("1"));
        Assert.That(options.RenderSessionVariables()!.Parameters[1].Value, Is.EqualTo("2"));
    }

    [Test]
    public void RenderedSessionVariablesDoNotShareParameterInstances()
    {
        var options = _options.WithSessionVariables(("a.b", "c"));
        var first = options.RenderSessionVariables()!;
        var second = options.RenderSessionVariables()!;
        Assert.That(first.Parameters[0], Is.Not.SameAs(second.Parameters[0]));
    }

    [Test]
    public void SessionVariablesDoNotAffectRenderedStatement()
    {
        var options = _options.WithSessionVariables(("a.b", "c"));
        var rendered = options.RenderSql($"SELECT {1}");
        Assert.That(rendered.CommandText, Is.EqualTo("SELECT $1"));
    }

    [DbMappers]
    private partial class DbMappers;
}
