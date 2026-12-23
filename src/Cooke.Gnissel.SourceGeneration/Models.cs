using Microsoft.CodeAnalysis;

namespace Cooke.Gnissel.SourceGeneration;

// The models in this file are what flows through the incremental pipeline. They hold no symbols, syntax or
// compilations (which would keep old compilations alive and never compare equal between runs), only
// strings and flags with value equality.

internal enum MappingTechnique
{
    Default,
    AsIs,
    AsString,
    AsInteger,
    Custom,
}

/// <summary>Everything the generator needs to know about a type that takes part in a mapping.</summary>
internal sealed record TypeModel
{
    /// <summary>Identity of the type, ignoring nullable annotations and tuple element names.</summary>
    public string Key { get; init; } = "";

    /// <summary>The type as written in generated code (corresponds to <c>ITypeSymbol.ToDisplayString()</c>).</summary>
    public string DisplayName { get; init; } = "";

    public string FullyQualifiedName { get; init; } = "";

    public string NotAnnotatedDisplayName { get; init; } = "";

    /// <summary>Name used for the generated members of this type, e.g. <c>User</c> in <c>UserReader</c>.</summary>
    public string IdentifierName { get; init; } = "";

    /// <summary><see cref="IdentifierName"/> of the type the mapping is generated for (see <see cref="MappingType"/>).</summary>
    public string MappingIdentifierName { get; init; } = "";

    public string? EnumUnderlyingTypeName { get; init; }

    public bool IsValueType { get; init; }

    public bool IsReferenceType { get; init; }

    public NullableAnnotation NullableAnnotation { get; init; }

    public bool IsTupleType { get; init; }

    public bool AllTupleElementsNullable { get; init; }

    public bool IsAbstractClass { get; init; }

    public bool IsEnum { get; init; }

    /// <summary>True for <c>Nullable&lt;T&gt;</c>; <see cref="NullableUnderlying"/> is then T.</summary>
    public bool IsNullableValueType { get; init; }

    public TypeModel? NullableUnderlying { get; init; }

    /// <summary>Types that are passed to and read from the database driver as is (System types, arrays).</summary>
    public bool IsBuildIn { get; init; }

    /// <summary>
    /// Set for a collection of single values that the driver may not support as is, and that is therefore
    /// written and read as an array of database values (<c>UserId[]</c>, <c>IReadOnlyList&lt;int&gt;</c>).
    /// </summary>
    public CollectionModel? Collection { get; init; }

    /// <summary>
    /// The widest accessibility (public, internal or private) a generated member exposing the type can have.
    /// </summary>
    public string AccessibilityText { get; init; } = "public";

    public bool IsPublic { get; init; }

    /// <summary>Declared private or protected: only reachable by a mappers class in the same containing type.</summary>
    public bool IsPrivate { get; init; }

    public string? ContainingTypeKey { get; init; }

    /// <summary>Technique from a [DbMap] attribute on the type, or the default for the kind of type.</summary>
    public MappingTechnique Technique { get; init; }

    public string? DbDataType { get; init; }

    /// <summary>
    /// The type the mapper is generated for: nullable value types are unwrapped and reference types are
    /// annotated as nullable. Null when that is this type itself.
    /// </summary>
    public TypeModel? MappingTypeOrNull { get; init; }

    public TypeModel MappingType => MappingTypeOrNull ?? this;

    public bool HasConstructor { get; init; }

    public EquatableArray<ReadParameterModel> CtorParameters { get; init; }

    /// <summary>Settable properties that are not set through the constructor.</summary>
    public EquatableArray<PropertyModel> InitProperties { get; init; }

    public EquatableArray<PropertyModel> WriteProperties { get; init; }

    /// <summary>A placeholder for a type that is a member of itself; it has no members.</summary>
    public bool IsRecursionStub { get; init; }

    /// <summary>True when expanding the members of the type never ends.</summary>
    public bool IsRecursive { get; init; }

    public string ToDisplayString() => DisplayName;

    public string ToNullableDisplayString() =>
        IsReferenceType && NullableAnnotation != NullableAnnotation.Annotated
        || IsValueType && !IsNullableValueType
            ? DisplayName + "?"
            : DisplayName;

    /// <summary>The members of the type are mapped by their own mappers (as opposed to one database value).</summary>
    public bool ExpandsToMembers =>
        !IsBuildIn && Technique == MappingTechnique.Default && HasConstructor;
}

internal enum CollectionElementKind
{
    /// <summary>A built-in type.</summary>
    Value,

    /// <summary>An enum, mapped with the technique of the enum or the mappers class.</summary>
    Enum,

    /// <summary>A type with one member of a built-in type.</summary>
    Wrapper,

    /// <summary>[DbMap(Technique = AsIs, DbTypeName = ...)]</summary>
    AsIs,
}

/// <param name="IsNative">An array or a List, which the driver supports when it supports the element.</param>
/// <param name="ReadMethod">The LINQ method that creates the collection when reading.</param>
/// <param name="ElementTypeName">The element type, without <c>?</c>.</param>
/// <param name="ValueTypeName">The type of the member of a wrapper, or the underlying type of an enum, without <c>?</c>.</param>
/// <param name="ValueIsNullable">The member of a wrapper is itself nullable.</param>
/// <param name="ReadMember">The property to set when a wrapper is not created through its constructor.</param>
/// <param name="WriteMember">The property that holds the value of a wrapper.</param>
internal sealed record CollectionModel(
    CollectionElementKind Kind,
    bool IsNative,
    string? ReadMethod,
    string ElementTypeName,
    bool ElementIsValueType,
    bool ElementIsNullable,
    MappingTechnique Technique,
    string? DbDataType,
    string ValueTypeName,
    bool ValueIsValueType,
    bool ValueIsNullable,
    string? ReadMember,
    string? WriteMember
);

/// <param name="ColumnName">Name from a [DbName] attribute on the parameter or its property.</param>
/// <param name="MemberName">The property the parameter corresponds to, or the parameter name.</param>
internal sealed record ReadParameterModel(
    string Name,
    TypeModel Type,
    string? ColumnName,
    string MemberName
);

/// <param name="ColumnName">Name from a [DbName] attribute.</param>
internal sealed record PropertyModel(string Name, TypeModel Type, string? ColumnName);

internal sealed record Mapping(TypeModel Type, MappingTechnique Technique, string? DbDataType)
{
    /// <summary>Two mappings with the same key produce the same mapper.</summary>
    public (string, MappingTechnique, string?) Key => (Type.Key, Technique, DbDataType);

    public static Mapping For(TypeModel type) =>
        new(type.MappingType, type.Technique, type.DbDataType);
}

internal sealed record ContainingTypeModel(string Name, string AccessibilityText);

internal sealed record MappersClass(
    string Name,
    string DisplayName,
    string SourceName,
    string? Namespace,
    // Outermost type first, the mappers class itself last
    EquatableArray<ContainingTypeModel> TypeChain,
    string? ContainingTypeKey,
    MappingTechnique EnumMappingTechnique,
    EquatableArray<Mapping> MappingsByAttributes,
    bool IsPartial
);

/// <summary>
/// Where a mappers class is declared. Kept apart from <see cref="MappersClass"/>: a location changes when
/// lines are added above it, which must not cause the mappers to be generated again.
/// </summary>
internal sealed record MappersClassLocation(string SourceName, LocationInfo? Location);
