using SpaceBattle.Server;

namespace SpaceBattle.Lib.Test;

public class GameTimeMemoryTests
{
    private static CommandDescriptor Move(string messageId, string targetId = "ship-1", CommandSchedule? schedule = null)
    {
        return new CommandDescriptor(
            "game-1",
            "session-1",
            messageId,
            "SpaceBattle_Lib_MoveCommand",
            new Dictionary<string, object?> { ["targetId"] = targetId },
            schedule);
    }

    [Fact]
    public void DefaultGameStateSizeEstimator_IncludesScheduleMetadataAndScheduledEntries()
    {
        var estimator = new DefaultGameStateSizeEstimator();
        var plain = Move("m1");
        var scheduled = Move("m1", schedule: new CommandSchedule(DelayTicks: 5, EveryTicks: 2, RepeatCount: 3));

        Assert.True(estimator.EstimateCommand(scheduled) > estimator.EstimateCommand(plain));

        var entry = new ScheduledGameCommand("session-1", "m1", 0, 5, plain, null, null);
        var biggerEntry = new ScheduledGameCommand(
            "session-with-a-long-id",
            "m1",
            1,
            5,
            Move("m1", "ship-with-a-long-id"),
            2,
            3);
        Assert.True(estimator.EstimateScheduledCommand(entry) > 0);
        Assert.True(estimator.EstimateScheduledCommand(biggerEntry) > estimator.EstimateScheduledCommand(entry));
        Assert.Throws<ArgumentNullException>(() => estimator.EstimateScheduledCommand(null!));
    }

    [Fact]
    public void GameContext_EstimatedBytesIncludesScheduledEntriesUntilCancelledOrPromoted()
    {
        var estimator = new DefaultGameStateSizeEstimator();
        var game = new GameContext("game-1", sizeEstimator: estimator);
        game.Schedule.Register(Move("m1", schedule: new CommandSchedule(DelayTicks: 2)), game.Tick);
        var withSchedule = game.EstimatedBytes;

        Assert.True(withSchedule > 0);
        Assert.True(game.Schedule.Cancel("session-1", "m1"));
        Assert.Equal(0, game.EstimatedBytes);

        game.Schedule.Register(Move("m1", schedule: new CommandSchedule(DelayTicks: 1)), game.Tick);
        Assert.True(game.EstimatedBytes > 0);
        Assert.Single(game.Schedule.PromoteDue(1));
        Assert.Equal(0, game.EstimatedBytes);

        var withoutEstimator = new GameContext("game-2");
        withoutEstimator.Schedule.Register(Move("m2", schedule: new CommandSchedule(DelayTicks: 1)), withoutEstimator.Tick);
        Assert.Equal(0, withoutEstimator.EstimatedBytes);
    }
}
