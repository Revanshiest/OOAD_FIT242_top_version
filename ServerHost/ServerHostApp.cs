using App;
using SpaceBattle.Lib;
using SpaceBattle.Server;

namespace SpaceBattle.Server.Host;

/// <summary>
/// Standalone composition root wiring SpaceBattle.Server to App.Ioc and the
/// generated SpaceBattle.Lib registrations, plus a sharded runtime.
/// </summary>
public sealed class ServerHostApp : IHttpHostApp
{
    public static readonly IReadOnlySet<string> DefaultAllowedProperties = HostComposition.DefaultAllowedProperties;

    private static readonly TimeSpan DefaultRateWindow = TimeSpan.FromSeconds(1);

    private readonly CancellationTokenSource _cts = new();
    private readonly Func<DateTimeOffset> _clock;
    private readonly TimeSpan _softStopTimeout;
    private readonly TimeSpan _watchdogTimeout;
    private readonly TimeSpan _rateWindow;
    private readonly TimeSpan _maintenanceInterval;
    private readonly ShardAutoBalancer _balancer;
    private Thread? _maintenanceThread;
    private bool _disposed;

    public ServerHostApp(
        ServerOptions? options = null,
        IReadOnlySet<string>? allowedProperties = null,
        Func<DateTimeOffset>? clock = null,
        TimeSpan? softStopTimeout = null,
        TimeSpan? watchdogTimeout = null)
    {
        Options = options ?? ServerOptions.Default;
        var now = clock ?? (() => DateTimeOffset.UtcNow);
        _clock = now;
        _softStopTimeout = softStopTimeout ?? TimeSpan.FromSeconds(5);
        _watchdogTimeout = watchdogTimeout ?? TimeSpan.FromSeconds(30);
        _rateWindow = DefaultRateWindow;
        _maintenanceInterval = TimeSpan.FromSeconds(Options.Shards.MaintenanceIntervalSeconds);

        ServerScope = HostComposition.InitializeServerScope();

        SnapshotBuilder = new GameSnapshotBuilder(
            allowedProperties ?? DefaultAllowedProperties,
            new DefaultSnapshotValueConverter());

        Placement = new GamePlacementService(
            Options.Shards.ShardCount,
            Options.Shards.MaxGamesPerShard);
        Sessions = new SessionService(
            SnapshotBuilder,
            TimeSpan.FromSeconds(Options.Sessions.IdleTimeoutSeconds),
            now,
            diffRetention: Options.DiffLog.RetainedVersions,
            scopeFactory: () => HostComposition.CreateGameScope(ServerScope),
            placement: Placement,
            sizeEstimator: new DefaultGameStateSizeEstimator(),
            maxDiffBytesPerGame: Options.DiffLog.MaxBytesPerGame);

        Schemas = CommandSchemaRegistry.Build(
            typeof(MoveCommand).Assembly,
            new MetadataScanner(),
            new NamingConventions());

        RateLimiter = new RateLimiter(now);
        ErrorLog = new BoundedCommandErrorLog();
        Executor = new GameCommandExecutor(
            Schemas,
            (key, args) => (SpaceBattle.Lib.ICommand)Ioc.Resolve<App.ICommand>(key, args!));
        Watchdog = new GameWatchdog(Sessions, _watchdogTimeout, now);
        Runtime = new ShardedGameRuntime(
            Sessions,
            Placement,
            Executor,
            Options,
            HostComposition.SetCurrentScope,
            HostComposition.GetCurrentScope,
            ErrorLog);
        Endpoint = new EndpointService(
            Sessions,
            Schemas,
            new CommandPayloadConverter(),
            Runtime.CommandQueue,
            RateLimiter,
            rateLimit: 100,
            rateWindow: _rateWindow,
            lifecycle: Runtime);
        var joinPolicy = new GameJoinPolicyRegistry();
        Rooms = new RoomService(
            new GameEndpointRoomLauncher(Endpoint),
            joinPolicyRegistry: joinPolicy,
            idleTimeout: TimeSpan.FromSeconds(Options.Rooms.IdleTimeoutSeconds));
        HttpAdapter = new ServerHttpAdapter(
            Endpoint,
            Options.Limits.MaxMessageBytes,
            joinPolicy,
            Rooms);
        _balancer = new ShardAutoBalancer(
            Runtime.GetShardLoads,
            new MemoryPressureBalancingPolicy(new ThresholdShardPressurePolicy()),
            (gameId, target) => Runtime.MigrateGame(gameId, target.ShardId));
    }

    public ServerOptions Options { get; }

    public object ServerScope { get; }

    public GameSnapshotBuilder SnapshotBuilder { get; }

    public GamePlacementService Placement { get; }

    public SessionService Sessions { get; }

    public IMessageProducer CommandQueue => Runtime.CommandQueue;

    public CommandSchemaRegistry Schemas { get; }

    public RateLimiter RateLimiter { get; }

    public EndpointService Endpoint { get; }

    public BoundedCommandErrorLog ErrorLog { get; }

    public GameCommandExecutor Executor { get; }

    public GameWatchdog Watchdog { get; }

    public ShardedGameRuntime Runtime { get; }

    public ServerHttpAdapter HttpAdapter { get; }

    public RoomService Rooms { get; }

    public void Start()
    {
        Runtime.Start();
        if (_maintenanceThread is not null)
        {
            return;
        }

        _maintenanceThread = new Thread(MaintenanceLoop)
        {
            IsBackground = true,
            Name = "SpaceBattle.Server.Maintenance"
        };
        _maintenanceThread.Start();
    }

    public HttpResponseData HandleHttp(HttpRequestData request)
    {
        return HttpAdapter.Handle(request);
    }

    public DrainResult Stop(TimeSpan? timeout = null)
    {
        Endpoint.StopAccepting();
        _cts.Cancel();
        _maintenanceThread?.Join(TimeSpan.FromSeconds(5));
        _maintenanceThread = null;
        return Runtime.Stop(timeout ?? _softStopTimeout);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Stop(TimeSpan.FromSeconds(1));
        Runtime.Dispose();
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

            Watchdog.Check();
            RateLimiter.Prune(_rateWindow);
            Rooms.PruneExpired();
            try
            {
                _balancer.RunOnce();
            }
            catch
            {
                // A failed migration must not stop the maintenance loop.
            }
        }
    }
}
