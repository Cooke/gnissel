using System.CodeDom.Compiler;
using Microsoft.CodeAnalysis;

namespace Cooke.Gnissel.SourceGeneration;

public partial class Generator
{
    private void GenerateReadMethod(
        TypeModel type,
        MappersClass mappersClass,
        IndentedTextWriter sourceWriter
    )
    {
        sourceWriter.Write("private ");
        sourceWriter.Write(
            type.IsReferenceType && type.NullableAnnotation != NullableAnnotation.Annotated
                ? type.ToDisplayString() + "?"
                : type.ToDisplayString()
        );
        sourceWriter.Write(" ");
        sourceWriter.Write(GetReadMethodName(type));
        sourceWriter.WriteLine("(DbDataReader reader, OrdinalReader ordinalReader) {");
        sourceWriter.Indent++;

        if (type.IsValueType)
        {
            sourceWriter.Write("return ");
            sourceWriter.Write(GetNullableReaderPropertyName(type));
            sourceWriter.Write(".Read(reader, ordinalReader) ?? ");
            // A tuple whose elements are all nullable is read as null when every column is NULL;
            // for the non-nullable tuple that is a valid value with all elements null.
            var allElementsNullable = type.AllTupleElementsNullable;
            sourceWriter.WriteLine(
                allElementsNullable
                    ? "default;"
                    : "throw new InvalidOperationException(\"Expected non-null value\");"
            );
        }
        else
        {
            GenerateReadMethodBody(type, mappersClass, sourceWriter);
        }

        sourceWriter.Indent--;
        sourceWriter.WriteLine("}");
        sourceWriter.WriteLine();
    }

    private static void GenerateReadMethodBody(
        TypeModel type,
        MappersClass mappersClass,
        IndentedTextWriter sourceWriter
    )
    {
        if (IsBuildIn(type) || GetMapTechnique(type) == MappingTechnique.AsIs)
        {
            sourceWriter.Write("return ");
            GenerateNativeReadCall(type, mappersClass, sourceWriter);
            sourceWriter.WriteLine(";");
        }
        else if (type.EnumUnderlyingTypeName is { } underlyingEnumType)
        {
            switch (GetEnumTechnique(type.Technique, mappersClass))
            {
                case MappingTechnique.AsIs:
                    sourceWriter.Write("return reader.GetNullableValue<");
                    sourceWriter.Write(type.ToDisplayString());
                    sourceWriter.WriteLine(">(ordinalReader.Read());");
                    break;

                case MappingTechnique.AsString:
                    sourceWriter.WriteLine(
                        "var str = reader.GetValueOrNull<string>(ordinalReader.Read());"
                    );
                    sourceWriter.Write("return str is null ? null : ");
                    sourceWriter.Write("Enum.Parse<");
                    sourceWriter.Write(type.ToDisplayString());
                    sourceWriter.WriteLine(">(str);");
                    break;

                case MappingTechnique.AsInteger:
                    sourceWriter.Write("var val = reader.GetNullableValue<");
                    sourceWriter.Write(underlyingEnumType);
                    sourceWriter.WriteLine(">(ordinalReader.Read());");
                    sourceWriter.Write("return val is null ? null : ");
                    sourceWriter.Write("(");
                    sourceWriter.Write(type.ToDisplayString());
                    sourceWriter.WriteLine(")val;");
                    break;

                default:
                    throw new ArgumentOutOfRangeException();
            }
        }
        else
        {
            var ctorParameters = type.CtorParameters;
            var initializeProperties = type.InitProperties;

            foreach (var parameter in ctorParameters)
            {
                sourceWriter.Write("var ");
                sourceWriter.Write(parameter.Name);
                sourceWriter.Write(" = ");
                GenerateReadCall(parameter.Type, mappersClass, sourceWriter);
                sourceWriter.WriteLine(";");
            }

            foreach (var property in initializeProperties)
            {
                sourceWriter.Write("var ");
                sourceWriter.Write(property.Name);
                sourceWriter.Write(" = ");
                GenerateReadCall(property.Type, mappersClass, sourceWriter);
                sourceWriter.WriteLine(";");
            }

            sourceWriter.WriteLine();

            if (ctorParameters.Length > 0)
            {
                sourceWriter.Write("if (");
                var paramsAndProps = ctorParameters
                    .Select(x => x.Name)
                    .Concat(initializeProperties.Select(x => x.Name))
                    .ToArray();
                for (var i = 0; i < paramsAndProps.Length; i++)
                {
                    var parameter = paramsAndProps[i];
                    sourceWriter.Write(parameter);
                    sourceWriter.Write(" is null");

                    if (i < paramsAndProps.Length - 1)
                    {
                        sourceWriter.Write(" && ");
                    }
                }

                sourceWriter.WriteLine(")");
                sourceWriter.WriteLine("{");
                sourceWriter.Indent++;
                sourceWriter.WriteLine("return null;");
                sourceWriter.Indent--;
                sourceWriter.WriteLine("}");
                sourceWriter.WriteLine();
            }

            sourceWriter.Write("return ");
            if (!type.IsTupleType)
            {
                sourceWriter.Write("new ");
                sourceWriter.Write(type.FullyQualifiedName);
            }

            sourceWriter.WriteLine("(");
            sourceWriter.Indent++;
            for (var i = 0; i < ctorParameters.Length; i++)
            {
                var parameter = ctorParameters[i];
                sourceWriter.Write(parameter.Name);

                if (
                    parameter.Type is
                    { IsReferenceType: true, NullableAnnotation: NullableAnnotation.NotAnnotated }
                )
                {
                    sourceWriter.Write(
                        " ?? throw new InvalidOperationException(\"Expected non-null value\")"
                    );
                }
                else if (parameter.Type.IsValueType && !IsNullableValueType(parameter.Type))
                {
                    sourceWriter.Write(
                        " ?? throw new InvalidOperationException(\"Expected non-null value\")"
                    );
                }

                if (i < ctorParameters.Length - 1)
                {
                    sourceWriter.WriteLine(",");
                }
            }

            sourceWriter.Indent--;
            sourceWriter.Write(")");

            if (initializeProperties.Any())
            {
                sourceWriter.WriteLine(" {");
                sourceWriter.Indent++;
                for (var index = 0; index < initializeProperties.Length; index++)
                {
                    var property = initializeProperties[index];
                    sourceWriter.Write(property.Name);
                    sourceWriter.Write(" = ");
                    sourceWriter.Write(property.Name);

                    if (
                        property.Type is
                        {
                            IsReferenceType: true,
                            NullableAnnotation: NullableAnnotation.NotAnnotated
                        }
                    )
                    {
                        sourceWriter.Write(
                            " ?? throw new InvalidOperationException(\"Expected non-null value\")"
                        );
                    }
                    else if (property.Type.IsValueType && !IsNullableValueType(property.Type))
                    {
                        sourceWriter.Write(
                            " ?? throw new InvalidOperationException(\"Expected non-null value\")"
                        );
                    }

                    if (index < initializeProperties.Length - 1)
                    {
                        sourceWriter.WriteLine(",");
                    }
                    else
                    {
                        sourceWriter.WriteLine();
                    }
                }

                sourceWriter.Indent--;
                sourceWriter.Write("}");
            }

            sourceWriter.WriteLine(";");
        }
    }

    private static void GenerateReadCall(
        TypeModel type,
        MappersClass mappersClass,
        IndentedTextWriter sourceWriter
    )
    {
        // Values the driver reads as is are read inline: going through the reader of the type would cost a
        // delegate call per column and row.
        if ((type.NullableUnderlying ?? type) is { IsBuildIn: true } buildIn)
        {
            GenerateNativeReadCall(buildIn, mappersClass, sourceWriter);
        }
        else if (type.NullableUnderlying is { } underlying)
        {
            sourceWriter.Write(GetNullableReaderPropertyName(underlying));
            sourceWriter.Write(".Read(reader, ordinalReader)");
        }
        else if (type.IsValueType)
        {
            sourceWriter.Write(GetNullableReaderPropertyName(type));
            sourceWriter.Write(".Read(reader, ordinalReader)");
        }
        else
        {
            sourceWriter.Write(GetReaderPropertyName(type));
            sourceWriter.Write(".Read(reader, ordinalReader)");
        }
    }

    private static void GenerateNativeReadCall(
        TypeModel type,
        MappersClass mappersClass,
        IndentedTextWriter sourceWriter
    )
    {
        if (GetConvertedCollection(type, mappersClass) is { ReadMethod: not null } collection)
        {
            GenerateReadCollection(collection, mappersClass, sourceWriter);
            return;
        }

        if (IsNullableValueType(type) || type.IsValueType)
        {
            sourceWriter.Write("reader.GetNullableValue<");
        }
        else
        {
            sourceWriter.Write("reader.GetValueOrNull<");
        }
        sourceWriter.Write(type.NotAnnotatedDisplayName);
        sourceWriter.Write(">(ordinalReader.Read()");
        sourceWriter.Write(")");
    }
}
