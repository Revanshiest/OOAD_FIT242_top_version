using System.Collections.Concurrent;
using System.Text.Json;
using SpaceBattle.Server;

namespace SpaceBattle.Lib.Test;

public class ShardedGameRuntimeTests
{
    private sealed class RecordingMoveCommand(IUObject target, ConcurrentBag<int> threadIds) : ICommand
    {
        public void Execute()
        {
            threadIds.Add(Environment.CurrentManagedThreadId);
            var pos = (Vector)target.getProperty("Pos");
            target.setProperty("Pos", pos + new Vector(1, 0));
        }
    }

    private sealed class ReenqueueMoveCommand(IUObject target, Action reenqueue) : ICommand
    {
        public void Execute()
        {
            reenqueue();
            var pos = (Vector)target.getProperty("Pos");
            target.setProperty("Pos", pos + new Vector(1, 0));
        }
    }

    private sealed record Fixture(
        ShardedGameRuntime Runtime,
        SessionService Sessions,
        EndpointService Endpoint,
        GamePlacementService Placement,
        ConcurrentBag<int> ExecutedThreadIds) : IDisposable
    {
        public void Dispose() => Runtime.Dispose();
    }

    private static Fixture CreateFixture(int shardCount = 3, int maxGamesPerShard = 1, int queueCapacity = 100, bool start = true)
    {
        var builder = new GameSnapshotBuilder(new HashSet<string> { "Pos" }, new DefaultSnapshotValueConverter());
        var options = new ServerOptions
        {
            Shards = new ShardOptions(shardCount, maxGamesPerShard, MaintenanceIntervalSeconds: 60),
            Scheduler = new SchedulerOptions(CommandsPerGamePerPass: 1),
            Router = new RouterOptions(MessagesPerPass: 64),
            ThreadQueue = new ThreadQueueOptions(queueCapacity, Math.Max(0, queueCapacity - 1)),
            DiffLog = new DiffLogOptions(RetainedVersions: 100),
            Sessions = new SessionOptions(IdleTimeoutSeconds: 60),
            Limits = new LimitsOptions(MaxMessageBytes: 65536)
        };
        var placement = new GamePlacementService(options.Shards.ShardCount, options.Shards.MaxGamesPerShard);
        var sessions = new SessionService(
            builder,
            TimeSpan.FromMinutes(1),
            () => DateTimeOffset.UtcNow,
            options.DiffLog.RetainedVersions,
            scopeFactory: () => "scope",
            placement: placement);
        var schemas = CommandSchemaRegistry.Build(
            typeof(MoveCommand).Assembly,
            new MetadataScanner(),
            new NamingConventions());
        var threads = new ConcurrentBag<int>();
        var executor = new GameCommandExecutor(schemas, (_, args) => new RecordingMoveCommand((IUObject)args[0]!, threads));
        var runtime = new ShardedGameRuntime(
            sessions,
            placement,
            executor,
            options,
            activateScope: _ => { });
        var endpoint = new EndpointService(
            sessions,
            schemas,
            new CommandPayloadConverter(),
            runtime.CommandQueue,
            lifecycle: runtime);
        if (start)
        {
            runtime.Start();
        }

        return new Fixture(runtime, sessions, endpoint, placement, threads);
    }

    private static void WaitUntil(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
            {
                throw new TimeoutException("Condition was not met in time.");
            }

            Thread.Sleep(10);
        }
    }

    private static MessageEnvelope Envelope(string gameId, string shipId, string messageId)
    {
        return new MessageEnvelope(
            messageId,
            gameId,
            "SpaceBattle_Lib_MoveCommand",
            JsonDocument.Parse($$"""{ "targetId": "{{shipId}}" }""").RootElement.Clone());
    }

    [Fact]
    public void CreateJoinPostAndPoll_RunThroughIndependentShardWorkers()
    {
        using var fixture = CreateFixture();
        fixture.Runtime.Start();
        var first = fixture.Runtime.CreateGame();
        var second = fixture.Runtime.CreateGame();

        Assert.NotEqual(fixture.Placement.GetPlacement(first.GameId).ShardId, fixture.Placement.GetPlacement(second.GameId).ShardId);
        WaitUntil(() => fixture.Runtime.WorkerThreadIds.All(threadId => threadId != 0));

        var firstGame = fixture.Sessions.FindGame(first.GameId)!;
        var secondGame = fixture.Sessions.FindGame(second.GameId)!;
        var firstShip = new PropertyBagObject();
        firstShip.setProperty("Pos", new Vector(0, 0));
        var secondShip = new PropertyBagObject();
        secondShip.setProperty("Pos", new Vector(0, 0));
        var firstShipId = firstGame.AddObject(firstShip);
        var secondShipId = secondGame.AddObject(secondShip);

        var firstJoin = fixture.Runtime.JoinGame(first.GameId);
        var secondJoin = fixture.Runtime.JoinGame(second.GameId);
        Assert.Equal(1, firstJoin.Snapshot.Version);
        Assert.Equal(1, secondJoin.Snapshot.Version);

        fixture.Endpoint.PostMessage(
            firstJoin.SessionId,
            firstJoin.AccessToken,
            Envelope(first.GameId, firstShipId, "m1"));
        fixture.Endpoint.PostMessage(
            secondJoin.SessionId,
            secondJoin.AccessToken,
            Envelope(second.GameId, secondShipId, "m2"));

        WaitUntil(() =>
            fixture.Sessions.Results.GetCurrentVersion(first.GameId) == 2 &&
            fixture.Sessions.Results.GetCurrentVersion(second.GameId) == 2);

        Assert.Equal(new Vector(1, 0), firstShip.getProperty("Pos"));
        Assert.Equal(new Vector(1, 0), secondShip.getProperty("Pos"));
        Assert.Equal(2, fixture.ExecutedThreadIds.Distinct().Count());
        Assert.All(fixture.ExecutedThreadIds, threadId => Assert.Contains(threadId, fixture.Runtime.WorkerThreadIds));

        var firstState = fixture.Endpoint.GetState(
            first.GameId,
            firstJoin.SessionId,
            firstJoin.AccessToken,
            after: 1);
        Assert.Equal(StatePollKind.Diff, firstState.Kind);
        Assert.Equal(2, firstState.CurrentVersion);
        Assert.Single(firstState.Diffs);
    }

    [Fact]
    public void ReadPolling_DoesNotCaptureNewVersionsOnHttpThread()
    {
        using var fixture = CreateFixture();
        var created = fixture.Runtime.CreateGame();
        var joined = fixture.Runtime.JoinGame(created.GameId);

        var state = fixture.Endpoint.GetState(
            created.GameId,
            joined.SessionId,
            joined.AccessToken,
            after: 1);

        Assert.Equal(StatePollKind.NotModified, state.Kind);
        Assert.Equal(1, fixture.Sessions.Results.GetCurrentVersion(created.GameId));
    }

    [Fact]
    public void JoinUnknownGame_ThrowsNotFoundAndQueueRejectsUnknownGame()
    {
        using var fixture = CreateFixture();

        var ex = Assert.Throws<ServerEndpointException>(() => fixture.Runtime.JoinGame("missing"));
        Assert.Equal(ServerEndpointErrorKind.NotFound, ex.Kind);
        Assert.False(fixture.Runtime.CommandQueue.TryEnqueue(new CommandDescriptor(
            "missing",
            "session-1",
            "m1",
            "SpaceBattle_Lib_MoveCommand",
            new Dictionary<string, object?> { ["targetId"] = "ship-1" })));
        Assert.Equal(0, fixture.Runtime.CommandQueue.Count);
        Assert.False(fixture.Runtime.CommandQueue.IsSoftLimitReached);
    }

    [Fact]
    public void JoinGame_WhenPlacementExistsButGameIsMissing_ThrowsNotFound()
    {
        using var fixture = CreateFixture();
        fixture.Placement.Assign("ghost");

        var ex = Assert.Throws<ServerEndpointException>(() => fixture.Runtime.JoinGame("ghost"));
        Assert.Equal(ServerEndpointErrorKind.NotFound, ex.Kind);
    }

    [Fact]
    public void CreateGame_WhenAllShardsAreFull_Throws()
    {
        using var fixture = CreateFixture(shardCount: 2, maxGamesPerShard: 1);
        fixture.Runtime.CreateGame();
        fixture.Runtime.CreateGame();

        Assert.Throws<InvalidOperationException>(() => fixture.Runtime.CreateGame());
    }

    [Fact]
    public void Stop_DrainsQueuedCommandsAndJoinsWorkers()
    {
        using var fixture = CreateFixture();
        var created = fixture.Runtime.CreateGame();
        var game = fixture.Sessions.FindGame(created.GameId)!;
        var ship = new PropertyBagObject();
        ship.setProperty("Pos", new Vector(0, 0));
        var shipId = game.AddObject(ship);
        var joined = fixture.Runtime.JoinGame(created.GameId);
        fixture.Endpoint.PostMessage(
            joined.SessionId,
            joined.AccessToken,
            Envelope(created.GameId, shipId, "m1"));

        var result = fixture.Runtime.Stop(TimeSpan.FromSeconds(5));

        Assert.True(result.IsDrained);
        Assert.False(result.TimedOut);
        Assert.False(fixture.Runtime.IsHardStopped);
        Assert.Equal(new Vector(1, 0), ship.getProperty("Pos"));
        Assert.Equal(2, fixture.Sessions.Results.GetCurrentVersion(created.GameId));
        Assert.Throws<ArgumentOutOfRangeException>(() => fixture.Runtime.Stop(TimeSpan.FromSeconds(-1)));
    }

    [Fact]
    public void CommandForOrphanGame_IsDroppedAndReleased()
    {
        using var fixture = CreateFixture();
        fixture.Placement.Assign("ghost");
        var command = new CommandDescriptor(
            "ghost",
            "session-1",
            "m1",
            "SpaceBattle_Lib_MoveCommand",
            new Dictionary<string, object?> { ["targetId"] = "ship-1" });

        Assert.True(fixture.Runtime.CommandQueue.TryEnqueue(command));
        WaitUntil(() => fixture.Runtime.CommandQueue.Count == 0);
        var result = fixture.Runtime.Stop(TimeSpan.FromSeconds(5));

        Assert.True(result.IsDrained);
        Assert.False(result.TimedOut);
    }

    [Fact]
    public void Stop_BeforeStart_ReportsDrainedAndIsHarmless()
    {
        using var fixture = CreateFixture(start: false);

        var result = fixture.Runtime.Stop(TimeSpan.Zero);

        Assert.True(result.IsDrained);
        Assert.False(result.TimedOut);
    }

    [Fact]
    public void CommandQueue_ReturnsFalseWhenShardQueueIsFull()
    {
        using var fixture = CreateFixture(queueCapacity: 1);
        var created = fixture.Runtime.CreateGame();
        fixture.Runtime.JoinGame(created.GameId);
        fixture.Runtime.Stop(TimeSpan.FromSeconds(5));
        var command = new CommandDescriptor(
            created.GameId,
            "session-1",
            "m1",
            "SpaceBattle_Lib_MoveCommand",
            new Dictionary<string, object?> { ["targetId"] = "ship-1" });

        Assert.True(fixture.Runtime.CommandQueue.TryEnqueue(command));
        Assert.Equal(1, fixture.Runtime.CommandQueue.Count);
        Assert.True(fixture.Runtime.CommandQueue.IsSoftLimitReached);
        Assert.False(fixture.Runtime.CommandQueue.TryEnqueue(command));
    }

    [Fact]
    public void Stop_TimesOutAndAbortsStuckWorkers()
    {
        var builder = new GameSnapshotBuilder(new HashSet<string> { "Pos" }, new DefaultSnapshotValueConverter());
        var options = new ServerOptions
        {
            Shards = new ShardOptions(2, 10, 60),
            ThreadQueue = new ThreadQueueOptions(100, 90)
        };
        var placement = new GamePlacementService(options.Shards.ShardCount, options.Shards.MaxGamesPerShard);
        var sessions = new SessionService(
            builder,
            TimeSpan.FromMinutes(1),
            () => DateTimeOffset.UtcNow,
            placement: placement);
        var schemas = CommandSchemaRegistry.Build(typeof(MoveCommand).Assembly, new MetadataScanner(), new NamingConventions());
        string? gameId = null;
        string? shipId = null;
        IMessageProducer? queue = null;
        var executor = new GameCommandExecutor(
            schemas,
            (_, args) => new ReenqueueMoveCommand(
                (IUObject)args[0]!,
                () => queue!.TryEnqueue(new CommandDescriptor(
                    gameId!,
                    "session-1",
                    Guid.NewGuid().ToString("D"),
                    "SpaceBattle_Lib_MoveCommand",
                    new Dictionary<string, object?> { ["targetId"] = shipId! }))));
        var runtime = new ShardedGameRuntime(sessions, placement, executor, options, _ => { });
        queue = runtime.CommandQueue;
        var endpoint = new EndpointService(
            sessions,
            schemas,
            new CommandPayloadConverter(),
            runtime.CommandQueue,
            lifecycle: runtime);
        runtime.Start();
        try
        {
            var created = runtime.CreateGame();
            gameId = created.GameId;
            var game = sessions.FindGame(created.GameId)!;
            var ship = new PropertyBagObject();
            ship.setProperty("Pos", new Vector(0, 0));
            shipId = game.AddObject(ship);
            var joined = runtime.JoinGame(created.GameId);
            endpoint.PostMessage(joined.SessionId, joined.AccessToken, Envelope(created.GameId, shipId, "m1"));

            var result = runtime.Stop(TimeSpan.FromMilliseconds(50));

            Assert.True(result.TimedOut);
            Assert.False(result.IsDrained);
            Assert.True(runtime.IsHardStopped);
        }
        finally
        {
            runtime.Dispose();
        }
    }

    [Fact]
    public void Dispose_IsIdempotentAndStartAfterDisposeThrows()
    {
        var fixture = CreateFixture();

        fixture.Runtime.Dispose();
        fixture.Runtime.Dispose();

        Assert.Throws<ObjectDisposedException>(() => fixture.Runtime.Start());
        fixture.Runtime.Dispose();
    }

    [Fact]
    public void GetShardLoads_ReportsMemoryGamesQueueDiffHistoryAndBudget()
    {
        using var fixture = CreateFixture();
        var created = fixture.Runtime.CreateGame();
        var game = fixture.Sessions.FindGame(created.GameId)!;
        var ship = new PropertyBagObject();
        ship.setProperty("Pos", new Vector(0, 0));
        var shipId = game.AddObject(ship);
        var joined = fixture.Runtime.JoinGame(created.GameId);
        fixture.Endpoint.PostMessage(joined.SessionId, joined.AccessToken, Envelope(created.GameId, shipId, "m1"));
        WaitUntil(() => fixture.Sessions.Results.GetCurrentVersion(created.GameId) == 2);

        var loads = fixture.Runtime.GetShardLoads();
        var shard0 = Assert.Single(loads, load => load.Address.ShardId == 0);

        Assert.Equal(3, loads.Count);
        Assert.Equal(new ShardAddress("local", 0), shard0.Address);
        Assert.Equal(1, shard0.GameCount);
        Assert.Equal(0, shard0.QueueCount);
        Assert.True(shard0.UsedBytes > 0);
        Assert.True(shard0.DiffHistoryBytes > 0);
        Assert.True(shard0.Budget.SoftLimitBytes > 0);
        Assert.True(shard0.Budget.HardLimitBytes >= shard0.Budget.SoftLimitBytes);
        var gameLoad = Assert.Single(shard0.Games);
        Assert.Equal(created.GameId, gameLoad.GameId);
        Assert.True(gameLoad.EstimatedBytes > 0);
        Assert.All(loads.Where(load => load.Address.ShardId != 0), load => Assert.Equal(0, load.UsedBytes));

        var direct = fixture.Runtime.GetShardLoad(0);
        Assert.Equal(shard0.Address, direct.Address);
        Assert.Equal(shard0.UsedBytes, direct.UsedBytes);
        Assert.Throws<ArgumentOutOfRangeException>(() => fixture.Runtime.GetShardLoad(9));
    }

    [Fact]
    public void Runtime_RejectsInvalidArguments()
    {
        var builder = new GameSnapshotBuilder(new HashSet<string>(), new DefaultSnapshotValueConverter());
        var sessions = new SessionService(builder, TimeSpan.FromMinutes(1), () => DateTimeOffset.UtcNow);
        var placement = new GamePlacementService(2, 10);
        var options = ServerOptions.Default;
        var schemas = CommandSchemaRegistry.Build(typeof(MoveCommand).Assembly, new MetadataScanner(), new NamingConventions());
        var executor = new GameCommandExecutor(
            schemas,
            (_, _) => new RecordingMoveCommand(new PropertyBagObject(), new ConcurrentBag<int>()));

        Assert.Throws<ArgumentNullException>(() => new ShardedGameRuntime(null!, placement, executor, options, _ => { }));
        Assert.Throws<ArgumentNullException>(() => new ShardedGameRuntime(sessions, null!, executor, options, _ => { }));
        Assert.Throws<ArgumentNullException>(() => new ShardedGameRuntime(sessions, placement, null!, options, _ => { }));
        Assert.Throws<ArgumentNullException>(() => new ShardedGameRuntime(sessions, placement, executor, null!, _ => { }));
        Assert.Throws<ArgumentNullException>(() => new ShardedGameRuntime(sessions, placement, executor, options, null!));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ShardedGameRuntime(sessions, placement, executor, new ServerOptions { Shards = new ShardOptions(0, 10, 10) }, _ => { }));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ShardedGameRuntime(sessions, placement, executor, new ServerOptions { Shards = new ShardOptions(2, 0, 10) }, _ => { }));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ShardedGameRuntime(sessions, placement, executor, new ServerOptions { Shards = new ShardOptions(2, 10, 0) }, _ => { }));
        Assert.Throws<ArgumentException>(() =>
            new ShardedGameRuntime(sessions, new GamePlacementService(1, 10), executor, options, _ => { }));
    }
}
