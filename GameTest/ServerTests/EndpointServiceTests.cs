using System.Text.Json;
using SpaceBattle.Server;

namespace SpaceBattle.Lib.Test;

public class EndpointServiceTests
{
    private sealed record Fixture(
        EndpointService Service,
        BoundedMessageQueue Queue,
        string GameId,
        JoinedSession Joined,
        SessionService Sessions,
        GameContext Game);

    private static Fixture CreateFixture(int capacity = 10, RateLimiter? rateLimiter = null, int rateLimit = 0, TimeSpan? rateWindow = null)
    {
        var builder = new GameSnapshotBuilder(
            new HashSet<string> { "Pos" },
            new DefaultSnapshotValueConverter());
        var sessions = new SessionService(builder, TimeSpan.FromMinutes(1), () => DateTimeOffset.UtcNow);
        var schemas = CommandSchemaRegistry.Build(
            typeof(MoveCommand).Assembly,
            new MetadataScanner(),
            new NamingConventions());
        var queue = new BoundedMessageQueue(capacity, Math.Max(0, capacity - 1));
        var service = new EndpointService(sessions, schemas, new CommandPayloadConverter(), queue, rateLimiter, rateLimit, rateWindow);
        var created = service.CreateGame();
        var joined = service.JoinGame(created.GameId);
        var game = sessions.FindGame(created.GameId)!;
        return new Fixture(service, queue, created.GameId, joined, sessions, game);
    }

    private static MessageEnvelope Envelope(string gameId, string messageId, string argsJson)
    {
        return new MessageEnvelope(
            messageId,
            gameId,
            "SpaceBattle_Lib_MoveCommand",
            JsonDocument.Parse(argsJson).RootElement.Clone());
    }

    [Fact]
    public void PostMessage_ValidCommandIsQueuedOnceAndDuplicateIsIdempotent()
    {
        var fixture = CreateFixture();
        var envelope = Envelope(fixture.GameId, "m1", """{ "targetId": "ship-1" }""");

        var first = fixture.Service.PostMessage(fixture.Joined.SessionId, fixture.Joined.AccessToken, envelope);
        var duplicate = fixture.Service.PostMessage(fixture.Joined.SessionId, fixture.Joined.AccessToken, envelope);

        Assert.False(first.Duplicated);
        Assert.True(duplicate.Duplicated);
        Assert.Equal(1, fixture.Queue.Count);
        Assert.True(fixture.Queue.TryDequeue(out var descriptor));
        Assert.Equal(fixture.GameId, descriptor!.GameId);
        Assert.Equal("ship-1", descriptor.Args["targetId"]);
    }

    [Fact]
    public void PostMessage_RejectsUnknownCommandSchemaAndWrongToken()
    {
        var fixture = CreateFixture();

        var unknown = new MessageEnvelope(
            "m1",
            fixture.GameId,
            "NoSuchCommand",
            JsonDocument.Parse("""{ "targetId": "ship-1" }""").RootElement.Clone());
        Assert.Equal(ServerEndpointErrorKind.BadRequest,
            Assert.Throws<ServerEndpointException>(() =>
                fixture.Service.PostMessage(fixture.Joined.SessionId, fixture.Joined.AccessToken, unknown)).Kind);

        var invalidArgs = Envelope(fixture.GameId, "m2", """{}""");
        Assert.Equal(ServerEndpointErrorKind.BadRequest,
            Assert.Throws<ServerEndpointException>(() =>
                fixture.Service.PostMessage(fixture.Joined.SessionId, fixture.Joined.AccessToken, invalidArgs)).Kind);

        var valid = Envelope(fixture.GameId, "m3", """{ "targetId": "ship-1" }""");
        Assert.Equal(ServerEndpointErrorKind.Unauthorized,
            Assert.Throws<ServerEndpointException>(() =>
                fixture.Service.PostMessage(fixture.Joined.SessionId, "wrong", valid)).Kind);
        Assert.Equal(0, fixture.Queue.Count);
    }

    [Fact]
    public void PostMessage_RejectsBlankEnvelopeFields()
    {
        var fixture = CreateFixture();
        var envelope = Envelope(fixture.GameId, " ", """{ "targetId": "ship-1" }""");

        Assert.Equal(ServerEndpointErrorKind.BadRequest,
            Assert.Throws<ServerEndpointException>(() =>
                fixture.Service.PostMessage(fixture.Joined.SessionId, fixture.Joined.AccessToken, envelope)).Kind);
    }

    [Fact]
    public void PostMessage_FullQueueReturnsOverloadedAndDoesNotMarkDuplicate()
    {
        var fixture = CreateFixture(capacity: 1);
        var first = Envelope(fixture.GameId, "m1", """{ "targetId": "ship-1" }""");
        var second = Envelope(fixture.GameId, "m2", """{ "targetId": "ship-2" }""");

        fixture.Service.PostMessage(fixture.Joined.SessionId, fixture.Joined.AccessToken, first);
        Assert.Equal(ServerEndpointErrorKind.Overloaded,
            Assert.Throws<ServerEndpointException>(() =>
                fixture.Service.PostMessage(fixture.Joined.SessionId, fixture.Joined.AccessToken, second)).Kind);

        fixture.Queue.TryDequeue(out _);
        var retried = fixture.Service.PostMessage(fixture.Joined.SessionId, fixture.Joined.AccessToken, second);
        Assert.False(retried.Duplicated);
    }

    [Fact]
    public void PostMessage_EvictsOldestSeenMessageWhenLimitIsReached()
    {
        var builder = new GameSnapshotBuilder(new HashSet<string> { "Pos" }, new DefaultSnapshotValueConverter());
        var sessions = new SessionService(builder, TimeSpan.FromMinutes(1), () => DateTimeOffset.UtcNow);
        var schemas = CommandSchemaRegistry.Build(typeof(MoveCommand).Assembly, new MetadataScanner(), new NamingConventions());
        var queue = new BoundedMessageQueue(10, 9);
        var service = new EndpointService(sessions, schemas, new CommandPayloadConverter(), queue, maxSeenMessages: 1);
        var created = service.CreateGame();
        var joined = service.JoinGame(created.GameId);
        var first = Envelope(created.GameId, "m1", """{ "targetId": "ship-1" }""");
        var second = Envelope(created.GameId, "m2", """{ "targetId": "ship-1" }""");

        Assert.False(service.PostMessage(joined.SessionId, joined.AccessToken, first).Duplicated);
        Assert.False(service.PostMessage(joined.SessionId, joined.AccessToken, second).Duplicated);
        Assert.False(service.PostMessage(joined.SessionId, joined.AccessToken, first).Duplicated);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new EndpointService(sessions, schemas, new CommandPayloadConverter(), queue, maxSeenMessages: 0));
    }

    [Fact]
    public void EndpointService_RejectsInvalidRateLimitConfiguration()
    {
        var builder = new GameSnapshotBuilder(new HashSet<string>(), new DefaultSnapshotValueConverter());
        var sessions = new SessionService(builder, TimeSpan.FromMinutes(1), () => DateTimeOffset.UtcNow);
        var schemas = CommandSchemaRegistry.Build(typeof(MoveCommand).Assembly, new MetadataScanner(), new NamingConventions());
        var limiter = new RateLimiter(() => DateTimeOffset.UtcNow);

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new EndpointService(sessions, schemas, new CommandPayloadConverter(), new BoundedMessageQueue(10, 9), limiter, rateLimit: 0, rateWindow: TimeSpan.FromMinutes(1)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new EndpointService(sessions, schemas, new CommandPayloadConverter(), new BoundedMessageQueue(10, 9), limiter, rateLimit: 1, rateWindow: TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new EndpointService(sessions, schemas, new CommandPayloadConverter(), new BoundedMessageQueue(10, 9), limiter, rateLimit: 1, rateWindow: null));
    }

    [Fact]
    public void PostMessage_StopAcceptingRejectsAndResumeAccepts()
    {
        var fixture = CreateFixture();
        var envelope = Envelope(fixture.GameId, "m1", """{ "targetId": "ship-1" }""");

        fixture.Service.StopAccepting();

        Assert.Equal(ServerEndpointErrorKind.Overloaded,
            Assert.Throws<ServerEndpointException>(() =>
                fixture.Service.PostMessage(fixture.Joined.SessionId, fixture.Joined.AccessToken, envelope)).Kind);

        fixture.Service.ResumeAccepting();
        Assert.False(fixture.Service.PostMessage(fixture.Joined.SessionId, fixture.Joined.AccessToken, envelope).Duplicated);
    }

    [Fact]
    public void PostMessage_RateLimiterRejectsExcessButDuplicateStillSucceeds()
    {
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var limiter = new RateLimiter(() => now);
        var fixture = CreateFixture(rateLimiter: limiter, rateLimit: 1, rateWindow: TimeSpan.FromSeconds(60));
        var first = Envelope(fixture.GameId, "m1", """{ "targetId": "ship-1" }""");
        var second = Envelope(fixture.GameId, "m2", """{ "targetId": "ship-2" }""");

        fixture.Service.PostMessage(fixture.Joined.SessionId, fixture.Joined.AccessToken, first);
        Assert.Equal(ServerEndpointErrorKind.RateLimited,
            Assert.Throws<ServerEndpointException>(() =>
                fixture.Service.PostMessage(fixture.Joined.SessionId, fixture.Joined.AccessToken, second)).Kind);
        Assert.True(fixture.Service.PostMessage(fixture.Joined.SessionId, fixture.Joined.AccessToken, first).Duplicated);

        now = now.AddSeconds(61);
        Assert.False(fixture.Service.PostMessage(fixture.Joined.SessionId, fixture.Joined.AccessToken, second).Duplicated);
    }

    [Fact]
    public void GetState_HandlesNotModifiedDiffWatermarkAndSnapshotFallback()
    {
        var fixture = CreateFixture();
        var ship = new PropertyBagObject();
        ship.setProperty("Pos", new Vector(0, 0));
        var shipId = fixture.Game.AddObject(ship);
        fixture.Sessions.CaptureGame(fixture.Game);

        var firstDiff = fixture.Service.GetState(
            fixture.GameId, fixture.Joined.SessionId, fixture.Joined.AccessToken, after: 1);
        Assert.Equal(StatePollKind.Diff, firstDiff.Kind);
        Assert.Equal(2, firstDiff.CurrentVersion);
        Assert.Single(firstDiff.Diffs);
        Assert.Equal(2, firstDiff.Diffs[0].ToVersion);

        var secondJoined = fixture.Service.JoinGame(fixture.GameId);
        ship.setProperty("Pos", new Vector(3, 0));
        fixture.Sessions.CaptureGame(fixture.Game);

        var aDiff = fixture.Service.GetState(
            fixture.GameId, fixture.Joined.SessionId, fixture.Joined.AccessToken, after: 2);
        Assert.Equal(StatePollKind.Diff, aDiff.Kind);
        var bDiff = fixture.Service.GetState(
            fixture.GameId, secondJoined.SessionId, secondJoined.AccessToken, after: 2);
        Assert.Equal(StatePollKind.Diff, bDiff.Kind);

        var fallback = fixture.Service.GetState(
            fixture.GameId, fixture.Joined.SessionId, fixture.Joined.AccessToken, after: 2);
        Assert.Equal(StatePollKind.Snapshot, fallback.Kind);
        Assert.NotNull(fallback.Snapshot);
        Assert.Equal(3, fallback.Snapshot!.Version);
        Assert.Equal(new[] { 3, 0 }, fallback.Snapshot.Objects[shipId]["Pos"]);

        var notModified = fixture.Service.GetState(
            fixture.GameId, fixture.Joined.SessionId, fixture.Joined.AccessToken, after: 3);
        Assert.Equal(StatePollKind.NotModified, notModified.Kind);
    }

    [Fact]
    public void GetState_RejectsInvalidCursor()
    {
        var fixture = CreateFixture();

        Assert.Equal(ServerEndpointErrorKind.BadRequest,
            Assert.Throws<ServerEndpointException>(() => fixture.Service.GetState(
                fixture.GameId, fixture.Joined.SessionId, fixture.Joined.AccessToken, after: -1)).Kind);
        Assert.Equal(ServerEndpointErrorKind.BadRequest,
            Assert.Throws<ServerEndpointException>(() => fixture.Service.GetState(
                fixture.GameId, fixture.Joined.SessionId, fixture.Joined.AccessToken, after: 999)).Kind);
    }

    [Fact]
    public void GetSnapshot_ReturnsCurrentSnapshotAfterValidation()
    {
        var fixture = CreateFixture();

        var snapshot = fixture.Service.GetSnapshot(
            fixture.GameId,
            fixture.Joined.SessionId,
            fixture.Joined.AccessToken);

        Assert.Equal(fixture.Joined.Snapshot.Version, snapshot.Version);
    }

    private sealed class FakeLifecycle(CreatedGame created, JoinedSession joined) : IGameLifecycle
    {
        public CreatedGame CreateGame() => created;

        public JoinedSession JoinGame(string gameId) => joined;
    }

    [Fact]
    public void GetSnapshotAndState_WithoutPublishedResult_ThrowNotFound()
    {
        var builder = new GameSnapshotBuilder(new HashSet<string>(), new DefaultSnapshotValueConverter());
        var sessions = new SessionService(builder, TimeSpan.FromMinutes(1), () => DateTimeOffset.UtcNow);
        var game = sessions.CreateGameContext("game-1");
        sessions.AddGame(game);
        var baseline = new GameSnapshot(0, new Dictionary<string, IReadOnlyDictionary<string, object?>>());
        var joined = sessions.CreateSession("game-1", baseline);
        var schemas = CommandSchemaRegistry.Build(typeof(MoveCommand).Assembly, new MetadataScanner(), new NamingConventions());
        var service = new EndpointService(
            sessions,
            schemas,
            new CommandPayloadConverter(),
            new BoundedMessageQueue(10, 9));

        var stateEx = Assert.Throws<ServerEndpointException>(() =>
            service.GetState("game-1", joined.SessionId, joined.AccessToken, after: 0));
        Assert.Equal(ServerEndpointErrorKind.NotFound, stateEx.Kind);
        var snapshotEx = Assert.Throws<ServerEndpointException>(() =>
            service.GetSnapshot("game-1", joined.SessionId, joined.AccessToken));
        Assert.Equal(ServerEndpointErrorKind.NotFound, snapshotEx.Kind);
        var session = sessions.Validate("game-1", joined.SessionId, joined.AccessToken);
        Assert.Throws<ServerEndpointException>(() => sessions.GetSnapshot(session));
    }

    [Fact]
    public void CreateAndJoin_AreDelegatedToInjectedLifecycle()
    {
        var builder = new GameSnapshotBuilder(new HashSet<string>(), new DefaultSnapshotValueConverter());
        var sessions = new SessionService(builder, TimeSpan.FromMinutes(1), () => DateTimeOffset.UtcNow);
        var schemas = CommandSchemaRegistry.Build(typeof(MoveCommand).Assembly, new MetadataScanner(), new NamingConventions());
        var created = new CreatedGame("game-1", 0);
        var joined = new JoinedSession("session-1", "token-1", new GameSnapshot(0, new Dictionary<string, IReadOnlyDictionary<string, object?>>()));
        var lifecycle = new FakeLifecycle(created, joined);
        var service = new EndpointService(
            sessions,
            schemas,
            new CommandPayloadConverter(),
            new BoundedMessageQueue(10, 9),
            lifecycle: lifecycle);

        Assert.Same(created, service.CreateGame());
        Assert.Same(joined, service.JoinGame("game-1"));
    }
}
