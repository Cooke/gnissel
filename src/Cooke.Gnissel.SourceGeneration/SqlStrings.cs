using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Cooke.Gnissel.SourceGeneration;

/// <summary>Recognizes the interpolated strings that become a <c>Cooke.Gnissel.Sql</c>.</summary>
internal static class SqlStrings
{
    /// <summary>
    /// Cheap syntactic check that rules out most interpolated strings that are ordinary strings (local string
    /// variables, exception messages, concatenations, ...), because the semantic check runs again for every
    /// remaining one on each compilation change.
    /// </summary>
    public static bool MayBeSqlWithParameters(InterpolatedStringExpressionSyntax interpolatedString)
    {
        var hasParameters = false;
        foreach (var content in interpolatedString.Contents)
        {
            if (content is InterpolationSyntax interpolation)
            {
                // Sql does not support {value,10}
                if (interpolation.AlignmentClause != null)
                {
                    return false;
                }

                hasParameters = true;
            }
        }

        if (!hasParameters)
        {
            return false;
        }

        // In `condition ? $"..." : Sql.Empty` the other branch can give the string its type
        var hasOtherBranch = false;
        for (SyntaxNode? node = interpolatedString.Parent; node != null; node = node.Parent)
        {
            switch (node)
            {
                case ParenthesizedExpressionSyntax:
                    continue;

                case ConditionalExpressionSyntax:
                case SwitchExpressionArmSyntax:
                case SwitchExpressionSyntax:
                case BinaryExpressionSyntax { RawKind: (int)SyntaxKind.CoalesceExpression }:
                    hasOtherBranch = true;
                    continue;

                case InterpolationSyntax:
                    return hasOtherBranch;

                case BinaryExpressionSyntax:
                case MemberAccessExpressionSyntax:
                    return false;

                case CastExpressionSyntax cast:
                    return cast.Type is not PredefinedTypeSyntax;

                case EqualsValueClauseSyntax
                {
                    Parent: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration }
                }:
                    return declaration.Type is not PredefinedTypeSyntax
                        && (hasOtherBranch || !declaration.Type.IsVar);

                case ArgumentSyntax
                {
                    Parent: ArgumentListSyntax
                    {
                        Parent: ObjectCreationExpressionSyntax { Type: var createdType }
                    }
                }:
                    return !createdType.ToString().EndsWith("Exception", StringComparison.Ordinal);

                default:
                    return true;
            }
        }

        return false;
    }

    public static bool IsConvertedToSql(
        InterpolatedStringExpressionSyntax interpolatedString,
        SemanticModel semanticModel,
        CancellationToken cancellationToken
    )
    {
        var parent = interpolatedString.Parent;
        while (parent is ParenthesizedExpressionSyntax)
        {
            parent = parent.Parent;
        }

        // The conversion of (Sql)$"..." belongs to the cast, not to the string
        var type = parent is CastExpressionSyntax cast
            ? semanticModel.GetTypeInfo(cast, cancellationToken).Type
            : semanticModel.GetTypeInfo(interpolatedString, cancellationToken).ConvertedType;
        return IsSql(type);
    }

    public static bool IsSql(ITypeSymbol? type) =>
        type
            is {
                Name: "Sql",
                ContainingType: null,
                ContainingNamespace: { Name: "Gnissel", ContainingNamespace.Name: "Cooke" },
            };
}
