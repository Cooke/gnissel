using System.Collections.Immutable;

namespace Cooke.Gnissel;

public delegate void ObjectWriterFunc<in T>(T value, IParameterWriter parameterWriter);

public interface IObjectWriter
{
    Type ObjectType { get; }

    ImmutableArray<WriteDescriptor> WriteDescriptors { get; }
}

public class ObjectWriter<T>(
    ObjectWriterFunc<T> write,
    Func<ImmutableArray<WriteDescriptor>> getWriteDescriptors
) : IObjectWriter
{
    // Writers are shared between threads. A nullable struct is written in two steps, so it cannot publish the array safely.
    private readonly Lazy<ImmutableArray<WriteDescriptor>> _writeDescriptors = new(
        getWriteDescriptors,
        LazyThreadSafetyMode.PublicationOnly
    );

    public ObjectWriterFunc<T> Write { get; } = write;

    public Type ObjectType { get; } = typeof(T);

    public ImmutableArray<WriteDescriptor> WriteDescriptors => _writeDescriptors.Value;
}

public abstract record WriteDescriptor
{
    public abstract WriteDescriptor WithParent(IDbNameProvider nameProvider, string parentMember);

    public abstract WriteDescriptor WithParent(
        IDbNameProvider nameProvider,
        string parentName,
        string parentMember
    );
}

public record UnspecifiedColumnWriteDescriptor : WriteDescriptor
{
    public override WriteDescriptor WithParent(IDbNameProvider nameProvider, string parentMember) =>
        new ColumnWriteDescriptor(nameProvider.ToColumnName(parentMember));

    public override WriteDescriptor WithParent(
        IDbNameProvider nameProvider,
        string parentName,
        string parentMember
    ) => new ColumnWriteDescriptor(parentName);
}

public record ColumnWriteDescriptor(string Name) : WriteDescriptor
{
    public override WriteDescriptor WithParent(IDbNameProvider nameProvider, string parentMember) =>
        new ColumnWriteDescriptor(
            nameProvider.CombineColumnNames(nameProvider.ToColumnName(parentMember), Name)
        );

    public override WriteDescriptor WithParent(
        IDbNameProvider nameProvider,
        string parentName,
        string parentMember
    ) =>
        new ColumnWriteDescriptor(
            nameProvider.CombineColumnNames(parentName, Name)
        );
}
