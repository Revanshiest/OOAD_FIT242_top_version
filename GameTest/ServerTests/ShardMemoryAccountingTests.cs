using SpaceBattle.Lib;
using SpaceBattle.Server;

namespace SpaceBattle.Lib.Test;

public class ShardMemoryAccountingTests
{
    private sealed class FixedObject : IUObject
    {
        private readonly object _value;

        public FixedObject(object value) => _value = value;
        public void setProperty(string key, object value) { }
        public object getProperty(string key) => _value;
    }

    private static CommandDescriptor Command(string id = "m1", string gameId = "game-1")
    {
        return new CommandDescriptor(
            gameId,
            "session-1",
            id,
            "Move",
            new Dictionary<string, object?> { ["targetId"] = "ship-1" });
    }

    [Fact]
    public void GameContext_EstimatedBytes_TracksObjectsQueueAndRemoval()
    {
        var estimator = new DefaultGameStateSizeEstimator();
        var game = new GameContext("game-1", sizeEstimator: estimator);
        var bag = new PropertyBagObject();
        bag.setProperty("Pos", new Vector(1, 2));

        var objectId = game.AddObject(bag);
        var afterObject = game.EstimatedBytes;
        Assert.True(afterObject > 0);

        game.RestoreObject("restored", new FixedObject("x"));
        Assert.True(game.EstimatedBytes > afterObject);

        var withRestored = game.EstimatedBytes;
        Assert.True(game.TryEnqueue(Command("m1")));
        Assert.True(game.EstimatedBytes > withRestored);

        var withCommand = game.EstimatedBytes;
        Assert.True(game.TryDequeue(out _));
        Assert.Equal(withRestored, game.EstimatedBytes);

        Assert.True(game.RemoveObject(objectId));
        Assert.True(game.EstimatedBytes < withRestored);
        Assert.True(game.RemoveObject("restored"));
        Assert.Equal(0, game.EstimatedBytes);

        var withoutEstimator = new GameContext("game-2");
        withoutEstimator.AddObject(bag);
        withoutEstimator.Enqueue(Command("m2", "game-2"));
        Assert.Equal(0, withoutEstimator.EstimatedBytes);
    }

    [Fact]
    public void BoundedMessageQueue_EstimatedBytes_TracksQueueContents()
    {
        var estimator = new DefaultGameStateSizeEstimator();
        var queue = new BoundedMessageQueue(10, 9, estimator: estimator);

        Assert.Equal(0, queue.EstimatedBytes);
        Assert.True(queue.TryEnqueue(Command("m1")));
        var one = queue.EstimatedBytes;
        Assert.True(one > 0);
        Assert.True(queue.TryEnqueue(Command("m2")));
        Assert.True(queue.EstimatedBytes > one);
        Assert.True(queue.TryDequeue(out _));
        Assert.True(queue.EstimatedBytes < one * 2);
        Assert.True(queue.TryDequeue(out _));
        Assert.Equal(0, queue.EstimatedBytes);

        var plain = new BoundedMessageQueue(10, 9);
        plain.TryEnqueue(Command());
        Assert.Equal(0, plain.EstimatedBytes);
    }

    [Fact]
    public void GameResultStore_TracksEstimatedBytesAndTrimsDiffHistoryByByteBudget()
    {
        var estimator = new DefaultGameStateSizeEstimator();
        var store = new GameResultStore(estimator, maxDiffBytesPerGame: 1);
        var snapshot = new GameSnapshot(
            1,
            new Dictionary<string, IReadOnlyDictionary<string, object?>>
            {
                ["ship"] = new Dictionary<string, object?> { ["Pos"] = new Vector(1, 2) }
            });
        var diff1 = new GameDiff(
            0,
            1,
            new Dictionary<string, IReadOnlyDictionary<string, object?>>
            {
                ["ship"] = new Dictionary<string, object?> { ["Pos"] = new Vector(1, 2) }
            },
            []);
        var diff2 = new GameDiff(
            1,
            2,
            new Dictionary<string, IReadOnlyDictionary<string, object?>>
            {
                ["ship"] = new Dictionary<string, object?> { ["Pos"] = new Vector(2, 2) }
            },
            []);

        store.Publish("game-1", snapshot, diff1, retainedVersions: 10);
        Assert.True(store.GetEstimatedBytes("game-1") > 0);
        Assert.True(store.GetDiffHistoryBytes("game-1") > 0);

        store.Publish("game-1", snapshot with { Version = 2 }, diff2, retainedVersions: 10);

        Assert.False(store.TryGetSince("game-1", 0, 2, out _));
        Assert.True(store.TryGetSince("game-1", 1, 2, out var diffs));
        Assert.Single(diffs!);
        Assert.Equal(2, diffs![0].ToVersion);

        store.TrimToWatermark("game-1", 2);
        Assert.Equal(0, store.GetDiffHistoryBytes("game-1"));
        Assert.Equal(0, store.GetEstimatedBytes("missing"));
        Assert.Equal(0, store.GetDiffHistoryBytes("missing"));

        var state = store.ExportGame("game-1");
        Assert.NotNull(state);
        Assert.Equal(0, store.GetEstimatedBytes("game-1"));
        store.ImportGame("game-1", state!);
        Assert.True(store.GetEstimatedBytes("game-1") > 0);

        Assert.Throws<ArgumentOutOfRangeException>(() => new GameResultStore(estimator, maxDiffBytesPerGame: -1));
        Assert.Throws<ArgumentException>(() => store.GetEstimatedBytes(" "));
        Assert.Throws<ArgumentException>(() => store.GetDiffHistoryBytes(" "));
    }

    [Fact]
    public void SessionService_UsesEstimatorAndPassesItToCreatedGames()
    {
        var builder = new GameSnapshotBuilder(
            new HashSet<string> { "Pos" },
            new DefaultSnapshotValueConverter());
        var estimator = new DefaultGameStateSizeEstimator();
        var sessions = new SessionService(
            builder,
            TimeSpan.FromMinutes(1),
            () => DateTimeOffset.UtcNow,
            sizeEstimator: estimator,
            maxDiffBytesPerGame: 1000);
        var game = sessions.CreateGameContext("game-1");
        var ship = new PropertyBagObject();
        ship.setProperty("Pos", new Vector(1, 2));
        game.AddObject(ship);

        Assert.Same(estimator, sessions.SizeEstimator);
        Assert.True(game.EstimatedBytes > 0);
        sessions.AddGame(game);
        sessions.CaptureGame(game);
        Assert.True(sessions.Results.GetEstimatedBytes("game-1") > 0);
    }
}
