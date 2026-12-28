using System.Collections.Immutable;

namespace Cooke.Gnissel.Test;

/// <summary>Readers and writers are shared, so several threads may ask for their descriptors for the first time at once.</summary>
public class DescriptorThreadSafetyTests
{
    private const int Threads = 8;
    private const int Rounds = 200_000;

    [Fact]
    public void ReadDescriptorsAreNeverSeenHalfWritten()
    {
        var made = ImmutableArray.Create<ReadDescriptor>(new NameReadDescriptor("a"));
        Assert.Equal(
            0,
            HalfWritten(
                () => new ObjectReader<int>((_, _) => 1, () => made),
                reader => reader.ReadDescriptors.IsDefault
            )
        );
    }

    [Fact]
    public void WriteDescriptorsAreNeverSeenHalfWritten()
    {
        var made = ImmutableArray.Create<WriteDescriptor>(new ColumnWriteDescriptor("a"));
        Assert.Equal(
            0,
            HalfWritten(
                () => new ObjectWriter<int>((_, _) => { }, () => made),
                writer => writer.WriteDescriptors.IsDefault
            )
        );
    }

    /// <summary>Lets all threads read a new object at the same moment, many times, and counts the reads that saw no array.</summary>
    private static int HalfWritten<T>(Func<T> create, Func<T, bool> isHalfWritten)
    {
        var current = create();
        var seen = 0;
        using var barrier = new Barrier(Threads, _ => current = create());
        var threads = Enumerable
            .Range(0, Threads)
            .Select(_ => new Thread(() =>
            {
                for (var round = 0; round < Rounds; round++)
                {
                    barrier.SignalAndWait();
                    if (isHalfWritten(current))
                    {
                        Interlocked.Increment(ref seen);
                    }
                }
            }))
            .ToList();
        threads.ForEach(thread => thread.Start());
        threads.ForEach(thread => thread.Join());
        return seen;
    }
}
