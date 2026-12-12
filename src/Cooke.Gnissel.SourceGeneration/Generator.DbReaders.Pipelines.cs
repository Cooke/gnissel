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
                (node, _) =>
                    node
                        is InvocationExpressionSyntax
                            {
                                Expression: MemberAccessExpressionSyntax
                                {
                                    Name.Identifier.ValueText: "ToArrayAsync"
                                        or "ToListAsync"
                                        or "Query"
                                        or "QuerySingle"
                                        or "QuerySingleOrDefault"
                                        or "Select"
                                        or "ToAsyncEnumerable",
                                },
                            }
                            or PropertyDeclarationSyntax
                            {
                                Type: GenericNameSyntax
                                {
                                    Identifier.ValueText: "Table",
                                    TypeArgumentList.Arguments.Count: 1
                                }
                            }
                            or AttributeSyntax
                            {
                                Name: SimpleNameSyntax { Identifier.Text: "DbMap" },
                                Parent: AttributeListSyntax { Parent: TypeDeclarationSyntax }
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
                            Expression: MemberAccessExpressionSyntax
                            {
                                Name.Identifier.ValueText: "ToAsyncEnumerable"
                            }
                        } invocation
                            when context.SemanticModel.GetOperation(invocation, ct)
                                is IInvocationOperation
                                {
                                    Instance.Type: { Name: "Query" or "IQuery" or "TypedQuery" },
                                    Type: INamedTypeSymbol
                                    {
                                        Name: "IAsyncEnumerable",
                                        TypeArguments: { Length: 1 } typeArguments
                                    }
                                }:
                        {
                            return typeArguments.Single();
                        }

                        case InvocationExpressionSyntax
                        {
                            Expression: MemberAccessExpressionSyntax memberAccessExpression
                        } invocation:
                        {
                            var operation = context.SemanticModel.GetOperation(invocation, ct);
                            if (
                                operation
                                is not IInvocationOperation
                                {
                                    TargetMethod.TypeArguments: { Length: 1 } typeArguments
                                }
                            )
                            {
                                return null;
                            }

                            // The anonymous type itself is handled by the anonymous pipeline, but the
                            // types of its members need regular readers
                            if (typeArguments[0].IsAnonymousType)
                            {
                                return typeArguments[0];
                            }

                            if (
                                context
                                    .SemanticModel.GetTypeInfo(
                                        memberAccessExpression.Expression,
                                        ct
                                    )
                                    .Type
                                is not INamedTypeSymbol objectType
                            )
                            {
                                return null;
                            }

                            if (
                                objectType.Name != "DbContext"
                                && objectType.BaseType?.Name != "DbContext"
                                && objectType.AllInterfaces.All(i => i.Name != "IQuery")
                            )
                            {
                                return null;
                            }

                            return typeArguments[0];
                        }

                        case PropertyDeclarationSyntax
                        {
                            Type: GenericNameSyntax genericNameSyntax
                        }:
                        {
                            return context
                                .SemanticModel.GetTypeInfo(
                                    genericNameSyntax.TypeArgumentList.Arguments[0],
                                    ct
                                )
                                .Type;
                        }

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
                                return null;
                            }

                            return context.SemanticModel.GetDeclaredSymbol(
                                    typeDeclarationSyntax,
                                    ct
                                ) as ITypeSymbol;
                        }

                        default:
                            throw new InvalidOperationException("Unexpected node type");
                    }
                }

    private static IncrementalValuesProvider<TypeModel> CreateAnonymousTypesProvider(
        IncrementalGeneratorInitializationContext initContext
    )
    {
        return initContext

            .SyntaxProvider.CreateSyntaxProvider(
                (node, _) =>
                    node
                        is InvocationExpressionSyntax
                        {
                            Expression: MemberAccessExpressionSyntax
                            {
                                Name.Identifier.ValueText: "Select",
                                Name: not GenericNameSyntax
                            },
                            ArgumentList.Arguments.Count: 1
                        },
                (context, ct) =>
                {
                    var invocation = (InvocationExpressionSyntax)context.Node;
                    var operation = context.SemanticModel.GetOperation(invocation, ct);
                    if (
                        operation
                        is not IInvocationOperation
                        {
                            TargetMethod.TypeArguments: { Length: 1 } typeArguments
                        }
                    )
                    {
                        return null;
                    }

                    var typeArg = typeArguments[0];
                    if (!typeArg.IsAnonymousType)
                    {
                        return null;
                    }

                    return ModelBuilder.Build(typeArg, context.SemanticModel.Compilation);
                }
            )
            .Where(x => x != null)
            .Select((v, _) => v!);
    }
}
