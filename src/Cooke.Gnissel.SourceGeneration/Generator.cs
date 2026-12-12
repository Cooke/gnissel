using System.CodeDom.Compiler;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Cooke.Gnissel.SourceGeneration;

[Generator]
public partial class Generator : IIncrementalGenerator
{
    /// <summary>Name of the pipeline step whose result is cached when the generated code is unchanged.</summary>
    public const string GenerationStepName = "GnisselGeneration";

    // Pipeline design: type discovery needs the semantic model and yields symbols, which are never equal
    // between compilations. Everything is therefore generated in one step that turns the symbols into
    // plain strings (GenerationResult). When an edit does not change the generated code, that result is
    // equal to the previous one and the driver reuses the existing generated syntax trees.
    public void Initialize(IncrementalGeneratorInitializationContext initContext)
    {
        var mappersPipeline = initContext.SyntaxProvider.ForAttributeWithMetadataName(
            "Cooke.Gnissel.DbMappersAttribute",
            (_, _) => true,
            (context, _) => CreateMappersClass(context)
        );

        var readTypeUses = CreateReadTypeUsesProvider(initContext);

        var readTypes = readTypeUses
            .Where(use => use.Type != null)
            .Select((use, _) => use.Type!)
            .Collect()
            .Select((types, _) => new EquatableArray<TypeModel>(types));
        var anonymousTypes = CreateAnonymousTypesProvider(initContext)
            .Collect()
            .Select((types, _) => new EquatableArray<TypeModel>(types));
        var writeTypes = CreateWriteTypesProvider(initContext)
            .Collect()
            .Select((types, _) => new EquatableArray<TypeModel>(types));

        var generationPipeline = mappersPipeline
            .Combine(readTypes)
            .Combine(anonymousTypes)
            .Combine(writeTypes)
            .Select(
                (input, cancellationToken) =>
                    Generate(
                        input.Left.Left.Left,
                        input.Left.Left.Right,
                        input.Left.Right,
                        input.Right,
                        cancellationToken
                    )
            )
            .WithTrackingName(GenerationStepName);

        initContext.RegisterImplementationSourceOutput(
            generationPipeline,
            static (context, result) =>
            {
                foreach (var file in result.Files)
                {
                    context.AddSource(file.HintName, file.Source);
                }
            }
        );

        // Diagnostics are reported at the mappers class. Its location is joined in here, after the
        // generation step, so that moving the class within its file does not regenerate anything.
        var mappersLocations = initContext
            .SyntaxProvider.ForAttributeWithMetadataName(
                "Cooke.Gnissel.DbMappersAttribute",
                (_, _) => true,
                (context, _) =>
                    new MappersClassLocation(
                        ModelBuilder.GetSourceName((INamedTypeSymbol)context.TargetSymbol),
                        LocationInfo.From(
                            context.TargetNode is TypeDeclarationSyntax declaration
                                ? declaration.Identifier.GetLocation()
                                : context.TargetNode.GetLocation()
                        )
                    )
            )
            .Collect();

        initContext.RegisterSourceOutput(
            generationPipeline
                .Select((result, _) => (result.MappersSourceName, result.Diagnostics))
                .Where(result => result.Diagnostics.Length > 0)
                .Combine(mappersLocations),
            static (context, input) =>
            {
                var location = input
                    .Right.FirstOrDefault(x => x.SourceName == input.Left.MappersSourceName)
                    ?.Location;
                foreach (var diagnostic in input.Left.Diagnostics)
                {
                    context.ReportDiagnostic(diagnostic.ToDiagnostic(location));
                }
            }
        );

        // Currently indirect usage is not supported (unbound type parameters)
        var typeParameterDiagnostics = readTypeUses
            .Where(use => use.TypeParameterDiagnostic != null)
            .Select((use, _) => use.TypeParameterDiagnostic!);

        initContext.RegisterSourceOutput(
            typeParameterDiagnostics,
            static (context, diagnostic) => context.ReportDiagnostic(diagnostic.ToDiagnostic())
        );
    }

    private static MappersClass CreateMappersClass(GeneratorAttributeSyntaxContext context)
    {
        var symbol = (INamedTypeSymbol)context.TargetSymbol;
        var compilation = context.SemanticModel.Compilation;

        var enumMappingTechnique = MappingTechnique.AsIs;
        foreach (var attribute in context.Attributes)
        {
            foreach (var argument in attribute.NamedArguments)
            {
                if (argument.Key == "EnumMappingTechnique")
                {
                    enumMappingTechnique = (MappingTechnique)argument.Value.Value!;
                }
            }
        }

        var mappingsByAttributes = symbol
            .GetAttributes()
            .Where(x =>
                x.AttributeClass?.Name == "DbMapAttribute"
                && x.ConstructorArguments.Length == 1
                && x.ConstructorArguments[0].Value is ITypeSymbol
            )
            .Select(attribute =>
                ModelBuilder.BuildMapping(
                    (ITypeSymbol)attribute.ConstructorArguments[0].Value!,
                    attribute,
                    compilation
                )
            );

        var typeChain = new List<ContainingTypeModel>();
        for (var type = symbol; type != null; type = type.ContainingType)
        {
            typeChain.Insert(
                0,
                new ContainingTypeModel(
                    type.Name,
                    ModelBuilder.AccessibilityToString(type.DeclaredAccessibility)
                )
            );
        }

        return new MappersClass(
            symbol.Name,
            symbol.ToDisplayString(),
            ModelBuilder.GetSourceName(symbol),
            symbol.ContainingNamespace is { IsGlobalNamespace: false } ns
                ? ns.ToDisplayString()
                : null,
            new EquatableArray<ContainingTypeModel>(typeChain),
            symbol.ContainingType is null ? null : ModelBuilder.GetKey(symbol.ContainingType),
            enumMappingTechnique,
            new EquatableArray<Mapping>(mappingsByAttributes),
            IsPartial(context.TargetNode)
        );
    }

    private static bool IsPartial(SyntaxNode node)
    {
        for (var current = node; current != null; current = current.Parent)
        {
            if (
                current is TypeDeclarationSyntax typeDeclaration
                && !typeDeclaration.Modifiers.Any(SyntaxKind.PartialKeyword)
            )
            {
                return false;
            }
        }

        return true;
    }

    private GenerationResult Generate(
        MappersClass mappersClass,
        EquatableArray<TypeModel> readTypes,
        EquatableArray<TypeModel> anonymousTypes,
        EquatableArray<TypeModel> writeTypes,
        CancellationToken cancellationToken
    )
    {
        var diagnostics = new List<DiagnosticInfo>();
        var files = new List<GeneratedFile>();

        if (!mappersClass.IsPartial)
        {
            diagnostics.Add(
                new DiagnosticInfo(
                    Diagnostics.MappersClassNotPartial,
                    null,
                    new EquatableArray<string>([mappersClass.DisplayName, mappersClass.Name])
                )
            );
            return CreateResult(mappersClass, files, diagnostics);
        }

        try
        {
            var sourceName = mappersClass.SourceName;

            var readMappings = ResolveMappings(mappersClass, readTypes, true, diagnostics);
            foreach (var mapping in readMappings)
            {
                cancellationToken.ThrowIfCancellationRequested();
                files.Add(
                    Render(
                        $"{sourceName}.ReadMappers.{GetTypeIdentifierName(mapping.Type)}.cs",
                        writer => GenerateReader(mappersClass, writer, mapping.Type)
                    )
                );
            }

            files.Add(
                Render(
                    $"{sourceName}.ReadMappers.cs",
                    writer => GenerateDbReaders(mappersClass, writer, readMappings)
                )
            );

            var anonymousMappings = anonymousTypes
                .Select(Mapping.For)
                .GroupBy(mapping => mapping.Key)
                .Select(group => group.First())
                .Where(mapping => !mapping.Type.IsRecursive)
                .Where(mapping => IsAccessibleDeep(mapping, mappersClass))
                .ToArray();
            files.Add(
                Render(
                    $"{sourceName}.ReadMappers.Anonymous.cs",
                    writer => GenerateAnonymousReaders(mappersClass, writer, anonymousMappings)
                )
            );

            var writeDiagnostics = new List<DiagnosticInfo>();
            var writeMappings = ResolveMappings(mappersClass, writeTypes, false, writeDiagnostics);
            // A type that is both read and written would otherwise be reported twice
            diagnostics.AddRange(writeDiagnostics.Where(d => !diagnostics.Contains(d)));
            foreach (var mapping in writeMappings)
            {
                cancellationToken.ThrowIfCancellationRequested();
                files.Add(
                    Render(
                        $"{sourceName}.WriteMappers.{GetTypeIdentifierName(mapping.Type)}.cs",
                        writer => GenerateWriter(mappersClass, writer, mapping)
                    )
                );
            }

            files.Add(
                Render(
                    $"{sourceName}.WriteMappers.cs",
                    writer => GenerateDbWriters(mappersClass, writer, writeMappings)
                )
            );
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Half a set of mappers only produces confusing compiler errors, report one clear error instead
            files.Clear();
            diagnostics.Add(
                new DiagnosticInfo(
                    Diagnostics.InternalError,
                    null,
                    new EquatableArray<string>(
                        [mappersClass.DisplayName, $"{exception.GetType().Name}: {exception.Message}"]
                    )
                )
            );
        }

        return CreateResult(mappersClass, files, diagnostics);
    }

    private static GenerationResult CreateResult(
        MappersClass mappersClass,
        List<GeneratedFile> files,
        List<DiagnosticInfo> diagnostics
    ) =>
        new(
            mappersClass.SourceName,
            new EquatableArray<GeneratedFile>(files),
            new EquatableArray<DiagnosticInfo>(diagnostics)
        );

    private static GeneratedFile Render(string hintName, Action<IndentedTextWriter> write)
    {
        var stringWriter = new StringWriter();
        var sourceWriter = new IndentedTextWriter(stringWriter);
        write(sourceWriter);
        sourceWriter.Flush();
        return new GeneratedFile(hintName, stringWriter.ToString());
    }

    /// <summary>
    /// Expands the discovered types to all types that need a mapper (members of members), and removes the
    /// ones that cannot be mapped, reporting why.
    /// </summary>
    private static Mapping[] ResolveMappings(
        MappersClass mappersClass,
        EquatableArray<TypeModel> types,
        bool forReading,
        List<DiagnosticInfo> diagnostics
    )
    {
        var roots = types
            .Select(Mapping.For)
            .Concat(mappersClass.MappingsByAttributes)
            .GroupBy(mapping => mapping.Key)
            .Select(group => group.First());

        var result = new List<Mapping>();
        var byName = new Dictionary<string, Mapping>();
        foreach (var root in roots)
        {
            if (root.Type.IsRecursive)
            {
                // Only report types this mappers class would otherwise map
                if (IsAccessible(root.Type, mappersClass))
                {
                    diagnostics.Add(
                        new DiagnosticInfo(
                            Diagnostics.RecursiveType,
                            null,
                            new EquatableArray<string>(
                                [root.Type.NotAnnotatedDisplayName, mappersClass.DisplayName]
                            )
                        )
                    );
                }

                continue;
            }

            if (!IsAccessibleDeep(root, mappersClass))
            {
                continue;
            }

            foreach (var mapping in FindAllMappings(root))
            {
                if (forReading && mapping.Type.IsAnonymousType)
                {
                    continue;
                }

                var name = GetTypeIdentifierName(mapping.Type);
                if (byName.TryGetValue(name, out var existing))
                {
                    if (existing.Type.Key != mapping.Type.Key)
                    {
                        var diagnostic = new DiagnosticInfo(
                            Diagnostics.TypeNameCollision,
                            null,
                            new EquatableArray<string>(
                                [
                                    existing.Type.NotAnnotatedDisplayName,
                                    mapping.Type.NotAnnotatedDisplayName,
                                    mappersClass.DisplayName,
                                    name,
                                ]
                            )
                        );
                        if (!diagnostics.Contains(diagnostic))
                        {
                            diagnostics.Add(diagnostic);
                        }
                    }

                    continue;
                }

                byName.Add(name, mapping);

                if (
                    forReading
                    && mapping is { Technique: MappingTechnique.Default, Type.IsAbstractClass: true }
                )
                {
                    diagnostics.Add(
                        new DiagnosticInfo(
                            Diagnostics.AbstractType,
                            null,
                            new EquatableArray<string>(
                                [mapping.Type.NotAnnotatedDisplayName, mappersClass.DisplayName]
                            )
                        )
                    );
                    continue;
                }

                result.Add(mapping);
            }
        }

        return result.ToArray();
    }
}
