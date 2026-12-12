using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Cooke.Gnissel.SourceGeneration;

/// <summary>
/// Reports Gnissel queries and statements that are created but never executed, e.g.
/// <c>db.NonQuery($"DELETE FROM users");</c> without <c>await</c>. Gnissel statements are lazy, so such a
/// line compiles and silently does nothing.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class QueryNotExecutedAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        [Diagnostics.QueryNotExecuted];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterOperationAction(Analyze, OperationKind.ExpressionStatement);
    }

    private static void Analyze(OperationAnalysisContext context)
    {
        var operation = ((IExpressionStatementOperation)context.Operation).Operation;
        while (true)
        {
            switch (operation)
            {
                case IConversionOperation conversion:
                    operation = conversion.Operand;
                    continue;
                case IParenthesizedOperation parenthesized:
                    operation = parenthesized.Operand;
                    continue;
            }

            break;
        }

        // Only values that are created and dropped on the spot: calls and constructions
        if (operation is not (IInvocationOperation or IObjectCreationOperation))
        {
            return;
        }

        if (operation.Type is not INamedTypeSymbol type || !IsLazyStatement(type))
        {
            return;
        }

        context.ReportDiagnostic(
            Diagnostic.Create(
                Diagnostics.QueryNotExecuted,
                operation.Syntax.GetLocation(),
                type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)
            )
        );
    }

    private static bool IsLazyStatement(INamedTypeSymbol type)
    {
        if (type.ContainingAssembly?.Name != "Cooke.Gnissel")
        {
            return false;
        }

        if (type.Name.EndsWith("Query", StringComparison.Ordinal))
        {
            return true;
        }

        foreach (var @interface in type.AllInterfaces)
        {
            if (
                @interface.Name is "INonQuery" or "IQuery"
                && @interface.ContainingAssembly?.Name == "Cooke.Gnissel"
            )
            {
                return true;
            }
        }

        return false;
    }
}
