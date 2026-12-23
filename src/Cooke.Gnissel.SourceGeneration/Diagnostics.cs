using Microsoft.CodeAnalysis;

namespace Cooke.Gnissel.SourceGeneration;

internal static class Diagnostics
{
    private const string Category = "Gnissel";

    public static readonly DiagnosticDescriptor InternalError = new(
        "GNISSEL000",
        "Gnissel source generator failed",
        "The Gnissel source generator failed for mappers class '{0}': {1}. No mappers were generated for this class. Please report this at https://github.com/Cooke/gnissel/issues.",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true
    );

    public static readonly DiagnosticDescriptor MappersClassNotPartial = new(
        "GNISSEL001",
        "Mappers class must be partial",
        "The class '{0}' is marked with [DbMappers] but is not partial (the class and all types containing it must be declared partial). Declare it as: [DbMappers] public partial class {1};.",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true
    );

    public static readonly DiagnosticDescriptor RecursiveType = new(
        "GNISSEL002",
        "Recursive types cannot be mapped",
        "The type '{0}' cannot be mapped by '{1}' because it (directly or indirectly) contains a member of its own type. Map a flat row type instead and build the object graph in code.",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true
    );

    public static readonly DiagnosticDescriptor TypeNameCollision = new(
        "GNISSEL003",
        "Mapped types have the same name",
        "The types '{0}' and '{1}' are both mapped by '{2}' but get the same mapper name '{3}'. Only '{0}' is mapped. Use a separate [DbMappers] class for one of them or rename one of the types.",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true
    );

    public static readonly DiagnosticDescriptor AbstractType = new(
        "GNISSEL004",
        "Abstract types need a custom reader",
        "The type '{0}' is abstract and cannot be constructed by the generated reader of '{1}'. Query a concrete type, or mark '{0}' with [DbMap(Technique = MappingTechnique.Custom)] and supply the reader when constructing '{1}'.",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true
    );

    public static readonly DiagnosticDescriptor TypeParameterQuery = new(
        "GNISSEL005",
        "Query type is a type parameter",
        "The row type '{0}' is a type parameter, so no mapper is generated from this call. Make sure every concrete type used for '{0}' is registered on the mappers class with [DbMap(typeof(...))] or used directly in another query.",
        Category,
        DiagnosticSeverity.Info,
        isEnabledByDefault: true
    );

    public static readonly DiagnosticDescriptor InaccessibleType = new(
        "GNISSEL006",
        "Query type is not accessible from a mappers class",
        "No reader is generated for '{0}' because it is (or contains) a private or protected type that no [DbMappers] class can access. This query fails at run time with \"No reader found\". Make the type internal or public, or declare a [DbMappers] class inside the class that contains the type.",
        Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true
    );

    public static readonly DiagnosticDescriptor QueryNotExecuted = new(
        "GNISSEL100",
        "Query is never executed",
        "The {0} created here is never executed. Gnissel statements are lazy: await it (or call ExecuteAsync/ToArrayAsync), pass it to Batch/Transaction, or assign it if it is executed later.",
        Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Creating a Gnissel query or statement does not send anything to the database. A statement whose value is discarded is almost always a missing await."
    );

    public static readonly DiagnosticDescriptor SqlTextAsParameter = new(
        "GNISSEL101",
        "SQL text is sent as a parameter",
        "The string {0} looks like SQL but is a string here, so it is sent as one parameter value and not as part of the statement. Declare it as Sql (Sql filter = $\"...\";), use Sql.Empty for the branch without SQL, or build conditions with Sql.And/Sql.Or/Sql.Join.",
        Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Every string interpolated into SQL becomes a parameter, also when the string itself was written with $\"...\". Only values of the type Sql are composed into the statement."
    );
}
