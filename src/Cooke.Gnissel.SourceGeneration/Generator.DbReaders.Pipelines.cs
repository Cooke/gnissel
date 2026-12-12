using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace Cooke.Gnissel.SourceGeneration;

public partial class Generator
{
    /// <summary>A type found at a use site, or a diagnostic when the type there is a type parameter.</summary>
    private sealed record ReadTypeUse(TypeModel? Type, DiagnosticInfo? TypeParameterDiagnostic);

    private static IncrementalValuesProvider<ReadTypeUse> CreateReadTypeUsesProvider(
        IncrementalGeneratorInitializationContext initContext
    )
    {
        return initContext
            .SyntaxProvider.CreateSyntaxProvider(
                // Kept narrow on purpose: the transform below needs the semantic model and runs again for
                // every matching node whenever the compilation changes
                (node, _) =>
                    node
                        is InvocationExpressionSyntax
                            {
                                Expression: MemberAccessExpressionSyntax
                                {
                                    Name: GenericNameSyntax
                                    {
                                        Identifier.ValueText: "Query"
                                            or "QuerySingle"
                                            or "QuerySingleOrDefault",
                                        TypeArgumentList.Arguments.Count: 1,
                                    },
                                },
                            }
                            or AttributeSyntax
                            {
                                Name: SimpleNameSyntax { Identifier.Text: "DbMap" },
                                Parent: AttributeListSyntax { Parent: TypeDeclarationSyntax },
                            },
                (context, ct) =>
                    FindReadType(context, ct) switch
                    {
                        null => null,
                        ITypeParameterSymbol typeParameter => new ReadTypeUse(
                            null,
                            DiagnosticInfo.Create(
                                Diagnostics.TypeParameterQuery,
                                context.Node.GetLocation(),
                                typeParameter.Name
                            )
                        ),
                        var type => new ReadTypeUse(
                            ModelBuilder.Build(type, context.SemanticModel.Compilation),
                            null
                        ),
                    }
            )
            .Where(use => use != null)
            .Select((use, _) => use!);
    }

    private static ITypeSymbol? FindReadType(GeneratorSyntaxContext context, CancellationToken ct)
    {
        switch (context.Node)
        {
            case InvocationExpressionSyntax
            {
                Expression: MemberAccessExpressionSyntax memberAccessExpression
            } invocation:
            {
                if (
                    context.SemanticModel.GetOperation(invocation, ct)
                    is not IInvocationOperation
                    {
                        TargetMethod.TypeArguments: { Length: 1 } typeArguments
                    }
                )
                {
                    return null;
                }

                if (
                    context.SemanticModel.GetTypeInfo(memberAccessExpression.Expression, ct).Type
                    is not INamedTypeSymbol objectType
                )
                {
                    return null;
                }

                for (var type = objectType; type != null; type = type.BaseType)
                {
                    if (type.Name == "DbContext")
                    {
                        return typeArguments[0];
                    }
                }

                return null;
            }

            case AttributeSyntax
            {
                Parent: AttributeListSyntax { Parent: TypeDeclarationSyntax typeDeclarationSyntax }
            } attributeSyntax:
            {
                // [DbMap(typeof(X))] on a mappers class maps X, not the declaring type
                if (IsDbMapForOtherType(attributeSyntax))
                {
                    return null;
                }

                return context.SemanticModel.GetDeclaredSymbol(typeDeclarationSyntax, ct)
                    as ITypeSymbol;
            }

            default:
                throw new InvalidOperationException("Unexpected node type");
        }
    }
}
