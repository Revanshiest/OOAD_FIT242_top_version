using App;
using App.Scopes;
using SpaceBattle.Lib;
using SpaceBattle.Server;

namespace SpaceBattle.Server.Host;

/// <summary>
/// Composition root wiring SpaceBattle.Server to App.Ioc and the generated
/// SpaceBattle.Lib command/adapter registrations, plus a background worker loop.
/// </summary>
public sealed class ServerHostApp : IDisposable
{
    public static readonly IReadOnlySet<string> DefaultAllowedProperties =
        new HashSet<string>(StringComparer.Ordinal) { "Pos", "Speed", "Angle" };

    private static readonly TimeSpan DefaultRateWindow = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaintenanceInterval = TimeSpan.FromSeconds(10);

    private readonly AutoResetEvent _workAvailable = new(initialState: false);
    private readonly CancellationTokenSource _cts = new();
    private readonly Func<DateTimeOffset> _clock;
    private readonly TimeSpan _softStopTimeout;
    private readonly TimeSpan _watchdogTimeout;
    private readonly TimeSpan _rateWindow;
    private DateTimeOffset _nextMaintenanceAt;
    private Thread? _workerThread;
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
        _nextMaintenanceAt = now() + MaintenanceInterval;

        ServerScope = InitializeServerScope();

        SnapshotBuilder = new GameSnapshotBuilder(
            allowedProperties ?? DefaultAllowedProperties,
            new DefaultSnapshotValueConverter());

        Placement = new GamePlacementService(shardCount: 2, maxGamesPerShard: 1000);
        Sessions = new SessionService(
            SnapshotBuilder,
            TimeSpan.FromSeconds(Options.Sessions.IdleTimeoutSeconds),
            now,
            diffRetention: Options.DiffLog.RetainedVersions,
            scopeFactory: CreateGameScope,
            placement: Placement);

        Queue = new BoundedMessageQueue(
            Options.ThreadQueue.Capacity,
            Options.ThreadQueue.SoftLimit,
            trackInFlight: true);

        Schemas = CommandSchemaRegistry.Build(
            typeof(MoveCommand).Assembly,
            new MetadataScanner(),
            new NamingConventions());

        RateLimiter = new RateLimiter(now);
        Endpoint = new EndpointService(
            Sessions,
            Schemas,
            new CommandPayloadConverter(),
            Queue,
            RateLimiter,
            rateLimit: 100,
            rateWindow: _rateWindow);

        Router = new MessageRouter(
            Queue,
            Sessions.FindGame,
            Options.Router.MessagesPerPass,
            onDropped: Queue.Release);

        ErrorLog = new BoundedCommandErrorLog();
        Executor = new GameCommandExecutor(
            Schemas,
            (key, args) => (SpaceBattle.Lib.ICommand)Ioc.Resolve<App.ICommand>(key, args!));

        Scheduler = new GameScheduler(
            Sessions,
            Executor,
            Options.Scheduler.CommandsPerGamePerPass,
            activateScope: SetCurrentScope,
            placement: Placement,
            errorSink: ErrorLog,
            onCommandFinished: Queue.Release,
            getCurrentScope: GetCurrentScope);

        Watchdog = new GameWatchdog(Sessions, _watchdogTimeout, now);
        Runtime = new ServerRuntime(Queue, Router, Scheduler, Endpoint, Sessions);
        HttpAdapter = new ServerHttpAdapter(Endpoint, Options.Limits.MaxMessageBytes);
    }

    public ServerOptions Options { get; }

    public object ServerScope { get; }

    public GameSnapshotBuilder SnapshotBuilder { get; }

    public GamePlacementService Placement { get; }

    public SessionService Sessions { get; }

    public BoundedMessageQueue Queue { get; }

    public CommandSchemaRegistry Schemas { get; }

    public RateLimiter RateLimiter { get; }

    public EndpointService Endpoint { get; }

    public MessageRouter Router { get; }

    public BoundedCommandErrorLog ErrorLog { get; }

    public GameCommandExecutor Executor { get; }

    public GameScheduler Scheduler { get; }

    public GameWatchdog Watchdog { get; }

    public ServerRuntime Runtime { get; }

    public ServerHttpAdapter HttpAdapter { get; }

    public void Start()
    {
        if (_workerThread is not null)
        {
            return;
        }

        _workerThread = new Thread(WorkerLoop)
        {
            IsBackground = true,
            Name = "SpaceBattle.Server.Worker"
        };
        _workerThread.Start();
    }

    public HttpResponseData HandleHttp(HttpRequestData request)
    {
        var response = HttpAdapter.Handle(request);
        if (response.StatusCode == 202)
        {
            _workAvailable.Set();
        }

        return response;
    }

    public DrainResult Stop(TimeSpan? timeout = null)
    {
        Endpoint.StopAccepting();
        _cts.Cancel();
        _workAvailable.Set();
        _workerThread?.Join(TimeSpan.FromSeconds(5));
        _workerThread = null;
        return Runtime.Stop(timeout ?? _softStopTimeout);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Stop(TimeSpan.Zero);
        _cts.Dispose();
        _workAvailable.Dispose();
    }

    private void WorkerLoop()
    {
        var token = _cts.Token;
        while (!token.IsCancellationRequested)
        {
            var routed = Router.RoutePending();
            var executed = Scheduler.RunPass();

            var now = _clock();
            if (now >= _nextMaintenanceAt)
            {
                Watchdog.Check();
                RateLimiter.Prune(_rateWindow);
                _nextMaintenanceAt = now + MaintenanceInterval;
            }

            if (routed == 0 && executed == 0)
            {
                _workAvailable.WaitOne(TimeSpan.FromMilliseconds(50));
            }
        }
    }

    private object InitializeServerScope()
    {
        new InitCommand().Execute();
        var serverScope = Ioc.Resolve<object>("IoC.Scope.Create");
        var previousScope = GetCurrentScope();
        SetCurrentScope(serverScope);
        try
        {
            RegisterPropertyAccess("Pos", allowSet: true);
            RegisterPropertyAccess("Speed", allowSet: false);
            RegisterPropertyAccess("Angle", allowSet: true);

            var naming = new NamingConventions();
            var templatesDir = Path.Combine(AppContext.BaseDirectory, "CodeGen", "Templates");
            new RegisterGeneratedDependenciesCommand(
                typeof(MoveCommand).Assembly,
                new MetadataScanner(),
                new AdapterCodeBuilder(
                    naming,
                    ScribanTemplateRenderer.FromFile(Path.Combine(templatesDir, "AdapterTemplate.txt"))),
                new RegistrationCodeBuilder(
                    [new AdapterParameterRule(naming), new DirectCastParameterRule()],
                    naming,
                    ScribanTemplateRenderer.FromFile(Path.Combine(templatesDir, "RegistrationTemplate.txt"))),
                new RuntimeCompiler()).Execute();
        }
        finally
        {
            SetCurrentScope(previousScope);
        }

        return serverScope;
    }

    private object CreateGameScope()
    {
        var previousScope = GetCurrentScope();
        SetCurrentScope(ServerScope);
        try
        {
            return Ioc.Resolve<object>("IoC.Scope.Create");
        }
        finally
        {
            SetCurrentScope(previousScope);
        }
    }

    private static void RegisterPropertyAccess(string propertyName, bool allowSet)
    {
        Ioc.Resolve<App.ICommand>(
            "IoC.Register",
            $"Properties.{propertyName}",
            (object[] args) => ((IUObject)args[0]).getProperty(propertyName)).Execute();

        if (allowSet)
        {
            Ioc.Resolve<App.ICommand>(
                "IoC.Register",
                $"Properties.{propertyName}.Set",
                (object[] args) => new GameUObjectSetPropertyCommand((IUObject)args[0], propertyName, args[1])).Execute();
        }
    }

    private static object? GetCurrentScope()
    {
        try
        {
            return Ioc.Resolve<object>("IoC.Scope.Current");
        }
        catch
        {
            return null;
        }
    }

    private static void SetCurrentScope(object? scope)
    {
        if (scope is null)
        {
            Ioc.Resolve<App.ICommand>("IoC.Scope.Current.Clear").Execute();
            return;
        }

        Ioc.Resolve<App.ICommand>("IoC.Scope.Current.Set", scope).Execute();
    }
}
