using System.Collections;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Cooke.Gnissel.SourceGeneration
{

/// <summary>
/// An immutable array with value equality, so that pipeline results holding it can be compared (and cached)
/// by the incremental generator driver.
/// </summary>
internal readonly struct EquatableArray<T> : IEquatable<EquatableArray<T>>, IEnumerable<T>
    where T : IEquatable<T>
{
    private readonly ImmutableArray<T> _items;

    public EquatableArray(ImmutableArray<T> items) => _items = items;

    public EquatableArray(IEnumerable<T> items) => _items = items.ToImmutableArray();

    private ImmutableArray<T> Items => _items.IsDefault ? ImmutableArray<T>.Empty : _items;

    public int Length => Items.Length;

    public T this[int index] => Items[index];

    public bool Equals(EquatableArray<T> other) => Items.SequenceEqual(other.Items);

    public override bool Equals(object? obj) => obj is EquatableArray<T> other && Equals(other);

    public override int GetHashCode()
    {
        unchecked
        {
            var hash = 17;
            foreach (var item in Items)
            {
                hash = hash * 31 + item.GetHashCode();
            }

            return hash;
        }
    }

    public ImmutableArray<T>.Enumerator GetEnumerator() => Items.GetEnumerator();

    IEnumerator<T> IEnumerable<T>.GetEnumerator() => ((IEnumerable<T>)Items).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => ((IEnumerable)Items).GetEnumerator();
}

/// <summary>A source location that does not reference a syntax tree (and thereby a compilation).</summary>
internal sealed record LocationInfo(string FilePath, TextSpan TextSpan, LinePositionSpan LineSpan)
{
    public static LocationInfo? From(Location? location) =>
        location?.SourceTree is null
            ? null
            : new LocationInfo(
                location.SourceTree.FilePath,
                location.SourceSpan,
                location.GetLineSpan().Span
            );

    public Location ToLocation() => Location.Create(FilePath, TextSpan, LineSpan);
}

internal sealed record DiagnosticInfo(
    DiagnosticDescriptor Descriptor,
    LocationInfo? Location,
    EquatableArray<string> Arguments
)
{
    public static DiagnosticInfo Create(
        DiagnosticDescriptor descriptor,
        Location? location,
        params string[] arguments
    ) => new(descriptor, LocationInfo.From(location), new EquatableArray<string>(arguments));

    public Diagnostic ToDiagnostic(LocationInfo? fallbackLocation = null) =>
        Diagnostic.Create(
            Descriptor,
            (Location ?? fallbackLocation)?.ToLocation(),
            ((IEnumerable<string>)Arguments).Cast<object>().ToArray()
        );
}

internal sealed record GeneratedFile(string HintName, string Source);

/// <summary>
/// Everything the generator produces for one mappers class. It only contains strings and locations, so two
/// results are equal when the generated code is unchanged, which lets the driver skip the output step.
/// </summary>
internal sealed record GenerationResult(
    string MappersSourceName,
    EquatableArray<GeneratedFile> Files,
    EquatableArray<DiagnosticInfo> Diagnostics
);
}

namespace System.Runtime.CompilerServices
{
    // Required for records and init accessors when targeting netstandard2.0
    internal static class IsExternalInit { }
}
