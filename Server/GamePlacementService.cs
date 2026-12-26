namespace SpaceBattle.Server;

public enum GamePlacementStatus
{
    Active,
    Migrating
}

public sealed record GamePlacement(
    string GameId,
    int ShardId,
    GamePlacementStatus Status,
    int? ProxyTargetShard);

/// <summary>
/// In-process game-to-shard table. The last shard is reserve capacity used
/// only after regular shards are full. Migration is two-phase: a proxy
/// target is recorded while markers in game queues preserve order.
/// </summary>
public sealed class GamePlacementService
{
    private readonly object _gate = new();
    private readonly Dictionary<string, GamePlacement> _placements = new(StringComparer.Ordinal);
    private readonly int _shardCount;
    private readonly int _maxGamesPerShard;

    public int ShardCount => _shardCount;

    public GamePlacementService(int shardCount, int maxGamesPerShard)
    {
        if (shardCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(shardCount));
        }

        if (maxGamesPerShard <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxGamesPerShard));
        }

        _shardCount = shardCount;
        _maxGamesPerShard = maxGamesPerShard;
    }

    public GamePlacement Assign(string gameId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);

        lock (_gate)
        {
            if (_placements.ContainsKey(gameId))
            {
                throw new InvalidOperationException($"Game '{gameId}' is already placed.");
            }

            var shardId = ChooseShardLocked();
            var placement = new GamePlacement(gameId, shardId, GamePlacementStatus.Active, null);
            _placements.Add(gameId, placement);
            return placement;
        }
    }

    public GamePlacement AssignAt(string gameId, int shardId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);
        if (shardId < 0 || shardId >= _shardCount)
        {
            throw new ArgumentOutOfRangeException(nameof(shardId));
        }

        lock (_gate)
        {
            if (_placements.ContainsKey(gameId))
            {
                throw new InvalidOperationException($"Game '{gameId}' is already placed.");
            }

            if (CountLocked(shardId) >= _maxGamesPerShard)
            {
                throw new InvalidOperationException($"Shard '{shardId}' is full.");
            }

            var placement = new GamePlacement(gameId, shardId, GamePlacementStatus.Active, null);
            _placements.Add(gameId, placement);
            return placement;
        }
    }

    public GamePlacement GetPlacement(string gameId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);
        lock (_gate)
        {
            return GetPlacementLocked(gameId);
        }
    }

    public bool TryGetShard(string gameId, out int shardId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);
        lock (_gate)
        {
            if (_placements.TryGetValue(gameId, out var placement))
            {
                shardId = placement.ShardId;
                return true;
            }

            shardId = -1;
            return false;
        }
    }

    public GamePlacement BeginMigration(string gameId, int targetShard)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);
        if (targetShard < 0 || targetShard >= _shardCount)
        {
            throw new ArgumentOutOfRangeException(nameof(targetShard));
        }

        lock (_gate)
        {
            var current = GetPlacementLocked(gameId);
            if (targetShard == current.ShardId)
            {
                throw new ArgumentException("Target shard is the current shard.", nameof(targetShard));
            }

            if (current.Status != GamePlacementStatus.Active)
            {
                throw new InvalidOperationException($"Game '{gameId}' is already migrating.");
            }

            if (CountLocked(targetShard) >= _maxGamesPerShard)
            {
                throw new InvalidOperationException($"Shard '{targetShard}' is full.");
            }

            var migrating = current with
            {
                Status = GamePlacementStatus.Migrating,
                ProxyTargetShard = targetShard
            };
            _placements[gameId] = migrating;
            return migrating;
        }
    }

    public GamePlacement CompleteMigration(string gameId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);

        lock (_gate)
        {
            var current = GetPlacementLocked(gameId);
            if (current.Status != GamePlacementStatus.Migrating)
            {
                throw new InvalidOperationException($"Game '{gameId}' is not migrating.");
            }

            var completed = current with
            {
                ShardId = current.ProxyTargetShard!.Value,
                Status = GamePlacementStatus.Active,
                ProxyTargetShard = null
            };
            _placements[gameId] = completed;
            return completed;
        }
    }

    public bool Release(string gameId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);
        lock (_gate)
        {
            return _placements.Remove(gameId);
        }
    }

    public int GetShardGameCount(int shardId)
    {
        if (shardId < 0 || shardId >= _shardCount)
        {
            throw new ArgumentOutOfRangeException(nameof(shardId));
        }

        lock (_gate)
        {
            return CountLocked(shardId);
        }
    }

    private int ChooseShardLocked()
    {
        var reserveShard = _shardCount - 1;

        var bestShard = -1;
        var bestCount = int.MaxValue;
        for (var shard = 0; shard < reserveShard; shard++)
        {
            var count = CountLocked(shard);
            if (count < _maxGamesPerShard && count < bestCount)
            {
                bestShard = shard;
                bestCount = count;
            }
        }

        if (bestShard >= 0)
        {
            return bestShard;
        }

        if (CountLocked(reserveShard) < _maxGamesPerShard)
        {
            return reserveShard;
        }

        throw new InvalidOperationException("No shard has placement capacity.");
    }

    private int CountLocked(int shardId)
    {
        return _placements.Values.Count(placement => placement.ShardId == shardId);
    }

    private GamePlacement GetPlacementLocked(string gameId)
    {
        return _placements.TryGetValue(gameId, out var placement)
            ? placement
            : throw new ArgumentException($"Unknown game '{gameId}'.", nameof(gameId));
    }
}

/// <summary>Simple sizing rule: grow when queued work passes soft capacity.</summary>
public static class WorkerPoolSizer
{
    public static int DesiredWorkers(int queued, int capacityPerWorker, int minWorkers, int maxWorkers)
    {
        if (queued < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(queued));
        }

        if (capacityPerWorker <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacityPerWorker));
        }

        if (minWorkers <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(minWorkers));
        }

        if (maxWorkers < minWorkers)
        {
            throw new ArgumentOutOfRangeException(nameof(maxWorkers));
        }

        if (queued == 0)
        {
            return minWorkers;
        }

        var softCapacity = capacityPerWorker * 0.75;
        var desired = (int)Math.Ceiling(queued / softCapacity);
        return Math.Clamp(desired, minWorkers, maxWorkers);
    }
}
