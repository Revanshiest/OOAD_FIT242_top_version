namespace SpaceBattle.Server;

public sealed record ClusterNodeServices(
    GameSnapshotBuilder SnapshotBuilder,
    CommandSchemaRegistry Schemas,
    CommandPayloadConverter PayloadConverter,
    GameCommandExecutor Executor,
    Func<DateTimeOffset> Clock,
    Action<object?> ActivateScope,
    Func<object?>? ScopeFactory = null,
    Func<object?>? GetCurrentScope = null,
    ICommandErrorSink? ErrorSink = null,
    IGameStateCodec? StateCodec = null,
    IGameStateSizeEstimator? SizeEstimator = null);

/// <summary>
/// One server node in a cluster: own sessions/results/placement and a local
/// sharded runtime. A node can be run in-process or behind an HTTP transport.
/// </summary>
public sealed class GameNode : IDisposable
{
    public GameNode(string nodeId, ServerOptions options, ClusterNodeServices services)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(services);
        NodeId = nodeId;
        var sizeEstimator = services.SizeEstimator ?? new DefaultGameStateSizeEstimator();
        Placement = new GamePlacementService(
            options.Shards.ShardCount,
            options.Shards.MaxGamesPerShard);
        Sessions = new SessionService(
            services.SnapshotBuilder,
            TimeSpan.FromSeconds(options.Sessions.IdleTimeoutSeconds),
            services.Clock,
            options.DiffLog.RetainedVersions,
            services.ScopeFactory,
            Placement,
            sizeEstimator: sizeEstimator,
            maxDiffBytesPerGame: options.DiffLog.MaxBytesPerGame);
        Runtime = new ShardedGameRuntime(
            Sessions,
            Placement,
            services.Executor,
            options,
            services.ActivateScope,
            services.GetCurrentScope,
            services.ErrorSink,
            services.StateCodec,
            nodeId);
        Endpoint = new EndpointService(
            Sessions,
            services.Schemas,
            services.PayloadConverter,
            Runtime.CommandQueue,
            lifecycle: Runtime);
    }

    public string NodeId { get; }

    public GamePlacementService Placement { get; }

    public SessionService Sessions { get; }

    public ShardedGameRuntime Runtime { get; }

    public EndpointService Endpoint { get; }

    public void Start()
    {
        Runtime.Start();
    }

    public DrainResult Stop(TimeSpan timeout)
    {
        Endpoint.StopAccepting();
        return Runtime.Stop(timeout);
    }

    public CreatedGame CreateGame(string gameId, int shardId)
    {
        return Runtime.CreateGame(gameId, shardId);
    }

    public JoinedSession JoinGame(string gameId)
    {
        return Endpoint.JoinGame(gameId);
    }

    public PostMessageResult PostMessage(string sessionId, string accessToken, MessageEnvelope envelope)
    {
        return Endpoint.PostMessage(sessionId, accessToken, envelope);
    }

    public StatePollResult GetState(string gameId, string sessionId, string accessToken, long after)
    {
        return Endpoint.GetState(gameId, sessionId, accessToken, after);
    }

    public GameSnapshot GetSnapshot(string gameId, string sessionId, string accessToken)
    {
        return Endpoint.GetSnapshot(gameId, sessionId, accessToken);
    }

    public GameStateSnapshot ExportGame(string gameId)
    {
        return Runtime.ExportGame(gameId);
    }

    public void ImportGame(GameStateSnapshot state, int shardId)
    {
        Runtime.ImportGame(state, shardId);
    }

    public IReadOnlyList<ShardLoadSnapshot> GetShardLoads()
    {
        return Runtime.GetShardLoads();
    }

    public void Dispose()
    {
        Runtime.Dispose();
    }
}
