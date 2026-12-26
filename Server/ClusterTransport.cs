namespace SpaceBattle.Server;

public interface IClusterNodeTransport
{
    CreatedGame CreateGame(ShardAddress target, string gameId);

    JoinedSession JoinGame(ShardAddress target, string gameId);

    PostMessageResult PostMessage(
        ShardAddress target,
        string sessionId,
        string accessToken,
        MessageEnvelope envelope);

    StatePollResult GetState(
        ShardAddress target,
        string gameId,
        string sessionId,
        string accessToken,
        long after);

    GameSnapshot GetSnapshot(
        ShardAddress target,
        string gameId,
        string sessionId,
        string accessToken);

    GameStateSnapshot ExportGame(ShardAddress source, string gameId);

    void ImportGame(ShardAddress target, GameStateSnapshot state);

    IReadOnlyList<ShardLoadSnapshot> GetShardLoads(string nodeId);
}

public sealed class InMemoryClusterTransport : IClusterNodeTransport
{
    private readonly Dictionary<string, GameNode> _nodes = new(StringComparer.Ordinal);

    public InMemoryClusterTransport(params GameNode[] nodes)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        foreach (var node in nodes)
        {
            ArgumentNullException.ThrowIfNull(node);
            if (!_nodes.TryAdd(node.NodeId, node))
            {
                throw new ArgumentException($"Node '{node.NodeId}' is already registered.", nameof(nodes));
            }
        }
    }

    public CreatedGame CreateGame(ShardAddress target, string gameId)
    {
        return RequireNode(target).CreateGame(gameId, target.ShardId);
    }

    public JoinedSession JoinGame(ShardAddress target, string gameId)
    {
        return RequireNode(target).JoinGame(gameId);
    }

    public PostMessageResult PostMessage(
        ShardAddress target,
        string sessionId,
        string accessToken,
        MessageEnvelope envelope)
    {
        return RequireNode(target).PostMessage(sessionId, accessToken, envelope);
    }

    public StatePollResult GetState(
        ShardAddress target,
        string gameId,
        string sessionId,
        string accessToken,
        long after)
    {
        return RequireNode(target).GetState(gameId, sessionId, accessToken, after);
    }

    public GameSnapshot GetSnapshot(
        ShardAddress target,
        string gameId,
        string sessionId,
        string accessToken)
    {
        return RequireNode(target).GetSnapshot(gameId, sessionId, accessToken);
    }

    public GameStateSnapshot ExportGame(ShardAddress source, string gameId)
    {
        return RequireNode(source).ExportGame(gameId);
    }

    public void ImportGame(ShardAddress target, GameStateSnapshot state)
    {
        RequireNode(target).ImportGame(state, target.ShardId);
    }

    public IReadOnlyList<ShardLoadSnapshot> GetShardLoads(string nodeId)
    {
        return RequireNode(nodeId).GetShardLoads();
    }

    private GameNode RequireNode(ShardAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        return RequireNode(address.NodeId);
    }

    private GameNode RequireNode(string nodeId)
    {
        return _nodes.TryGetValue(nodeId, out var node)
            ? node
            : throw new InvalidOperationException($"Node '{nodeId}' was not found.");
    }
}
