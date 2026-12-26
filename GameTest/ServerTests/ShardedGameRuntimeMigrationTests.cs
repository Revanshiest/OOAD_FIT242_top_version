using System.Collections.Concurrent;
using System.Text.Json;
using SpaceBattle.Lib;
using SpaceBattle.Server;

namespace SpaceBattle.Lib.Test;

public class ShardedGameRuntimeMigrationTests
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

    private sealed class BlockingMoveCommand(
        IUObject target,
        ConcurrentBag<int> threadIds,
        ManualResetEventSlim started,
        ManualResetEventSlim release) : ICommand
    {
        public void Execute()
        {
            started.Set();
            release.Wait(TimeSpan.FromSeconds(5));
            threadIds.Add(Environment.CurrentManagedThreadId);
            var pos = (Vector)target.getProperty("Pos");
            target.setProperty("Pos", pos + new Vector(1, 0));
        }
    }

    private sealed record Fixture(
        ShardedGameRuntime Runtime,
        SessionService Sessions,
        EndpointService Endpoint,
        GamePlacementService Placement,
        ConcurrentBag<int> ExecutedThreadIds,
        ManualResetEventSlim? CommandStarted = null,
        ManualResetEventSlim? ReleaseCommand = null) : IDisposable
    {
        public void Dispose()
        {
            ReleaseCommand?.Set();
            Runtime.Dispose();
            CommandStarted?.Dispose();
            ReleaseCommand?.Dispose();
        }
    }

    private static Fixture CreateFixture(
        bool blockingCommand = false,
        int queueCapacity = 100,
        int maxGamesPerShard = 1)
    {
        var builder = new GameSnapshotBuilder(
            new HashSet<string> { "Pos", "Angle" },
            new DefaultSnapshotValueConverter());
        var options = new ServerOptions
        {
            Shards = new ShardOptions(ShardCount: 3, MaxGamesPerShard: maxGamesPerShard, MaintenanceIntervalSeconds: 60),
            Scheduler = new SchedulerOptions(CommandsPerGamePerPass: 1),
            Router = new RouterOptions(MessagesPerPass: 64),
            ThreadQueue = new ThreadQueueOptions(Capacity: queueCapacity, SoftLimit: Math.Max(0, queueCapacity - 1)),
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
        var started = blockingCommand ? new ManualResetEventSlim(false) : null;
        var release = blockingCommand ? new ManualResetEventSlim(false) : null;
        var executor = new GameCommandExecutor(
            schemas,
            (_, args) => blockingCommand
                ? new BlockingMoveCommand((IUObject)args[0]!, threads, started!, release!)
                : new RecordingMoveCommand((IUObject)args[0]!, threads));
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
        runtime.Start();
        return new Fixture(runtime, sessions, endpoint, placement, threads, started, release);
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

    private static (string ShipId, PropertyBagObject Ship) AddShip(GameContext game)
    {
        var ship = new PropertyBagObject();
        ship.setProperty("Name", "ship");
        ship.setProperty("Pos", new Vector(0, 0));
        ship.setProperty("Angle", new MyAngle(1, 2));
        var shipId = game.AddObject(ship);
        return (shipId, ship);
    }

    [Fact]
    public void MigrateGame_MovesStateSessionsResultsAndContinuesOnTargetShard()
    {
        using var fixture = CreateFixture();
        var created = fixture.Runtime.CreateGame();
        var game = fixture.Sessions.FindGame(created.GameId)!;
        var (shipId, ship) = AddShip(game);
        var joined = fixture.Runtime.JoinGame(created.GameId);

        fixture.Endpoint.PostMessage(joined.SessionId, joined.AccessToken, Envelope(created.GameId, shipId, "m1"));
        WaitUntil(() => fixture.Sessions.Results.GetCurrentVersion(created.GameId) == 2);
        var firstThread = fixture.ExecutedThreadIds.Single();
        WaitUntil(() => fixture.Runtime.WorkerThreadIds.All(threadId => threadId != 0));
        var workerThreads = fixture.Runtime.WorkerThreadIds;

        fixture.Runtime.MigrateGame(created.GameId, targetShard: 1);

        Assert.Equal(1, fixture.Placement.GetPlacement(created.GameId).ShardId);
        var movedGame = fixture.Sessions.FindGame(created.GameId);
        Assert.NotNull(movedGame);
        Assert.Equal(new Vector(1, 0), ((PropertyBagObject)movedGame!.Items[shipId]).getProperty("Pos"));
        Assert.Equal(new MyAngle(1, 2), ((PropertyBagObject)movedGame.Items[shipId]).getProperty("Angle"));
        Assert.Equal("ship", ((PropertyBagObject)movedGame.Items[shipId]).getProperty("Name"));
        Assert.Equal(2, fixture.Sessions.Results.GetCurrentVersion(created.GameId));

        var stateAfterMigration = fixture.Endpoint.GetState(
            created.GameId,
            joined.SessionId,
            joined.AccessToken,
            after: 1);
        Assert.Equal(StatePollKind.Diff, stateAfterMigration.Kind);
        Assert.Equal(2, stateAfterMigration.CurrentVersion);
        Assert.Single(stateAfterMigration.Diffs);

        fixture.Endpoint.PostMessage(joined.SessionId, joined.AccessToken, Envelope(created.GameId, shipId, "m2"));
        WaitUntil(() => fixture.Sessions.Results.GetCurrentVersion(created.GameId) == 3);

        Assert.Equal(2, fixture.ExecutedThreadIds.Count);
        Assert.Equal(workerThreads[0], firstThread);
        var secondThread = fixture.ExecutedThreadIds.Single(threadId => threadId != firstThread);
        Assert.Equal(workerThreads[1], secondThread);
        var targetGame = fixture.Sessions.FindGame(created.GameId)!;
        Assert.Equal(new Vector(2, 0), ((PropertyBagObject)targetGame.Items[shipId]).getProperty("Pos"));
    }

    [Fact]
    public void MigrateGame_ProcessesAllPreviouslyAcceptedCommandsBeforeMoving()
    {
        using var fixture = CreateFixture();
        var created = fixture.Runtime.CreateGame();
        var game = fixture.Sessions.FindGame(created.GameId)!;
        var (shipId, _) = AddShip(game);
        var joined = fixture.Runtime.JoinGame(created.GameId);

        fixture.Endpoint.PostMessage(joined.SessionId, joined.AccessToken, Envelope(created.GameId, shipId, "m1"));
        fixture.Endpoint.PostMessage(joined.SessionId, joined.AccessToken, Envelope(created.GameId, shipId, "m2"));
        fixture.Runtime.MigrateGame(created.GameId, targetShard: 1);

        var movedGame = fixture.Sessions.FindGame(created.GameId)!;
        Assert.Equal(1, fixture.Placement.GetPlacement(created.GameId).ShardId);
        Assert.Equal(3, fixture.Sessions.Results.GetCurrentVersion(created.GameId));
        Assert.Equal(new Vector(2, 0), ((PropertyBagObject)movedGame.Items[shipId]).getProperty("Pos"));
        var state = fixture.Endpoint.GetState(
            created.GameId,
            joined.SessionId,
            joined.AccessToken,
            after: 1);
        Assert.Equal(StatePollKind.Diff, state.Kind);
        Assert.Equal(2, state.Diffs.Count);
        Assert.All(fixture.ExecutedThreadIds, threadId => Assert.Equal(fixture.Runtime.WorkerThreadIds[0], threadId));
    }

    [Fact]
    public void ExportAndImportGame_TransfersStateSessionsAndResults()
    {
        using var fixture = CreateFixture();
        var created = fixture.Runtime.CreateGame();
        var game = fixture.Sessions.FindGame(created.GameId)!;
        var (shipId, _) = AddShip(game);
        var joined = fixture.Runtime.JoinGame(created.GameId);
        fixture.Endpoint.PostMessage(joined.SessionId, joined.AccessToken, Envelope(created.GameId, shipId, "m1"));
        WaitUntil(() => fixture.Sessions.Results.GetCurrentVersion(created.GameId) == 2);

        var state = fixture.Runtime.ExportGame(created.GameId);

        Assert.Equal(created.GameId, state.GameId);
        Assert.Equal(0, state.SourceShardId);
        Assert.Single(state.Objects);
        Assert.Equal(shipId, state.Objects[0].ObjectId);
        Assert.Equal(2, state.Results.Snapshot!.Version);
        Assert.Single(state.Sessions);
        Assert.Null(fixture.Sessions.FindGame(created.GameId));
        Assert.Null(fixture.Sessions.Results.GetSnapshot(created.GameId));
        Assert.False(fixture.Placement.TryGetShard(created.GameId, out _));
        Assert.Throws<ServerEndpointException>(() =>
            fixture.Sessions.Validate(created.GameId, joined.SessionId, joined.AccessToken));

        fixture.Runtime.ImportGame(state, shardId: 1);

        Assert.Equal(1, fixture.Placement.GetPlacement(created.GameId).ShardId);
        var importedGame = fixture.Sessions.FindGame(created.GameId)!;
        Assert.Equal(new MyAngle(1, 2), ((PropertyBagObject)importedGame.Items[shipId]).getProperty("Angle"));
        Assert.Equal(2, fixture.Sessions.Results.GetCurrentVersion(created.GameId));
        var session = fixture.Sessions.Validate(created.GameId, joined.SessionId, joined.AccessToken);
        Assert.Equal(1, session.CursorVersion);
        var poll = fixture.Endpoint.GetState(created.GameId, joined.SessionId, joined.AccessToken, after: 1);
        Assert.Equal(StatePollKind.Diff, poll.Kind);
        Assert.Single(poll.Diffs);
        Assert.Equal(2, fixture.Sessions.Validate(created.GameId, joined.SessionId, joined.AccessToken).CursorVersion);
    }

    [Fact]
    public void ExportGame_BeforeJoin_UsesEmptyResultsAndCanBeImported()
    {
        using var fixture = CreateFixture();
        var created = fixture.Runtime.CreateGame();

        var state = fixture.Runtime.ExportGame(created.GameId);

        Assert.Empty(state.Objects);
        Assert.Empty(state.Sessions);
        Assert.Empty(state.Results.Diffs);
        Assert.Null(state.Results.Snapshot);
        fixture.Runtime.ImportGame(state, shardId: 1);
        Assert.NotNull(fixture.Sessions.FindGame(created.GameId));
        Assert.Equal(0, fixture.Sessions.Results.GetCurrentVersion(created.GameId));
    }

    [Fact]
    public void ExportGame_WithUnsupportedObjectProperty_ThrowsAndKeepsGameOnSource()
    {
        using var fixture = CreateFixture();
        var created = fixture.Runtime.CreateGame();
        var game = fixture.Sessions.FindGame(created.GameId)!;
        var (_, ship) = AddShip(game);
        ship.setProperty("Bad", new IntPtr(1));

        Assert.Throws<InvalidOperationException>(() => fixture.Runtime.ExportGame(created.GameId));

        Assert.NotNull(fixture.Sessions.FindGame(created.GameId));
        Assert.Equal(0, fixture.Placement.GetPlacement(created.GameId).ShardId);
    }

    [Fact]
    public void ImportGame_InvalidStateAndQueueOverflowReleasePlacement()
    {
        using var fixture = CreateFixture(queueCapacity: 1, maxGamesPerShard: 10);
        var invalid = new GameStateSnapshot(
            "bad-game",
            0,
            [
                new GameObjectState(
                    "ship",
                    new Dictionary<string, GameStateValue>
                    {
                        ["Pos"] = new GameStateValue("unknown", "")
                    })
            ],
            [],
            DateTimeOffset.UtcNow.UtcDateTime.Ticks,
            new GameResultState(null, 0, []),
            [],
            0,
            []);

        Assert.Throws<InvalidOperationException>(() => fixture.Runtime.ImportGame(invalid, 0));
        Assert.False(fixture.Placement.TryGetShard("bad-game", out _));

        var overflow = new GameStateSnapshot(
            "overflow-game",
            0,
            [],
            [
                new GameCommandState(
                    "overflow-game",
                    "s",
                    "m1",
                    "SpaceBattle_Lib_MoveCommand",
                    new Dictionary<string, GameStateValue>()),
                new GameCommandState(
                    "overflow-game",
                    "s",
                    "m2",
                    "SpaceBattle_Lib_MoveCommand",
                    new Dictionary<string, GameStateValue>())
            ],
            DateTimeOffset.UtcNow.UtcDateTime.Ticks,
            new GameResultState(null, 0, []),
            [],
            0,
            []);

        var ex = Assert.Throws<ServerEndpointException>(() => fixture.Runtime.ImportGame(overflow, 0));
        Assert.Equal(ServerEndpointErrorKind.Overloaded, ex.Kind);
        Assert.False(fixture.Placement.TryGetShard("overflow-game", out _));
        Assert.Null(fixture.Sessions.FindGame("overflow-game"));
    }

    [Fact]
    public void MigrateGame_TargetShardFull_RollsBackToSourceShard()
    {
        using var fixture = CreateFixture();
        var first = fixture.Runtime.CreateGame();
        var second = fixture.Runtime.CreateGame();
        Assert.Equal(0, fixture.Placement.GetPlacement(first.GameId).ShardId);
        Assert.Equal(1, fixture.Placement.GetPlacement(second.GameId).ShardId);

        var ex = Assert.Throws<InvalidOperationException>(() =>
            fixture.Runtime.MigrateGame(first.GameId, targetShard: 1));

        Assert.Contains("full", ex.Message);
        Assert.Equal(0, fixture.Placement.GetPlacement(first.GameId).ShardId);
        Assert.NotNull(fixture.Sessions.FindGame(first.GameId));
        Assert.NotNull(fixture.Sessions.FindGame(second.GameId));
    }

    [Fact]
    public void ExportAndImportGame_TransfersPendingCommandsAfterMarker()
    {
        using var fixture = CreateFixture(blockingCommand: true);
        var created = fixture.Runtime.CreateGame();
        var game = fixture.Sessions.FindGame(created.GameId)!;
        var (shipId, _) = AddShip(game);
        var joined = fixture.Runtime.JoinGame(created.GameId);
        fixture.Endpoint.PostMessage(joined.SessionId, joined.AccessToken, Envelope(created.GameId, shipId, "m1"));
        Assert.True(fixture.CommandStarted!.Wait(TimeSpan.FromSeconds(5)));

        var exportTask = Task.Run(() => fixture.Runtime.ExportGame(created.GameId));
        WaitUntil(() => fixture.Runtime.CommandQueue.Count == 1);
        var pending = new CommandDescriptor(
            created.GameId,
            joined.SessionId,
            "m2",
            "SpaceBattle_Lib_MoveCommand",
            new Dictionary<string, object?> { ["targetId"] = shipId });
        Assert.True(fixture.Runtime.CommandQueue.TryEnqueue(pending));
        fixture.ReleaseCommand!.Set();

        var state = exportTask.GetAwaiter().GetResult();
        var pendingState = Assert.Single(state.PendingCommands);
        Assert.Equal(created.GameId, pendingState.GameId);
        Assert.Equal(joined.SessionId, pendingState.SessionId);
        Assert.Equal("m2", pendingState.MessageId);
        Assert.Equal("SpaceBattle_Lib_MoveCommand", pendingState.CommandType);
        Assert.True(pendingState.Args.ContainsKey("targetId"));

        fixture.Runtime.ImportGame(state, shardId: 2);
        WaitUntil(() => fixture.Sessions.Results.GetCurrentVersion(created.GameId) == 3);
        var targetGame = fixture.Sessions.FindGame(created.GameId)!;
        Assert.Equal(new Vector(2, 0), ((PropertyBagObject)targetGame.Items[shipId]).getProperty("Pos"));
    }

    [Fact]
    public void ExportGame_WithUnsupportedPendingArgument_ReenqueuesPendingAndThrows()
    {
        using var fixture = CreateFixture(blockingCommand: true);
        var created = fixture.Runtime.CreateGame();
        var game = fixture.Sessions.FindGame(created.GameId)!;
        var (shipId, _) = AddShip(game);
        var joined = fixture.Runtime.JoinGame(created.GameId);
        fixture.Endpoint.PostMessage(joined.SessionId, joined.AccessToken, Envelope(created.GameId, shipId, "m1"));
        Assert.True(fixture.CommandStarted!.Wait(TimeSpan.FromSeconds(5)));

        var exportTask = Task.Run(() => fixture.Runtime.ExportGame(created.GameId));
        WaitUntil(() => fixture.Runtime.CommandQueue.Count == 1);
        Assert.True(fixture.Runtime.CommandQueue.TryEnqueue(new CommandDescriptor(
            created.GameId,
            joined.SessionId,
            "m2",
            "SpaceBattle_Lib_MoveCommand",
            new Dictionary<string, object?>
            {
                ["targetId"] = shipId,
                ["bad"] = new IntPtr(1)
            })));
        fixture.ReleaseCommand!.Set();

        Assert.Throws<InvalidOperationException>(() => exportTask.GetAwaiter().GetResult());
        Assert.NotNull(fixture.Sessions.FindGame(created.GameId));
    }

    [Fact]
    public void ExportGame_WhenShardQueueIsFull_ReturnsOverloaded()
    {
        using var fixture = CreateFixture(blockingCommand: true, queueCapacity: 1);
        var created = fixture.Runtime.CreateGame();
        var game = fixture.Sessions.FindGame(created.GameId)!;
        var (shipId, _) = AddShip(game);
        var joined = fixture.Runtime.JoinGame(created.GameId);
        fixture.Endpoint.PostMessage(joined.SessionId, joined.AccessToken, Envelope(created.GameId, shipId, "m1"));
        Assert.True(fixture.CommandStarted!.Wait(TimeSpan.FromSeconds(5)));

        var ex = Assert.Throws<ServerEndpointException>(() => fixture.Runtime.ExportGame(created.GameId));

        Assert.Equal(ServerEndpointErrorKind.Overloaded, ex.Kind);
    }

    [Fact]
    public void RuntimeMigration_RejectsInvalidArguments()
    {
        using var fixture = CreateFixture();
        var created = fixture.Runtime.CreateGame();
        var game = fixture.Sessions.FindGame(created.GameId)!;
        var (_, _) = AddShip(game);

        Assert.Throws<ArgumentException>(() => fixture.Runtime.ExportGame(" "));
        Assert.Throws<ServerEndpointException>(() => fixture.Runtime.ExportGame("missing"));
        Assert.Throws<ArgumentException>(() => fixture.Runtime.MigrateGame(" ", 1));
        Assert.Throws<ServerEndpointException>(() => fixture.Runtime.MigrateGame("missing", 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => fixture.Runtime.MigrateGame(created.GameId, 99));
        Assert.Throws<ArgumentException>(() => fixture.Runtime.MigrateGame(created.GameId, 0));
        var state = fixture.Runtime.ExportGame(created.GameId);
        Assert.Throws<ArgumentNullException>(() => fixture.Runtime.ImportGame(null!, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => fixture.Runtime.ImportGame(state, 99));
        fixture.Runtime.ImportGame(state, 1);
    }

    [Fact]
    public void ExportAndImportGame_TransfersClockScheduleAndCancelTargetsNewOwner()
    {
        using var fixture = CreateFixture(maxGamesPerShard: 10);
        var created = fixture.Runtime.CreateGame();
        var game = fixture.Sessions.FindGame(created.GameId)!;
        var (shipId, _) = AddShip(game);
        var joined = fixture.Runtime.JoinGame(created.GameId);
        var scheduled = new MessageEnvelope(
            "scheduled-1",
            created.GameId,
            "SpaceBattle_Lib_MoveCommand",
            JsonDocument.Parse($$"""{ "targetId": "{{shipId}}" }""").RootElement.Clone(),
            new CommandSchedule(DelayTicks: 100000));

        fixture.Endpoint.PostMessage(joined.SessionId, joined.AccessToken, scheduled);
        WaitUntil(() => fixture.Sessions.FindGame(created.GameId)!.Schedule.Count == 1);
        WaitUntil(() => fixture.Sessions.FindGame(created.GameId)!.Tick >= 5);
        var tickBefore = fixture.Sessions.FindGame(created.GameId)!.Tick;

        var state = fixture.Runtime.ExportGame(created.GameId);

        Assert.True(state.ClockTick >= tickBefore);
        var scheduledState = Assert.Single(state.ScheduledCommands);
        Assert.Equal(created.GameId, scheduledState.GameId);
        Assert.Equal(joined.SessionId, scheduledState.SessionId);
        Assert.Equal("scheduled-1", scheduledState.MessageId);
        Assert.Equal("SpaceBattle_Lib_MoveCommand", scheduledState.CommandType);
        Assert.True(scheduledState.DueTick > 100000);
        Assert.Null(scheduledState.EveryTicks);
        Assert.Null(scheduledState.RemainingRepeats);
        Assert.True(scheduledState.Args.ContainsKey("targetId"));

        fixture.Runtime.ImportGame(state, shardId: 1);

        Assert.Equal(1, fixture.Placement.GetPlacement(created.GameId).ShardId);
        var moved = fixture.Sessions.FindGame(created.GameId)!;
        Assert.True(moved.Tick >= state.ClockTick);
        var entry = Assert.Single(moved.Schedule.Snapshot());
        Assert.Equal("scheduled-1", entry.MessageId);
        Assert.Equal(joined.SessionId, entry.SessionId);
        Assert.Equal("SpaceBattle_Lib_MoveCommand", entry.Command.CommandType);
        Assert.Null(entry.Command.Schedule);
        Assert.Equal(new Vector(0, 0), ((PropertyBagObject)moved.Items[shipId]).getProperty("Pos"));
        Assert.Equal(1, fixture.Sessions.Results.GetCurrentVersion(created.GameId));

        fixture.Endpoint.PostMessage(
            joined.SessionId,
            joined.AccessToken,
            new MessageEnvelope("cancel-1", created.GameId, null, null, null, "scheduled-1"));
        WaitUntil(() => fixture.Sessions.FindGame(created.GameId)!.Schedule.Count == 0);
        Thread.Sleep(50);

        Assert.Empty(fixture.Sessions.FindGame(created.GameId)!.Schedule.Snapshot());
        Assert.Equal(new Vector(0, 0), ((PropertyBagObject)moved.Items[shipId]).getProperty("Pos"));
        Assert.Equal(1, fixture.Sessions.Results.GetCurrentVersion(created.GameId));
    }

    [Fact]
    public void ExportAndImportGame_TransfersPendingScheduledIntentAfterMarker()
    {
        using var fixture = CreateFixture(blockingCommand: true);
        var created = fixture.Runtime.CreateGame();
        var game = fixture.Sessions.FindGame(created.GameId)!;
        var (shipId, _) = AddShip(game);
        var joined = fixture.Runtime.JoinGame(created.GameId);
        fixture.Endpoint.PostMessage(joined.SessionId, joined.AccessToken, Envelope(created.GameId, shipId, "m1"));
        Assert.True(fixture.CommandStarted!.Wait(TimeSpan.FromSeconds(5)));

        var exportTask = Task.Run(() => fixture.Runtime.ExportGame(created.GameId));
        WaitUntil(() => fixture.Runtime.CommandQueue.Count == 1);
        var schedule = new CommandSchedule(DelayTicks: 100000);
        var pending = new CommandDescriptor(
            created.GameId,
            joined.SessionId,
            "m2",
            "SpaceBattle_Lib_MoveCommand",
            new Dictionary<string, object?> { ["targetId"] = shipId },
            schedule);
        Assert.True(fixture.Runtime.CommandQueue.TryEnqueue(pending));
        fixture.ReleaseCommand!.Set();

        var state = exportTask.GetAwaiter().GetResult();

        Assert.True(state.ClockTick >= 1);
        Assert.Empty(state.ScheduledCommands);
        var pendingState = Assert.Single(state.PendingCommands);
        Assert.Equal("m2", pendingState.MessageId);
        Assert.Equal(schedule, pendingState.Schedule);

        fixture.Runtime.ImportGame(state, shardId: 2);
        WaitUntil(() => fixture.Sessions.FindGame(created.GameId)!.Schedule.Count == 1);

        var target = fixture.Sessions.FindGame(created.GameId)!;
        var entry = Assert.Single(target.Schedule.Snapshot());
        Assert.Equal("m2", entry.MessageId);
        Assert.Equal(joined.SessionId, entry.SessionId);
        Assert.Equal(new Vector(1, 0), ((PropertyBagObject)target.Items[shipId]).getProperty("Pos"));
        Assert.Equal(2, fixture.Sessions.Results.GetCurrentVersion(created.GameId));

        Thread.Sleep(50);
        Assert.Equal(new Vector(1, 0), ((PropertyBagObject)target.Items[shipId]).getProperty("Pos"));
    }
}
