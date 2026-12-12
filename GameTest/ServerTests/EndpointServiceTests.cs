using System.Text.Json;
using SpaceBattle.Server;

namespace SpaceBattle.Lib.Test;

public class EndpointServiceTests
{
    private sealed record Fixture(
        EndpointService Service,
        BoundedMessageQueue Queue,
        string GameId,
        JoinedSession Joined);

    private static Fixture CreateFixture(int capacity = 10)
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
        var service = new EndpointService(sessions, schemas, new CommandPayloadConverter(), queue);
        var created = service.CreateGame();
        var joined = service.JoinGame(created.GameId);
        return new Fixture(service, queue, created.GameId, joined);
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
    public void GetSnapshot_ReturnsCurrentSnapshotAfterValidation()
    {
        var fixture = CreateFixture();

        var snapshot = fixture.Service.GetSnapshot(
            fixture.GameId,
            fixture.Joined.SessionId,
            fixture.Joined.AccessToken);

        Assert.Equal(fixture.Joined.Snapshot.Version, snapshot.Version);
    }
}
