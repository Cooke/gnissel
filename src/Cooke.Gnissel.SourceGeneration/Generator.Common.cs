using System.CodeDom.Compiler;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Cooke.Gnissel.SourceGeneration;

public partial class Generator
{
    // Positional argument means the [DbMap(typeof(X))] form, which is handled via the mappers class
    private static bool IsDbMapForOtherType(AttributeSyntax attributeSyntax) =>
        attributeSyntax.ArgumentList?.Arguments.Any(a => a.NameEquals == null) == true;

    /// <summary>The method name of a call with a receiver (also conditional) or without one.</summary>
    private static SimpleNameSyntax? GetInvokedName(InvocationExpressionSyntax invocation) =>
        invocation.Expression switch
        {
            MemberAccessExpressionSyntax memberAccess => memberAccess.Name,
            MemberBindingExpressionSyntax memberBinding => memberBinding.Name,
            SimpleNameSyntax simpleName => simpleName,
            _ => null,
        };

    private static bool IsQueryMethodName(SimpleNameSyntax? name) =>
        name
            is GenericNameSyntax
            {
                Identifier.ValueText: "Query" or "QuerySingle" or "QuerySingleOrDefault",
                TypeArgumentList.Arguments.Count: 1,
            };

    private static string GetTypeIdentifierName(TypeModel type) => type.IdentifierName;

    private static void WriteTypeNameEnsureNullable(IndentedTextWriter sourceWriter, TypeModel type)
    {
        sourceWriter.Write(type.ToNullableDisplayString());
    }

    private static bool IsAccessibleDeep(Mapping mapping, MappersClass mappersClass) =>
        FindAllMappings(mapping).All(t => IsAccessible(t.Type, mappersClass));

    private static bool IsAccessible(TypeModel type, MappersClass mappersClass) =>
        !type.IsPrivate || type.ContainingTypeKey == mappersClass.ContainingTypeKey;

    /// <summary>The mapping and the mappings of all its members, recursively. Not valid for recursive types.</summary>
    private static IEnumerable<Mapping> FindAllMappings(Mapping mapping)
    {
        yield return mapping;

        if (
            mapping.Technique != MappingTechnique.Default
            || mapping.Type.IsBuildIn
            || !mapping.Type.HasConstructor
        )
        {
            yield break;
        }

        foreach (var parameter in mapping.Type.CtorParameters)
        {
            foreach (var inner in FindAllMappings(Mapping.For(parameter.Type)))
            {
                yield return inner;
            }
        }

        foreach (var property in mapping.Type.InitProperties)
        {
            foreach (var inner in FindAllMappings(Mapping.For(property.Type)))
            {
                yield return inner;
            }
        }
    }

    private static MappingTechnique GetMapTechnique(TypeModel type) => type.Technique;

    private static string GetCreateReaderDescriptorsName(TypeModel type) =>
        $"Create{type.MappingIdentifierName}Descriptors";

    private static bool IsNullableValueType(TypeModel type) => type.IsNullableValueType;

    private static bool IsBuildIn(TypeModel type) => type.IsBuildIn;
}
