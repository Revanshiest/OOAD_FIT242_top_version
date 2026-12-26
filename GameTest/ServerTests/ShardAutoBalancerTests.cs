using SpaceBattle.Server;

namespace SpaceBattle.Lib.Test;

public class ShardAutoBalancerTests
{
    private sealed class FakePolicy(IReadOnlyList<MemoryRebalanceAction> actions) : IBalancingPolicy
    {
        public int Calls { get; private set; }

        public IReadOnlyList<MemoryRebalanceAction> Plan(IReadOnlyList<ShardLoadSnapshot> loads)
        {
            Calls++;
            return actions;
        }
    }

    [Fact]
    public void RunOnce_PlansAndExecutesMigrationsInOrder()
    {
        var budget = new ShardMemoryBudget(100, 120, 10);
        var loads = new[]
        {
            ShardMemoryBudgetTests.Load(110, budget, "node-a", 0, new GameMemoryUsage("g1", 60))
        };
        var actions = new[]
        {
            new MemoryRebalanceAction("g1", new ShardAddress("node-a", 0), new ShardAddress("node-b", 0), 60),
            new MemoryRebalanceAction("g2", new ShardAddress("node-a", 0), new ShardAddress("node-b", 1), 30)
        };
        var policy = new FakePolicy(actions);
        var migrated = new List<(string GameId, ShardAddress Target)>();
        var balancer = new ShardAutoBalancer(
            () => loads,
            policy,
            (gameId, target) => migrated.Add((gameId, target)));

        var result = balancer.RunOnce();

        Assert.Equal(1, policy.Calls);
        Assert.Equal(actions, result);
        Assert.Equal(
            [("g1", new ShardAddress("node-b", 0)), ("g2", new ShardAddress("node-b", 1))],
            migrated);
    }

    [Fact]
    public void RunOnce_WithoutActionsDoesNotMigrate()
    {
        var migrated = 0;
        var balancer = new ShardAutoBalancer(
            () => [],
            new FakePolicy([]),
            (_, _) => migrated++);

        var result = balancer.RunOnce();

        Assert.Empty(result);
        Assert.Equal(0, migrated);
    }

    [Fact]
    public void AutoBalancer_RejectsInvalidArguments()
    {
        var policy = new FakePolicy([]);
        Assert.Throws<ArgumentNullException>(() => new ShardAutoBalancer(null!, policy, (_, _) => { }));
        Assert.Throws<ArgumentNullException>(() => new ShardAutoBalancer(() => [], null!, (_, _) => { }));
        Assert.Throws<ArgumentNullException>(() => new ShardAutoBalancer(() => [], policy, null!));
    }
}
