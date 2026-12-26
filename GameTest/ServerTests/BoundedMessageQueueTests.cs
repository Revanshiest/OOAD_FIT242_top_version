using SpaceBattle.Server;

namespace SpaceBattle.Lib.Test;

public class BoundedMessageQueueTests
{
    private static CommandDescriptor Descriptor(string messageId)
    {
        return new CommandDescriptor("game-1", "session-1", messageId, "Move", new Dictionary<string, object?>());
    }

    [Fact]
    public void Queue_EnforcesCapacityAndSoftLimit()
    {
        var queue = new BoundedMessageQueue(capacity: 2, softLimit: 1);

        Assert.True(queue.TryEnqueue(Descriptor("m1")));
        Assert.True(queue.IsSoftLimitReached);
        Assert.True(queue.TryEnqueue(Descriptor("m2")));
        Assert.False(queue.TryEnqueue(Descriptor("m3")));
        Assert.Equal(2, queue.Count);

        Assert.True(queue.TryDequeue(out var first));
        Assert.Equal("m1", first!.MessageId);
        Assert.True(queue.TryDequeue(out var second));
        Assert.Equal("m2", second!.MessageId);
        Assert.False(queue.TryDequeue(out _));
    }

    [Fact]
    public void Queue_TracksInFlightCommandsUntilReleased()
    {
        var queue = new BoundedMessageQueue(capacity: 2, softLimit: 1, trackInFlight: true);

        Assert.True(queue.TryEnqueue(Descriptor("m1")));
        Assert.True(queue.TryEnqueue(Descriptor("m2")));
        Assert.True(queue.TryDequeue(out _));
        Assert.Equal(1, queue.Count);
        Assert.Equal(2, queue.ActiveCount);
        Assert.True(queue.IsSoftLimitReached);
        Assert.False(queue.TryEnqueue(Descriptor("m3")));

        queue.Release();
        Assert.Equal(1, queue.ActiveCount);
        Assert.True(queue.TryEnqueue(Descriptor("m3")));
        Assert.Equal(2, queue.ActiveCount);

        queue.Release();
        queue.Release();
        Assert.Equal(0, queue.ActiveCount);
        Assert.Throws<InvalidOperationException>(queue.Release);
    }

    [Fact]
    public void Queue_RejectsInvalidLimits()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new BoundedMessageQueue(0, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new BoundedMessageQueue(2, 3));
        Assert.Throws<ArgumentNullException>(() => new BoundedMessageQueue(2, 1).TryEnqueue(null!));
    }
}
