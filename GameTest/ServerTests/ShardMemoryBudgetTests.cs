using SpaceBattle.Server;

namespace SpaceBattle.Lib.Test;

public class ShardMemoryBudgetTests
{
    [Fact]
    public void Budget_StoresLimitsAndRejectsInvalidValues()
    {
        var budget = new ShardMemoryBudget(softLimitBytes: 100, hardLimitBytes: 120, reserveBytes: 20);

        Assert.Equal(100, budget.SoftLimitBytes);
        Assert.Equal(120, budget.HardLimitBytes);
        Assert.Equal(20, budget.ReserveBytes);

        Assert.Throws<ArgumentOutOfRangeException>(() => new ShardMemoryBudget(0, 120, 20));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ShardMemoryBudget(100, 90, 20));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ShardMemoryBudget(100, 120, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ShardMemoryBudget(100, 120, 121));
    }

    [Fact]
    public void PressurePolicy_ClassifiesNormalSoftAndHard()
    {
        var policy = new ThresholdShardPressurePolicy();
        var budget = new ShardMemoryBudget(100, 120, 20);

        Assert.Equal(
            ShardPressureState.Normal,
            policy.Evaluate(Load(99, budget)));
        Assert.Equal(
            ShardPressureState.Soft,
            policy.Evaluate(Load(100, budget)));
        Assert.Equal(
            ShardPressureState.Soft,
            policy.Evaluate(Load(119, budget)));
        Assert.Equal(
            ShardPressureState.Hard,
            policy.Evaluate(Load(120, budget)));
        Assert.Throws<ArgumentNullException>(() => policy.Evaluate(null!));
    }

    internal static ShardLoadSnapshot Load(
        long usedBytes,
        ShardMemoryBudget budget,
        string nodeId = "node-a",
        int shardId = 0,
        params GameMemoryUsage[] games)
    {
        return new ShardLoadSnapshot(
            new ShardAddress(nodeId, shardId),
            usedBytes,
            games.Length,
            0,
            games.Sum(game => game.EstimatedBytes / 4),
            budget,
            games);
    }
}
