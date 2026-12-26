namespace SpaceBattle.Server.Host;

public sealed class ClusterConfig
{
    public string Mode { get; init; } = "Standalone";

    public string NodeId { get; init; } = "node-a";

    public List<ClusterNodeConfig> Nodes { get; init; } = [];
}

public sealed class ClusterNodeConfig
{
    public string NodeId { get; init; } = "";

    public string BaseUrl { get; init; } = "";

    public int ShardCount { get; init; } = 1;

    public int MaxGamesPerShard { get; init; } = 1000;
}
