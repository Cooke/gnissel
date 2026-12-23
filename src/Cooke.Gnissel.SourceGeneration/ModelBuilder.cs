using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;

namespace Cooke.Gnissel.SourceGeneration;

/// <summary>
/// Turns symbols into <see cref="TypeModel"/>s. This is the only place where the generator reads symbols,
/// and it runs in the first step of the pipeline.
/// </summary>
internal static class ModelBuilder
{
    // The same type is typically found at many call sites: build its model once per compilation. The table
    // does not keep the compilation alive.
    private static readonly ConditionalWeakTable<
        Compilation,
        ConcurrentDictionary<ITypeSymbol, TypeModel>
    > Cache = new();

    public static TypeModel Build(ITypeSymbol type, Compilation compilation)
    {
        var cache = Cache.GetValue(
            compilation,
            _ => new ConcurrentDictionary<ITypeSymbol, TypeModel>(
                SymbolEqualityComparer.IncludeNullability
            )
        );
        return Build(
            type,
            cache,
            new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default),
            out _
        );
    }

    public static Mapping BuildMapping(
        ITypeSymbol type,
        AttributeData mapAttribute,
        Compilation compilation
    )
    {
        ReadMapAttribute(mapAttribute, out var technique, out var dbDataType);
        return new Mapping(Build(type, compilation).MappingType, technique, dbDataType);
    }

    private static TypeModel Build(
        ITypeSymbol type,
        ConcurrentDictionary<ITypeSymbol, TypeModel> cache,
        HashSet<ITypeSymbol> path,
        out bool containsStub
    )
    {
        containsStub = false;
        if (cache.TryGetValue(type, out var cached))
        {
            return cached;
        }

        var isBuildIn = IsBuildIn(type);
        var mappingSymbol = AdjustNull(Unwrap(type));
        var isOwnMappingType = SymbolEqualityComparer.IncludeNullability.Equals(
            mappingSymbol,
            type
        );
        var mapAttribute = FindMapAttribute(Unwrap(type));

        TypeModel? nullableUnderlying = null;
        if (type is INamedTypeSymbol { Name: "Nullable", TypeArguments.Length: 1 } nullable)
        {
            nullableUnderlying = Build(nullable.TypeArguments[0], cache, path, out var stub);
            containsStub |= stub;
        }

        TypeModel? mappingType = null;
        if (!isOwnMappingType)
        {
            mappingType = Build(mappingSymbol, cache, path, out var stub);
            containsStub |= stub;
        }

        var model = new TypeModel
        {
            Key = GetKey(type),
            DisplayName = type.ToDisplayString(),
            FullyQualifiedName = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            NotAnnotatedDisplayName = type.WithNullableAnnotation(NullableAnnotation.NotAnnotated)
                .ToDisplayString(),
            IdentifierName = GetTypeIdentifierName(type),
            MappingIdentifierName = GetTypeIdentifierName(AdjustNull(type)),
            EnumUnderlyingTypeName = (type as INamedTypeSymbol)
                ?.EnumUnderlyingType
                ?.ToDisplayString(),
            IsValueType = type.IsValueType,
            IsReferenceType = type.IsReferenceType,
            NullableAnnotation = type.NullableAnnotation,
            IsTupleType = type.IsTupleType,
            AllTupleElementsNullable =
                type is INamedTypeSymbol { IsTupleType: true } tuple
                && tuple.TupleElements.All(e =>
                    IsNullableValueType(e.Type)
                    || e.Type
                        is { IsReferenceType: true, NullableAnnotation: NullableAnnotation.Annotated }
                ),
            IsAbstractClass = type is { IsAbstract: true, TypeKind: TypeKind.Class },
            IsEnum = type.TypeKind == TypeKind.Enum,
            IsNullableValueType = IsNullableValueType(type),
            NullableUnderlying = nullableUnderlying,
            IsBuildIn = isBuildIn,
            Collection = isBuildIn ? GetCollection(type) : null,
            AccessibilityText = AccessibilityToString(MemberAccessibility(type)),
            IsPublic = MemberAccessibility(type) == Accessibility.Public,
            IsPrivate = Narrow(EffectiveAccessibility(type)) == Accessibility.Private,
            ContainingTypeKey = type.ContainingType is null ? null : GetKey(type.ContainingType),
            MappingTypeOrNull = mappingType,
        };

        if (path.Contains(type))
        {
            // The type is a member of itself. The stub is never used to generate a mapper: every type that
            // leads here by expanding members is marked as recursive and reported.
            containsStub = true;
            ReadTechnique(type, mapAttribute, out var stubTechnique, out _);
            return model with { IsRecursionStub = true, Technique = stubTechnique };
        }

        var readParameters = isBuildIn ? null : GetCtorParametersOrNull(type);
        ReadTechnique(type, mapAttribute, out var technique, out var dbDataType);
        model = model with
        {
            Technique = technique,
            DbDataType = dbDataType,
            HasConstructor = readParameters != null,
        };

        if (!isBuildIn && !model.IsEnum)
        {
            path.Add(type);

            var anyMemberStub = false;
            TypeModel Member(ITypeSymbol memberType)
            {
                var member = Build(memberType, cache, path, out var stub);
                anyMemberStub |= stub;
                return member;
            }

            var ctorParameters = (readParameters ?? [])
                .Select(p => new ReadParameterModel(
                    p.Parameter.Name,
                    Member(p.Parameter.Type),
                    GetColumnName(p.Parameter, p.Property),
                    p.Property?.Name ?? p.Parameter.Name
                ))
                .ToArray();

            var initProperties = GetInitializeProperties(type, readParameters)
                .Select(p => new PropertyModel(
                    p.Name,
                    Member(p.Type),
                    GetColumnName(p)
                ))
                .ToArray();

            var writeProperties = GetWriteProperties(type, readParameters)
                .Select(p => new PropertyModel(
                    p.Name,
                    Member(p.Type),
                    GetColumnName(
                        p,
                        readParameters
                            ?.FirstOrDefault(x =>
                                x.Parameter.Name.Equals(
                                    p.Name,
                                    StringComparison.InvariantCultureIgnoreCase
                                )
                            )
                            ?.Parameter
                    )
                ))
                .ToArray();

            path.Remove(type);
            containsStub |= anyMemberStub;

            model = model with
            {
                CtorParameters = new EquatableArray<ReadParameterModel>(ctorParameters),
                InitProperties = new EquatableArray<PropertyModel>(initProperties),
                WriteProperties = new EquatableArray<PropertyModel>(writeProperties),
            };

            if (model.ExpandsToMembers)
            {
                var memberTypes = ctorParameters
                    .Select(x => x.Type)
                    .Concat(initProperties.Select(x => x.Type));
                model = model with
                {
                    IsRecursive = memberTypes.Any(member =>
                        member.MappingType.IsRecursionStub || member.MappingType.IsRecursive
                    ),
                };
            }
        }

        // A model containing a stub depends on where the traversal started, so it is not shared
        if (!containsStub)
        {
            cache.TryAdd(type, model);
        }

        return model;
    }

    private static ITypeSymbol Unwrap(ITypeSymbol type) =>
        type is INamedTypeSymbol { Name: "Nullable", TypeArguments.Length: 1 } nullable
            ? nullable.TypeArguments[0]
            : type;

    private static AttributeData? FindMapAttribute(ITypeSymbol type) =>
        type.GetAttributes().FirstOrDefault(x => x.AttributeClass?.Name == "DbMapAttribute");

    private static void ReadTechnique(
        ITypeSymbol type,
        AttributeData? mapAttribute,
        out MappingTechnique technique,
        out string? dbDataType
    )
    {
        // [DbMap] on the underlying type also applies to T?
        type = Unwrap(type);
        if (mapAttribute != null)
        {
            ReadMapAttribute(mapAttribute, out technique, out dbDataType);
            return;
        }

        dbDataType = null;
        technique =
            !IsBuildIn(type)
            && !type.IsTupleType
            && type.TypeKind != TypeKind.Enum
            && GetCtorParametersOrNull(type) == null
                ? MappingTechnique.Custom
                : MappingTechnique.Default;
    }

    private static void ReadMapAttribute(
        AttributeData mapAttribute,
        out MappingTechnique technique,
        out string? dbDataType
    )
    {
        technique = MappingTechnique.Default;
        dbDataType = null;
        foreach (var argument in mapAttribute.NamedArguments)
        {
            switch (argument.Key)
            {
                case "Technique":
                    technique = (MappingTechnique)argument.Value.Value!;
                    break;

                case "DbTypeName":
                    dbDataType = (string?)argument.Value.Value;
                    break;
            }
        }
    }

    public static string GetKey(ITypeSymbol type) =>
        type switch
        {
            IArrayTypeSymbol array => GetKey(array.ElementType) + "[]",
            INamedTypeSymbol { Name: "Nullable", TypeArguments.Length: 1 } nullable
                when nullable.ContainingNamespace?.Name == "System" => GetKey(
                    nullable.TypeArguments[0]
                ) + "?",
            INamedTypeSymbol { IsTupleType: true } tuple => "("
                + string.Join(",", tuple.TupleElements.Select(e => GetKey(e.Type)))
                + ")",
            INamedTypeSymbol { TypeArguments.Length: > 0 } generic => generic.ConstructedFrom.ToDisplayString(
                SymbolDisplayFormat.FullyQualifiedFormat
            )
                + "<"
                + string.Join(",", generic.TypeArguments.Select(GetKey))
                + ">",
            _ => type.WithNullableAnnotation(NullableAnnotation.NotAnnotated)
                .ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
        };

    public static string GetSourceName(INamedTypeSymbol type)
    {
        var name = type.Name;
        for (
            var containing = type.ContainingType;
            containing != null;
            containing = containing.ContainingType
        )
        {
            name = containing.Name + "." + name;
        }

        // Hint names must be unique per compilation, so the namespace is part of the name
        return type.ContainingNamespace is { IsGlobalNamespace: false } ns
            ? ns.ToDisplayString() + "." + name
            : name;
    }

    private static string GetTypeIdentifierName(ITypeSymbol type)
    {
        // Must match the name of the nullable mapper generated for the underlying type, also when that
        // type is nested (the containing type is part of its name)
        if (type is INamedTypeSymbol { Name: "Nullable", TypeArguments.Length: 1 } nullable)
        {
            return GetTypeIdentifierName(nullable.TypeArguments[0]) + "Nullable";
        }

        var baseName = GetBaseName(type);

        if (type.ContainingType != null)
        {
            return GetTypeIdentifierName(type.ContainingType) + baseName;
        }

        return baseName;

        static string GetBaseName(ITypeSymbol type) =>
            type switch
            {
                INamedTypeSymbol { Name: "Nullable" } nullableType => GetBaseName(
                    nullableType.TypeArguments[0]
                ) + "Nullable",

                IArrayTypeSymbol arrayType => GetBaseName(arrayType.ElementType) + "Array",

                INamedTypeSymbol { IsTupleType: true } tupleType => string.Join(
                    "",
                    tupleType.TypeArguments.Select(GetBaseName)
                ),

                _ => string.Join(
                    "",
                    type.ToDisplayParts(SymbolDisplayFormat.MinimallyQualifiedFormat)
                        .Select(x => x.Symbol?.Name)
                        .Where(x => !string.IsNullOrEmpty(x))
                ),
            };
    }

    // An array has no accessibility of its own; it is as accessible as its element type
    private static Accessibility EffectiveAccessibility(ITypeSymbol type) =>
        type is IArrayTypeSymbol array
            ? EffectiveAccessibility(array.ElementType)
            : type.DeclaredAccessibility;

    /// <summary>
    /// The widest accessibility (public, internal or private) that a generated member exposing the type can
    /// have: the narrowest of the type itself, the types it is nested in, its type arguments (tuples) and its
    /// element type (arrays).
    /// </summary>
    private static Accessibility MemberAccessibility(ITypeSymbol type)
    {
        if (type is IArrayTypeSymbol array)
        {
            return MemberAccessibility(array.ElementType);
        }

        if (type is ITypeParameterSymbol)
        {
            return Accessibility.Public;
        }

        var result = Narrow(type.DeclaredAccessibility);
        if (type.ContainingType is { } containingType)
        {
            result = Narrowest(result, MemberAccessibility(containingType));
        }

        if (type is INamedTypeSymbol named)
        {
            foreach (var typeArgument in named.TypeArguments)
            {
                result = Narrowest(result, MemberAccessibility(typeArgument));
            }
        }

        return result;
    }

    // Protected types are only reachable from the containing type, like private ones
    private static Accessibility Narrow(Accessibility accessibility) =>
        accessibility switch
        {
            Accessibility.Public or Accessibility.NotApplicable => Accessibility.Public,
            Accessibility.Internal or Accessibility.ProtectedOrInternal => Accessibility.Internal,
            _ => Accessibility.Private,
        };

    private static Accessibility Narrowest(Accessibility a, Accessibility b) =>
        a == Accessibility.Private || b == Accessibility.Private ? Accessibility.Private
        : a == Accessibility.Internal || b == Accessibility.Internal ? Accessibility.Internal
        : Accessibility.Public;

    public static string AccessibilityToString(Accessibility accessibility) =>
        accessibility switch
        {
            Accessibility.Public => "public",
            Accessibility.Private => "private",
            Accessibility.Protected => "protected",
            Accessibility.ProtectedAndInternal => "private protected",
            Accessibility.ProtectedOrInternal => "protected internal",
            _ => "internal",
        };

    private static ITypeSymbol AdjustNull(ITypeSymbol type)
    {
        return type switch
        {
            INamedTypeSymbol { Name: "Nullable", TypeArguments.Length: 1 } nullable =>
                nullable.TypeArguments[0],

            INamedTypeSymbol { IsTupleType: true } tupleType => tupleType.ConstructedFrom.Construct(
                tupleType
                    .TupleElements.Select(x => x.Type.IsReferenceType ? AdjustNull(x.Type) : x.Type)
                    .ToArray()
            ),

            // Includes oblivious (None) symbols, e.g. from GetDeclaredSymbol on a [DbMap] type,
            // so every reference type mapping is canonically annotated
            { IsReferenceType: true, NullableAnnotation: not NullableAnnotation.Annotated } =>
                type.WithNullableAnnotation(NullableAnnotation.Annotated),

            _ => type,
        };
    }

    private static bool IsNullableValueType(ITypeSymbol type) => type is { Name: "Nullable" };

    // Arrays (e.g. int[] for "= ANY({ids})") are passed to the database driver as is
    private static bool IsBuildIn(ITypeSymbol type) =>
        type is IArrayTypeSymbol
        || GetRootNamespace(type)?.StartsWith("System") == true && !type.IsTupleType;

    /// <summary>
    /// Describes a collection whose elements are one database value each. Null for other types, for collections
    /// of types with several members, and for those that the driver supports as they are (<c>int[]</c>).
    /// </summary>
    private static CollectionModel? GetCollection(ITypeSymbol type)
    {
        ITypeSymbol element;
        var isNative = false;
        string? readMethod;
        switch (type)
        {
            case IArrayTypeSymbol { Rank: 1 } array:
                element = array.ElementType;
                isNative = true;
                readMethod = "ToArray";
                break;

            case INamedTypeSymbol { TypeArguments.Length: 1 } named
                when named.ContainingNamespace.ToDisplayString()
                    is "System.Collections.Generic"
                        or "System.Collections.Immutable"
                    && named
                        .AllInterfaces.Append(named)
                        .Any(x =>
                            x.OriginalDefinition.SpecialType
                                == SpecialType.System_Collections_Generic_IEnumerable_T
                            && SymbolEqualityComparer.Default.Equals(
                                x.TypeArguments[0],
                                named.TypeArguments[0]
                            )
                        ):
                element = named.TypeArguments[0];
                isNative = named.Name == "List";
                readMethod = named.Name switch
                {
                    "List" => "ToList",
                    "IEnumerable"
                    or "ICollection"
                    or "IList"
                    or "IReadOnlyCollection"
                    or "IReadOnlyList" => "ToArray",
                    "HashSet" or "ISet" or "IReadOnlySet" => "ToHashSet",
                    "ImmutableArray" => "ToImmutableArray",
                    "ImmutableList" or "IImmutableList" => "ToImmutableList",
                    "ImmutableHashSet" or "IImmutableSet" => "ToImmutableHashSet",
                    _ => null,
                };
                break;

            default:
                return null;
        }

        var elementIsNullable =
            IsNullableValueType(element)
            || element
                is { IsReferenceType: true, NullableAnnotation: NullableAnnotation.Annotated };
        element = Unwrap(element);
        var elementName = TypeName(element);
        ReadTechnique(element, FindMapAttribute(element), out var technique, out var dbDataType);

        CollectionModel Create(
            CollectionElementKind kind,
            ITypeSymbol value,
            string? readMember = null,
            string? writeMember = null
        ) =>
            new(
                kind,
                isNative,
                readMethod,
                elementName,
                element.IsValueType,
                elementIsNullable,
                technique,
                dbDataType,
                TypeName(Unwrap(value)),
                Unwrap(value).IsValueType,
                IsNullableValueType(value)
                    || value
                        is { IsReferenceType: true, NullableAnnotation: NullableAnnotation.Annotated },
                readMember,
                writeMember
            );

        if (technique == MappingTechnique.AsIs && !IsBuildIn(element))
        {
            return isNative && dbDataType is null
                ? null
                : Create(CollectionElementKind.AsIs, element);
        }

        if (element is INamedTypeSymbol { EnumUnderlyingType: { } underlying } && !IsBuildIn(element))
        {
            return technique == MappingTechnique.Custom
                ? null
                : Create(CollectionElementKind.Enum, underlying);
        }

        if (IsBuildIn(element))
        {
            return isNative ? null : Create(CollectionElementKind.Value, element);
        }

        if (technique != MappingTechnique.Default || element.IsTupleType)
        {
            return null;
        }

        // The same rule as for a single value: exactly one member, of a built-in type
        var ctorParameters = GetCtorParametersOrNull(element);
        var initProperties = GetInitializeProperties(element, ctorParameters);
        var writeProperties = GetWriteProperties(element, ctorParameters);
        if (
            writeProperties.Length != 1
            || (ctorParameters?.Length ?? 0) + initProperties.Length != 1
            || !IsBuildIn(writeProperties[0].Type)
            || writeProperties[0].Type is IArrayTypeSymbol
            || GetCollection(writeProperties[0].Type) != null
        )
        {
            return null;
        }

        return Create(
            CollectionElementKind.Wrapper,
            writeProperties[0].Type,
            initProperties.FirstOrDefault()?.Name,
            writeProperties[0].Name
        );

        static string TypeName(ITypeSymbol type) =>
            type.WithNullableAnnotation(NullableAnnotation.NotAnnotated)
                .ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
    }

    private static string? GetRootNamespace(ITypeSymbol typeSymbol)
    {
        var containingNamespace = typeSymbol.ContainingNamespace;
        while (containingNamespace?.ContainingNamespace is { IsGlobalNamespace: false })
        {
            containingNamespace = containingNamespace.ContainingNamespace;
        }

        return containingNamespace?.Name;
    }

    private sealed class ReadParameter(IParameterSymbol parameter, IPropertySymbol? property)
    {
        public IParameterSymbol Parameter { get; } = parameter;

        public IPropertySymbol? Property { get; } = property;
    }

    private static ReadParameter[]? GetCtorParametersOrNull(ITypeSymbol type) =>
        type.GetMembers(".ctor")
            .Where(x => x.DeclaredAccessibility != Accessibility.Private)
            .Cast<IMethodSymbol>()
            .OrderByDescending(x => x.Parameters.Length)
            .FirstOrDefault()
            ?.Parameters.Select(p => new ReadParameter(
                p,
                type.GetMembers()
                    .OfType<IPropertySymbol>()
                    .FirstOrDefault(x =>
                        x.Name.Equals(p.Name, StringComparison.InvariantCultureIgnoreCase)
                    )
            ))
            .ToArray();

    private static IPropertySymbol[] GetInitializeProperties(
        ITypeSymbol type,
        ReadParameter[]? ctorParameters
    ) =>
        type.GetMembers()
            .OfType<IPropertySymbol>()
            .Where(x =>
                x.SetMethod is { DeclaredAccessibility: Accessibility.Public }
                && ctorParameters
                    ?.Select(p => p.Parameter.Name)
                    .Contains(x.Name, StringComparer.InvariantCultureIgnoreCase) != true
            )
            .ToArray();

    private static IPropertySymbol[] GetWriteProperties(
        ITypeSymbol type,
        ReadParameter[]? ctorParameters
    ) =>
        type.GetMembers()
            .OfType<IPropertySymbol>()
            .Where(x =>
                x.DeclaredAccessibility == Accessibility.Public
                && !x.IsStatic
                && (
                    x
                        is {
                            IsReadOnly: false,
                            SetMethod.DeclaredAccessibility: Accessibility.Public
                        }
                    || ctorParameters?.Any(ctorParam =>
                        SymbolEqualityComparer.Default.Equals(ctorParam.Property, x)
                    ) == true
                )
            )
            .ToArray();

    private static string? GetColumnName(ISymbol symbol1, ISymbol? symbol2 = null)
    {
        var nameAttribute =
            symbol1.GetAttributes().FirstOrDefault(x => x.AttributeClass?.Name == "DbNameAttribute")
            ?? symbol2
                ?.GetAttributes()
                .FirstOrDefault(x => x.AttributeClass?.Name == "DbNameAttribute");
        return nameAttribute?.ConstructorArguments.First().Value as string;
    }
}
