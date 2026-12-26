using System.Text.Json;
using SpaceBattle.Server;

namespace SpaceBattle.Server.Host;

/// <summary>
/// Cluster gateway host: owns placement, proxies public HTTP requests to
/// worker nodes and exposes internal rebalance/drain/migration endpoints.
/// </summary>
public sealed class GatewayHostApp : IHttpHostApp
{
    private readonly ClusterPlacementService _placement;
    private readonly HttpClusterTransport _transport;
    private readonly ClusterRuntime _runtime;
    private readonly ServerHttpAdapter _adapter;
    private readonly ShardAutoBalancer _balancer;
    private readonly TimeSpan _maintenanceInterval;
    private readonly CancellationTokenSource _cts = new();
    private Thread? _maintenanceThread;

    public GatewayHostApp(ClusterConfig config, ServerOptions options)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(options);
        if (config.Nodes.Count == 0)
        {
            throw new InvalidOperationException("Gateway requires at least one cluster node.");
        }

        _placement = new ClusterPlacementService(config.Nodes.Select(node =>
            new ClusterNodeRegistration(node.NodeId, node.ShardCount, node.MaxGamesPerShard)));
        _transport = new HttpClusterTransport(config.Nodes);
        _runtime = new ClusterRuntime(_placement, _transport);
        var joinPolicy = new GameJoinPolicyRegistry();
        Rooms = new RoomService(
            new GameEndpointRoomLauncher(_runtime),
            joinPolicyRegistry: joinPolicy,
            idleTimeout: TimeSpan.FromSeconds(options.Rooms.IdleTimeoutSeconds));
        _adapter = new ServerHttpAdapter(
            _runtime,
            options.Limits.MaxMessageBytes,
            joinPolicy,
            Rooms);
        _maintenanceInterval = TimeSpan.FromSeconds(options.Shards.MaintenanceIntervalSeconds);
        _balancer = new ShardAutoBalancer(
            _runtime.GetShardLoads,
            new MemoryPressureBalancingPolicy(new ThresholdShardPressurePolicy()),
            (gameId, target) => _runtime.MigrateGame(gameId, target));
    }

    public RoomService Rooms { get; }

    public void Start()
    {
        if (_maintenanceThread is not null)
        {
            return;
        }

        _maintenanceThread = new Thread(MaintenanceLoop)
        {
            IsBackground = true,
            Name = "SpaceBattle.Cluster.AutoBalancer"
        };
        _maintenanceThread.Start();
    }

    public HttpResponseData HandleHttp(HttpRequestData request)
    {
        ArgumentNullException.ThrowIfNull(request);
        try
        {
            var segments = SplitPath(request.Path);
            if (segments.Length >= 2 && segments[0] == "internal" && segments[1] == "cluster")
            {
                return RouteClusterAdmin(request, segments);
            }

            if (segments.Length >= 1 && segments[0] == "internal")
            {
                return new HttpResponseData(404, "{\"error\":\"Route not found.\"}");
            }

            return _adapter.Handle(request);
        }
        catch (Exception ex)
        {
            return InternalErrors.Map(ex);
        }
    }

    public DrainResult Stop(TimeSpan? timeout = null)
    {
        _runtime.StopAccepting();
        _cts.Cancel();
        _maintenanceThread?.Join(TimeSpan.FromSeconds(5));
        _maintenanceThread = null;
        return new DrainResult(IsDrained: true, TimedOut: false);
    }

    public void Dispose()
    {
        Stop();
        _transport.Dispose();
        _cts.Dispose();
    }

    private void MaintenanceLoop()
    {
        var token = _cts.Token;
        while (!token.IsCancellationRequested)
        {
            if (token.WaitHandle.WaitOne(_maintenanceInterval))
            {
                break;
            }

            try
            {
                Rooms.PruneExpired();
                _balancer.RunOnce();
            }
            catch
            {
                // A single failed migration must not stop the balancer loop.
            }
        }
    }

    private HttpResponseData RouteClusterAdmin(HttpRequestData request, string[] segments)
    {
        if (segments.Length == 4 && segments[2] == "games" && IsMethod(request, "GET"))
        {
            var gameId = segments[3];
            if (!_placement.TryGetOwner(gameId, out _))
            {
                return new HttpResponseData(404, "{\"error\":\"Game not found.\"}");
            }

            return Respond(200, _placement.GetPlacement(gameId));
        }

        if (segments.Length == 3 && segments[2] == "loads" && IsMethod(request, "GET"))
        {
            return Respond(200, _runtime.GetShardLoads());
        }

        if (segments.Length == 3 && segments[2] == "status" && IsMethod(request, "GET"))
        {
            var status = new
            {
                nodes = _placement.NodeIds,
                games = _placement.NodeIds.ToDictionary(
                    nodeId => nodeId,
                    nodeId => _placement.GetGamesOnNode(nodeId).Count)
            };
            return Respond(200, status);
        }

        if (segments.Length == 3 && segments[2] == "migrate" && IsMethod(request, "POST"))
        {
            var body = JsonSerializer.Deserialize<MigrateGameRequest>(request.Body, HostJson.Options)!;
            return Respond(200, _runtime.MigrateGame(
                body.GameId,
                new ShardAddress(body.NodeId, body.ShardId)));
        }

        if (segments.Length == 3 && segments[2] == "rebalance" && IsMethod(request, "POST"))
        {
            return Respond(200, _runtime.Rebalance());
        }

        if (segments.Length == 5 && segments[2] == "nodes" && segments[4] == "drain" &&
            IsMethod(request, "POST"))
        {
            return Respond(200, _runtime.DrainNode(segments[3]));
        }

        return new HttpResponseData(404, "{\"error\":\"Cluster admin route not found.\"}");
    }

    private static string[] SplitPath(string path)
    {
        var queryIndex = path.IndexOf('?');
        var pathPart = queryIndex >= 0 ? path[..queryIndex] : path;
        return pathPart.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(Uri.UnescapeDataString)
            .ToArray();
    }

    private static bool IsMethod(HttpRequestData request, string method)
    {
        return string.Equals(request.Method, method, StringComparison.OrdinalIgnoreCase);
    }

    private static HttpResponseData Respond(int statusCode, object value)
    {
        return new HttpResponseData(statusCode, JsonSerializer.Serialize(value, HostJson.Options));
    }
}
