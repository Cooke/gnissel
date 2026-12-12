using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace Cooke.Gnissel.SourceGeneration;

public partial class Generator
{
    /// <summary>
    /// A type found at a use site, or a diagnostic when the type there is a type parameter. The location is
    /// only kept for types that a mappers class may be unable to access (it changes with every edit above the
    /// use site, which would otherwise defeat caching).
    /// </summary>
    private sealed record ReadTypeUse(
        TypeModel? Type,
        DiagnosticInfo? TypeParameterDiagnostic,
        LocationInfo? PrivateTypeLocation = null
    );

    private static ReadTypeUse CreateReadTypeUse(TypeModel type, SyntaxNode node) =>
        new(
            type,
            null,
            !type.IsRecursive && FindAllMappings(Mapping.For(type)).Any(x => x.Type.IsPrivate)
                ? LocationInfo.From(node.GetLocation())
                : null
        );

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
                                // db.Query<T>(...), db?.Query<T>(...) and, inside a derived context, Query<T>(...)
                                Expression: MemberAccessExpressionSyntax { Name: GenericNameSyntax }
                                    or MemberBindingExpressionSyntax { Name: GenericNameSyntax }
                                    or GenericNameSyntax,
                            } invocation
                        && IsQueryMethodName(GetInvokedName(invocation))
                    || node
                        is AttributeSyntax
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
                        var type => CreateReadTypeUse(
                            ModelBuilder.Build(type, context.SemanticModel.Compilation),
                            context.Node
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
            case InvocationExpressionSyntax invocation:
            {
                if (
                    context.SemanticModel.GetOperation(invocation, ct)
                    is not IInvocationOperation
                    {
                        TargetMethod.TypeArguments: { Length: 1 } typeArguments
                    } operation
                )
                {
                    return null;
                }

                // The instance is the implicit `this` for a call without a receiver
                var receiverType = invocation.Expression
                    is MemberAccessExpressionSyntax memberAccessExpression
                    ? context.SemanticModel.GetTypeInfo(memberAccessExpression.Expression, ct).Type
                    : operation.Instance?.Type;

                for (
                    var type = receiverType as INamedTypeSymbol;
                    type != null;
                    type = type.BaseType
                )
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
