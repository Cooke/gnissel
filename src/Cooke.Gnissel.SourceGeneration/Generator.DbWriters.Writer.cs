using System.CodeDom.Compiler;
using Microsoft.CodeAnalysis;

namespace Cooke.Gnissel.SourceGeneration;

public partial class Generator
{
    private static void GenerateWriter(
        MappersClass mappersClass,
        IndentedTextWriter sourceWriter,
        Mapping mapping
    )
    {
        var type = mapping.Type;
        GenerateWriteMappersClassStart(mappersClass, sourceWriter);

        GenerateWriteMapperProperty(sourceWriter, type);

        if (type.IsValueType)
        {
            GenerateNullableWriterProperty(sourceWriter, type);
        }

        GenerateWriterDescriptors(mappersClass, sourceWriter, type);

        GenerateWriteMethod(type, mappersClass, sourceWriter);

        if (type.IsValueType)
        {
            WriteNullableWriteMethod(sourceWriter, type, mappersClass);
        }

        GenerateWriteMappersClassEnd(mappersClass, sourceWriter);
    }

    private static void GenerateWriterDescriptors(
        MappersClass mappersClass,
        IndentedTextWriter sourceWriter,
        TypeModel type
    )
    {
        sourceWriter.Write("private ImmutableArray<WriteDescriptor> ");
        sourceWriter.Write(GetCreateWriterDescriptorsName(type));
        sourceWriter.WriteLine("() => [");
        sourceWriter.Indent++;
        if (
            IsBuildIn(type)
            || type.IsEnum
            || IsCustomMapped(type)
            || GetMapTechnique(type) == MappingTechnique.AsIs
        )
        {
            sourceWriter.WriteLine("new UnspecifiedColumnWriteDescriptor()");
        }
        else if (type.IsTupleType)
        {
            var ctorParameters = type.CtorParameters;
            for (var i = 0; i < ctorParameters.Length; i++)
            {
                sourceWriter.Write("..");
                sourceWriter.Write(GetWriterPropertyName(ctorParameters[i].Type));
                sourceWriter.Write(".WriteDescriptors");
                if (i < ctorParameters.Length - 1)
                {
                    sourceWriter.WriteLine(",");
                }
            }
        }
        else
        {
            var props = type.WriteProperties;

            if (props.Length == 1 && IsBuildIn(props[0].Type))
            {
                sourceWriter.WriteLine("new UnspecifiedColumnWriteDescriptor()");
            }
            else
            {
                for (int i = 0; i < props.Length; i++)
                {
                    WriteSubWriterDescriptor(props[i]);
                    if (i < props.Length - 1)
                    {
                        sourceWriter.WriteLine(",");
                    }
                }
            }
        }

        sourceWriter.Indent--;
        sourceWriter.WriteLine("];");
        sourceWriter.WriteLine();

        void WriteSubWriterDescriptor(PropertyModel property)
        {
            sourceWriter.Write("..");
            sourceWriter.Write(GetWriterPropertyName(property.Type));
            sourceWriter.Write(".WriteDescriptors.Select(d => d.WithParent(NameProvider, ");
            if (property.ColumnName != null)
            {
                sourceWriter.WriteStringOrNull(property.ColumnName);
                sourceWriter.Write(", ");
            }
            sourceWriter.WriteStringOrNull(property.Name);
            sourceWriter.Write("))");
        }
    }

    private static string GetCreateWriterDescriptorsName(TypeModel type) =>
        $"Create{type.MappingIdentifierName}Descriptors";

    private static void GenerateNullableWriterProperty(
        IndentedTextWriter sourceWriter,
        TypeModel type
    )
    {
        if (!type.IsPublic)
        {
            sourceWriter.Write(type.AccessibilityText);
            sourceWriter.Write(" ");
        }

        sourceWriter.Write("ObjectWriter<");
        sourceWriter.Write(type.ToDisplayString());
        sourceWriter.Write("?> ");
        sourceWriter.Write(GetNullableWriterPropertyName(type));
        sourceWriter.WriteLine(" { get; init; }");
        sourceWriter.WriteLine();
    }

    private static void GenerateWriteMapperProperty(
        IndentedTextWriter sourceWriter,
        TypeModel type
    )
    {
        if (!type.IsPublic)
        {
            sourceWriter.Write(type.AccessibilityText);
            sourceWriter.Write(" ");
        }

        sourceWriter.Write("ObjectWriter<");
        sourceWriter.Write(type.ToDisplayString());
        sourceWriter.Write("> ");
        sourceWriter.Write(GetWriterPropertyName(type));
        sourceWriter.WriteLine(" { get; init; }");
        sourceWriter.WriteLine();
    }

    private static void GenerateWriteMappersClassStart(
        MappersClass mappersClass,
        IndentedTextWriter sourceWriter
    )
    {
        WritePartialMappersClassStart(mappersClass, sourceWriter);
        sourceWriter.WriteLine("public partial class DbWriters {");
        sourceWriter.Indent++;
    }

    private static void GenerateWriteMappersClassEnd(
        MappersClass mappersClass,
        IndentedTextWriter sourceWriter
    )
    {
        WritePartialMappersClassEnd(mappersClass, sourceWriter);
        sourceWriter.Indent--;
        sourceWriter.WriteLine("}");
    }

    private static string GetNullableWriterPropertyName(TypeModel type) =>
        $"{GetTypeIdentifierName(type)}NullableWriter";

    private static string GetWriterPropertyName(TypeModel type) =>
        GetWriterPropertyName(GetTypeIdentifierName(type));

    private static string GetWriterPropertyName(string typeIdentifierName) =>
        $"{typeIdentifierName}Writer";

    private static string GetWriteMethodName(TypeModel type) =>
        $"Write{GetTypeIdentifierName(type)}";

    private static string GetNullableWriteMethodName(TypeModel type) =>
        $"Write{GetTypeIdentifierName(type)}Nullable";
}
