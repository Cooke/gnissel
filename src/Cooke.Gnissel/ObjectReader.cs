using System.Collections.Immutable;
using System.Data.Common;

namespace Cooke.Gnissel;

public interface IObjectReader
{
    Type ObjectType { get; }

    ImmutableArray<ReadDescriptor> ReadDescriptors { get; }
}

public delegate TOut ObjectReaderFunc<out TOut>(
    DbDataReader dataReader,
    OrdinalReader ordinalReader
);

public class OrdinalReader(int[] ordinals)
{
    private int _index = 0;

    public int Read() => ordinals[_index++];

    public void Reset() => _index = 0;
}

public class ObjectReader<TOut>(
    ObjectReaderFunc<TOut> read,
    Func<ImmutableArray<ReadDescriptor>> readDescriptorsFunc
) : IObjectReader
{
    // Readers are shared between threads. A nullable struct is written in two steps, so it cannot publish the array safely.
    private readonly Lazy<ImmutableArray<ReadDescriptor>> _readDescriptors = new(
        readDescriptorsFunc,
        LazyThreadSafetyMode.PublicationOnly
    );

    public ObjectReaderFunc<TOut> Read { get; } = read;

    public ImmutableArray<ReadDescriptor> ReadDescriptors => _readDescriptors.Value;

    public Type ObjectType => typeof(TOut);
}

public abstract record ReadDescriptor
{
    public abstract ReadDescriptor WithParent(IDbNameProvider nameProvider, string parentMember);

    public abstract ReadDescriptor WithParent(
        IDbNameProvider nameProvider,
        string parentName,
        string parentMember
    );
}

public record NextOrdinalReadDescriptor : ReadDescriptor
{
    public override ReadDescriptor WithParent(IDbNameProvider nameProvider, string parentMember) =>
        new NameReadDescriptor(nameProvider.ToColumnName(parentMember));

    public override ReadDescriptor WithParent(
        IDbNameProvider nameProvider,
        string parentName,
        string parentMember
    ) => new NameReadDescriptor(parentName);
}

public record NameReadDescriptor(string Name) : ReadDescriptor
{
    public override ReadDescriptor WithParent(IDbNameProvider nameProvider, string parentMember) =>
        new NameReadDescriptor(
            nameProvider.CombineColumnNames(nameProvider.ToColumnName(parentMember), Name)
        );

    public override ReadDescriptor WithParent(
        IDbNameProvider nameProvider,
        string parentName,
        string parentMember
    ) =>
        new NameReadDescriptor(
            nameProvider.CombineColumnNames(parentName, Name)
        );
}
