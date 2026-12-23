using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Cooke.Gnissel.SourceGeneration;

/// <summary>
/// Reports strings with SQL text that are interpolated into SQL, e.g.
/// <c>$"SELECT * FROM users {(active ? $"WHERE active" : $"")}"</c> or <c>var filter = $"age > {age}"</c>
/// followed by <c>$"... WHERE {filter}"</c>. The inner string is a <c>string</c>, so it compiles and becomes a
/// parameter value.
/// </summary>
/// <remarks>
/// Strings are also legitimate parameters (<c>LIKE {$"%{term}%"}</c>), so only text that starts like an SQL
/// clause or is a comparison is reported.
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class SqlTextAsParameterAnalyzer : DiagnosticAnalyzer
{
    // Interpolated values are replaced with \0. Clauses are only recognized in upper case, because a value may
    // well be a sentence that starts with "from" or "and", and comparisons only with spaces ("count={n}" is not SQL).
    private static readonly Regex SqlText = new(
        """
        ^\s*(
            (AND|OR|WHERE|HAVING|LIMIT|OFFSET|SELECT|FROM|SET|ON|RETURNING|UNION|(ORDER|GROUP)\s+BY
                |((LEFT|RIGHT|FULL|INNER|CROSS)\s+)?(OUTER\s+)?JOIN)\s+\S
            | (ASC|DESC)\s*$
            | \(*[\w."]+\s+(=|<>|!=|<=|>=|<|>|LIKE|ILIKE|IN|IS|BETWEEN)\s+(ANY\s*)?\(?\0
        )
        """,
        RegexOptions.CultureInvariant | RegexOptions.IgnorePatternWhitespace
    );

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        [Diagnostics.SqlTextAsParameter];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterSyntaxNodeAction(Analyze, SyntaxKind.InterpolatedStringExpression);
    }

    private static void Analyze(SyntaxNodeAnalysisContext context)
    {
        var interpolatedString = (InterpolatedStringExpressionSyntax)context.Node;
        bool? isSql = null;
        foreach (var content in interpolatedString.Contents)
        {
            if (content is not InterpolationSyntax interpolation)
            {
                continue;
            }

            foreach (var text in FindStrings(interpolation.Expression, context, followLocals: true))
            {
                if (!SqlText.IsMatch(GetText(text)))
                {
                    continue;
                }

                isSql ??= SqlStrings.IsConvertedToSql(
                    interpolatedString,
                    context.SemanticModel,
                    context.CancellationToken
                );
                if (isSql == false)
                {
                    return;
                }

                // `condition ? $"..." : Sql.Empty` is SQL
                if (
                    context
                        .SemanticModel.GetTypeInfo(interpolation.Expression, context.CancellationToken)
                        .Type?.SpecialType != SpecialType.System_String
                )
                {
                    break;
                }

                context.ReportDiagnostic(
                    Diagnostic.Create(
                        Diagnostics.SqlTextAsParameter,
                        interpolation.Expression.GetLocation(),
                        text.ToString()
                    )
                );
                break;
            }
        }
    }

    /// <summary>The string literals that can be the value of an expression.</summary>
    private static IEnumerable<ExpressionSyntax> FindStrings(
        ExpressionSyntax expression,
        SyntaxNodeAnalysisContext context,
        bool followLocals
    )
    {
        switch (expression)
        {
            case InterpolatedStringExpressionSyntax:
            case LiteralExpressionSyntax { RawKind: (int)SyntaxKind.StringLiteralExpression }:
                return [expression];

            case ParenthesizedExpressionSyntax parenthesized:
                return FindStrings(parenthesized.Expression, context, followLocals);

            case ConditionalExpressionSyntax conditional:
                return FindStrings(conditional.WhenTrue, context, followLocals)
                    .Concat(FindStrings(conditional.WhenFalse, context, followLocals));

            case SwitchExpressionSyntax @switch:
                return @switch.Arms.SelectMany(arm =>
                    FindStrings(arm.Expression, context, followLocals)
                );

            case BinaryExpressionSyntax { RawKind: (int)SyntaxKind.CoalesceExpression } coalesce:
                return FindStrings(coalesce.Left, context, followLocals)
                    .Concat(FindStrings(coalesce.Right, context, followLocals));

            // var filter = $"..."; the initializer is enough, reassigned variables are not followed
            case IdentifierNameSyntax identifier
                when followLocals
                    && context.SemanticModel.GetSymbolInfo(identifier, context.CancellationToken).Symbol
                        is ILocalSymbol
                        {
                            Type.SpecialType: SpecialType.System_String,
                            DeclaringSyntaxReferences: { Length: 1 } declarations
                        }
                    && declarations[0].GetSyntax(context.CancellationToken)
                        is VariableDeclaratorSyntax { Initializer.Value: var value }:
                return FindStrings(value, context, followLocals: false);

            default:
                return [];
        }
    }

    private static string GetText(ExpressionSyntax text) =>
        text is InterpolatedStringExpressionSyntax interpolatedString
            ? string.Concat(
                interpolatedString.Contents.Select(content =>
                    content is InterpolatedStringTextSyntax part ? part.TextToken.ValueText : "\0"
                )
            )
            : ((LiteralExpressionSyntax)text).Token.ValueText;
}
