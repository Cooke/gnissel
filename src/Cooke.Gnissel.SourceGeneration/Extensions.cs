using System.CodeDom.Compiler;

namespace Cooke.Gnissel.SourceGeneration;

public static class Extensions
{
    public static void WriteStringOrNull(this IndentedTextWriter sourceWriter, string? value)
    {
        if (value is null)
        {
            sourceWriter.Write("null");
        }
        else
        {
            sourceWriter.Write("\"");
            sourceWriter.Write(value.Replace("\"", "\"\""));
            sourceWriter.Write("\"");
        }
    }
}
