using System.Reflection;

namespace Cooke.Gnissel.Typed.Internals;

internal static class ColumnBuilder
{
    public static IEnumerable<Column<T>> CreateColumns<T>(DbOptions options)
    {
        var writer = options.GetWriter<T>();
        foreach (var writeDescriptor in writer.WriteDescriptors)
        {
            if (writeDescriptor is not ColumnWriteDescriptor columnDescriptor)
            {
                throw new NotSupportedException($"{typeof(T)} cannot be used as a table type: it is mapped to a single value and has no named columns.");
            }

            var memberChain = new List<PropertyInfo>(columnDescriptor.MemberChain.Length);
            var type = typeof(T);
            foreach (var property in columnDescriptor.MemberChain)
            {
                var propertyInfo = type.GetProperty(property);
                memberChain.Add(propertyInfo ?? throw new InvalidOperationException($"Property {property} was not found on {type} while resolving the columns of {typeof(T)}."));
                type = propertyInfo.PropertyType;
            }
            yield return new Column<T>(columnDescriptor.Name, memberChain);
        }
    }
}
