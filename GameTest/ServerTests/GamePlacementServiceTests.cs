using SpaceBattle.Server;

namespace SpaceBattle.Lib.Test;

public class GamePlacementServiceTests
{
    [Fact]
    public void Assign_ChoosesLeastLoadedShardAndThenReserve()
    {
        var placement = new GamePlacementService(shardCount: 3, maxGamesPerShard: 2);

        Assert.Equal("g1", placement.Assign("g1").GameId);
        Assert.Equal(0, placement.GetPlacement("g1").ShardId);
        Assert.Equal(1, placement.Assign("g2").ShardId);
        Assert.Equal(0, placement.Assign("g3").ShardId);
        Assert.Equal(1, placement.Assign("g4").ShardId);
        Assert.Equal(2, placement.Assign("g5").ShardId);
        Assert.Equal(2, placement.Assign("g6").ShardId);
        Assert.Throws<InvalidOperationException>(() => placement.Assign("g7"));
        Assert.Throws<InvalidOperationException>(() => placement.Assign("g1"));
    }

    [Fact]
    public void Migration_BeginsWithProxyAndCompletesOnce()
    {
        var placement = new GamePlacementService(shardCount: 3, maxGamesPerShard: 10);
        placement.Assign("g1");

        var migrating = placement.BeginMigration("g1", targetShard: 1);

        Assert.Equal(GamePlacementStatus.Migrating, migrating.Status);
        Assert.Equal(1, migrating.ProxyTargetShard);
        Assert.Throws<InvalidOperationException>(() => placement.BeginMigration("g1", 2));

        var completed = placement.CompleteMigration("g1");

        Assert.Equal(1, completed.ShardId);
        Assert.Equal(GamePlacementStatus.Active, completed.Status);
        Assert.Null(completed.ProxyTargetShard);
        Assert.Equal(0, placement.GetShardGameCount(0));
        Assert.Equal(1, placement.GetShardGameCount(1));
        Assert.Throws<InvalidOperationException>(() => placement.CompleteMigration("g1"));
        Assert.True(placement.Release("g1"));
        Assert.False(placement.Release("g1"));
        Assert.Equal(0, placement.GetShardGameCount(1));
    }

    [Fact]
    public void Placement_RejectsInvalidMigrationArguments()
    {
        var placement = new GamePlacementService(shardCount: 2, maxGamesPerShard: 1);
        placement.Assign("g1");
        placement.Assign("g2");

        Assert.Throws<ArgumentException>(() => placement.BeginMigration("missing", 0));
        Assert.Throws<ArgumentException>(() => placement.BeginMigration("g1", 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => placement.BeginMigration("g1", 9));
        Assert.Throws<InvalidOperationException>(() => placement.BeginMigration("g1", 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => placement.GetShardGameCount(9));
        Assert.Throws<ArgumentOutOfRangeException>(() => placement.GetShardGameCount(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new GamePlacementService(0, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new GamePlacementService(1, 0));
    }

    [Fact]
    public void AssignAt_PlacesOnRequestedShardAndValidatesCapacityAndArguments()
    {
        var placement = new GamePlacementService(shardCount: 2, maxGamesPerShard: 1);

        Assert.Throws<ArgumentException>(() => placement.AssignAt(" ", 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => placement.AssignAt("g1", -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => placement.AssignAt("g1", 2));
        Assert.Equal(1, placement.AssignAt("g1", 1).ShardId);
        Assert.Throws<InvalidOperationException>(() => placement.AssignAt("g1", 0));
        Assert.Throws<InvalidOperationException>(() => placement.AssignAt("g2", 1));
    }

    [Fact]
    public void TryGetShard_ReturnsShardForPlacedGameAndRejectsInvalidInput()
    {
        var placement = new GamePlacementService(shardCount: 2, maxGamesPerShard: 10);
        placement.Assign("g1");

        Assert.True(placement.TryGetShard("g1", out var shardId));
        Assert.Equal(0, shardId);
        Assert.False(placement.TryGetShard("missing", out _));
        Assert.Throws<ArgumentException>(() => placement.TryGetShard(" ", out _));
    }

    [Fact]
    public void WorkerPoolSizer_ScalesBySoftThresholdAndClamps()
    {
        Assert.Equal(1, WorkerPoolSizer.DesiredWorkers(queued: 0, capacityPerWorker: 1000, minWorkers: 1, maxWorkers: 8));
        Assert.Equal(1, WorkerPoolSizer.DesiredWorkers(750, 1000, 1, 8));
        Assert.Equal(2, WorkerPoolSizer.DesiredWorkers(751, 1000, 1, 8));
        Assert.Equal(4, WorkerPoolSizer.DesiredWorkers(2500, 1000, 1, 8));
        Assert.Equal(8, WorkerPoolSizer.DesiredWorkers(100_000, 1000, 1, 8));
        Assert.Throws<ArgumentOutOfRangeException>(() => WorkerPoolSizer.DesiredWorkers(-1, 1000, 1, 8));
        Assert.Throws<ArgumentOutOfRangeException>(() => WorkerPoolSizer.DesiredWorkers(0, 0, 1, 8));
        Assert.Throws<ArgumentOutOfRangeException>(() => WorkerPoolSizer.DesiredWorkers(0, 1000, 0, 8));
        Assert.Throws<ArgumentOutOfRangeException>(() => WorkerPoolSizer.DesiredWorkers(0, 1000, 9, 8));
    }
}
