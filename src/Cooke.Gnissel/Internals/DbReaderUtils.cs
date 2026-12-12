using System.Data.Common;

namespace Cooke.Gnissel.Internals;

internal static class DbReaderUtils
{
    public static void PopulateOrdinals<TOut>(
        DbDataReader reader,
        ObjectReader<TOut> objectReader,
        int[] ordinalsByReadIndex
    )
    {
        var descriptors = objectReader.ReadDescriptors;
        var fieldCount = reader.FieldCount;
        Span<bool> consumedOrdinals = fieldCount <= 256 ? stackalloc bool[fieldCount] : new bool[fieldCount];
        consumedOrdinals.Clear();

        for (var readIndex = 0; readIndex < descriptors.Length; readIndex++)
        {
            switch (descriptors[readIndex])
            {
                case NameReadDescriptor { Name: var columnName }:
                {
                    var foundOrdinal = false;
                    for (var ordinal = 0; ordinal < fieldCount; ordinal++)
                    {
                        if (!consumedOrdinals[ordinal] && reader.GetName(ordinal) == columnName)
                        {
                            ordinalsByReadIndex[readIndex] = ordinal;
                            consumedOrdinals[ordinal] = true;
                            foundOrdinal = true;
                            break;
                        }
                    }

                    if (!foundOrdinal)
                    {
                        throw ColumnNotFound<TOut>(reader, columnName);
                    }

                    break;
                }

                case NextOrdinalReadDescriptor:
                    if (readIndex >= fieldCount)
                    {
                        throw new InvalidOperationException(
                            $"Cannot map the query result to {typeof(TOut)}: the result has {fieldCount} column(s) but a value is expected at position {readIndex + 1}."
                        );
                    }

                    ordinalsByReadIndex[readIndex] = readIndex;
                    consumedOrdinals[readIndex] = true;
                    break;

                default:
                    throw new InvalidOperationException("Unknown read descriptor type");
            }
        }
    }

    private static InvalidOperationException ColumnNotFound<TOut>(
        DbDataReader reader,
        string columnName
    )
    {
        var columns = new string[reader.FieldCount];
        for (var i = 0; i < columns.Length; i++)
        {
            columns[i] = reader.GetName(i);
        }

        return new InvalidOperationException(
            $"Cannot map the query result to {typeof(TOut)}: column \"{columnName}\" was not found or is already mapped to another member. "
                + $"Columns in the result: [{string.Join(", ", columns)}]. "
                + "Column matching is case-sensitive and uses the configured IDbNameProvider (for example SnakeCaseDbNameProvider maps UserName to user_name); "
                + "alias the column in SQL (SELECT x AS \"name\") or annotate the member with [DbName(\"...\")]."
        );
    }
}
