using System.Collections.Frozen;
using System.Collections.Immutable;

namespace Cooke.Gnissel.Services.Implementations;

public class DictionaryObjectWriterProvider(IImmutableDictionary<Type, IObjectWriter> writers)
    : IObjectWriterProvider
{
    private readonly FrozenDictionary<Type, IObjectWriter> _writers = writers.ToFrozenDictionary();

    public ObjectWriter<T> Get<T>() => (ObjectWriter<T>)Get(typeof(T));

    public IObjectWriter Get(Type type) =>
        _writers.TryGetValue(type, out var writer)
            ? writer
            : throw new InvalidOperationException(
                $"No writer found for type {type}. Writers are source generated for types used as SQL parameters or in Table<T> that are visible to the [DbMappers] class. "
                    + $"Add [DbMap(typeof({type.Name}))] to the [DbMappers] class or [DbMap] to the type, and make sure the type is accessible from the mappers class."
            );

    public static DictionaryObjectWriterProvider From(IEnumerable<IObjectWriter> writers)
    {
        var builder = ImmutableDictionary.CreateBuilder<Type, IObjectWriter>();
        foreach (var writer in writers)
        {
            builder[writer.ObjectType] = writer;
        }

        return new DictionaryObjectWriterProvider(builder.ToImmutable());
    }
}
