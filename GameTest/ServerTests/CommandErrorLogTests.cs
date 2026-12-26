using SpaceBattle.Server;

namespace SpaceBattle.Lib.Test;

public class CommandErrorLogTests
{
    [Fact]
    public void BoundedCommandErrorLog_KeepsLatestEntriesUpToCapacity()
    {
        var log = new BoundedCommandErrorLog(capacity: 2);

        log.Record(new ExecutionFailure("game-1", "m1", "e1"));
        log.Record(new ExecutionFailure("game-1", "m2", "e2"));
        log.Record(new ExecutionFailure("game-1", "m3", "e3"));

        Assert.Equal(2, log.Failures.Count);
        Assert.Equal("m2", log.Failures[0].MessageId);
        Assert.Equal("m3", log.Failures[1].MessageId);
        Assert.Equal(3, log.TotalRecorded);
    }

    [Fact]
    public void BoundedCommandErrorLog_ReturnsSnapshotCopy()
    {
        var log = new BoundedCommandErrorLog(capacity: 2);
        log.Record(new ExecutionFailure("game-1", "m1", "e1"));

        var snapshot = log.Failures;
        log.Record(new ExecutionFailure("game-1", "m2", "e2"));

        Assert.Single(snapshot);
        Assert.Equal(2, log.Failures.Count);
    }

    [Fact]
    public void BoundedCommandErrorLog_RejectsInvalidArguments()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new BoundedCommandErrorLog(0));
        var log = new BoundedCommandErrorLog(capacity: 1);
        Assert.Throws<ArgumentNullException>(() => log.Record(null!));
    }
}
