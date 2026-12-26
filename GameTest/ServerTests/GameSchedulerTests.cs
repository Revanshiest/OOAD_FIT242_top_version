using SpaceBattle.Server;

namespace SpaceBattle.Lib.Test;

public class GameSchedulerTests
{
    private sealed class IncrementPosCommand(IUObject target) : ICommand
    {
        public void Execute()
        {
            var pos = (Vector)target.getProperty("Pos");
            target.setProperty("Pos", pos + new Vector(1, 0));
        }
    }

    private static (SessionService Sessions, GameContext Game, string ShipId) SetupGame(
        string gameId,
        GameSnapshotBuilder builder)
    {
        var sessions = new SessionService(builder, TimeSpan.FromMinutes(1), () => DateTimeOffset.UtcNow);
        var created = sessions.CreateGame();
        var game = sessions.FindGame(created.GameId)!;
        var ship = new PropertyBagObject();
        ship.setProperty("Pos", new Vector(0, 0));
        var shipId = game.AddObject(ship);
        return (sessions, game, shipId);
    }

    private static GameSnapshotBuilder CreateBuilder()
    {
        return new GameSnapshotBuilder(new HashSet<string> { "Pos" }, new DefaultSnapshotValueConverter());
    }

    private static GameCommandExecutor CreateExecutor()
    {
        var schemas = CommandSchemaRegistry.Build(
            typeof(MoveCommand).Assembly,
            new MetadataScanner(),
            new NamingConventions());
        return new GameCommandExecutor(schemas, (_, args) => new IncrementPosCommand((IUObject)args[0]!));
    }

    private static CommandDescriptor Descriptor(string gameId, string targetId, string messageId)
    {
        return new CommandDescriptor(
            gameId,
            "session-1",
            messageId,
            "SpaceBattle_Lib_MoveCommand",
            new Dictionary<string, object?> { ["targetId"] = targetId });
    }

    [Fact]
    public void RunPass_ExecutesRoundRobinActivatesScopesAndCapturesOneDiffPerGame()
    {
        var builder = CreateBuilder();
        var sessions = new SessionService(builder, TimeSpan.FromMinutes(1), () => DateTimeOffset.UtcNow);
        var createdA = sessions.CreateGame();
        var createdB = sessions.CreateGame();
        var gameA = sessions.FindGame(createdA.GameId)!;
        var gameB = sessions.FindGame(createdB.GameId)!;
        var shipA = new PropertyBagObject();
        shipA.setProperty("Pos", new Vector(0, 0));
        var shipB = new PropertyBagObject();
        shipB.setProperty("Pos", new Vector(10, 0));
        var idA = gameA.AddObject(shipA);
        var idB = gameB.AddObject(shipB);
        gameA.Scope = "scope-a";
        gameB.Scope = "scope-b";
        gameA.Enqueue(Descriptor(gameA.GameId, idA, "a1"));
        gameA.Enqueue(Descriptor(gameA.GameId, idA, "a2"));
        gameB.Enqueue(Descriptor(gameB.GameId, idB, "b1"));

        var activated = new List<object?>();
        var scheduler = new GameScheduler(
            sessions,
            CreateExecutor(),
            commandsPerGamePerPass: 1,
            activateScope: scope => activated.Add(scope));
        sessions.CaptureGame(gameA);
        sessions.CaptureGame(gameB);

        var executed = scheduler.RunPass();

        Assert.Equal(2, executed);
        Assert.Equal(["scope-a", "scope-b"], activated.Select(s => (string)s!));
        Assert.Equal(new Vector(1, 0), shipA.getProperty("Pos"));
        Assert.Equal(new Vector(11, 0), shipB.getProperty("Pos"));
        Assert.Equal(2, gameA.CurrentSnapshot!.Version);
        Assert.True(sessions.Results.TryGetSince(gameA.GameId, 0, 2, out var diffs));
        Assert.Equal(2, diffs!.Count);
        Assert.Equal(1, gameA.PendingCount);
    }

    [Fact]
    public void RunPass_WithQuantumTwoExecutesBatchButCapturesSingleVersion()
    {
        var (sessions, game, shipId) = SetupGame("game-1", CreateBuilder());
        var ship = (PropertyBagObject)game.Items[shipId];
        game.Enqueue(Descriptor(game.GameId, shipId, "m1"));
        game.Enqueue(Descriptor(game.GameId, shipId, "m2"));
        var scheduler = new GameScheduler(
            sessions,
            CreateExecutor(),
            commandsPerGamePerPass: 2,
            activateScope: _ => { });
        sessions.CaptureGame(game);
        var versionAfterJoin = game.CurrentSnapshot!.Version;

        var executed = scheduler.RunPass();

        Assert.Equal(2, executed);
        Assert.Equal(new Vector(2, 0), ship.getProperty("Pos"));
        Assert.Equal(versionAfterJoin + 1, game.CurrentSnapshot!.Version);
    }

    [Fact]
    public void RunPass_RecordsFailureAndContinuesWithNextCommand()
    {
        var (sessions, game, shipId) = SetupGame("game-1", CreateBuilder());
        var ship = (PropertyBagObject)game.Items[shipId];
        game.Enqueue(Descriptor(game.GameId, "missing", "bad"));
        game.Enqueue(Descriptor(game.GameId, shipId, "good"));
        var scheduler = new GameScheduler(
            sessions,
            CreateExecutor(),
            commandsPerGamePerPass: 2,
            activateScope: _ => { });
        sessions.CaptureGame(game);

        var executed = scheduler.RunPass();

        Assert.Equal(2, executed);
        Assert.Single(scheduler.Failures);
        Assert.Equal("bad", scheduler.Failures[0].MessageId);
        Assert.Equal(new Vector(1, 0), ship.getProperty("Pos"));
    }

    [Fact]
    public void RunPass_ProcessesMigrationMarkerInFifoOrder()
    {
        var (sessions, game, shipId) = SetupGame("game-1", CreateBuilder());
        var ship = (PropertyBagObject)game.Items[shipId];
        var placement = new GamePlacementService(shardCount: 2, maxGamesPerShard: 10);
        placement.Assign(game.GameId);
        game.Enqueue(Descriptor(game.GameId, shipId, "m1"));
        placement.BeginMigration(game.GameId, targetShard: 1);
        game.Enqueue(new CommandDescriptor(
            game.GameId,
            "system",
            "migration",
            GameScheduler.MigrationCommandType,
            new Dictionary<string, object?>()));
        game.Enqueue(Descriptor(game.GameId, shipId, "m2"));
        var scheduler = new GameScheduler(
            sessions,
            CreateExecutor(),
            commandsPerGamePerPass: 10,
            activateScope: _ => { },
            placement: placement);
        sessions.CaptureGame(game);

        scheduler.RunPass();

        Assert.Equal(new Vector(2, 0), ship.getProperty("Pos"));
        Assert.Empty(scheduler.Failures);
        var moved = placement.GetPlacement(game.GameId);
        Assert.Equal(1, moved.ShardId);
        Assert.Equal(GamePlacementStatus.Active, moved.Status);
    }

    [Fact]
    public void RunPass_RecordsMarkerFailureWithoutPlacementService()
    {
        var (sessions, game, _) = SetupGame("game-1", CreateBuilder());
        game.Enqueue(new CommandDescriptor(
            game.GameId,
            "system",
            "migration",
            GameScheduler.MigrationCommandType,
            new Dictionary<string, object?>()));
        var scheduler = new GameScheduler(
            sessions,
            CreateExecutor(),
            commandsPerGamePerPass: 1,
            activateScope: _ => { });
        sessions.CaptureGame(game);

        var attempted = scheduler.RunPass();

        Assert.Equal(1, attempted);
        Assert.Single(scheduler.Failures);
        Assert.Equal("migration", scheduler.Failures[0].MessageId);
    }

    [Fact]
    public void RunPass_UsesInjectedErrorSinkAndNotifiesCompletion()
    {
        var (sessions, game, shipId) = SetupGame("game-1", CreateBuilder());
        game.Enqueue(Descriptor(game.GameId, "missing", "bad"));
        game.Enqueue(Descriptor(game.GameId, shipId, "good"));
        var errorLog = new BoundedCommandErrorLog(capacity: 4);
        var completed = 0;
        var scheduler = new GameScheduler(
            sessions,
            CreateExecutor(),
            commandsPerGamePerPass: 2,
            activateScope: _ => { },
            errorSink: errorLog,
            onCommandFinished: () => completed++);
        sessions.CaptureGame(game);

        var executed = scheduler.RunPass();

        Assert.Equal(2, executed);
        Assert.Equal(2, completed);
        Assert.Single(errorLog.Failures);
        Assert.Equal(errorLog.Failures, scheduler.Failures);
        Assert.Equal("bad", errorLog.Failures[0].MessageId);
    }

    [Fact]
    public void RunPass_RestoresPreviousScopeEvenWhenCommandFails()
    {
        var (sessions, game, _) = SetupGame("game-1", CreateBuilder());
        game.Scope = "game-scope";
        game.Enqueue(Descriptor(game.GameId, "missing", "bad"));
        object? currentScope = "outer-scope";
        var scheduler = new GameScheduler(
            sessions,
            CreateExecutor(),
            commandsPerGamePerPass: 1,
            activateScope: scope => currentScope = scope,
            getCurrentScope: () => currentScope);
        sessions.CaptureGame(game);

        scheduler.RunPass();

        Assert.Equal("outer-scope", currentScope);
        Assert.Single(scheduler.Failures);
    }

    [Fact]
    public void RunPass_WithExplicitGamesProcessesOnlyThatShard()
    {
        var builder = CreateBuilder();
        var sessions = new SessionService(builder, TimeSpan.FromMinutes(1), () => DateTimeOffset.UtcNow);
        var createdA = sessions.CreateGame();
        var createdB = sessions.CreateGame();
        var gameA = sessions.FindGame(createdA.GameId)!;
        var gameB = sessions.FindGame(createdB.GameId)!;
        var shipA = new PropertyBagObject();
        shipA.setProperty("Pos", new Vector(0, 0));
        var shipB = new PropertyBagObject();
        shipB.setProperty("Pos", new Vector(0, 0));
        var idA = gameA.AddObject(shipA);
        var idB = gameB.AddObject(shipB);
        gameA.Enqueue(Descriptor(gameA.GameId, idA, "a1"));
        gameB.Enqueue(Descriptor(gameB.GameId, idB, "b1"));
        var scheduler = new GameScheduler(sessions, CreateExecutor(), 1, _ => { });
        sessions.CaptureGame(gameA);
        sessions.CaptureGame(gameB);

        var executed = scheduler.RunPass([gameA]);

        Assert.Equal(1, executed);
        Assert.Equal(new Vector(1, 0), shipA.getProperty("Pos"));
        Assert.Equal(new Vector(0, 0), shipB.getProperty("Pos"));
        Assert.Equal(0, gameA.PendingCount);
        Assert.Equal(1, gameB.PendingCount);
        Assert.Throws<ArgumentNullException>(() => scheduler.RunPass(null!));
    }

    [Fact]
    public void RunPass_WithMigrationHandlerDetachesGameAndRecordsHandlerFailure()
    {
        var builder = CreateBuilder();
        var sessions = new SessionService(builder, TimeSpan.FromMinutes(1), () => DateTimeOffset.UtcNow);
        var created = sessions.CreateGame();
        var game = sessions.FindGame(created.GameId)!;
        var ship = new PropertyBagObject();
        ship.setProperty("Pos", new Vector(0, 0));
        var shipId = game.AddObject(ship);
        game.Enqueue(new CommandDescriptor(
            game.GameId,
            "system",
            "migration-1",
            GameScheduler.MigrationCommandType,
            new Dictionary<string, object?>()));
        game.Enqueue(Descriptor(game.GameId, shipId, "after-marker"));
        var migrations = 0;
        var scheduler = new GameScheduler(
            sessions,
            CreateExecutor(),
            10,
            _ => { },
            onMigration: _ =>
            {
                migrations++;
                return true;
            });
        sessions.CaptureGame(game);

        var attempted = scheduler.RunPass();

        Assert.Equal(1, attempted);
        Assert.Equal(1, migrations);
        Assert.Equal(1, game.PendingCount);
        Assert.Equal(1, game.CurrentSnapshot!.Version);
        while (game.TryDequeue(out _))
        {
        }

        var failing = new GameScheduler(
            sessions,
            CreateExecutor(),
            10,
            _ => { },
            onMigration: _ => throw new InvalidOperationException("migration failed"));
        var another = sessions.CreateGame();
        var anotherGame = sessions.FindGame(another.GameId)!;
        anotherGame.Enqueue(new CommandDescriptor(
            anotherGame.GameId,
            "system",
            "migration-2",
            GameScheduler.MigrationCommandType,
            new Dictionary<string, object?>()));
        sessions.CaptureGame(anotherGame);

        Assert.Equal(1, failing.RunPass());
        Assert.Single(failing.Failures);
        Assert.Equal("migration-2", failing.Failures[0].MessageId);
    }

    [Fact]
    public void Scheduler_RejectsInvalidArguments()
    {
        var builder = CreateBuilder();
        var sessions = new SessionService(builder, TimeSpan.FromMinutes(1), () => DateTimeOffset.UtcNow);
        Assert.Throws<ArgumentNullException>(() => new GameScheduler(null!, CreateExecutor(), 1, _ => { }));
        Assert.Throws<ArgumentNullException>(() => new GameScheduler(sessions, null!, 1, _ => { }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new GameScheduler(sessions, CreateExecutor(), 0, _ => { }));
        Assert.Throws<ArgumentNullException>(() => new GameScheduler(sessions, CreateExecutor(), 1, null!));
    }
}
