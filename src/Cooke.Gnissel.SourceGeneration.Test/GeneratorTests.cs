using System.Collections.Immutable;
using Cooke.Gnissel;
using Cooke.Gnissel.Npgsql;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Cooke.Gnissel.SourceGeneration.Test;

public partial class GeneratorTests
{
    private const string Prelude = """
        using System;
        using Cooke.Gnissel;
        using Cooke.Gnissel.Queries;

        """;

    [Fact]
    public void GeneratesReadersForQueriedTypesAndWritersForParameterTypes()
    {
        var result = Run(
            Prelude
                + """
                public record UserId(int Value);
                public record User(UserId Id, string Name, int? Age);

                public static class Usage
                {
                    public static object Run(DbContext db, UserId id) =>
                        db.Query<User>($"SELECT * FROM users WHERE id = {id}");
                }

                [DbMappers]
                public partial class Mappers;
                """
        );

        AssertNoErrors(result);
        Assert.Contains(result.HintNames, x => x.Contains("ReadMappers.User."));
        Assert.Contains(result.HintNames, x => x.Contains("WriteMappers.UserId"));
        Assert.DoesNotContain(result.HintNames, x => x.Contains("WriteMappers.User."));
    }

    [Fact]
    public void GeneratesWritersForCopyAndUnnestRowTypes()
    {
        var result = Run(
            Prelude
                + """
                using System.Collections.Generic;
                using Cooke.Gnissel.Npgsql;

                public record User(int Id, string Name);
                public record Event(long Id, string Kind);
                public record Tag(int Id, string Label);

                public static class Usage
                {
                    public static async void Run(DbContext db, List<User> users, IAsyncEnumerable<Event> events)
                    {
                        await db.Copy($"COPY users (id, name) FROM STDIN (FORMAT BINARY)", users);
                        await db.Copy($"COPY events (id, kind) FROM STDIN (FORMAT BINARY)", events);
                        await db.NonQuery($"INSERT INTO tags SELECT * FROM {Sql.Unnest(new List<Tag>())}");
                    }

                    // Not a Gnissel method: no writer
                    public static void Copy<T>(string sql, T value) { }

                    public static void Other() => Copy("x", new Uri("https://example.com"));
                }

                [DbMappers]
                public partial class Mappers;
                """
        );

        AssertNoErrors(result);
        Assert.Contains(result.HintNames, x => x.Contains("WriteMappers.User."));
        Assert.Contains(result.HintNames, x => x.Contains("WriteMappers.Event."));
        Assert.Contains(result.HintNames, x => x.Contains("WriteMappers.Tag."));
        Assert.DoesNotContain(result.HintNames, x => x.Contains("WriteMappers.Uri"));
    }

    [Theory]
    [InlineData("Sql f = $\"x = {value}\";")]
    [InlineData("Sql? f = null; f = $\"x = {value}\";")]
    [InlineData("var f = (Sql)$\"x = {value}\";")]
    [InlineData("var f = on ? $\"x = {value}\" : Sql.Empty;")]
    [InlineData("Sql f = on switch { true => $\"x = {value}\", _ => $\"\" };")]
    [InlineData("var f = new List<Sql>(); f.Add($\"x = {value}\");")]
    [InlineData("List<Sql> f = [$\"x = {value}\"];")]
    [InlineData("Sql[] f = { $\"x = {value}\" };")]
    [InlineData("var f = Sql.And($\"x = {value}\", $\"TRUE\");")]
    [InlineData("db.NonQuery($\"DELETE FROM t WHERE {Sql.Or($\"x = {value}\")}\");")]
    [InlineData("db.NonQuery($\"DELETE FROM t {(on ? $\"WHERE x = {value}\" : Sql.Empty)}\");")]
    [InlineData("db.NonQuery(on ? $\"DELETE FROM t WHERE x = {value}\" : Sql.Empty);")]
    [InlineData("Sql F() => $\"x = {value}\";")]
    [InlineData("Sql F() { return $\"x = {value}\"; }")]
    [InlineData("Func<Sql> f = () => $\"x = {value}\";")]
    public void GeneratesWritersForParametersOfSqlFragments(string statement)
    {
        var result = Run(FragmentSource(statement));

        AssertNoErrors(result);
        Assert.Contains(result.HintNames, x => x.Contains("WriteMappers.Money"));
        Assert.DoesNotContain(result.HintNames, x => x.Contains("WriteMappers.Sql"));
    }

    [Theory]
    [InlineData("var f = $\"x = {value}\";")]
    [InlineData("string f = $\"x = {value}\";")]
    [InlineData("Console.WriteLine($\"x = {value}\");")]
    [InlineData("FormattableString f = $\"x = {value}\";")]
    [InlineData("throw new Exception($\"x = {value}\");")]
    public void GeneratesNoWritersForOrdinaryInterpolatedStrings(string statement)
    {
        var result = Run(FragmentSource(statement));

        AssertNoErrors(result);
        Assert.DoesNotContain(result.HintNames, x => x.Contains("WriteMappers.Money"));
    }

    private static string FragmentSource(string statement) =>
        Prelude
        + $$"""
            using System.Collections.Generic;

            public record Money(decimal Value);

            public static class Usage
            {
                public static void Run(DbContext db, Money value, bool on)
                {
                    {{statement}}
                }
            }

            [DbMappers]
            public partial class Mappers;
            """;

    [Fact]
    public void GeneratesReadersForQueryCallTypes()
    {
        var result = Run(
            Prelude
                + """
                public record User(int Id, string Name);
                public record Device(string Name, string? Model);

                public static class Usage
                {
                    public static void Run(DbContext db)
                    {
                        db.Query<User>($"SELECT * FROM users");
                        db.Query<(User, Device?)>($"SELECT * FROM users");
                        db.QuerySingle<int>($"SELECT count(*) FROM users");
                    }
                }

                [DbMappers]
                public partial class Mappers;
                """
        );

        AssertNoErrors(result);
        Assert.Contains(result.HintNames, x => x.Contains("ReadMappers.User."));
        Assert.Contains(result.HintNames, x => x.Contains("ReadMappers.UserDevice"));
        Assert.Contains(result.HintNames, x => x.Contains("ReadMappers.Int32"));
    }

    [Fact]
    public void GeneratesMappersForCallsWithoutReceiverInDerivedContext()
    {
        var result = Run(
            Prelude
                + """
                public record User(int Id, string Name);
                public record UserId(int Value);
                public record Tag(string Value);

                public class AppDbContext(DbOptions options) : DbContext(options)
                {
                    public object Count() => QuerySingle<int>($"SELECT count(*) FROM users");

                    public object Get(UserId id) => Query<User>($"SELECT * FROM users WHERE id = {id}");

                    public object Tagged(Tag tag) => NonQuery($"DELETE FROM users WHERE tag = {tag}");

                    public static object? Find(AppDbContext? db) =>
                        db?.QuerySingleOrDefault<long>($"SELECT 1");
                }

                [DbMappers]
                public partial class Mappers;
                """
        );

        AssertNoErrors(result);
        Assert.Contains(result.HintNames, x => x.Contains("ReadMappers.Int32"));
        Assert.Contains(result.HintNames, x => x.Contains("ReadMappers.User."));
        Assert.Contains(result.HintNames, x => x.Contains("ReadMappers.Int64"));
        Assert.Contains(result.HintNames, x => x.Contains("WriteMappers.UserId"));
        Assert.Contains(result.HintNames, x => x.Contains("WriteMappers.Tag"));
    }

    [Fact]
    public void GeneratesReaderForDbMapAttributeType()
    {
        var result = Run(
            Prelude
                + """
                [DbMappers]
                [DbMap(typeof(TimeSpan))]
                public partial class Mappers;
                """
        );

        AssertNoErrors(result);
        Assert.Contains(result.HintNames, x => x.Contains("ReadMappers.TimeSpan"));
    }

    [Theory]
    [InlineData("MappingTechnique.AsString", "value?.ToString()")]
    [InlineData("MappingTechnique.AsInteger", "(int?)value")]
    public void NullableEnumWriterWritesNull(string technique, string expected)
    {
        var result = Run(
            Prelude
                + $$"""
                public enum Role { Admin, User }

                public record Account(int Id, Role Role, Role? PreviousRole);

                public static class Usage
                {
                    public static void Run(DbContext db, Role role, Role? previous)
                    {
                        db.Query<Account>($"SELECT * FROM accounts WHERE role = {role} OR previous_role = {previous}");
                    }
                }

                [DbMappers(EnumMappingTechnique = {{technique}})]
                public partial class Mappers;
                """
        );

        AssertNoErrors(result);
        var roleWriter = result.Sources.Single(x => x.HintName.Contains("WriteMappers.Role"));
        Assert.Contains(expected, roleWriter.Text);
    }

    [Fact]
    public void NullableEnumColumnWithDefaultMappingCompiles()
    {
        var result = Run(
            Prelude
                + """
                public enum Role { Admin, User }

                public record Account(int Id, Role Role, Role? PreviousRole);

                public static class Usage
                {
                    public static void Run(DbContext db, Role role, Role? previous)
                    {
                        db.Query<Account>($"SELECT * FROM accounts WHERE role = {role} OR previous_role = {previous}");
                    }
                }

                [DbMappers]
                public partial class Mappers;
                """
        );

        AssertNoErrors(result);
    }

    [Theory]
    [InlineData("AsIs")]
    [InlineData("AsString")]
    [InlineData("AsInteger")]
    public void EnumWithDbMapUsedDirectlyAndAsNullableMemberCompiles(string technique)
    {
        var result = Run(
            Prelude
                + $$"""
                [DbMap(Technique = MappingTechnique.{{technique}})]
                public enum Role { Admin, User }

                public record Account(int Id, Role? Role);

                public static class Usage
                {
                    public static void Run(DbContext db)
                    {
                        db.Query<Role>($"SELECT role FROM accounts");
                        db.Query<Account>($"SELECT * FROM accounts");
                    }
                }

                [DbMappers]
                public partial class Mappers;
                """
        );

        AssertNoErrors(result);
    }

    [Fact]
    public void ArrayParameterCompiles()
    {
        var result = Run(
            Prelude
                + """
                public static class Usage
                {
                    public static void Run(DbContext db, int[] ids, string[] names)
                    {
                        db.Query<int>($"SELECT id FROM users WHERE id = ANY({ids}) OR name = ANY({names})");
                    }
                }

                [DbMappers]
                public partial class Mappers;
                """
        );

        AssertNoErrors(result);
        Assert.Contains(result.HintNames, x => x.Contains("WriteMappers.Int32Array"));
    }

    [Theory]
    [InlineData("AsIs")]
    [InlineData("AsString")]
    [InlineData("AsInteger")]
    public void NullableNestedEnumAndStructColumnsCompile(string technique)
    {
        var result = Run(
            Prelude
                + $$"""
                public class Outer
                {
                    public enum Mood { Happy, Sad }
                    public record struct Point(int X, int Y);
                    public record Row(int Id, Mood Current, Mood? Previous, Point? Position);
                }

                public static class Usage
                {
                    public static void Run(DbContext db, Outer.Mood? mood, Outer.Point? point)
                    {
                        db.Query<Outer.Row>($"SELECT * FROM rows WHERE previous = {mood} OR position = {point}");
                    }
                }

                [DbMappers(EnumMappingTechnique = MappingTechnique.{{technique}})]
                public partial class Mappers;
                """
        );

        AssertNoErrors(result);
    }

    [Fact]
    public void GeneratesNothingWithoutMappersClass()
    {
        var result = Run(Prelude + "public record User(int Id);");

        AssertNoErrors(result);
        Assert.Empty(result.Sources);
    }

    [Fact]
    public void OutputIsDeterministic()
    {
        const string source =
            Prelude
            + """
                public record User(int Id, string Name);
                public record Device(string Name);

                public class AppDbContext(DbOptions options) : DbContext(options)
                {
                    public Query<User> Users => Query<User>($"SELECT * FROM t");
                    public Query<Device> Devices => Query<Device>($"SELECT * FROM t");
                }

                [DbMappers]
                public partial class Mappers;
                """;

        var first = Run(source);
        var second = Run(source);

        Assert.Equal(first.Sources.Select(x => x.HintName), second.Sources.Select(x => x.HintName));
        Assert.Equal(first.Sources.Select(x => x.Text), second.Sources.Select(x => x.Text));
    }

    private static void AssertNoErrors(RunResult result)
    {
        // A crashing generator is reported as warning CS8785
        Assert.Empty(result.GeneratorDiagnostics.Where(x => x.Severity >= DiagnosticSeverity.Warning));
        Assert.Empty(result.CompilationDiagnostics.Where(x => x.Severity == DiagnosticSeverity.Error));
    }

    private static RunResult Run(string source)
    {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest);
        var compilation = CreateCompilation(source, parseOptions);

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new Generator().AsSourceGenerator()],
            parseOptions: parseOptions
        );
        driver = driver.RunGeneratorsAndUpdateCompilation(
            compilation,
            out var outputCompilation,
            out var generatorDiagnostics
        );

        var sources = driver
            .GetRunResult()
            .Results.SelectMany(x => x.GeneratedSources)
            .Select(x => new GeneratedFile(x.HintName, x.SourceText.ToString()))
            .ToImmutableArray();

        return new RunResult(sources, generatorDiagnostics, outputCompilation.GetDiagnostics());
    }

    private static CSharpCompilation CreateCompilation(
        string source,
        CSharpParseOptions parseOptions
    ) =>
        CSharpCompilation.Create(
            "GeneratorTestAssembly",
            [CSharpSyntaxTree.ParseText(source, parseOptions, path: "Test.cs")],
            References.Value,
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: NullableContextOptions.Enable
            )
        );

    private static readonly Lazy<ImmutableArray<MetadataReference>> References = new(() =>
    {
        var paths = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Append(typeof(DbContext).Assembly.Location)
            .Append(typeof(NpgsqlDbAdapter).Assembly.Location)
            .Distinct(StringComparer.OrdinalIgnoreCase);
        return [.. paths.Select(x => (MetadataReference)MetadataReference.CreateFromFile(x))];
    });

    private sealed record GeneratedFile(string HintName, string Text);

    private sealed record RunResult(
        ImmutableArray<GeneratedFile> Sources,
        ImmutableArray<Diagnostic> GeneratorDiagnostics,
        ImmutableArray<Diagnostic> CompilationDiagnostics
    )
    {
        public IEnumerable<string> HintNames => Sources.Select(x => x.HintName);
    }
}
