namespace SpaceBattle.Server;

public sealed class ShardMemoryBudget
{
    public ShardMemoryBudget(long softLimitBytes, long hardLimitBytes, long reserveBytes)
    {
        if (softLimitBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(softLimitBytes));
        }

        if (hardLimitBytes < softLimitBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(hardLimitBytes));
        }

        if (reserveBytes < 0 || reserveBytes > hardLimitBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(reserveBytes));
        }

        SoftLimitBytes = softLimitBytes;
        HardLimitBytes = hardLimitBytes;
        ReserveBytes = reserveBytes;
    }

    public long SoftLimitBytes { get; }

    public long HardLimitBytes { get; }

    public long ReserveBytes { get; }
}

public sealed record GameMemoryUsage(string GameId, long EstimatedBytes);

public sealed record ShardLoadSnapshot(
    ShardAddress Address,
    long UsedBytes,
    int GameCount,
    int QueueCount,
    long DiffHistoryBytes,
    ShardMemoryBudget Budget,
    IReadOnlyList<GameMemoryUsage> Games);

public enum ShardPressureState
{
    Normal,
    Soft,
    Hard
}

public interface IShardPressurePolicy
{
    ShardPressureState Evaluate(ShardLoadSnapshot load);
}

public sealed class ThresholdShardPressurePolicy : IShardPressurePolicy
{
    public ShardPressureState Evaluate(ShardLoadSnapshot load)
    {
        ArgumentNullException.ThrowIfNull(load);
        if (load.UsedBytes >= load.Budget.HardLimitBytes)
        {
            return ShardPressureState.Hard;
        }

        if (load.UsedBytes >= load.Budget.SoftLimitBytes)
        {
            return ShardPressureState.Soft;
        }

        return ShardPressureState.Normal;
    }
}
