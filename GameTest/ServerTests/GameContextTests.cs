using SpaceBattle.Server;

namespace SpaceBattle.Lib.Test;

public class GameContextTests
{
    [Fact]
    public void PropertyBagObject_StoresAndReturnsProperties()
    {
        var obj = new PropertyBagObject();

        obj.setProperty("Pos", new Vector(1, 2));
        obj.setProperty("Pos", new Vector(3, 4));

        Assert.Equal(new Vector(3, 4), obj.getProperty("Pos"));
    }

    [Fact]
    public void PropertyBagObject_ThrowsWhenPropertyIsMissing()
    {
        var obj = new PropertyBagObject();

        Assert.Throws<KeyNotFoundException>(() => obj.getProperty("Missing"));
    }

    [Fact]
    public void AddObject_AssignsUniqueGuidIdsThatAreNotReusedAfterRemoval()
    {
        var game = new GameContext("game-1");
        var obj = new PropertyBagObject();

        var firstId = game.AddObject(obj);
        Assert.True(Guid.TryParse(firstId, out _));
        Assert.Same(obj, game.Items[firstId]);

        Assert.True(game.RemoveObject(firstId));
        Assert.False(game.RemoveObject(firstId));

        var secondId = game.AddObject(obj);
        Assert.NotEqual(firstId, secondId);
    }

    [Fact]
    public void GameContext_QueueIsFifo()
    {
        var game = new GameContext("game-1");
        var first = new CommandDescriptor("game-1", "session-1", "m1", "Move", new Dictionary<string, object?>());
        var second = new CommandDescriptor("game-1", "session-1", "m2", "Shoot", new Dictionary<string, object?>());

        game.Enqueue(first);
        game.Enqueue(second);

        Assert.Equal(2, game.PendingCount);
        Assert.True(game.TryDequeue(out var dequeuedFirst));
        Assert.Same(first, dequeuedFirst);
        Assert.True(game.TryDequeue(out var dequeuedSecond));
        Assert.Same(second, dequeuedSecond);
        Assert.False(game.TryDequeue(out _));
    }

    [Fact]
    public void GuardClauses_ThrowForInvalidArguments()
    {
        Assert.Throws<ArgumentException>(() => new GameContext(" "));
        Assert.Throws<ArgumentNullException>(() => new PropertyBagObject().getProperty(null!));
        Assert.Throws<ArgumentNullException>(() => new PropertyBagObject().setProperty("HP", null!));

        var game = new GameContext("game-1");
        Assert.Throws<ArgumentNullException>(() => game.AddObject(null!));
        Assert.Throws<ArgumentNullException>(() => game.RemoveObject(null!));
        Assert.Throws<ArgumentNullException>(() => game.Enqueue(null!));
        Assert.Throws<ArgumentException>(() => game.Enqueue(
            new CommandDescriptor("game-1", " ", "m1", "Move", new Dictionary<string, object?>())));
        Assert.Throws<ArgumentException>(() => game.Enqueue(
            new CommandDescriptor("game-1", "session-1", " ", "Move", new Dictionary<string, object?>())));
        Assert.Throws<ArgumentException>(() => game.Enqueue(
            new CommandDescriptor("game-1", "session-1", "m1", " ", new Dictionary<string, object?>())));
        Assert.Throws<ArgumentNullException>(() => game.Enqueue(
            new CommandDescriptor("game-1", "session-1", "m1", "Move", null!)));
    }

    [Fact]
    public void GameContext_EnforcesOptionalLocalQueueLimit()
    {
        var game = new GameContext("game-1", maxQueueLength: 1);
        var first = new CommandDescriptor("game-1", "session-1", "m1", "Move", new Dictionary<string, object?>());
        var second = new CommandDescriptor("game-1", "session-1", "m2", "Move", new Dictionary<string, object?>());

        Assert.True(game.TryEnqueue(first));
        Assert.False(game.TryEnqueue(second));
        Assert.Throws<InvalidOperationException>(() => game.Enqueue(second));
        Assert.Throws<ArgumentOutOfRangeException>(() => new GameContext("game-2", maxQueueLength: 0));
    }

    [Fact]
    public void GameContext_RejectsDescriptorForAnotherGame()
    {
        var game = new GameContext("game-1");
        var foreign = new CommandDescriptor("game-2", "session-1", "m1", "Move", new Dictionary<string, object?>());

        Assert.Throws<ArgumentException>(() => game.Enqueue(foreign));
    }
}
