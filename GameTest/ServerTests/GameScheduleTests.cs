using SpaceBattle.Server;

namespace SpaceBattle.Lib.Test;

public class GameScheduleTests
{
    private static CommandDescriptor ScheduledCommand(
        string messageId,
        CommandSchedule schedule,
        string sessionId = "session-1",
        string targetId = "ship-1")
    {
        return new CommandDescriptor(
            "game-1",
            sessionId,
            messageId,
            "SpaceBattle_Lib_MoveCommand",
            new Dictionary<string, object?> { ["targetId"] = targetId },
            schedule);
    }

    [Fact]
    public void Register_StripsScheduleAndComputesDueTickAndRepeatMetadata()
    {
        var schedule = new GameSchedule();
        schedule.Register(ScheduledCommand("delayed", new CommandSchedule(DelayTicks: 5)), currentTick: 10);
        schedule.Register(ScheduledCommand("periodic", new CommandSchedule(EveryTicks: 4)), currentTick: 10);
        schedule.Register(
            ScheduledCommand("counted", new CommandSchedule(DelayTicks: 2, EveryTicks: 3, RepeatCount: 4)),
            currentTick: 10);

        Assert.Equal(3, schedule.Count);
        var entries = schedule.Snapshot();
        Assert.Equal(["counted", "periodic", "delayed"], entries.Select(entry => entry.MessageId));

        var delayed = entries.Single(entry => entry.MessageId == "delayed");
        Assert.Equal("session-1", delayed.SessionId);
        Assert.Equal(15, delayed.DueTick);
        Assert.Null(delayed.EveryTicks);
        Assert.Null(delayed.RemainingRepeats);
        Assert.Equal("SpaceBattle_Lib_MoveCommand", delayed.Command.CommandType);
        Assert.Equal("ship-1", delayed.Command.Args["targetId"]);
        Assert.Null(delayed.Command.Schedule);
        Assert.Equal(0, delayed.Sequence);

        var periodic = entries.Single(entry => entry.MessageId == "periodic");
        Assert.Equal(14, periodic.DueTick);
        Assert.Equal(4, periodic.EveryTicks);
        Assert.Null(periodic.RemainingRepeats);
        Assert.Equal(1, periodic.Sequence);

        var counted = entries.Single(entry => entry.MessageId == "counted");
        Assert.Equal(12, counted.DueTick);
        Assert.Equal(3, counted.EveryTicks);
        Assert.Equal(4, counted.RemainingRepeats);
        Assert.Equal(2, counted.Sequence);
    }

    [Fact]
    public void Register_RejectsInvalidDescriptorsSchedulesAndDuplicates()
    {
        var schedule = new GameSchedule();
        var valid = ScheduledCommand("m1", new CommandSchedule(DelayTicks: 1));

        Assert.Throws<ArgumentNullException>(() => schedule.Register(null!, 0));
        Assert.Throws<ArgumentException>(() =>
            schedule.Register(new CommandDescriptor("game-1", "session-1", "m1", "Move", new Dictionary<string, object?>()), 0));
        Assert.Throws<ArgumentException>(() =>
            schedule.Register(ScheduledCommand("m1", new CommandSchedule(DelayTicks: 1), sessionId: " "), 0));
        Assert.Throws<ArgumentException>(() =>
            schedule.Register(new CommandDescriptor("game-1", "session-1", " ", "Move", new Dictionary<string, object?>(), new CommandSchedule(DelayTicks: 1)), 0));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            schedule.Register(ScheduledCommand("m1", new CommandSchedule(DelayTicks: -1)), 0));
        Assert.Throws<ArgumentException>(() =>
            schedule.Register(ScheduledCommand("m1", new CommandSchedule()), 0));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            schedule.Register(ScheduledCommand("m1", new CommandSchedule(EveryTicks: 0)), 0));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            schedule.Register(ScheduledCommand("m1", new CommandSchedule(DelayTicks: 1, RepeatCount: 0)), 0));
        Assert.Throws<ArgumentException>(() =>
            schedule.Register(ScheduledCommand("m1", new CommandSchedule(DelayTicks: 1, RepeatCount: 2)), 0));

        schedule.Register(valid, 0);
        Assert.Throws<InvalidOperationException>(() => schedule.Register(valid, 0));
        Assert.Throws<OverflowException>(() =>
            schedule.Register(ScheduledCommand("m2", new CommandSchedule(DelayTicks: 1)), long.MaxValue));
    }

    [Fact]
    public void PromoteDue_ReturnsDueDescriptorsInOrderAndHandlesFiniteRepeats()
    {
        var schedule = new GameSchedule();
        schedule.Register(ScheduledCommand("one", new CommandSchedule(DelayTicks: 2)), currentTick: 0);
        schedule.Register(ScheduledCommand("two", new CommandSchedule(DelayTicks: 1, EveryTicks: 2, RepeatCount: 3)), currentTick: 0);
        schedule.Register(ScheduledCommand("three", new CommandSchedule(DelayTicks: 1)), currentTick: 0);

        Assert.Empty(schedule.PromoteDue(0));

        var tickOne = schedule.PromoteDue(1);
        Assert.Equal(["two", "three"], tickOne.Select(command => command.MessageId));
        Assert.All(tickOne, command => Assert.Null(command.Schedule));
        Assert.Equal(2, schedule.Count);
        Assert.Equal("two", schedule.Snapshot().Single(entry => entry.MessageId == "two").MessageId);
        Assert.Equal(1, schedule.Snapshot().Single(entry => entry.MessageId == "two").Sequence);
        Assert.Equal(3, schedule.Snapshot().Single(entry => entry.MessageId == "two").DueTick);
        Assert.Equal(2, schedule.Snapshot().Single(entry => entry.MessageId == "two").RemainingRepeats);

        Assert.Equal(["one"], schedule.PromoteDue(2).Select(command => command.MessageId));
        Assert.Single(schedule.Snapshot());

        Assert.Equal(["two"], schedule.PromoteDue(3).Select(command => command.MessageId));
        var secondFiring = schedule.Snapshot().Single();
        Assert.Equal(5, secondFiring.DueTick);
        Assert.Equal(1, secondFiring.RemainingRepeats);

        Assert.Empty(schedule.PromoteDue(4));
        Assert.Equal(["two"], schedule.PromoteDue(5).Select(command => command.MessageId));
        Assert.Equal(0, schedule.Count);
    }

    [Fact]
    public void PromoteDue_KeepsInfinitePeriodicEntryForever()
    {
        var schedule = new GameSchedule();
        schedule.Register(ScheduledCommand("forever", new CommandSchedule(EveryTicks: 2)), currentTick: 0);

        Assert.Equal(["forever"], schedule.PromoteDue(2).Select(command => command.MessageId));
        var entry = Assert.Single(schedule.Snapshot());
        Assert.Equal(4, entry.DueTick);
        Assert.Null(entry.RemainingRepeats);

        Assert.Equal(["forever"], schedule.PromoteDue(4).Select(command => command.MessageId));
        Assert.Equal(6, Assert.Single(schedule.Snapshot()).DueTick);
    }

    [Fact]
    public void Cancel_RemovesOnlyMatchingSessionAndMessage()
    {
        var schedule = new GameSchedule();
        schedule.Register(ScheduledCommand("m1", new CommandSchedule(DelayTicks: 5), sessionId: "session-1"), 0);
        schedule.Register(ScheduledCommand("m1", new CommandSchedule(DelayTicks: 5), sessionId: "session-2"), 0);
        schedule.Register(ScheduledCommand("m2", new CommandSchedule(DelayTicks: 5), sessionId: "session-1"), 0);

        Assert.True(schedule.Cancel("session-1", "m1"));
        Assert.Equal(2, schedule.Count);
        Assert.DoesNotContain(schedule.Snapshot(), entry => entry.SessionId == "session-1" && entry.MessageId == "m1");
        Assert.Contains(schedule.Snapshot(), entry => entry.SessionId == "session-2" && entry.MessageId == "m1");
        Assert.False(schedule.Cancel("session-1", "m1"));
        Assert.False(schedule.Cancel("session-1", "missing"));
        Assert.Equal(2, schedule.Count);
    }

    [Fact]
    public void SnapshotAndRestore_RoundTripEntriesAndContinueSequence()
    {
        var original = new GameSchedule();
        original.Register(ScheduledCommand("m2", new CommandSchedule(DelayTicks: 2, EveryTicks: 5, RepeatCount: 2)), 5);
        original.Register(ScheduledCommand("m1", new CommandSchedule(DelayTicks: 1)), 5);
        var exported = original.Snapshot();

        var restored = new GameSchedule();
        restored.Restore(exported);

        Assert.Equal(2, restored.Count);
        Assert.Equal(exported.Select(entry => entry.MessageId), restored.Snapshot().Select(entry => entry.MessageId));
        Assert.Equal(exported.Select(entry => entry.Sequence), restored.Snapshot().Select(entry => entry.Sequence));
        Assert.Equal(exported.Select(entry => entry.DueTick), restored.Snapshot().Select(entry => entry.DueTick));

        restored.Register(ScheduledCommand("m3", new CommandSchedule(DelayTicks: 1)), 5);
        var added = restored.Snapshot().Single(entry => entry.MessageId == "m3");
        Assert.Equal(2, added.Sequence);
        Assert.Equal(["m1", "m3"], restored.PromoteDue(6).Select(command => command.MessageId));

        Assert.Throws<ArgumentNullException>(() => new GameSchedule().Restore(null!));
    }
}
