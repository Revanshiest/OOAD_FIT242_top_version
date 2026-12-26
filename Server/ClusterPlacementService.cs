namespace SpaceBattle.Server;

public sealed record ShardAddress(string NodeId, int ShardId);

public sealed record ClusterNodeRegistration(
    string NodeId,
    int ShardCount,
    int MaxGamesPerShard);

public enum ClusterGameStatus
{
    Active,
    Migrating
}

public sealed record ClusterGamePlacement(
    string GameId,
    ShardAddress Owner,
    ClusterGameStatus Status,
    ShardAddress? Target);

public sealed record MigrationPlanItem(
    string GameId,
    ShardAddress From,
    ShardAddress To);

/// <summary>
/// Cluster-wide ownership table. Every game has exactly one current owner shard
/// (NodeId + local ShardId); migration marks a target until completion.
/// </summary>
public sealed class ClusterPlacementService
{
    private readonly object _gate = new();
    private readonly Dictionary<string, ClusterNodeRegistration> _nodes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<ShardAddress>> _nodeShards = new(StringComparer.Ordinal);
    private readonly Dictionary<ShardAddress, int> _counts = new();
    private readonly Dictionary<string, ClusterGamePlacement> _placements = new(StringComparer.Ordinal);

    public ClusterPlacementService(IEnumerable<ClusterNodeRegistration> nodes)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        foreach (var node in nodes)
        {
            RegisterNode(node);
        }
    }

    public IReadOnlyList<string> NodeIds
    {
        get
        {
            lock (_gate)
            {
                return _nodes.Keys.ToList();
            }
        }
    }

    public void RegisterNode(ClusterNodeRegistration node)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentException.ThrowIfNullOrWhiteSpace(node.NodeId);
        if (node.ShardCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(node), "Shard count must be positive.");
        }

        if (node.MaxGamesPerShard <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(node), "Shard capacity must be positive.");
        }

        lock (_gate)
        {
            if (_nodes.ContainsKey(node.NodeId))
            {
                throw new ArgumentException($"Node '{node.NodeId}' is already registered.", nameof(node));
            }

            var shards = new List<ShardAddress>(node.ShardCount);
            for (var shardId = 0; shardId < node.ShardCount; shardId++)
            {
                var address = new ShardAddress(node.NodeId, shardId);
                shards.Add(address);
                _counts[address] = 0;
            }

            _nodes.Add(node.NodeId, node);
            _nodeShards.Add(node.NodeId, shards);
        }
    }

    public bool UnregisterNode(string nodeId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);
        lock (_gate)
        {
            if (!_nodes.ContainsKey(nodeId))
            {
                return false;
            }

            if (_placements.Values.Any(placement => placement.Owner.NodeId == nodeId))
            {
                return false;
            }

            _nodes.Remove(nodeId);
            foreach (var shard in _nodeShards[nodeId])
            {
                _counts.Remove(shard);
            }

            _nodeShards.Remove(nodeId);
            return true;
        }
    }

    public ClusterGamePlacement Assign(string gameId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);
        lock (_gate)
        {
            if (_placements.ContainsKey(gameId))
            {
                throw new InvalidOperationException($"Game '{gameId}' is already placed.");
            }

            var owner = ChooseLeastLoadedShardLocked();
            var placement = new ClusterGamePlacement(gameId, owner, ClusterGameStatus.Active, null);
            _placements.Add(gameId, placement);
            _counts[owner]++;
            return placement;
        }
    }

    public ClusterGamePlacement GetPlacement(string gameId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);
        lock (_gate)
        {
            return RequirePlacementLocked(gameId);
        }
    }

    public bool TryGetOwner(string gameId, out ShardAddress owner)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);
        lock (_gate)
        {
            if (_placements.TryGetValue(gameId, out var placement))
            {
                owner = placement.Owner;
                return true;
            }

            owner = null!;
            return false;
        }
    }

    public ClusterGamePlacement BeginMigration(string gameId, ShardAddress target)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);
        ArgumentNullException.ThrowIfNull(target);
        lock (_gate)
        {
            var current = RequirePlacementLocked(gameId);
            if (current.Owner == target)
            {
                throw new ArgumentException("Target shard is the current owner.", nameof(target));
            }

            if (!_nodes.TryGetValue(target.NodeId, out var node) ||
                target.ShardId < 0 ||
                target.ShardId >= node.ShardCount)
            {
                throw new ArgumentException($"Target shard '{target.NodeId}:{target.ShardId}' does not exist.", nameof(target));
            }

            if (current.Status != ClusterGameStatus.Active)
            {
                throw new InvalidOperationException($"Game '{gameId}' is already migrating.");
            }

            if (_counts[target] >= node.MaxGamesPerShard)
            {
                throw new InvalidOperationException($"Shard '{target.NodeId}:{target.ShardId}' is full.");
            }

            var migrating = current with
            {
                Status = ClusterGameStatus.Migrating,
                Target = target
            };
            _placements[gameId] = migrating;
            return migrating;
        }
    }

    public ClusterGamePlacement CompleteMigration(string gameId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);
        lock (_gate)
        {
            var current = RequirePlacementLocked(gameId);
            if (current.Status != ClusterGameStatus.Migrating)
            {
                throw new InvalidOperationException($"Game '{gameId}' is not migrating.");
            }

            var target = current.Target!;
            var completed = current with
            {
                Owner = target,
                Status = ClusterGameStatus.Active,
                Target = null
            };
            _counts[current.Owner]--;
            _counts[target]++;
            _placements[gameId] = completed;
            return completed;
        }
    }

    public ClusterGamePlacement CancelMigration(string gameId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);
        lock (_gate)
        {
            var current = RequirePlacementLocked(gameId);
            if (current.Status != ClusterGameStatus.Migrating)
            {
                throw new InvalidOperationException($"Game '{gameId}' is not migrating.");
            }

            var cancelled = current with
            {
                Status = ClusterGameStatus.Active,
                Target = null
            };
            _placements[gameId] = cancelled;
            return cancelled;
        }
    }

    public bool Release(string gameId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);
        lock (_gate)
        {
            if (!_placements.Remove(gameId, out var placement))
            {
                return false;
            }

            _counts[placement.Owner]--;
            return true;
        }
    }

    public int GetShardGameCount(ShardAddress shard)
    {
        ArgumentNullException.ThrowIfNull(shard);
        lock (_gate)
        {
            ValidateShardLocked(shard);
            return _counts[shard];
        }
    }

    public IReadOnlyList<ClusterGamePlacement> GetGamesOnNode(string nodeId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);
        lock (_gate)
        {
            if (!_nodes.ContainsKey(nodeId))
            {
                throw new ArgumentException($"Node '{nodeId}' was not found.", nameof(nodeId));
            }

            return _placements.Values
                .Where(placement => string.Equals(placement.Owner.NodeId, nodeId, StringComparison.Ordinal))
                .ToList();
        }
    }

    public IReadOnlyList<MigrationPlanItem> PlanRebalance()
    {
        lock (_gate)
        {
            var counts = new Dictionary<ShardAddress, int>(_counts);
            var gamesByShard = _placements.Values
                .Where(placement => placement.Status == ClusterGameStatus.Active)
                .GroupBy(placement => placement.Owner)
                .ToDictionary(
                    group => group.Key,
                    group => new Queue<string>(group.Select(placement => placement.GameId)));
            var plan = new List<MigrationPlanItem>();
            while (true)
            {
                var busiest = counts.OrderByDescending(pair => pair.Value).ThenBy(pair => pair.Key.NodeId, StringComparer.Ordinal).ThenBy(pair => pair.Key.ShardId).First();
                var emptiest = counts.OrderBy(pair => pair.Value).ThenBy(pair => pair.Key.NodeId, StringComparer.Ordinal).ThenBy(pair => pair.Key.ShardId).First();
                if (busiest.Value - emptiest.Value <= 1)
                {
                    return plan;
                }

                if (!gamesByShard.TryGetValue(busiest.Key, out var games) || games.Count == 0)
                {
                    return plan;
                }

                var gameId = games.Dequeue();
                plan.Add(new MigrationPlanItem(gameId, busiest.Key, emptiest.Key));
                counts[busiest.Key]--;
                counts[emptiest.Key]++;
            }
        }
    }

    public IReadOnlyList<MigrationPlanItem> PlanDrainNode(string nodeId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);
        lock (_gate)
        {
            if (!_nodes.ContainsKey(nodeId))
            {
                throw new ArgumentException($"Node '{nodeId}' was not found.", nameof(nodeId));
            }

            var games = _placements.Values
                .Where(placement => placement.Status == ClusterGameStatus.Active &&
                                    string.Equals(placement.Owner.NodeId, nodeId, StringComparison.Ordinal))
                .Select(placement => placement.GameId)
                .ToList();
            var counts = new Dictionary<ShardAddress, int>(_counts);
            var plan = new List<MigrationPlanItem>();
            foreach (var gameId in games)
            {
                var from = _placements[gameId].Owner;
                var candidates = _counts.Keys
                    .Where(shard => !string.Equals(shard.NodeId, nodeId, StringComparison.Ordinal))
                    .Where(shard => counts[shard] < _nodes[shard.NodeId].MaxGamesPerShard)
                    .ToList();
                if (candidates.Count == 0)
                {
                    throw new InvalidOperationException("No cluster capacity to drain node.");
                }

                var target = candidates
                    .OrderBy(shard => counts[shard])
                    .ThenBy(shard => shard.NodeId, StringComparer.Ordinal)
                    .ThenBy(shard => shard.ShardId)
                    .First();
                plan.Add(new MigrationPlanItem(gameId, from, target));
                counts[from]--;
                counts[target]++;
            }

            return plan;
        }
    }

    private ClusterGamePlacement RequirePlacementLocked(string gameId)
    {
        return _placements.TryGetValue(gameId, out var placement)
            ? placement
            : throw new ArgumentException($"Unknown game '{gameId}'.", nameof(gameId));
    }

    private ShardAddress ChooseLeastLoadedShardLocked()
    {
        ShardAddress? best = null;
        var bestCount = int.MaxValue;
        foreach (var (nodeId, shards) in _nodeShards)
        {
            var max = _nodes[nodeId].MaxGamesPerShard;
            foreach (var shard in shards)
            {
                var count = _counts[shard];
                if (count < max && count < bestCount)
                {
                    best = shard;
                    bestCount = count;
                }
            }
        }

        return best ?? throw new InvalidOperationException("No cluster shard has placement capacity.");
    }

    private void ValidateShardLocked(ShardAddress shard)
    {
        if (!_nodes.TryGetValue(shard.NodeId, out var node))
        {
            throw new ArgumentException($"Node '{shard.NodeId}' was not found.", nameof(shard));
        }

        if (shard.ShardId < 0 || shard.ShardId >= node.ShardCount)
        {
            throw new ArgumentOutOfRangeException(nameof(shard), "Shard id is outside the node shard range.");
        }
    }
}
