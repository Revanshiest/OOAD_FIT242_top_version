using SpaceBattle.Server;

namespace SpaceBattle.Lib.Test;

public class SessionServiceTests
{
    private static SessionService CreateService(Func<DateTimeOffset>? clock = null)
    {
        var builder = new GameSnapshotBuilder(
            new HashSet<string> { "Pos" },
            new DefaultSnapshotValueConverter());
        return new SessionService(builder, TimeSpan.FromSeconds(30), clock ?? (() => DateTimeOffset.UtcNow));
    }

    [Fact]
    public void CreateAndJoin_IssuesSessionTokenAndBaselineSnapshot()
    {
        var service = CreateService();

        var created = service.CreateGame();
        var joined = service.JoinGame(created.GameId);

        Assert.False(string.IsNullOrWhiteSpace(created.GameId));
        Assert.Equal(0, created.Version);
        Assert.False(string.IsNullOrWhiteSpace(joined.SessionId));
        Assert.False(string.IsNullOrWhiteSpace(joined.AccessToken));
        Assert.Equal(1, joined.Snapshot.Version);
    }

    [Fact]
    public void Join_UnknownGameThrowsNotFound()
    {
        var service = CreateService();

        var ex = Assert.Throws<ServerEndpointException>(() => service.JoinGame("missing"));
        Assert.Equal(ServerEndpointErrorKind.NotFound, ex.Kind);
    }

    [Fact]
    public void Validate_RejectsWrongTokenAndUnknownSession()
    {
        var service = CreateService();
        var created = service.CreateGame();
        var joined = service.JoinGame(created.GameId);

        Assert.Equal(created.GameId, service.Validate(created.GameId, joined.SessionId, joined.AccessToken).GameId);

        var wrongToken = Assert.Throws<ServerEndpointException>(() =>
            service.Validate(created.GameId, joined.SessionId, "wrong"));
        Assert.Equal(ServerEndpointErrorKind.Unauthorized, wrongToken.Kind);

        var unknownSession = Assert.Throws<ServerEndpointException>(() =>
            service.Validate(created.GameId, "missing-session", joined.AccessToken));
        Assert.Equal(ServerEndpointErrorKind.Unauthorized, unknownSession.Kind);
    }

    [Fact]
    public void SessionService_RejectsNonPositiveIdleTimeout()
    {
        var builder = new GameSnapshotBuilder(new HashSet<string>(), new DefaultSnapshotValueConverter());
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new SessionService(builder, TimeSpan.Zero, () => DateTimeOffset.UtcNow));
    }

    [Fact]
    public void Validate_ExpiresIdleSession()
    {
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var service = CreateService(() => now);
        var created = service.CreateGame();
        var joined = service.JoinGame(created.GameId);

        now = now.AddSeconds(31);

        var ex = Assert.Throws<ServerEndpointException>(() =>
            service.Validate(created.GameId, joined.SessionId, joined.AccessToken));
        Assert.Equal(ServerEndpointErrorKind.Unauthorized, ex.Kind);
    }

    [Fact]
    public void Join_CreatesIndependentSessionsForSameGame()
    {
        var service = CreateService();
        var created = service.CreateGame();

        var first = service.JoinGame(created.GameId);
        var second = service.JoinGame(created.GameId);

        Assert.NotEqual(first.SessionId, second.SessionId);
        Assert.NotEqual(first.AccessToken, second.AccessToken);
    }
}
