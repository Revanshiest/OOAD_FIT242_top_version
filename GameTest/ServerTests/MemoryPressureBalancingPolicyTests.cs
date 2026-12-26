using SpaceBattle.Server;

namespace SpaceBattle.Lib.Test;

public class MemoryPressureBalancingPolicyTests
{
    private static readonly ShardMemoryBudget Budget = new(100, 120, 10);

    [Fact]
    public void Plan_MovesLargestGameFromHotShardToColdShardWithRoom()
    {
        var policy = new MemoryPressureBalancingPolicy(new ThresholdShardPressurePolicy());
        var loads = new[]
        {
            ShardMemoryBudgetTests.Load(
                110,
                Budget,
                "node-a",
                0,
                new GameMemoryUsage("big", 60),
                new GameMemoryUsage("small", 10)),
            ShardMemoryBudgetTests.Load(
                10,
                Budget,
                "node-b",
                0,
                new GameMemoryUsage("other", 10))
        };

        var plan = policy.Plan(loads);

        var action = Assert.Single(plan);
        Assert.Equal("big", action.GameId);
        Assert.Equal(new ShardAddress("node-a", 0), action.From);
        Assert.Equal(new ShardAddress("node-b", 0), action.To);
        Assert.Equal(60, action.EstimatedBytes);
    }

    [Fact]
    public void Plan_DoesNotOverfillTargetAboveSoftLimitAndStopsWhenNoMoveHelps()
    {
        var policy = new MemoryPressureBalancingPolicy(new ThresholdShardPressurePolicy());
        var loads = new[]
        {
            ShardMemoryBudgetTests.Load(
                180,
                Budget,
                "node-a",
                0,
                new GameMemoryUsage("g1", 40),
                new GameMemoryUsage("g2", 40),
                new GameMemoryUsage("g3", 40),
                new GameMemoryUsage("g4", 40)),
            ShardMemoryBudgetTests.Load(0, Budget, "node-b", 0)
        };

        var plan = policy.Plan(loads);

        Assert.Equal(2, plan.Count);
        Assert.All(plan, action => Assert.Equal(new ShardAddress("node-b", 0), action.To));
        Assert.Equal(80, plan.Sum(action => action.EstimatedBytes));
    }

    [Fact]
    public void Plan_SkipsWhenNoTargetCanFitAnyGameOrTargetHasNoGames()
    {
        var policy = new MemoryPressureBalancingPolicy(new ThresholdShardPressurePolicy());
        var hugeSource = new[]
        {
            ShardMemoryBudgetTests.Load(150, Budget, "node-a", 0, new GameMemoryUsage("huge", 1000)),
            ShardMemoryBudgetTests.Load(95, Budget, "node-b", 0, new GameMemoryUsage("other", 95))
        };

        Assert.Empty(policy.Plan(hugeSource));

        var emptySource = new[]
        {
            ShardMemoryBudgetTests.Load(150, Budget, "node-a", 0),
            ShardMemoryBudgetTests.Load(0, Budget, "node-b", 0)
        };
        Assert.Empty(policy.Plan(emptySource));
    }

    [Fact]
    public void Plan_PrefersHardPressureOverSoftAndUsesDeterministicOrder()
    {
        var policy = new MemoryPressureBalancingPolicy(new ThresholdShardPressurePolicy());
        var softBudget = new ShardMemoryBudget(100, 200, 10);
        var loads = new[]
        {
            ShardMemoryBudgetTests.Load(110, softBudget, "node-a", 0, new GameMemoryUsage("a", 20)),
            ShardMemoryBudgetTests.Load(150, softBudget, "node-b", 0, new GameMemoryUsage("b", 80)),
            ShardMemoryBudgetTests.Load(0, softBudget, "node-c", 0)
        };

        var plan = policy.Plan(loads);

        Assert.NotEmpty(plan);
        Assert.Contains(plan, action => action.GameId == "b" && action.From.NodeId == "node-b");
    }

    [Fact]
    public void Plan_TieBreaksByNodeAndShardAddressAndPrefersHardSource()
    {
        var policy = new MemoryPressureBalancingPolicy(new ThresholdShardPressurePolicy());
        var tieLoads = new[]
        {
            ShardMemoryBudgetTests.Load(110, Budget, "node-a", 1, new GameMemoryUsage("a1", 10)),
            ShardMemoryBudgetTests.Load(110, Budget, "node-a", 0, new GameMemoryUsage("a0", 10)),
            ShardMemoryBudgetTests.Load(110, Budget, "node-z", 0, new GameMemoryUsage("z", 10)),
            ShardMemoryBudgetTests.Load(110, Budget, "node-z", 1, new GameMemoryUsage("z1", 10)),
            ShardMemoryBudgetTests.Load(0, Budget, "node-b", 0)
        };

        var tiePlan = policy.Plan(tieLoads);

        Assert.NotEmpty(tiePlan);
        Assert.Equal(new ShardAddress("node-a", 0), tiePlan[0].From);
        Assert.Equal("a0", tiePlan[0].GameId);

        var hardLoads = new[]
        {
            ShardMemoryBudgetTests.Load(110, Budget, "node-a", 0, new GameMemoryUsage("soft", 20)),
            ShardMemoryBudgetTests.Load(130, Budget, "node-b", 0, new GameMemoryUsage("hard", 20)),
            ShardMemoryBudgetTests.Load(0, Budget, "node-c", 0)
        };

        var hardPlan = policy.Plan(hardLoads);

        Assert.NotEmpty(hardPlan);
        Assert.Equal(new ShardAddress("node-b", 0), hardPlan[0].From);
        Assert.Equal("hard", hardPlan[0].GameId);
    }

    [Fact]
    public void Policy_RejectsInvalidArguments()
    {
        Assert.Throws<ArgumentNullException>(() => new MemoryPressureBalancingPolicy(null!));
        var policy = new MemoryPressureBalancingPolicy(new ThresholdShardPressurePolicy());
        Assert.Throws<ArgumentNullException>(() => policy.Plan(null!));
    }
}
