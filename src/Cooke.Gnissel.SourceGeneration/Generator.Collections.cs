using System.CodeDom.Compiler;

namespace Cooke.Gnissel.SourceGeneration;

// Collections of single values are written and read as arrays of what the driver supports: UserId[] as int[],
// an enum mapped AsString as string[], IReadOnlyList<int> as int[].
public partial class Generator
{
    /// <summary>The conversion of a collection, or null when the driver gets it as it is.</summary>
    private static CollectionModel? GetConvertedCollection(TypeModel type, MappersClass mappersClass) =>
        type.Collection is { } collection
        && !(
            collection is { IsNative: true, Kind: CollectionElementKind.Enum }
            && GetEnumTechnique(collection.Technique, mappersClass) == MappingTechnique.AsIs
        )
            ? collection
            : null;

    // [DbMap(Technique = ...)] on the enum takes precedence over the default of the mappers class
    private static MappingTechnique GetEnumTechnique(
        MappingTechnique technique,
        MappersClass mappersClass
    ) =>
        technique is MappingTechnique.AsString or MappingTechnique.AsInteger
            ? technique
            : mappersClass.EnumMappingTechnique;

    /// <summary>The integer type an enum is written as: int, unless its values may not fit.</summary>
    private static string GetWrittenIntegerType(string underlyingType) =>
        underlyingType is "long" or "uint" ? "long" : "int";

    private static void GenerateWriteCollection(
        CollectionModel collection,
        MappersClass mappersClass,
        IndentedTextWriter sourceWriter
    )
    {
        // Null elements are kept as NULL. The elements of a collection of a reference type can be null at run time
        // whatever the annotation says.
        var nullable = collection.ElementIsNullable || !collection.ElementIsValueType ? "?" : "";
        var element = collection.Kind switch
        {
            CollectionElementKind.Wrapper => $"x{nullable}.{collection.WriteMember}",
            CollectionElementKind.Enum => GetEnumTechnique(collection.Technique, mappersClass) switch
            {
                MappingTechnique.AsString => $"x{nullable}.ToString()",
                MappingTechnique.AsInteger =>
                    $"({GetWrittenIntegerType(collection.ValueTypeName)}{nullable})x",
                _ => null,
            },
            _ => null,
        };

        sourceWriter.Write("parameterWriter.Write(value?");
        if (element != null)
        {
            sourceWriter.Write($".Select(x => {element})");
        }

        sourceWriter.Write(".ToArray()");
        if (collection is { Kind: CollectionElementKind.AsIs, DbDataType: { } dbDataType })
        {
            sourceWriter.Write($", \"{dbDataType}[]\"");
        }

        sourceWriter.WriteLine(");");
    }

    /// <summary>Generates the expression that reads the collection, or null when the column is NULL.</summary>
    private static void GenerateReadCollection(
        CollectionModel collection,
        MappersClass mappersClass,
        IndentedTextWriter sourceWriter
    )
    {
        var technique = GetEnumTechnique(collection.Technique, mappersClass);
        var (valueType, valueIsValueType) = collection.Kind switch
        {
            CollectionElementKind.Wrapper => (collection.ValueTypeName, collection.ValueIsValueType),
            CollectionElementKind.Enum when technique == MappingTechnique.AsString => ("string", false),
            CollectionElementKind.Enum when technique == MappingTechnique.AsInteger => (
                collection.ValueTypeName,
                true
            ),
            _ => (collection.ElementTypeName, collection.ElementIsValueType),
        };
        var valueIsNullable = collection.ElementIsNullable || collection.ValueIsNullable;
        var value = valueIsNullable && valueIsValueType ? "x.Value" : "x";
        var element = collection.Kind switch
        {
            CollectionElementKind.Wrapper when collection.ReadMember is { } member =>
                $"new {collection.ElementTypeName} {{ {member} = {(collection.ValueIsNullable ? "x" : value)} }}",
            CollectionElementKind.Wrapper =>
                $"new {collection.ElementTypeName}({(collection.ValueIsNullable ? "x" : value)})",
            CollectionElementKind.Enum when technique == MappingTechnique.AsString =>
                $"Enum.Parse<{collection.ElementTypeName}>(x)",
            CollectionElementKind.Enum when technique == MappingTechnique.AsInteger =>
                $"({collection.ElementTypeName}){value}",
            _ => null,
        };
        if (element != null && collection.ElementIsNullable)
        {
            var nullableType = collection.ElementTypeName + (collection.ElementIsValueType ? "?" : "");
            element = $"x is null ? ({nullableType})null : {element}";
        }

        sourceWriter.Write("reader.GetValueOrNull<");
        sourceWriter.Write(valueType);
        sourceWriter.Write(valueIsNullable && valueIsValueType ? "?[]" : "[]");
        sourceWriter.Write(">(ordinalReader.Read())");
        if (element != null)
        {
            sourceWriter.Write($"?.Select(x => {element})");
            sourceWriter.Write($".{collection.ReadMethod}()");
        }
        else if (collection.ReadMethod != "ToArray")
        {
            sourceWriter.Write($"?.{collection.ReadMethod}()");
        }
    }
}
