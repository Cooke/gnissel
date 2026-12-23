using System.CodeDom.Compiler;
using Microsoft.CodeAnalysis;

namespace Cooke.Gnissel.SourceGeneration;

public partial class Generator
{
    private static void WriteNullableWriteMethod(
        IndentedTextWriter sourceWriter,
        TypeModel type,
        MappersClass mappersClass
    )
    {
        sourceWriter.Write("private void ");
        sourceWriter.Write(GetNullableWriteMethodName(type));
        sourceWriter.Write("(");
        sourceWriter.Write(type.ToDisplayString());
        sourceWriter.WriteLine("? value, IParameterWriter parameterWriter) {");
        sourceWriter.Indent++;

        GenerateWriteMethodBody(type, mappersClass, sourceWriter);

        sourceWriter.Indent--;
        sourceWriter.WriteLine("}");
    }

    private static void GenerateWriteMethod(
        TypeModel type,
        MappersClass mappersClass,
        IndentedTextWriter sourceWriter
    )
    {
        sourceWriter.Write("private void ");
        sourceWriter.Write(GetWriteMethodName(type));
        sourceWriter.Write("(");
        sourceWriter.Write(
            type.IsReferenceType ? type.ToNullableDisplayString() : type.ToDisplayString()
        );
        sourceWriter.WriteLine(" value, IParameterWriter parameterWriter) {");
        sourceWriter.Indent++;

        if (type.IsValueType)
        {
            sourceWriter.Write(GetNullableWriterPropertyName(type));
            sourceWriter.WriteLine(".Write(value, parameterWriter);");
        }
        else
        {
            GenerateWriteMethodBody(type, mappersClass, sourceWriter);
        }

        sourceWriter.Indent--;
        sourceWriter.WriteLine("}");
        sourceWriter.WriteLine();
    }

    private static void GenerateWriteMethodBody(
        TypeModel type,
        MappersClass mappersClass,
        IndentedTextWriter sourceWriter
    )
    {
        if (GetConvertedCollection(type, mappersClass) is { } collection)
        {
            GenerateWriteCollection(collection, mappersClass, sourceWriter);
        }
        else if (IsBuildIn(type))
        {
            sourceWriter.Write("parameterWriter.Write(value");
            sourceWriter.WriteLine(");");
        }
        else if (type is { Technique: MappingTechnique.AsIs, DbDataType: var dbDataType })
        {
            sourceWriter.Write("parameterWriter.Write(value");
            sourceWriter.Write(dbDataType is not null ? $", \"{dbDataType}\"" : string.Empty);
            sourceWriter.WriteLine(");");
        }
        else if (type.IsEnum)
        {
            switch (GetEnumTechnique(type.Technique, mappersClass))
            {
                case MappingTechnique.AsIs:
                    sourceWriter.WriteLine("parameterWriter.Write(value);");
                    break;

                case MappingTechnique.AsString:
                    // value is a nullable enum here: null must be written as NULL, not as an empty string
                    sourceWriter.WriteLine("parameterWriter.Write(value?.ToString());");
                    break;

                case MappingTechnique.AsInteger:
                    sourceWriter.WriteLine(
                        $"parameterWriter.Write(({GetWrittenIntegerType(type.EnumUnderlyingTypeName!)}?)value);"
                    );
                    break;

                default:
                    throw new ArgumentOutOfRangeException();
            }
        }
        else
        {
            var props = type.WriteProperties;

            foreach (var prop in props)
            {
                sourceWriter.Write(
                    prop.Type.IsValueType && !IsNullableValueType(prop.Type)
                        ? GetNullableWriterPropertyName(prop.Type)
                        : GetWriterPropertyName(prop.Type)
                );
                sourceWriter.Write(".Write(value?.");
                sourceWriter.Write(prop.Name);
                sourceWriter.WriteLine(", parameterWriter);");
            }
        }
    }
}
