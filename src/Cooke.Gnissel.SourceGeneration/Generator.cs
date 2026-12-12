using System.CodeDom.Compiler;
using System.Collections.Immutable;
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
            (context, _) =>
                new MappersClass(
                    (INamedTypeSymbol)context.TargetSymbol,
                    IsPartial(context.TargetNode),
                    context.TargetNode is TypeDeclarationSyntax declaration
                        ? declaration.Identifier.GetLocation()
                        : context.TargetNode.GetLocation()
                )
        );

        var readTypeUses = CreateReadTypeUsesProvider(initContext);

        var readTypes = readTypeUses
            // Currently indirect usage is not supported (unbound type parameters)
            .Where(use => use.Type is not ITypeParameterSymbol)
            .Select((use, _) => use.Type)
            .Collect();

        var generationPipeline = mappersPipeline
            .Combine(readTypes)
            .Combine(CreateAnonymousTypesProvider(initContext).Collect())
            .Combine(CreateWriteTypesProvider(initContext).Collect())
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
                foreach (var diagnostic in result.Diagnostics)
                {
                    context.ReportDiagnostic(diagnostic.ToDiagnostic());
                }

                foreach (var file in result.Files)
                {
                    context.AddSource(file.HintName, file.Source);
                }
            }
        );

        var typeParameterDiagnostics = readTypeUses
            .Where(use => use.Type is ITypeParameterSymbol)
            .Select(
                (use, _) =>
                    DiagnosticInfo.Create(
                        Diagnostics.TypeParameterQuery,
                        use.Location,
                        use.Type.Name
                    )
            );

        initContext.RegisterSourceOutput(
            typeParameterDiagnostics,
            static (context, diagnostic) => context.ReportDiagnostic(diagnostic.ToDiagnostic())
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
        ImmutableArray<ITypeSymbol> readTypes,
        ImmutableArray<ITypeSymbol> anonymousTypes,
        ImmutableArray<ITypeSymbol> writeTypes,
        CancellationToken cancellationToken
    )
    {
        var diagnostics = new List<DiagnosticInfo>();
        var files = new List<GeneratedFile>();

        if (!mappersClass.IsPartial)
        {
            diagnostics.Add(
                DiagnosticInfo.Create(
                    Diagnostics.MappersClassNotPartial,
                    mappersClass.Location,
                    mappersClass.Symbol.ToDisplayString(),
                    mappersClass.Symbol.Name
                )
            );
            return CreateResult(files, diagnostics);
        }

        try
        {
            var sourceName = GetSourceName(mappersClass.Symbol);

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
                .Select(CreateMapping)
                .Distinct(Mapping.TechniqueDbDataTypeTypeComparer)
                .Where(mapping => !ContainsCycle(mapping))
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
                DiagnosticInfo.Create(
                    Diagnostics.InternalError,
                    mappersClass.Location,
                    mappersClass.Symbol.ToDisplayString(),
                    $"{exception.GetType().Name}: {exception.Message}"
                )
            );
        }

        return CreateResult(files, diagnostics);
    }

    private static GenerationResult CreateResult(
        List<GeneratedFile> files,
        List<DiagnosticInfo> diagnostics
    ) =>
        new(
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
        ImmutableArray<ITypeSymbol> types,
        bool forReading,
        List<DiagnosticInfo> diagnostics
    )
    {
        var mappersName = mappersClass.Symbol.ToDisplayString();
        var roots = types
            .Select(CreateMapping)
            .Concat(mappersClass.MappingsByAttributes)
            .Distinct(Mapping.TechniqueDbDataTypeTypeComparer)
            .ToArray();

        var result = new List<Mapping>();
        var byName = new Dictionary<string, Mapping>();
        foreach (var root in roots)
        {
            if (ContainsCycle(root))
            {
                // Only report types this mappers class would otherwise map
                if (IsAccessible(root.Type, mappersClass.Symbol))
                {
                    diagnostics.Add(
                        DiagnosticInfo.Create(
                            Diagnostics.RecursiveType,
                            LocationOf(root.Type, mappersClass),
                            DisplayName(root.Type),
                            mappersName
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
                    if (!SymbolEqualityComparer.Default.Equals(existing.Type, mapping.Type))
                    {
                        var diagnostic = DiagnosticInfo.Create(
                            Diagnostics.TypeNameCollision,
                            LocationOf(mapping.Type, mappersClass),
                            DisplayName(existing.Type),
                            DisplayName(mapping.Type),
                            mappersName,
                            name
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
                    && mapping
                        is {
                            Technique: MappingTechnique.Default,
                            Type: { IsAbstract: true, TypeKind: TypeKind.Class }
                        }
                )
                {
                    diagnostics.Add(
                        DiagnosticInfo.Create(
                            Diagnostics.AbstractType,
                            LocationOf(mapping.Type, mappersClass),
                            DisplayName(mapping.Type),
                            mappersName
                        )
                    );
                    byName.Remove(name);
                    continue;
                }

                result.Add(mapping);
            }
        }

        return result.ToArray();
    }

    // Mappings of reference types are canonically annotated as nullable, which is noise in a message
    private static string DisplayName(ITypeSymbol type) =>
        type.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString();

    private static Location LocationOf(ITypeSymbol type, MappersClass mappersClass) =>
        type.Locations.FirstOrDefault(location => location.IsInSource) ?? mappersClass.Location;

    private static bool ContainsCycle(Mapping mapping) =>
        ContainsCycle(mapping, new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default));

    // Mirrors the traversal in FindAllMappings, which would never terminate for a recursive type
    private static bool ContainsCycle(Mapping mapping, HashSet<ITypeSymbol> path)
    {
        if (IsBuildIn(mapping.Type) || mapping.Technique != MappingTechnique.Default)
        {
            return false;
        }

        var ctorParameters = GetCtorParametersOrNull(mapping.Type);
        if (ctorParameters == null)
        {
            return false;
        }

        if (!path.Add(mapping.Type))
        {
            return true;
        }

        var memberTypes = ctorParameters
            .Select(parameter => parameter.Parameter.Type)
            .Concat(GetInitializeProperties(mapping.Type, ctorParameters).Select(p => p.Type));
        foreach (var memberType in memberTypes)
        {
            if (ContainsCycle(CreateMapping(memberType), path))
            {
                return true;
            }
        }

        path.Remove(mapping.Type);
        return false;
    }
}
