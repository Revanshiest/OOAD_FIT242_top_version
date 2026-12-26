using SpaceBattle.Server;

namespace SpaceBattle.Lib.Test;

public class MessageRouterTests
{
    private static CommandDescriptor Descriptor(string gameId, string messageId)
    {
        return new CommandDescriptor(gameId, "session-1", messageId, "Move", new Dictionary<string, object?>());
    }

    [Fact]
    public void RoutePending_RoutesUpToQuotaAndCountsOrphans()
    {
        var game = new GameContext("game-1");
        var queue = new BoundedMessageQueue(10, 9);
        queue.TryEnqueue(Descriptor("game-1", "m1"));
        queue.TryEnqueue(Descriptor("missing", "m2"));
        queue.TryEnqueue(Descriptor("game-1", "m3"));
        var router = new MessageRouter(queue, id => id == "game-1" ? game : null, messagesPerPass: 2);

        var firstPass = router.RoutePending();
        var secondPass = router.RoutePending();

        Assert.Equal(1, firstPass);
        Assert.Equal(1, secondPass);
        Assert.Equal(2, router.RoutedCount);
        Assert.Equal(1, router.OrphanCount);
        Assert.Equal(2, game.PendingCount);
    }

    [Fact]
    public void RoutePending_DropsWhenGameQueueIsFullAndNotifiesCallback()
    {
        var game = new GameContext("game-1", maxQueueLength: 1);
        var queue = new BoundedMessageQueue(10, 9, trackInFlight: true);
        queue.TryEnqueue(Descriptor("game-1", "m1"));
        queue.TryEnqueue(Descriptor("game-1", "m2"));
        queue.TryEnqueue(Descriptor("missing", "m3"));
        var dropped = 0;
        var router = new MessageRouter(
            queue,
            id => id == "game-1" ? game : null,
            messagesPerPass: 3,
            onDropped: () =>
            {
                dropped++;
                queue.Release();
            });

        var routed = router.RoutePending();

        Assert.Equal(1, routed);
        Assert.Equal(1, router.RoutedCount);
        Assert.Equal(1, router.DroppedCount);
        Assert.Equal(1, router.OrphanCount);
        Assert.Equal(2, dropped);
        Assert.Equal(1, queue.ActiveCount);
    }

    [Fact]
    public void Router_RejectsInvalidArguments()
    {
        var queue = new BoundedMessageQueue(10, 9);
        Assert.Throws<ArgumentNullException>(() => new MessageRouter(null!, _ => null, 1));
        Assert.Throws<ArgumentNullException>(() => new MessageRouter(queue, null!, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new MessageRouter(queue, _ => null, 0));
    }
}
