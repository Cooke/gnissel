using System.Collections.Frozen;
using System.Collections.Immutable;

namespace Cooke.Gnissel.Services.Implementations;

public class DictionaryObjectReaderProvider(IImmutableDictionary<Type, IObjectReader> readers)
    : IObjectReaderProvider
{
    private readonly FrozenDictionary<Type, IObjectReader> _readers = readers.ToFrozenDictionary();

    public ObjectReader<TOut> Get<TOut>() => (ObjectReader<TOut>)Get(typeof(TOut));

    private IObjectReader Get(Type type) =>
        _readers.TryGetValue(type, out var reader)
            ? reader
            : throw new InvalidOperationException(
                $"No reader found for type {type}. Readers are source generated for types used in Query<T>/QuerySingle<T>/QuerySingleOrDefault<T> calls that are visible to the [DbMappers] class. "
                    + $"If the type is only used indirectly (for example through a generic method), add [DbMap(typeof({type.Name}))] to the [DbMappers] class or [DbMap] to the type, and make sure the type is accessible from the mappers class."
            );

    public static IObjectReaderProvider From(IEnumerable<IObjectReader> objectReaders)
    {
        var builder = ImmutableDictionary.CreateBuilder<Type, IObjectReader>();

        foreach (var reader in objectReaders)
        {
            builder[reader.ObjectType] = reader;
        }

        return new DictionaryObjectReaderProvider(builder.ToImmutable());
    }
}
