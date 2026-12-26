namespace SpaceBattle.Server;

public sealed record MemoryRebalanceAction(
    string GameId,
    ShardAddress From,
    ShardAddress To,
    long EstimatedBytes);

public interface IBalancingPolicy
{
    IReadOnlyList<MemoryRebalanceAction> Plan(IReadOnlyList<ShardLoadSnapshot> loads);
}

/// <summary>
/// Moves games away from shards that reached the soft/hard memory threshold.
/// A target must remain below its soft limit after receiving the game and
/// must keep its reserve inside the hard limit.
/// </summary>
public sealed class MemoryPressureBalancingPolicy : IBalancingPolicy
{
    private readonly IShardPressurePolicy _pressurePolicy;

    public MemoryPressureBalancingPolicy(IShardPressurePolicy pressurePolicy)
    {
        ArgumentNullException.ThrowIfNull(pressurePolicy);
        _pressurePolicy = pressurePolicy;
    }

    public IReadOnlyList<MemoryRebalanceAction> Plan(IReadOnlyList<ShardLoadSnapshot> loads)
    {
        ArgumentNullException.ThrowIfNull(loads);
        var states = loads.Select(load => new WorkingShard(load)).ToList();
        var plan = new List<MemoryRebalanceAction>();
        var blocked = new HashSet<ShardAddress>();

        while (true)
        {
            var source = FindSource(states, blocked);
            if (source is null)
            {
                return plan;
            }

            var choice = FindMove(source, states);
            if (choice is null)
            {
                blocked.Add(source.Snapshot.Address);
                continue;
            }

            var (target, game) = choice.Value;
            plan.Add(new MemoryRebalanceAction(
                game.GameId,
                source.Snapshot.Address,
                target.Snapshot.Address,
                game.EstimatedBytes));
            source.Games.Remove(game);
            source.UsedBytes -= game.EstimatedBytes;
            target.Games.Add(game);
            target.UsedBytes += game.EstimatedBytes;
        }
    }

    private WorkingShard? FindSource(List<WorkingShard> states, HashSet<ShardAddress> blocked)
    {
        WorkingShard? best = null;
        ShardPressureState bestPressure = ShardPressureState.Normal;
        foreach (var candidate in states)
        {
            if (blocked.Contains(candidate.Snapshot.Address))
            {
                continue;
            }

            var pressure = _pressurePolicy.Evaluate(candidate.ToSnapshot());
            if (pressure == ShardPressureState.Normal)
            {
                continue;
            }

            if (best is null ||
                pressure > bestPressure ||
                (pressure == bestPressure && candidate.UsedBytes > best.UsedBytes) ||
                (pressure == bestPressure &&
                 candidate.UsedBytes == best.UsedBytes &&
                 CompareAddress(candidate.Snapshot.Address, best.Snapshot.Address) < 0))
            {
                best = candidate;
                bestPressure = pressure;
            }
        }

        return best;
    }

    private static (WorkingShard Target, GameMemoryUsage Game)? FindMove(
        WorkingShard source,
        List<WorkingShard> states)
    {
        foreach (var target in states
                     .Where(candidate => !ReferenceEquals(candidate, source))
                     .OrderBy(candidate => candidate.UsedBytes)
                     .ThenBy(candidate => candidate.Snapshot.Address.NodeId, StringComparer.Ordinal)
                     .ThenBy(candidate => candidate.Snapshot.Address.ShardId))
        {
            var game = source.Games
                .OrderByDescending(item => item.EstimatedBytes)
                .ThenBy(item => item.GameId, StringComparer.Ordinal)
                .FirstOrDefault(item =>
                    target.UsedBytes + item.EstimatedBytes < target.Snapshot.Budget.SoftLimitBytes &&
                    target.UsedBytes + item.EstimatedBytes + target.Snapshot.Budget.ReserveBytes <=
                    target.Snapshot.Budget.HardLimitBytes);
            if (game is not null)
            {
                return (target, game);
            }
        }

        return null;
    }

    private static int CompareAddress(ShardAddress left, ShardAddress right)
    {
        var node = string.CompareOrdinal(left.NodeId, right.NodeId);
        return node != 0 ? node : left.ShardId.CompareTo(right.ShardId);
    }

    private sealed class WorkingShard(ShardLoadSnapshot snapshot)
    {
        public ShardLoadSnapshot Snapshot { get; } = snapshot;

        public long UsedBytes { get; set; } = snapshot.UsedBytes;

        public List<GameMemoryUsage> Games { get; } = snapshot.Games.ToList();

        public ShardLoadSnapshot ToSnapshot()
        {
            return Snapshot with { UsedBytes = UsedBytes };
        }
    }
}
