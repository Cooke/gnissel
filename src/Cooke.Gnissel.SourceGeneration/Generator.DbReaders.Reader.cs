using System.CodeDom.Compiler;
using Microsoft.CodeAnalysis;

namespace Cooke.Gnissel.SourceGeneration;

public partial class Generator
{
    private void GenerateReader(
        MappersClass mappersClass,
        IndentedTextWriter sourceWriter,
        TypeModel type
    )
    {
        WritePartialReadMappersClassStart(mappersClass, sourceWriter);
        sourceWriter.WriteLine();

        if (IsCustomMapped(type))
        {
            GenerateReaderProperty(sourceWriter, type, true);
            WritePartialReadMappersClassEnd(mappersClass, sourceWriter);
            return;
        }

        if (GetMapTechnique(type) == MappingTechnique.AsIs)
        {
            GenerateReaderProperty(sourceWriter, type);
            GenerateReaderMetadata(sourceWriter, type, mappersClass);
            GenerateReadMethod(type, mappersClass, sourceWriter);
            WritePartialReadMappersClassEnd(mappersClass, sourceWriter);
            return;
        }

        GenerateReaderProperty(sourceWriter, type);
        GenerateReaderMetadata(sourceWriter, type, mappersClass);

        if (type.IsValueType)
        {
            GenerateNullableReaderProperty(sourceWriter, type);
        }

        GenerateReadMethod(type, mappersClass, sourceWriter);

        if (type.IsValueType)
        {
            WriteNullableReadMethod(sourceWriter, type, mappersClass);
        }

        WritePartialReadMappersClassEnd(mappersClass, sourceWriter);
    }

    private static bool IsCustomMapped(TypeModel type) =>
        GetMapTechnique(type) == MappingTechnique.Custom;

    private static void GenerateReaderMetadata(
        IndentedTextWriter sourceWriter,
        TypeModel type,
        MappersClass mappersClass
    )
    {
        sourceWriter.Write("private ImmutableArray<ReadDescriptor> ");
        sourceWriter.Write(GetCreateReaderDescriptorsName(type));
        sourceWriter.WriteLine("() => [");
        sourceWriter.Indent++;
        if (
            IsBuildIn(type)
            || type.IsEnum
            || IsCustomMapped(type)
            || GetMapTechnique(type) == MappingTechnique.AsIs
        )
        {
            sourceWriter.WriteLine("new NextOrdinalReadDescriptor()");
        }
        else if (type.IsTupleType)
        {
            var ctorParameters = type.CtorParameters;
            for (var i = 0; i < ctorParameters.Length; i++)
            {
                sourceWriter.Write("..");
                sourceWriter.Write(GetReaderPropertyName(ctorParameters[i].Type));
                sourceWriter.Write(".ReadDescriptors");
                if (i < ctorParameters.Length - 1)
                {
                    sourceWriter.WriteLine(",");
                }
            }
        }
        else
        {
            var ctorParameters = type.CtorParameters;
            var initializeProperties = type.InitProperties;

            // Support "next reading" any type (not only build-in) which can be read by one read
            if (
                initializeProperties.Length + ctorParameters.Length == 1
                && IsBuildIn(
                    initializeProperties.FirstOrDefault()?.Type ?? ctorParameters.First().Type
                )
            )
            {
                sourceWriter.WriteLine("new NextOrdinalReadDescriptor()");
            }
            else
            {
                var newArgs = ctorParameters
                    .Select(x => new
                    {
                        Name = x.ColumnName,
                        x.Type,
                        Member = x.MemberName,
                    })
                    .Concat(
                        initializeProperties.Select(x => new
                        {
                            Name = x.ColumnName,
                            x.Type,
                            Member = x.Name,
                        })
                    )
                    .ToArray();

                for (int i = 0; i < newArgs.Length; i++)
                {
                    WriteSubReaderDescriptor(newArgs[i].Type, newArgs[i].Name, newArgs[i].Member);
                    if (i < newArgs.Length - 1)
                    {
                        sourceWriter.WriteLine(",");
                    }
                }
            }
        }

        sourceWriter.Indent--;
        sourceWriter.WriteLine("];");
        sourceWriter.WriteLine();

        void WriteSubReaderDescriptor(TypeModel typeSymbol, string? name, string member)
        {
            sourceWriter.Write("..");
            sourceWriter.Write(GetReaderPropertyName(typeSymbol));
            sourceWriter.Write(".ReadDescriptors.Select(d => d.WithParent(NameProvider, ");
            if (name != null)
            {
                sourceWriter.WriteStringOrNull(name);
                sourceWriter.Write(", ");
            }
            sourceWriter.WriteStringOrNull(member);
            sourceWriter.Write("))");
        }
    }

    private static void GenerateReaderProperty(
        IndentedTextWriter sourceWriter,
        TypeModel type,
        bool isRequired = false
    )
    {
        if (isRequired)
        {
            // A required member cannot be less visible than its class. For a type that is not public this
            // compiles when the mappers class is not more accessible than the type.
            sourceWriter.Write("public required");
        }
        else
        {
            sourceWriter.Write(type.AccessibilityText);
        }

        sourceWriter.Write(" ObjectReader<");
        sourceWriter.Write(type.ToDisplayString());
        if (
            type is
            {
                IsReferenceType: true,
                NullableAnnotation: NullableAnnotation.NotAnnotated or NullableAnnotation.None
            }
        )
        {
            sourceWriter.Write("?");
        }

        sourceWriter.Write("> ");
        sourceWriter.Write(GetReaderPropertyName(type));
        sourceWriter.WriteLine(" { get; init; }");
        sourceWriter.WriteLine();
    }

    private static void GenerateNullableReaderProperty(
        IndentedTextWriter sourceWriter,
        TypeModel type
    )
    {
        sourceWriter.Write(type.AccessibilityText);
        sourceWriter.Write(" ObjectReader<");
        WriteTypeNameEnsureNullable(sourceWriter, type);
        sourceWriter.Write("> ");
        sourceWriter.Write(GetNullableReaderPropertyName(type));
        sourceWriter.WriteLine(" { get; init; }");
        sourceWriter.WriteLine();
    }

    private static void WriteNullableReadMethod(
        IndentedTextWriter sourceWriter,
        TypeModel type,
        MappersClass mappersClass
    )
    {
        sourceWriter.Write("private ");
        sourceWriter.Write(type.ToDisplayString());
        sourceWriter.Write("? ");
        sourceWriter.Write(GetNullableReadMethodName(type));
        sourceWriter.WriteLine("(DbDataReader reader, OrdinalReader ordinalReader) {");
        sourceWriter.Indent++;

        GenerateReadMethodBody(type, mappersClass, sourceWriter);

        sourceWriter.Indent--;
        sourceWriter.WriteLine("}");
    }

    private static string GetReadMethodName(TypeModel type) =>
        $"Read{GetTypeIdentifierName(type)}";

    private static string GetNullableReadMethodName(TypeModel type) =>
        $"Read{GetTypeIdentifierName(type)}Nullable";

    private static void WritePartialReadMappersClassStart(
        MappersClass mappersClass,
        IndentedTextWriter sourceWriter
    )
    {
        WritePartialMappersClassStart(mappersClass, sourceWriter);
        sourceWriter.WriteLine("public partial class DbReaders {");
        sourceWriter.Indent++;
    }

    private static void WritePartialReadMappersClassEnd(
        MappersClass mapperClass,
        IndentedTextWriter sourceWriter
    )
    {
        WritePartialMappersClassEnd(mapperClass, sourceWriter);
        sourceWriter.Indent--;
        sourceWriter.WriteLine("}");
    }

    private static void WritePartialMappersClassEnd(
        MappersClass mapperClass,
        IndentedTextWriter sourceWriter
    )
    {
        for (var i = 0; i < mapperClass.TypeChain.Length; i++)
        {
            sourceWriter.Indent--;
            sourceWriter.WriteLine("}");
        }
    }

    private static void WritePartialMappersClassStart(
        MappersClass mappersClass,
        IndentedTextWriter sourceWriter,
        bool withPrimaryConstructor = false
    )
    {
        sourceWriter.WriteLine("using System;");
        sourceWriter.WriteLine("using System.Data.Common;");
        sourceWriter.WriteLine("using System.Collections.Immutable;");
        sourceWriter.WriteLine("using System.Linq;");
        sourceWriter.WriteLine("using Cooke.Gnissel;");
        sourceWriter.WriteLine("using Cooke.Gnissel.Services;");
        sourceWriter.WriteLine("using Cooke.Gnissel.Services.Implementations;");
        sourceWriter.WriteLine();
        if (mappersClass.Namespace != null)
        {
            sourceWriter.Write("namespace ");
            sourceWriter.Write(mappersClass.Namespace);
            sourceWriter.WriteLine(";");
            sourceWriter.WriteLine();
        }

        for (var i = 0; i < mappersClass.TypeChain.Length; i++)
        {
            if (i > 0)
            {
                sourceWriter.WriteLine(" {");
                sourceWriter.Indent++;
            }

            sourceWriter.Write(mappersClass.TypeChain[i].AccessibilityText);
            sourceWriter.Write(" partial class ");
            sourceWriter.Write(mappersClass.TypeChain[i].Name);
        }

        if (withPrimaryConstructor)
        {
            sourceWriter.WriteLine("(IDbNameProvider nameProvider)");
        }
        sourceWriter.Write(" : IMapperProvider ");
        sourceWriter.WriteLine(" {");
        sourceWriter.Indent++;
    }

    private static string GetNullableReaderPropertyName(TypeModel type) =>
        $"{GetTypeIdentifierName(type)}NullableReader";

    private static string GetReaderPropertyName(TypeModel type)
    {
        if (type.NullableUnderlying is { } underlying)
        {
            return $"{GetTypeIdentifierName(underlying)}NullableReader";
        }

        return $"{GetTypeIdentifierName(type)}Reader";
    }

    private static string GetReaderPropertyName(string typeIdentifierName) =>
        $"{typeIdentifierName}Reader";
}
