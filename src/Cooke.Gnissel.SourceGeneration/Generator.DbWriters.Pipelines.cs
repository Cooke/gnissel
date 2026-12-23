using System.CodeDom.Compiler;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Cooke.Gnissel.SourceGeneration;

public partial class Generator
{
    private static IncrementalValuesProvider<TypeModel> CreateWriteTypesProvider(
        IncrementalGeneratorInitializationContext initContext
    )
    {
        return initContext
            .SyntaxProvider.CreateSyntaxProvider(
                (x, _) =>
                    x
                        is InvocationExpressionSyntax
                            {
                                // With a receiver (db.Query<T>, db?.NonQuery) or without one inside a derived context
                                Expression: MemberAccessExpressionSyntax
                                    or MemberBindingExpressionSyntax
                                    or SimpleNameSyntax
                            } invocation
                        && GetInvokedName(invocation) is { } name
                        && (
                            IsQueryMethodName(name)
                            || name.Identifier.ValueText is "NonQuery" or "Copy" or "Unnest"
                        )
                    || x
                        is AttributeSyntax
                        {
                            Name: SimpleNameSyntax { Identifier.Text: "DbMap" },
                            Parent: AttributeListSyntax { Parent: TypeDeclarationSyntax }
                        }
                    // A fragment declared on its own and composed into a statement: Sql filter = $"age > {age}"
                    || x is InterpolatedStringExpressionSyntax interpolatedString
                        && !IsStatementArgument(interpolatedString)
                        && SqlStrings.MayBeSqlWithParameters(interpolatedString),
                (context, ct) =>
                    FindWriteTypes(context, ct)
                        .Where(type => type.Name != "Object" && type is not ITypeParameterSymbol)
                        .Select(type => ModelBuilder.Build(type, context.SemanticModel.Compilation))
                        .ToArray()
            )
            .SelectMany((types, _) => types);
    }

    private static ITypeSymbol[] FindWriteTypes(GeneratorSyntaxContext context, CancellationToken ct)
    {
                {
                    switch (context.Node)
                    {
                        case InvocationExpressionSyntax invocation
                            when GetInvokedName(invocation)?.Identifier.ValueText is "Copy" or "Unnest":
                            return FindRowType(context, invocation, ct);

                        case InvocationExpressionSyntax invocation:
                        {
                            if (
                                invocation.ArgumentList.Arguments.FirstOrDefault()?.Expression
                                is not InterpolatedStringExpressionSyntax interpolatedString
                            )
                            {
                                return [];
                            }

                            return FindParameterTypes(context, interpolatedString, ct);
                        }

                        case InterpolatedStringExpressionSyntax interpolatedString:
                            return SqlStrings.IsConvertedToSql(
                                interpolatedString,
                                context.SemanticModel,
                                ct
                            )
                                ? FindParameterTypes(context, interpolatedString, ct)
                                : [];

                        case AttributeSyntax
                        {
                            Parent: AttributeListSyntax
                            {
                                Parent: TypeDeclarationSyntax typeDeclarationSyntax
                            }
                        } attributeSyntax:
                        {
                            // [DbMap(typeof(X))] on a mappers class maps X, not the declaring type
                            if (IsDbMapForOtherType(attributeSyntax))
                            {
                                return [];
                            }

                            return context.SemanticModel.GetDeclaredSymbol(typeDeclarationSyntax, ct)
                                is ITypeSymbol declaredType
                                ? [declaredType]
                                : [];
                        }
                        default:
                            throw new InvalidOperationException("Unexpected node type");
                    }
                }
    }

    private static ITypeSymbol[] FindParameterTypes(
        GeneratorSyntaxContext context,
        InterpolatedStringExpressionSyntax interpolatedString,
        CancellationToken ct
    ) =>
        interpolatedString
            .Contents.OfType<InterpolationSyntax>()
            .Select(x => context.SemanticModel.GetTypeInfo(x.Expression, ct).Type)
            .OfType<ITypeSymbol>()
            // Composed SQL, Sql.Id(...) and Sql.Inject(...) are not parameters
            .Where(type => !SqlStrings.IsSql(type) && !SqlStrings.IsSql(type.ContainingType))
            .ToArray();

    // The SQL of db.Query<T>($"...") and db.NonQuery($"..."), which is found through the call
    private static bool IsStatementArgument(InterpolatedStringExpressionSyntax interpolatedString) =>
        interpolatedString.Parent
            is ArgumentSyntax
            {
                Parent: ArgumentListSyntax { Parent: InvocationExpressionSyntax invocation } arguments
            } argument
        && arguments.Arguments[0] == argument
        && GetInvokedName(invocation) is { } name
        && (IsQueryMethodName(name) || name.Identifier.ValueText is "NonQuery");

    // db.Copy(sql, rows) and Sql.Unnest(rows) in Cooke.Gnissel.Npgsql: the rows are written by the writer of the
    // element type
    private static ITypeSymbol[] FindRowType(
        GeneratorSyntaxContext context,
        InvocationExpressionSyntax invocation,
        CancellationToken ct
    ) =>
        context.SemanticModel.GetSymbolInfo(invocation, ct).Symbol
            is IMethodSymbol { IsGenericMethod: true, TypeArguments.Length: 1 } method
        && method
            .ContainingNamespace.ToDisplayString()
            .StartsWith("Cooke.Gnissel", StringComparison.Ordinal)
            ? [method.TypeArguments[0]]
            : [];
}
