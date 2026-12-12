using SpaceBattle.Server;

namespace SpaceBattle.Lib.Test;

public class GameWatchdogTests
{
    [Fact]
    public void Check_RemovesOnlyStaleGamesWithPendingCommands()
    {
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var builder = new GameSnapshotBuilder(new HashSet<string>(), new DefaultSnapshotValueConverter());
        var sessions = new SessionService(builder, TimeSpan.FromMinutes(10), () => now);
        var stale = sessions.CreateGame();
        var staleGame = sessions.FindGame(stale.GameId)!;
        staleGame.Enqueue(new CommandDescriptor(stale.GameId, "s", "m1", "Move", new Dictionary<string, object?>()));

        var fresh = sessions.CreateGame();
        sessions.CaptureGame(sessions.FindGame(fresh.GameId)!);

        var watchdog = new GameWatchdog(sessions, TimeSpan.FromSeconds(30), () => now);
        now = now.AddSeconds(31);

        var lost = watchdog.Check();

        Assert.Equal([stale.GameId], lost);
        Assert.Null(sessions.FindGame(stale.GameId));
        Assert.NotNull(sessions.FindGame(fresh.GameId));
    }

    [Fact]
    public void Watchdog_RejectsInvalidArguments()
    {
        var builder = new GameSnapshotBuilder(new HashSet<string>(), new DefaultSnapshotValueConverter());
        var sessions = new SessionService(builder, TimeSpan.FromMinutes(1), () => DateTimeOffset.UtcNow);
        Assert.Throws<ArgumentNullException>(() => new GameWatchdog(null!, TimeSpan.FromSeconds(1), () => DateTimeOffset.UtcNow));
        Assert.Throws<ArgumentOutOfRangeException>(() => new GameWatchdog(sessions, TimeSpan.Zero, () => DateTimeOffset.UtcNow));
        Assert.Throws<ArgumentNullException>(() => new GameWatchdog(sessions, TimeSpan.FromSeconds(1), null!));
    }
}
