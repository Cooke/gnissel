using Cooke.Gnissel;

namespace Gnissel.SourceGeneration;

internal partial class DbMappers : IMapperProvider
{
    internal partial class DbReaders
    {
        private static IObjectReader CreateReader<T>(
            ObjectReaderFunc<T> read,
            Func<System.Collections.Immutable.ImmutableArray<ReadDescriptor>> readDescriptors
        ) => new ObjectReader<T>(read, readDescriptors);

        public IEnumerable<IObjectReader> CreateAnonymousReaders() =>
            [
                CreateReader(
                    (reader, ordinalReader) =>
                    {
                        var name = reader.GetValueOrNull<string>(ordinalReader.Read());
                        if (name is null)
                        {
                            return null;
                        }

                        return new { Name = name };
                    },
                    () =>

                        [
                            .. StringReader.ReadDescriptors.Select(d =>
                                d.WithParent(NameProvider, "Name")
                            ),
                        ]
                ),
            ];
    }
}
