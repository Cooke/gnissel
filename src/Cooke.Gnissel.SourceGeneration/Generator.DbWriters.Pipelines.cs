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
                                Expression: MemberAccessExpressionSyntax
                                {
                                    Name: GenericNameSyntax
                                        {
                                            Identifier.ValueText: "Query"
                                                or "QuerySingle"
                                                or "QuerySingleOrDefault",
                                            TypeArgumentList.Arguments.Count: 1
                                        }
                                        or { Identifier.ValueText: "NonQuery" }
                                }
                            }
                            or PropertyDeclarationSyntax
                            {
                                Type: GenericNameSyntax
                                {
                                    Identifier.ValueText: "Table",
                                    TypeArgumentList.Arguments.Count: 1
                                }
                            }
                            or ObjectCreationExpressionSyntax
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
                        case PropertyDeclarationSyntax
                        {
                            Type: GenericNameSyntax genericNameSyntax
                        }:
                        {
                            var typeInfo = context.SemanticModel.GetTypeInfo(
                                genericNameSyntax.TypeArgumentList.Arguments[0]
                            );
                            return typeInfo.Type is null ? [] : [typeInfo.Type];
                        }

                        case ObjectCreationExpressionSyntax
                        {
                            Type: GenericNameSyntax genericNameSyntax
                        }:
                        {
                            var typeInfo = context.SemanticModel.GetTypeInfo(
                                genericNameSyntax.TypeArgumentList.Arguments[0]
                            );
                            return typeInfo.Type is null ? [] : [typeInfo.Type];
                        }

                        case InvocationExpressionSyntax invocation:
                        {
                            if (
                                invocation.ArgumentList.Arguments.FirstOrDefault()?.Expression
                                is not InterpolatedStringExpressionSyntax interpolatedString
                            )
                            {
                                return [];
                            }

                            return interpolatedString
                                .Contents.OfType<InterpolationSyntax>()
                                .Select(x => context.SemanticModel.GetTypeInfo(x.Expression))
                                .Where(writeTypeInfo => writeTypeInfo.Type != null)
                                .Select(x => x.Type!)
                                .Where(type =>
                                    type.ContainingType?.Name != "Sql" && type.Name != "Raw"
                                )
                                .ToArray();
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
}
