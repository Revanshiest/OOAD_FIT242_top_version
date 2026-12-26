using SpaceBattle.Server;

namespace SpaceBattle.Lib.Test;

public class ClusterPlacementServiceTests
{
    private static ClusterPlacementService CreateService()
    {
        return new ClusterPlacementService(
        [
            new ClusterNodeRegistration("node-a", ShardCount: 2, MaxGamesPerShard: 2),
            new ClusterNodeRegistration("node-b", ShardCount: 2, MaxGamesPerShard: 2)
        ]);
    }

    [Fact]
    public void Assign_DistributesGamesAcrossAllNodeShardsAndHonorsCapacity()
    {
        var placement = CreateService();

        var assigned = Enumerable.Range(1, 8)
            .Select(index => placement.Assign($"g{index}"))
            .ToList();

        Assert.Equal(4, assigned.Select(item => item.Owner).Distinct().Count());
        foreach (var nodeId in placement.NodeIds)
        {
            for (var shardId = 0; shardId < 2; shardId++)
            {
                Assert.Equal(2, placement.GetShardGameCount(new ShardAddress(nodeId, shardId)));
            }
        }

        Assert.Throws<InvalidOperationException>(() => placement.Assign("g9"));
        Assert.Throws<InvalidOperationException>(() => placement.Assign("g1"));
    }

    [Fact]
    public void RegisterAndUnregisterNode_ManagesAvailableCapacity()
    {
        var placement = new ClusterPlacementService(
        [
            new ClusterNodeRegistration("node-a", ShardCount: 1, MaxGamesPerShard: 1)
        ]);
        placement.Assign("g1");

        Assert.False(placement.UnregisterNode("node-a"));
        Assert.Throws<ArgumentException>(() =>
            placement.RegisterNode(new ClusterNodeRegistration("node-a", 1, 1)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            placement.RegisterNode(new ClusterNodeRegistration("node-x", 0, 1)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            placement.RegisterNode(new ClusterNodeRegistration("node-x", 1, 0)));

        placement.RegisterNode(new ClusterNodeRegistration("node-b", ShardCount: 1, MaxGamesPerShard: 1));
        Assert.Contains("node-b", placement.NodeIds);
        Assert.True(placement.Release("g1"));
        Assert.True(placement.UnregisterNode("node-a"));
        Assert.False(placement.UnregisterNode("node-a"));
        Assert.Throws<ArgumentException>(() => placement.Assign(" "));
    }

    [Fact]
    public void BeginCompleteAndCancelMigration_TransfersOwnership()
    {
        var placement = CreateService();
        var assigned = placement.Assign("g1");
        var target = new ShardAddress("node-b", 1);

        Assert.True(placement.TryGetOwner("g1", out var owner));
        Assert.Equal(assigned.Owner, owner);
        Assert.False(placement.TryGetOwner("missing", out _));

        var migrating = placement.BeginMigration("g1", target);
        Assert.Equal(ClusterGameStatus.Migrating, migrating.Status);
        Assert.Equal(target, migrating.Target);
        Assert.Equal(assigned.Owner, migrating.Owner);
        Assert.Throws<InvalidOperationException>(() => placement.BeginMigration("g1", target));
        Assert.Throws<ArgumentException>(() => placement.BeginMigration("g1", assigned.Owner));
        Assert.Throws<ArgumentException>(() =>
            placement.BeginMigration("g1", new ShardAddress("missing", 0)));
        Assert.Throws<ArgumentException>(() => placement.BeginMigration("missing", target));

        var cancelled = placement.CancelMigration("g1");
        Assert.Equal(ClusterGameStatus.Active, cancelled.Status);
        Assert.Equal(assigned.Owner, cancelled.Owner);
        Assert.Null(cancelled.Target);
        Assert.Throws<InvalidOperationException>(() => placement.CancelMigration("g1"));

        placement.BeginMigration("g1", target);
        var completed = placement.CompleteMigration("g1");
        Assert.Equal(ClusterGameStatus.Active, completed.Status);
        Assert.Equal(target, completed.Owner);
        Assert.Null(completed.Target);
        Assert.Throws<InvalidOperationException>(() => placement.CompleteMigration("g1"));
        Assert.Equal(1, placement.GetShardGameCount(target));
        Assert.Equal(0, placement.GetShardGameCount(assigned.Owner));
        Assert.True(placement.Release("g1"));
        Assert.False(placement.Release("g1"));
    }

    [Fact]
    public void RebalanceAndDrainPlans_MoveGamesToFreeNodes()
    {
        var placement = new ClusterPlacementService(
        [
            new ClusterNodeRegistration("node-a", ShardCount: 2, MaxGamesPerShard: 10)
        ]);
        var games = Enumerable.Range(1, 6).Select(index => placement.Assign($"g{index}")).ToList();
        placement.RegisterNode(new ClusterNodeRegistration("node-b", ShardCount: 2, MaxGamesPerShard: 10));

        var rebalance = placement.PlanRebalance();
        Assert.NotEmpty(rebalance);
        Assert.All(rebalance, item => Assert.Equal("node-a", item.From.NodeId));
        Assert.All(rebalance, item => Assert.Equal("node-b", item.To.NodeId));
        Assert.Equal(rebalance.Count, rebalance.Select(item => item.GameId).Distinct().Count());

        var drain = placement.PlanDrainNode("node-a");
        Assert.Equal(games.Count, drain.Count);
        Assert.All(drain, item => Assert.Equal("node-a", item.From.NodeId));
        Assert.All(drain, item => Assert.Equal("node-b", item.To.NodeId));
        Assert.Throws<ArgumentException>(() => placement.PlanDrainNode("missing"));
        Assert.Empty(placement.PlanDrainNode("node-b"));
        Assert.Equal(games.Count, placement.GetGamesOnNode("node-a").Count);
    }

    [Fact]
    public void MigrationAndPlans_RejectFullTargetsAndHandleMigratingGames()
    {
        var fullTarget = new ClusterPlacementService(
        [
            new ClusterNodeRegistration("node-a", 1, 1),
            new ClusterNodeRegistration("node-b", 1, 1)
        ]);
        fullTarget.Assign("g1");
        fullTarget.Assign("g2");
        Assert.Throws<InvalidOperationException>(() =>
            fullTarget.BeginMigration("g1", new ShardAddress("node-b", 0)));

        var allMigrating = new ClusterPlacementService(
        [
            new ClusterNodeRegistration("node-a", 1, 10),
            new ClusterNodeRegistration("node-b", 1, 1)
        ]);
        for (var index = 0; index < 4; index++)
        {
            allMigrating.Assign($"g{index}");
        }

        allMigrating.RegisterNode(new ClusterNodeRegistration("node-c", 1, 10));
        foreach (var placement in allMigrating.GetGamesOnNode("node-a"))
        {
            allMigrating.BeginMigration(placement.GameId, new ShardAddress("node-c", 0));
        }

        Assert.Empty(allMigrating.PlanRebalance());

        var noCapacity = new ClusterPlacementService(
        [
            new ClusterNodeRegistration("node-a", 1, 1),
            new ClusterNodeRegistration("node-b", 1, 1)
        ]);
        noCapacity.Assign("d1");
        noCapacity.Assign("d2");
        Assert.Throws<InvalidOperationException>(() => noCapacity.PlanDrainNode("node-a"));

        var drainMigrating = new ClusterPlacementService(
        [
            new ClusterNodeRegistration("node-a", 1, 10),
            new ClusterNodeRegistration("node-b", 1, 10)
        ]);
        var migrating = drainMigrating.Assign("m1");
        drainMigrating.BeginMigration("m1", new ShardAddress("node-b", 0));
        Assert.Empty(drainMigrating.PlanDrainNode("node-a"));
        Assert.Equal("node-a", migrating.Owner.NodeId);
    }

    [Fact]
    public void ConstructorAndQueries_RejectInvalidArguments()
    {
        Assert.Throws<ArgumentNullException>(() => new ClusterPlacementService(null!));
        Assert.Throws<ArgumentException>(() => new ClusterPlacementService(
        [
            new ClusterNodeRegistration(" ", 1, 1)
        ]));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ClusterPlacementService(
        [
            new ClusterNodeRegistration("node-a", 0, 1)
        ]));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ClusterPlacementService(
        [
            new ClusterNodeRegistration("node-a", 1, 0)
        ]));
        Assert.Throws<ArgumentException>(() => new ClusterPlacementService(
        [
            new ClusterNodeRegistration("node-a", 1, 1),
            new ClusterNodeRegistration("node-a", 1, 1)
        ]));

        var placement = new ClusterPlacementService(
        [
            new ClusterNodeRegistration("node-a", 1, 1)
        ]);
        Assert.Throws<ArgumentException>(() => placement.GetPlacement(" "));
        Assert.Throws<ArgumentException>(() => placement.GetPlacement("missing"));
        Assert.Throws<ArgumentException>(() => placement.TryGetOwner(" ", out _));
        Assert.Throws<ArgumentException>(() => placement.GetShardGameCount(new ShardAddress("missing", 0)));
        Assert.Throws<ArgumentOutOfRangeException>(() => placement.GetShardGameCount(new ShardAddress("node-a", 9)));
        Assert.Throws<ArgumentException>(() => placement.GetGamesOnNode("missing"));
    }
}
