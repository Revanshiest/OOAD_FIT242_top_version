using SpaceBattle.Server;

namespace SpaceBattle.Lib.Test;

public class ServerOptionsTests
{
    [Fact]
    public void Default_ContainsStageDefaults()
    {
        var options = ServerOptions.Default;

        Assert.Equal(1, options.Scheduler.CommandsPerGamePerPass);
        Assert.Equal(64, options.Router.MessagesPerPass);
        Assert.Equal(1000, options.ThreadQueue.Capacity);
        Assert.Equal(750, options.ThreadQueue.SoftLimit);
        Assert.Equal(1000, options.DiffLog.RetainedVersions);
        Assert.Equal(30, options.Sessions.IdleTimeoutSeconds);
        Assert.Equal(65536, options.Limits.MaxMessageBytes);
        Assert.Equal(2, options.Shards.ShardCount);
        Assert.Equal(1000, options.Shards.MaxGamesPerShard);
        Assert.Equal(10, options.Shards.MaintenanceIntervalSeconds);
        Assert.Equal(1800, options.Rooms.IdleTimeoutSeconds);
    }
}
