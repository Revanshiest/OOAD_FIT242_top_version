using SpaceBattle.Server;

namespace SpaceBattle.Lib.Test;

public class GameTicksSchedulerTests
{
    private sealed class IncrementPosCommand(IUObject target) : ICommand
    {
        public void Execute()
        {
            var pos = (Vector)target.getProperty("Pos");
            target.setProperty("Pos", pos + new Vector(1, 0));
        }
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

    private static (SessionService Sessions, GameContext Game, string ShipId) SetupGame(
        string gameId = "game-1",
        GameSnapshotBuilder? builder = null)
    {
        var sessions = new SessionService(builder ?? CreateBuilder(), TimeSpan.FromMinutes(1), () => DateTimeOffset.UtcNow);
        var created = sessions.CreateGame();
        var game = sessions.FindGame(created.GameId)!;
        var ship = new PropertyBagObject();
        ship.setProperty("Name", "ship-1");
        ship.setProperty("Pos", new Vector(0, 0));
        var shipId = game.AddObject(ship);
        sessions.CaptureGame(game);
        return (sessions, game, shipId);
    }

    private static CommandDescriptor MoveDescriptor(
        GameContext game,
        string targetId,
        string messageId,
        CommandSchedule? schedule = null)
    {
        return new CommandDescriptor(
            game.GameId,
            "session-1",
            messageId,
            "SpaceBattle_Lib_MoveCommand",
            new Dictionary<string, object?> { ["targetId"] = targetId },
            schedule);
    }

    private static CommandDescriptor CancelDescriptor(
        GameContext game,
        string sessionId,
        string messageId,
        object? cancelMessageId)
    {
        var args = new Dictionary<string, object?>();
        if (cancelMessageId is not null)
        {
            args["cancelMessageId"] = cancelMessageId;
        }

        return new CommandDescriptor(
            game.GameId,
            sessionId,
            messageId,
            CommandDescriptor.CancelScheduleCommandType,
            args);
    }

    [Fact]
    public void RunPass_AdvancesTickOnlyForActiveGamesAndPromotesOnDueTick()
    {
        var (sessions, game, shipId) = SetupGame();
        var ship = (PropertyBagObject)game.Items[shipId];
        game.Enqueue(MoveDescriptor(game, shipId, "scheduled", new CommandSchedule(DelayTicks: 2)));
        var scheduler = new GameScheduler(sessions, CreateExecutor(), 1, _ => { });

        Assert.Equal(0, game.Tick);
        Assert.Equal(1, game.CurrentSnapshot!.Version);

        Assert.Equal(1, scheduler.RunPass());
        Assert.Equal(1, game.Tick);
        Assert.Equal(1, game.Schedule.Count);
        Assert.Equal(3, game.Schedule.Snapshot().Single().DueTick);
        Assert.Equal(new Vector(0, 0), ship.getProperty("Pos"));
        Assert.Equal(1, game.CurrentSnapshot.Version);

        Assert.Equal(0, scheduler.RunPass());
        Assert.Equal(2, game.Tick);
        Assert.Equal(new Vector(0, 0), ship.getProperty("Pos"));
        Assert.Equal(1, sessions.Results.GetCurrentVersion(game.GameId));

        Assert.Equal(1, scheduler.RunPass());
        Assert.Equal(3, game.Tick);
        Assert.Equal(new Vector(1, 0), ship.getProperty("Pos"));
        Assert.Equal(2, game.CurrentSnapshot.Version);
        Assert.Equal(0, game.Schedule.Count);

        Assert.Equal(0, scheduler.RunPass());
        Assert.Equal(3, game.Tick);
        Assert.Equal(2, game.CurrentSnapshot.Version);
        Assert.Empty(scheduler.Failures);
    }

    [Fact]
    public void RunPass_AppendsPromotedDueCommandsToQueueTailAndHonorsQuantum()
    {
        var sessions = new SessionService(CreateBuilder(), TimeSpan.FromMinutes(1), () => DateTimeOffset.UtcNow);
        var created = sessions.CreateGame();
        var game = sessions.FindGame(created.GameId)!;
        var firstShip = new PropertyBagObject();
        firstShip.setProperty("Pos", new Vector(0, 0));
        var firstShipId = game.AddObject(firstShip);
        var secondShip = new PropertyBagObject();
        secondShip.setProperty("Pos", new Vector(0, 0));
        var secondShipId = game.AddObject(secondShip);
        sessions.CaptureGame(game);
        var second = (PropertyBagObject)game.Items[secondShipId];
        game.Schedule.Register(MoveDescriptor(game, secondShipId, "due", new CommandSchedule(DelayTicks: 1)), game.Tick);
        game.Enqueue(MoveDescriptor(game, firstShipId, "manual-1"));
        game.Enqueue(MoveDescriptor(game, firstShipId, "manual-2"));
        var scheduler = new GameScheduler(sessions, CreateExecutor(), 2, _ => { });

        Assert.Equal(2, scheduler.RunPass());

        Assert.Equal(1, game.Tick);
        Assert.Equal(new Vector(2, 0), firstShip.getProperty("Pos"));
        Assert.Equal(new Vector(0, 0), second.getProperty("Pos"));
        Assert.Equal(0, game.Schedule.Count);
        Assert.Equal(1, game.PendingCount);
        Assert.Equal(2, game.CurrentSnapshot!.Version);

        Assert.Equal(1, scheduler.RunPass());

        Assert.Equal(2, game.Tick);
        Assert.Equal(new Vector(1, 0), second.getProperty("Pos"));
        Assert.Equal(0, game.PendingCount);
        Assert.Equal(3, game.CurrentSnapshot.Version);
    }

    [Fact]
    public void RunPass_RepeatsScheduledCommandUntilRepeatCountIsExhausted()
    {
        var (sessions, game, shipId) = SetupGame();
        var ship = (PropertyBagObject)game.Items[shipId];
        game.Enqueue(MoveDescriptor(
            game,
            shipId,
            "repeat",
            new CommandSchedule(DelayTicks: 1, EveryTicks: 1, RepeatCount: 2)));
        var scheduler = new GameScheduler(sessions, CreateExecutor(), 1, _ => { });

        Assert.Equal(1, scheduler.RunPass());
        Assert.Equal(1, game.Tick);
        Assert.Equal(1, game.Schedule.Count);
        Assert.Equal(1, game.CurrentSnapshot!.Version);

        Assert.Equal(1, scheduler.RunPass());
        Assert.Equal(2, game.Tick);
        Assert.Equal(new Vector(1, 0), ship.getProperty("Pos"));
        Assert.Equal(1, game.Schedule.Count);
        Assert.Equal(3, game.Schedule.Snapshot().Single().DueTick);
        Assert.Equal(2, game.CurrentSnapshot.Version);

        Assert.Equal(1, scheduler.RunPass());
        Assert.Equal(3, game.Tick);
        Assert.Equal(new Vector(2, 0), ship.getProperty("Pos"));
        Assert.Equal(0, game.Schedule.Count);
        Assert.Equal(3, game.CurrentSnapshot.Version);

        Assert.Equal(0, scheduler.RunPass());
        Assert.Equal(3, game.Tick);
        Assert.Equal(new Vector(2, 0), ship.getProperty("Pos"));
        Assert.Empty(scheduler.Failures);
    }

    [Fact]
    public void RunPass_RecordsFailureOnScheduledExecutionAndKeepsRepeating()
    {
        var (sessions, game, _) = SetupGame();
        game.Enqueue(MoveDescriptor(
            game,
            "missing",
            "bad-repeat",
            new CommandSchedule(DelayTicks: 1, EveryTicks: 1, RepeatCount: 2)));
        var scheduler = new GameScheduler(sessions, CreateExecutor(), 1, _ => { });

        scheduler.RunPass();
        Assert.Equal(1, game.Tick);
        Assert.Empty(scheduler.Failures);

        scheduler.RunPass();
        Assert.Equal(2, game.Tick);
        Assert.Single(scheduler.Failures);
        Assert.Equal("bad-repeat", scheduler.Failures[0].MessageId);
        Assert.Equal(1, game.Schedule.Count);

        scheduler.RunPass();
        Assert.Equal(3, game.Tick);
        Assert.Equal(2, scheduler.Failures.Count);
        Assert.Equal("bad-repeat", scheduler.Failures[1].MessageId);
        Assert.Equal(0, game.Schedule.Count);
        Assert.Equal(1, game.CurrentSnapshot!.Version);
    }

    [Fact]
    public void RunPass_RecordsInvalidScheduleAndContinuesWithNextCommand()
    {
        var (sessions, game, shipId) = SetupGame();
        var ship = (PropertyBagObject)game.Items[shipId];
        game.Enqueue(MoveDescriptor(game, shipId, "bad-schedule", new CommandSchedule(DelayTicks: -1)));
        game.Enqueue(MoveDescriptor(game, shipId, "good"));
        var scheduler = new GameScheduler(sessions, CreateExecutor(), 2, _ => { });

        Assert.Equal(2, scheduler.RunPass());

        Assert.Equal(1, game.Tick);
        Assert.Equal(new Vector(1, 0), ship.getProperty("Pos"));
        Assert.Single(scheduler.Failures);
        Assert.Equal("bad-schedule", scheduler.Failures[0].MessageId);
    }

    [Fact]
    public void RunPass_CancelIntentRemovesFutureScheduleAndReportsMissingTarget()
    {
        var (sessions, game, shipId) = SetupGame();
        game.Schedule.Register(MoveDescriptor(game, shipId, "scheduled", new CommandSchedule(DelayTicks: 5)), game.Tick);
        game.Enqueue(CancelDescriptor(game, "session-1", "cancel-1", "scheduled"));
        var scheduler = new GameScheduler(sessions, CreateExecutor(), 1, _ => { });

        Assert.Equal(1, scheduler.RunPass());

        Assert.Equal(1, game.Tick);
        Assert.Equal(0, game.Schedule.Count);
        Assert.Empty(scheduler.Failures);
        Assert.Equal(1, game.CurrentSnapshot!.Version);

        game.Enqueue(CancelDescriptor(game, "session-1", "cancel-2", "missing"));
        Assert.Equal(1, scheduler.RunPass());

        Assert.Equal(2, game.Tick);
        Assert.Single(scheduler.Failures);
        Assert.Equal("cancel-2", scheduler.Failures[0].MessageId);
        Assert.Contains("missing", scheduler.Failures[0].Error);
    }

    [Fact]
    public void RunPass_CancelFromAnotherSessionDoesNotRemoveSchedule()
    {
        var (sessions, game, shipId) = SetupGame();
        game.Schedule.Register(MoveDescriptor(game, shipId, "scheduled", new CommandSchedule(DelayTicks: 5)), game.Tick);
        game.Enqueue(CancelDescriptor(game, "session-2", "cancel-1", "scheduled"));
        var scheduler = new GameScheduler(sessions, CreateExecutor(), 1, _ => { });

        Assert.Equal(1, scheduler.RunPass());

        Assert.Equal(1, game.Schedule.Count);
        Assert.Single(scheduler.Failures);
        Assert.Equal("cancel-1", scheduler.Failures[0].MessageId);
    }

    [Fact]
    public void RunPass_CancelDescriptorWithMissingOrNonStringTargetRecordsFailure()
    {
        var (sessions, game, _) = SetupGame();
        game.Enqueue(CancelDescriptor(game, "session-1", "cancel-missing", null));
        game.Enqueue(CancelDescriptor(game, "session-1", "cancel-blank", " "));
        game.Enqueue(CancelDescriptor(game, "session-1", "cancel-bad-type", 42));
        var scheduler = new GameScheduler(sessions, CreateExecutor(), 3, _ => { });

        Assert.Equal(3, scheduler.RunPass());

        Assert.Equal(1, game.Tick);
        Assert.Equal(3, scheduler.Failures.Count);
        Assert.Equal("cancel-missing", scheduler.Failures[0].MessageId);
        Assert.Equal("cancel-blank", scheduler.Failures[1].MessageId);
        Assert.Equal("cancel-bad-type", scheduler.Failures[2].MessageId);
    }

    [Fact]
    public void RunPass_TicksOnlyGamesWithPendingOrScheduledWork()
    {
        var builder = CreateBuilder();
        var sessions = new SessionService(builder, TimeSpan.FromMinutes(1), () => DateTimeOffset.UtcNow);
        var activeCreated = sessions.CreateGame();
        var idleCreated = sessions.CreateGame();
        var active = sessions.FindGame(activeCreated.GameId)!;
        var idle = sessions.FindGame(idleCreated.GameId)!;
        var ship = new PropertyBagObject();
        ship.setProperty("Pos", new Vector(0, 0));
        var shipId = active.AddObject(ship);
        sessions.CaptureGame(active);
        sessions.CaptureGame(idle);
        active.Enqueue(MoveDescriptor(active, shipId, "scheduled", new CommandSchedule(DelayTicks: 5)));
        var scheduler = new GameScheduler(sessions, CreateExecutor(), 1, _ => { });

        scheduler.RunPass();
        scheduler.RunPass();

        Assert.Equal(2, active.Tick);
        Assert.Equal(0, idle.Tick);
    }
}
