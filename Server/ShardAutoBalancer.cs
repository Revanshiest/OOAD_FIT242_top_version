namespace SpaceBattle.Server;

public sealed class ShardAutoBalancer
{
    private readonly Func<IReadOnlyList<ShardLoadSnapshot>> _loadProvider;
    private readonly IBalancingPolicy _policy;
    private readonly Action<string, ShardAddress> _migrate;

    public ShardAutoBalancer(
        Func<IReadOnlyList<ShardLoadSnapshot>> loadProvider,
        IBalancingPolicy policy,
        Action<string, ShardAddress> migrate)
    {
        ArgumentNullException.ThrowIfNull(loadProvider);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(migrate);
        _loadProvider = loadProvider;
        _policy = policy;
        _migrate = migrate;
    }

    public IReadOnlyList<MemoryRebalanceAction> RunOnce()
    {
        var plan = _policy.Plan(_loadProvider());
        foreach (var action in plan)
        {
            _migrate(action.GameId, action.To);
        }

        return plan;
    }
}
