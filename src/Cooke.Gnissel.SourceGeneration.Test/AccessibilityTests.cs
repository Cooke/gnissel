using Microsoft.CodeAnalysis;

namespace Cooke.Gnissel.SourceGeneration.Test;

public partial class GeneratorTests
{
    [Theory]
    [InlineData("internal record Row(int Id);", "Row", "public")]
    [InlineData("internal record Row(int Id);", "Row", "internal")]
    [InlineData("internal record Row(int Id);", "(Row, int)", "public")]
    [InlineData("internal record Row(int Id);", "Row[]", "public")]
    [InlineData("internal static class Rows { public record Row(int Id); }", "Rows.Row", "public")]
    [InlineData("public static class Rows { internal record Row(int Id); }", "Rows.Row", "public")]
    [InlineData("internal record Inner(int A, int B); internal record Row(Inner Inner);", "Row", "public")]
    public void MapsTypesThatAreNotPublic(string declarations, string rowType, string mappersAccessibility)
    {
        var result = Run(
            Prelude
                + declarations
                + $$"""

                public static class Usage
                {
                    public static object Run(DbContext db) => db.Query<{{rowType}}>($"SELECT 1");
                }

                [DbMappers]
                {{mappersAccessibility}} partial class Mappers;
                """
        );

        AssertNoErrors(result);
        Assert.Contains(result.HintNames, x => x.Contains("ReadMappers.Row"));
    }

    [Theory]
    [InlineData("private", "private", "Row")]
    [InlineData("private", "public", "Row")]
    [InlineData("protected", "public", "Row")]
    [InlineData("private", "public", "(Row, int)")]
    public void MapsPrivateTypeWhenMappersClassIsNestedInTheSameClass(
        string rowAccessibility,
        string mappersAccessibility,
        string rowType
    )
    {
        var result = Run(
            Prelude
                + $$"""
                public partial class Repository
                {
                    {{rowAccessibility}} record Row(int Id);

                    public static object Run(DbContext db) => db.Query<{{rowType}}>($"SELECT 1");

                    [DbMappers]
                    {{mappersAccessibility}} partial class Mappers;
                }

                // Cannot access the row type, but the nested mappers class can: nothing to report
                [DbMappers]
                public partial class OtherMappers;
                """
        );

        AssertNoErrors(result);
        Assert.Contains(result.HintNames, x => x.StartsWith("Repository.Mappers.ReadMappers.RepositoryRow."));
    }

    [Theory]
    [InlineData("private", "Row")]
    [InlineData("protected", "Row")]
    [InlineData("private", "(Row, int)")]
    public void ReportsPrivateTypeThatNoMappersClassCanAccess(string rowAccessibility, string rowType)
    {
        var result = Run(
            Prelude
                + $$"""
                public record User(int Id);

                public class Repository
                {
                    {{rowAccessibility}} record Row(int Id);

                    public static void Run(DbContext db)
                    {
                        db.Query<{{rowType}}>($"SELECT 1");
                        db.Query<User>($"SELECT 1");
                    }
                }

                [DbMappers]
                public partial class Mappers;
                """
        );

        var diagnostic = Assert.Single(result.GeneratorDiagnostics);
        Assert.Equal("GNISSEL006", diagnostic.Id);
        Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
        Assert.Contains("Row", diagnostic.GetMessage());
        // Reported at the query call
        Assert.Equal("Test.cs", diagnostic.Location.GetLineSpan().Path);
        Assert.Equal(11, diagnostic.Location.GetLineSpan().StartLinePosition.Line);
        Assert.Contains(result.HintNames, x => x.Contains("ReadMappers.User."));
        Assert.Empty(result.CompilationDiagnostics.Where(x => x.Severity == DiagnosticSeverity.Error));
    }
}
