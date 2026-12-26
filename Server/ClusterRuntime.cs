using System.Diagnostics;

namespace SpaceBattle.Server;

/// <summary>
/// Cluster gateway: routes game operations to the current owner node, waits
/// for in-flight migrations instead of dropping requests, and orchestrates
/// cross-node migration, rebalance and node drain.
/// </summary>
public sealed class ClusterRuntime : IGameEndpoint
{
    private readonly ClusterPlacementService _placement;
    private readonly IClusterNodeTransport _transport;
    private readonly TimeSpan _migrationWaitTimeout;
    private readonly object[] _gameGates =
        Enumerable.Range(0, 64).Select(_ => new object()).ToArray();
    private volatile bool _isAccepting = true;

    public ClusterRuntime(
        ClusterPlacementService placement,
        IClusterNodeTransport transport,
        TimeSpan? migrationWaitTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(placement);
        ArgumentNullException.ThrowIfNull(transport);
        var timeout = migrationWaitTimeout ?? TimeSpan.FromSeconds(5);
        if (timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(migrationWaitTimeout));
        }

        _placement = placement;
        _transport = transport;
        _migrationWaitTimeout = timeout;
    }

    public bool IsAccepting => _isAccepting;

    public void StopAccepting() => _isAccepting = false;

    public void ResumeAccepting() => _isAccepting = true;

    public CreatedGame CreateGame()
    {
        var assigned = _placement.Assign(Guid.NewGuid().ToString("D"));
        try
        {
            return _transport.CreateGame(assigned.Owner, assigned.GameId);
        }
        catch
        {
            _placement.Release(assigned.GameId);
            throw;
        }
    }

    public JoinedSession JoinGame(string gameId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);
        lock (GateFor(gameId))
        {
            return _transport.JoinGame(ResolveActiveOwner(gameId), gameId);
        }
    }

    public PostMessageResult PostMessage(string sessionId, string accessToken, MessageEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        EnsureAccepting();
        if (string.IsNullOrWhiteSpace(envelope.GameId))
        {
            throw new ServerEndpointException(
                ServerEndpointErrorKind.BadRequest,
                "MessageId, GameId and CommandType are required.");
        }

        lock (GateFor(envelope.GameId))
        {
            return _transport.PostMessage(
                ResolveActiveOwner(envelope.GameId),
                sessionId,
                accessToken,
                envelope);
        }
    }

    public GameSnapshot GetSnapshot(string gameId, string sessionId, string accessToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);
        lock (GateFor(gameId))
        {
            return _transport.GetSnapshot(
                ResolveActiveOwner(gameId),
                gameId,
                sessionId,
                accessToken);
        }
    }

    public StatePollResult GetState(string gameId, string sessionId, string accessToken, long after)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);
        lock (GateFor(gameId))
        {
            return _transport.GetState(
                ResolveActiveOwner(gameId),
                gameId,
                sessionId,
                accessToken,
                after);
        }
    }

    public IReadOnlyList<ShardLoadSnapshot> GetShardLoads()
    {
        var loads = new List<ShardLoadSnapshot>();
        foreach (var nodeId in _placement.NodeIds)
        {
            loads.AddRange(_transport.GetShardLoads(nodeId));
        }

        return loads;
    }

    public ClusterGamePlacement MigrateGame(string gameId, ShardAddress target)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);
        ArgumentNullException.ThrowIfNull(target);
        lock (GateFor(gameId))
        {
            var migrating = _placement.BeginMigration(gameId, target);
            var source = migrating.Owner;
            GameStateSnapshot? exported = null;
            try
            {
                exported = _transport.ExportGame(source, gameId);
                _transport.ImportGame(target, exported);
                return _placement.CompleteMigration(gameId);
            }
            catch
            {
                _placement.CancelMigration(gameId);
                if (exported is not null)
                {
                    _transport.ImportGame(source, exported);
                }

                throw;
            }
        }
    }

    public IReadOnlyList<ClusterGamePlacement> Rebalance()
    {
        var plan = _placement.PlanRebalance();
        var completed = new List<ClusterGamePlacement>(plan.Count);
        foreach (var item in plan)
        {
            completed.Add(MigrateGame(item.GameId, item.To));
        }

        return completed;
    }

    public IReadOnlyList<ClusterGamePlacement> DrainNode(string nodeId)
    {
        var plan = _placement.PlanDrainNode(nodeId);
        var completed = new List<ClusterGamePlacement>(plan.Count);
        foreach (var item in plan)
        {
            completed.Add(MigrateGame(item.GameId, item.To));
        }

        _placement.UnregisterNode(nodeId);
        return completed;
    }

    private ShardAddress ResolveActiveOwner(string gameId)
    {
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            if (!_placement.TryGetOwner(gameId, out _))
            {
                throw new ServerEndpointException(
                    ServerEndpointErrorKind.NotFound,
                    $"Game '{gameId}' was not found.");
            }

            var placement = _placement.GetPlacement(gameId);
            if (placement.Status == ClusterGameStatus.Active)
            {
                return placement.Owner;
            }

            if (stopwatch.Elapsed >= _migrationWaitTimeout)
            {
                throw new ServerEndpointException(
                    ServerEndpointErrorKind.Overloaded,
                    "Game is migrating; retry later.");
            }

            Thread.Sleep(10);
        }
    }

    private void EnsureAccepting()
    {
        if (!_isAccepting)
        {
            throw new ServerEndpointException(
                ServerEndpointErrorKind.Overloaded,
                "Server is stopping and does not accept new messages.");
        }
    }

    private object GateFor(string gameId)
    {
        return _gameGates[(StringComparer.Ordinal.GetHashCode(gameId) & int.MaxValue) % _gameGates.Length];
    }
}
