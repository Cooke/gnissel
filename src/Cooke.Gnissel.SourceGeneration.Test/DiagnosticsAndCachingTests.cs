using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Cooke.Gnissel.SourceGeneration.Test;

public partial class GeneratorTests
{
    [Fact]
    public void ReportsMappersClassThatIsNotPartial()
    {
        var result = Run(
            Prelude
                + """
                public record User(int Id);

                public class AppDbContext(DbOptions options) : DbContext(options)
                {
                    public Query<User> Users => Query<User>($"SELECT * FROM t");
                }

                [DbMappers]
                public class Mappers;
                """
        );

        var diagnostic = Assert.Single(result.GeneratorDiagnostics);
        Assert.Equal("GNISSEL001", diagnostic.Id);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Contains("partial", diagnostic.GetMessage());
        Assert.Equal("Test.cs", diagnostic.Location.GetLineSpan().Path);
        Assert.Empty(result.Sources);
    }

    [Fact]
    public void ReportsRecursiveTypeInsteadOfCrashing()
    {
        var result = Run(
            Prelude
                + """
                public record Node(int Id, Node? Parent);
                public record Wrapper(int Id, Inner Inner);
                public record Inner(string Name, Wrapper? Back);
                public record User(int Id);

                public static class Usage
                {
                    public static void Run(DbContext db)
                    {
                        db.Query<Node>($"SELECT 1");
                        db.Query<Wrapper>($"SELECT 1");
                        db.Query<User>($"SELECT 1");
                    }
                }

                [DbMappers]
                public partial class Mappers;
                """
        );

        Assert.All(result.GeneratorDiagnostics, x => Assert.Equal("GNISSEL002", x.Id));
        Assert.Contains(result.GeneratorDiagnostics, x => x.GetMessage().Contains("'Node'"));
        Assert.Contains(result.GeneratorDiagnostics, x => x.GetMessage().Contains("'Wrapper'"));
        // The other types are still mapped and the generated code compiles
        Assert.Contains(result.HintNames, x => x.Contains("ReadMappers.User."));
        Assert.Empty(result.CompilationDiagnostics.Where(x => x.Severity == DiagnosticSeverity.Error));
    }

    [Fact]
    public void ReportsTypesWithTheSameName()
    {
        var result = Run(
            Prelude
                + """
                namespace A { public record User(int Id); }
                namespace B { public record User(string Name); }

                public static class Usage
                {
                    public static void Run(DbContext db)
                    {
                        db.Query<A.User>($"SELECT 1");
                        db.Query<B.User>($"SELECT 'x'");
                    }
                }

                [DbMappers]
                public partial class Mappers;
                """
        );

        var diagnostic = Assert.Single(result.GeneratorDiagnostics);
        Assert.Equal("GNISSEL003", diagnostic.Id);
        Assert.Contains("A.User", diagnostic.GetMessage());
        Assert.Contains("B.User", diagnostic.GetMessage());
        Assert.Empty(result.CompilationDiagnostics.Where(x => x.Severity == DiagnosticSeverity.Error));
    }

    [Fact]
    public void ReportsAbstractRowType()
    {
        var result = Run(
            Prelude
                + """
                public abstract record Shape(int Id);

                public static class Usage
                {
                    public static void Run(DbContext db) => db.Query<Shape>($"SELECT 1");
                }

                [DbMappers]
                public partial class Mappers;
                """
        );

        var diagnostic = Assert.Single(result.GeneratorDiagnostics);
        Assert.Equal("GNISSEL004", diagnostic.Id);
        Assert.Contains("MappingTechnique.Custom", diagnostic.GetMessage());
    }

    [Fact]
    public void ReportsQueryOnTypeParameterAsInfo()
    {
        var result = Run(
            Prelude
                + """
                public static class Usage
                {
                    public static object Run<T>(DbContext db) => db.Query<T>($"SELECT 1");
                }

                [DbMappers]
                public partial class Mappers;
                """
        );

        var diagnostic = Assert.Single(result.GeneratorDiagnostics);
        Assert.Equal("GNISSEL005", diagnostic.Id);
        Assert.Equal(DiagnosticSeverity.Info, diagnostic.Severity);
        Assert.Empty(result.CompilationDiagnostics.Where(x => x.Severity == DiagnosticSeverity.Error));
    }

    [Fact]
    public void MappersClassesWithTheSameNameInDifferentNamespacesDoNotCollide()
    {
        var result = Run(
            Prelude
                + """
                public record User(int Id);

                public static class Usage
                {
                    public static void Run(DbContext db) => db.Query<User>($"SELECT 1");
                }

                namespace A { [DbMappers] public partial class Mappers; }
                namespace B { [DbMappers] public partial class Mappers; }
                """
        );

        AssertNoErrors(result);
        Assert.Contains(result.HintNames, x => x.StartsWith("A.Mappers."));
        Assert.Contains(result.HintNames, x => x.StartsWith("B.Mappers."));
    }

    [Fact]
    public void UnrelatedEditReusesGeneratedOutput()
    {
        const string source =
            Prelude
            + """
                public record User(int Id, string Name);

                public class AppDbContext(DbOptions options) : DbContext(options)
                {
                    public Query<User> Users => Query<User>($"SELECT * FROM t");
                }

                public static class Usage
                {
                    public static object Run(AppDbContext db) => db.Query<User>($"SELECT 1");
                }

                [DbMappers]
                public partial class Mappers;
                """;

        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest);
        var compilation = CreateCompilation(source, parseOptions);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new Generator().AsSourceGenerator()],
            parseOptions: parseOptions,
            driverOptions: new GeneratorDriverOptions(
                IncrementalGeneratorOutputKind.None,
                trackIncrementalGeneratorSteps: true
            )
        );
        driver = driver.RunGenerators(compilation);

        // An edit that does not affect any mapped type: a new method body in another file
        var edited = compilation.AddSyntaxTrees(
            CSharpSyntaxTree.ParseText(
                "public static class Other { public static int Add(int a, int b) => a + b; }",
                parseOptions
            )
        );
        driver = driver.RunGenerators(edited);
        var unrelated = driver.GetRunResult().Results.Single();

        AssertGenerationReused(unrelated);

        // Editing the file with the queries (a comment, a new unrelated statement) builds the same models,
        // so nothing is generated again
        var sameModels = edited.ReplaceSyntaxTree(
            edited.SyntaxTrees.First(),
            CSharpSyntaxTree.ParseText(
                source.Replace(
                    "public static object Run(AppDbContext db) => db.Query<User>($\"SELECT 1\");",
                    "// a comment\n    public static object Run(AppDbContext db) => db.Query<User>($\"SELECT 2\");\n    public static int Other() => 1;"
                ),
                parseOptions,
                path: "Test.cs"
            )
        );
        Assert.NotEqual(edited.SyntaxTrees.First().ToString(), sameModels.SyntaxTrees.First().ToString());
        driver = driver.RunGenerators(sameModels);
        AssertGenerationReused(driver.GetRunResult().Results.Single());
        edited = sameModels;

        // An edit that does affect a mapped type regenerates
        var changed = edited.ReplaceSyntaxTree(
            edited.SyntaxTrees.First(),
            CSharpSyntaxTree.ParseText(
                source.Replace("record User(int Id, string Name)", "record User(int Id, string Name, int Age)"),
                parseOptions,
                path: "Test.cs"
            )
        );
        driver = driver.RunGenerators(changed);
        var relevant = driver.GetRunResult().Results.Single();
        Assert.Contains(
            relevant.TrackedSteps[Generator.GenerationStepName].SelectMany(step => step.Outputs),
            output => output.Reason == IncrementalStepRunReason.Modified
        );
        Assert.Contains(relevant.GeneratedSources, x => x.SourceText.ToString().Contains("Age"));
    }

    [Fact]
    public async Task AnalyzerReportsStatementsThatAreNeverExecuted()
    {
        var diagnostics = await Analyze(
            Prelude
                + """
                using System.Threading.Tasks;
                using System.Linq;

                public record User(int Id);

                public class AppDbContext(DbOptions options) : DbContext(options)
                {
                    public Query<User> Users => Query<User>($"SELECT * FROM t");
                }

                public static class Usage
                {
                    public static async Task Run(AppDbContext db)
                    {
                        db.NonQuery($"DELETE FROM users");               // line 18: reported
                        db.QuerySingleOrDefault<User>($"SELECT 1");      // line 19: reported
                        db.Query<User>($"SELECT 1");                     // line 20: reported
                        db.QuerySingle<int>($"SELECT 1");                // line 21: reported

                        await db.NonQuery($"DELETE FROM users");
                        await db.QuerySingleOrDefault<User>($"SELECT 1");
                        var later = db.NonQuery($"DELETE FROM users");
                        _ = db.NonQuery($"DELETE FROM users");
                        await db.Batch(later, db.NonQuery($"SELECT 1"));
                        await db.NonQuery($"DELETE FROM users").ExecuteAsync();
                    }

                    public static INonQuery Create(AppDbContext db) => db.NonQuery($"SELECT 1");
                }

                [DbMappers]
                public partial class Mappers;
                """
        );

        Assert.All(diagnostics, x => Assert.Equal("GNISSEL100", x.Id));
        Assert.All(diagnostics, x => Assert.Equal(DiagnosticSeverity.Warning, x.Severity));
        Assert.Equal(
            [18, 19, 20, 21],
            diagnostics.Select(x => x.Location.GetLineSpan().StartLinePosition.Line + 1).Order()
        );
    }

    [Fact]
    public async Task AnalyzerReportsSqlTextThatBecomesAParameter()
    {
        const string source =
            Prelude
            + """
                using System.Collections.Generic;

                public static class Usage
                {
                    public static void Run(DbContext db, string name, string? term, int n, bool on)
                    {
                        var filter = $"name = {name}";
                        Sql sqlFilter = $"name = {name}";
                        var pattern = $"%{term}%";
                        object[] queries =
                        [
                            db.Query<int>($"SELECT 1 {(on ? $"AND name = {name}" : $"")}"), // reported
                            db.Query<int>($"SELECT 1 WHERE {filter}"), // reported
                            db.Query<int>($"SELECT 1 ORDER BY id {(on ? "DESC" : "ASC")}"), // reported
                            db.Query<int>($"SELECT 1 {(on ? "WHERE active" : null)}"), // reported
                            db.Query<int>($"SELECT 1 {n switch { 1 => $"LIMIT {n}", _ => "" }}"), // reported
                            Sql.And($"x = {(on ? $"(id = {n})" : "")}"), // reported

                            db.Query<int>($"SELECT 1 WHERE {sqlFilter}"),
                            db.Query<int>($"SELECT 1 {(on ? $"AND name = {name}" : Sql.Empty)}"),
                            db.Query<int>($"SELECT 1 {(on ? (Sql)$"AND name = {name}" : null)}"),
                            db.Query<int>($"SELECT 1 WHERE {Sql.And($"name = {name}", $"id = {n}")}"),
                            db.Query<int>($"SELECT 1 WHERE name LIKE {pattern} OR name LIKE {$"{term}%"}"),
                            db.Query<int>($"SELECT 1 WHERE name = {(on ? "from here" : $"and {name}")}"),
                            db.Query<int>($"SELECT 1 WHERE note = {$"count={n}"}"),
                            $"SELECT 1 {(on ? $"AND name = {name}" : $"")}",
                        ];
                    }
                }

                [DbMappers]
                public partial class Mappers;
                """;
        var diagnostics = await Analyze(source);

        Assert.All(diagnostics, x => Assert.Equal("GNISSEL101", x.Id));
        Assert.All(diagnostics, x => Assert.Equal(DiagnosticSeverity.Warning, x.Severity));
        var expected = source
            .Split('\n')
            .Select((text, index) => (text, line: index + 1))
            .Where(x => x.text.Contains("// reported"))
            .Select(x => x.line);
        Assert.Equal(
            expected,
            diagnostics.Select(x => x.Location.GetLineSpan().StartLinePosition.Line + 1).Order()
        );
    }

    private static void AssertGenerationReused(GeneratorRunResult result)
    {
        var generationOutputs = result
            .TrackedSteps[Generator.GenerationStepName]
            .SelectMany(step => step.Outputs)
            .ToArray();
        Assert.NotEmpty(generationOutputs);
        var summary = string.Join(
            "; ",
            result.TrackedSteps.Select(x =>
                x.Key + "=" + string.Join(",", x.Value.SelectMany(s => s.Outputs).Select(o => o.Reason).Distinct())
            )
        );
        Assert.True(generationOutputs.All(o => o.Reason == IncrementalStepRunReason.Cached), summary);
        // Cached: the step did not run at all because its inputs (the models) were unchanged
        Assert.All(
            generationOutputs,
            output => Assert.Equal(IncrementalStepRunReason.Cached, output.Reason)
        );
        Assert.All(
            result.TrackedOutputSteps.SelectMany(x => x.Value).SelectMany(step => step.Outputs),
            output => Assert.Equal(IncrementalStepRunReason.Cached, output.Reason)
        );
    }

    private static async Task<ImmutableArray<Diagnostic>> Analyze(string source)
    {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new Generator().AsSourceGenerator()],
            parseOptions: parseOptions
        );
        driver.RunGeneratorsAndUpdateCompilation(
            CreateCompilation(source, parseOptions),
            out var compilation,
            out _
        );
        Assert.Empty(compilation.GetDiagnostics().Where(x => x.Severity == DiagnosticSeverity.Error));

        return await compilation
            .WithAnalyzers([new QueryNotExecutedAnalyzer(), new SqlTextAsParameterAnalyzer()])
            .GetAnalyzerDiagnosticsAsync();
    }
}
