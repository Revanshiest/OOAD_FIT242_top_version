using System.Text.Json;
using Moq;
using SpaceBattle.Server;

namespace SpaceBattle.Lib.Test;

public class RoomHttpTests
{
    private sealed class FakeRoomLauncher : IRoomGameLauncher
    {
        public Func<JsonElement, CreatedGame> OnCreate { get; set; } =
            _ => new CreatedGame("room-game-1", 0);

        public Func<string, JoinedSession> OnJoin { get; set; } = gameId =>
            new JoinedSession(
                $"game-session-{gameId}",
                $"game-token-{gameId}",
                new GameSnapshot(0, new Dictionary<string, IReadOnlyDictionary<string, object?>>()));

        public List<string> CreatedConfigurations { get; } = [];

        public List<string> JoinedGameIds { get; } = [];

        public CreatedGame CreateGame(JsonElement configuration)
        {
            CreatedConfigurations.Add(configuration.GetRawText());
            return OnCreate(configuration);
        }

        public JoinedSession JoinGame(string gameId)
        {
            JoinedGameIds.Add(gameId);
            return OnJoin(gameId);
        }
    }

    private sealed class AlwaysStartPolicy : IRoomStartPolicy
    {
        public bool CanStart(RoomSnapshot room) => true;
    }

    private sealed class Fixture
    {
        public Fixture(IRoomStartPolicy? startPolicy = null)
        {
            Rooms = new RoomService(
                Launcher,
                joinPolicyRegistry: JoinPolicy,
                startPolicy: startPolicy);
            Adapter = new ServerHttpAdapter(
                GameEndpoint.Object,
                joinPolicy: JoinPolicy,
                rooms: Rooms);
        }

        public Mock<IGameEndpoint> GameEndpoint { get; } = new();

        public FakeRoomLauncher Launcher { get; } = new();

        public GameJoinPolicyRegistry JoinPolicy { get; } = new();

        public RoomService Rooms { get; }

        public ServerHttpAdapter Adapter { get; }
    }

    private static HttpRequestData Request(
        string method,
        string path,
        string body = "",
        params (string Key, string Value)[] headers)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in headers)
        {
            map[key] = value;
        }

        return new HttpRequestData(method, path, map, body);
    }

    private static HttpRequestData AuthRequest(
        string method,
        string path,
        string participantId,
        string token,
        string body = "")
    {
        return Request(
            method,
            path,
            body,
            ("X-Participant-Id", participantId),
            ("Authorization", $"Bearer {token}"));
    }

    private static string GetString(string json, string property)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.GetProperty(property).GetString()!;
    }

    private static long GetVersion(string json, string property = "version")
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.GetProperty(property).GetInt64();
    }

    private static string SnapshotJson(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.GetProperty("snapshot").GetRawText();
    }

    [Fact]
    public void Handle_FullRoomFlowConfiguresStartsAndGatesGameAccess()
    {
        var fixture = new Fixture();
        var created = fixture.Adapter.Handle(Request(
            "POST",
            "/rooms",
            """{ "custom": { "rule": [1, true, "x"] } }"""));
        Assert.Equal(201, created.StatusCode);
        var roomId = GetString(created.Body, "roomId");
        var hostId = GetString(created.Body, "participantId");
        var hostToken = GetString(created.Body, "participantToken");
        Assert.Equal(1, GetVersion(SnapshotJson(created.Body)));
        Assert.Equal("Lobby", GetSnapshotString(created.Body, "status"));
        Assert.Equal(hostId, GetSnapshotString(created.Body, "hostParticipantId"));
        Assert.DoesNotContain("participantToken", SnapshotJson(created.Body), StringComparison.OrdinalIgnoreCase);

        var joined = fixture.Adapter.Handle(Request(
            "POST",
            $"/rooms/{roomId}/join",
            """{ "name": "Bob" }"""));
        Assert.Equal(200, joined.StatusCode);
        var guestId = GetString(joined.Body, "participantId");
        var guestToken = GetString(joined.Body, "participantToken");
        Assert.Equal(2, GetVersion(SnapshotJson(joined.Body)));
        using (var joinedDoc = JsonDocument.Parse(SnapshotJson(joined.Body)))
        {
            var participants = joinedDoc.RootElement.GetProperty("participants");
            Assert.Equal(2, participants.GetArrayLength());
            Assert.Equal("Bob", participants[1].GetProperty("name").GetString());
        }

        Assert.Equal(304, fixture.Adapter.Handle(AuthRequest("GET", $"/rooms/{roomId}?after=2", hostId, hostToken)).StatusCode);
        var state = fixture.Adapter.Handle(AuthRequest("GET", $"/rooms/{roomId}?after=1", hostId, hostToken));
        Assert.Equal(200, state.StatusCode);
        Assert.Equal(2, GetVersion(state.Body));
        Assert.Equal(400, fixture.Adapter.Handle(AuthRequest("GET", $"/rooms/{roomId}?after=abc", hostId, hostToken)).StatusCode);
        Assert.Equal(400, fixture.Adapter.Handle(AuthRequest("GET", $"/rooms/{roomId}?after=-1", hostId, hostToken)).StatusCode);
        Assert.Equal(400, fixture.Adapter.Handle(AuthRequest("GET", $"/rooms/{roomId}?after=99", hostId, hostToken)).StatusCode);
        Assert.Equal(401, fixture.Adapter.Handle(Request("GET", $"/rooms/{roomId}?after=0")).StatusCode);
        Assert.Equal(401, fixture.Adapter.Handle(AuthRequest("GET", $"/rooms/{roomId}?after=0", hostId, "wrong")).StatusCode);
        Assert.Equal(404, fixture.Adapter.Handle(AuthRequest("GET", "/rooms/MISSING?after=0", hostId, hostToken)).StatusCode);

        Assert.Equal(403, fixture.Adapter.Handle(AuthRequest(
            "POST",
            $"/rooms/{roomId}/configuration",
            guestId,
            guestToken,
            """{ "changed": true }""")).StatusCode);
        var configured = fixture.Adapter.Handle(AuthRequest(
            "POST",
            $"/rooms/{roomId}/configuration",
            hostId,
            hostToken,
            """{ "changed": true }"""));
        Assert.Equal(200, configured.StatusCode);
        Assert.Equal(3, GetVersion(configured.Body));
        AssertJsonEqual("""{"changed":true}""", GetConfiguration(configured.Body));
        var sameConfiguration = fixture.Adapter.Handle(AuthRequest(
            "POST",
            $"/rooms/{roomId}/configuration",
            hostId,
            hostToken,
            """{ "changed": true }"""));
        Assert.Equal(3, GetVersion(sameConfiguration.Body));
        Assert.Equal(400, fixture.Adapter.Handle(AuthRequest(
            "POST", $"/rooms/{roomId}/configuration", hostId, hostToken, "{")).StatusCode);
        Assert.Equal(400, fixture.Adapter.Handle(AuthRequest(
            "POST", $"/rooms/{roomId}/configuration", hostId, hostToken, "[1]")).StatusCode);

        var hostConfirmed = fixture.Adapter.Handle(AuthRequest("POST", $"/rooms/{roomId}/confirm", hostId, hostToken));
        Assert.Equal(200, hostConfirmed.StatusCode);
        var guestConfirmed = fixture.Adapter.Handle(AuthRequest("POST", $"/rooms/{roomId}/confirm", guestId, guestToken));
        Assert.Equal(200, guestConfirmed.StatusCode);
        Assert.Equal(5, GetVersion(guestConfirmed.Body));

        Assert.Equal(403, fixture.Adapter.Handle(AuthRequest(
            "POST", $"/rooms/{roomId}/start", guestId, guestToken)).StatusCode);
        var started = fixture.Adapter.Handle(AuthRequest("POST", $"/rooms/{roomId}/start", hostId, hostToken));
        Assert.Equal(200, started.StatusCode);
        Assert.Equal("InProgress", GetString(started.Body, "status"));
        Assert.Equal("room-game-1", GetString(started.Body, "gameId"));
        Assert.Equal(6, GetVersion(started.Body));
        AssertJsonEqual("""{"changed":true}""", fixture.Launcher.CreatedConfigurations.Single());

        Assert.Equal(403, fixture.Adapter.Handle(Request("POST", "/games/room-game-1/join")).StatusCode);
        fixture.GameEndpoint.Verify(service => service.JoinGame(It.IsAny<string>()), Times.Never);

        var hostSession = fixture.Adapter.Handle(AuthRequest(
            "POST", $"/rooms/{roomId}/game-session", hostId, hostToken));
        Assert.Equal(200, hostSession.StatusCode);
        Assert.Equal("game-session-room-game-1", GetString(hostSession.Body, "sessionId"));
        Assert.Equal("game-token-room-game-1", GetString(hostSession.Body, "accessToken"));
        var guestSession = fixture.Adapter.Handle(AuthRequest(
            "POST", $"/rooms/{roomId}/game-session", guestId, guestToken));
        Assert.Equal(200, guestSession.StatusCode);
        Assert.Equal(["room-game-1", "room-game-1"], fixture.Launcher.JoinedGameIds);

        Assert.Equal(409, fixture.Adapter.Handle(Request("POST", $"/rooms/{roomId}/join", """{"name":"Late"}""")).StatusCode);
        Assert.Equal(409, fixture.Adapter.Handle(AuthRequest(
            "POST", $"/rooms/{roomId}/configuration", hostId, hostToken, "{}")).StatusCode);
        Assert.Equal(409, fixture.Adapter.Handle(AuthRequest(
            "POST", $"/rooms/{roomId}/confirm", guestId, guestToken)).StatusCode);
        Assert.Equal(409, fixture.Adapter.Handle(AuthRequest(
            "POST", $"/rooms/{roomId}/leave", guestId, guestToken)).StatusCode);
        Assert.Equal(401, fixture.Adapter.Handle(Request("POST", $"/rooms/{roomId}/game-session")).StatusCode);
    }

    [Fact]
    public void Handle_UnconfirmedParticipantCannotGetGameSession()
    {
        var fixture = new Fixture(startPolicy: new AlwaysStartPolicy());
        var created = fixture.Adapter.Handle(Request("POST", "/rooms"));
        var roomId = GetString(created.Body, "roomId");
        var hostId = GetString(created.Body, "participantId");
        var hostToken = GetString(created.Body, "participantToken");
        var joined = fixture.Adapter.Handle(Request("POST", $"/rooms/{roomId}/join"));
        var guestId = GetString(joined.Body, "participantId");
        var guestToken = GetString(joined.Body, "participantToken");
        fixture.Adapter.Handle(AuthRequest("POST", $"/rooms/{roomId}/confirm", hostId, hostToken));

        var started = fixture.Adapter.Handle(AuthRequest("POST", $"/rooms/{roomId}/start", hostId, hostToken));
        Assert.Equal(200, started.StatusCode);
        Assert.Equal(403, fixture.Adapter.Handle(AuthRequest(
            "POST", $"/rooms/{roomId}/game-session", guestId, guestToken)).StatusCode);
        Assert.Empty(fixture.Launcher.JoinedGameIds);
        Assert.Equal(200, fixture.Adapter.Handle(AuthRequest(
            "POST", $"/rooms/{roomId}/game-session", hostId, hostToken)).StatusCode);
    }

    [Fact]
    public void Handle_LeaveRoomTransfersHostAndClosesEmptyRoom()
    {
        var fixture = new Fixture();
        var created = fixture.Adapter.Handle(Request("POST", "/rooms"));
        var roomId = GetString(created.Body, "roomId");
        var hostId = GetString(created.Body, "participantId");
        var hostToken = GetString(created.Body, "participantToken");
        var joined = fixture.Adapter.Handle(Request("POST", $"/rooms/{roomId}/join"));
        var guestId = GetString(joined.Body, "participantId");
        var guestToken = GetString(joined.Body, "participantToken");

        var left = fixture.Adapter.Handle(AuthRequest("POST", $"/rooms/{roomId}/leave", hostId, hostToken));
        Assert.Equal(204, left.StatusCode);
        Assert.Equal("", left.Body);
        var state = fixture.Adapter.Handle(AuthRequest("GET", $"/rooms/{roomId}?after=0", guestId, guestToken));
        Assert.Equal(200, state.StatusCode);
        Assert.Equal(guestId, GetString(state.Body, "hostParticipantId"));
        Assert.Equal(204, fixture.Adapter.Handle(AuthRequest(
            "POST", $"/rooms/{roomId}/leave", guestId, guestToken)).StatusCode);
        Assert.Equal(404, fixture.Adapter.Handle(AuthRequest(
            "GET", $"/rooms/{roomId}?after=0", guestId, guestToken)).StatusCode);
    }

    [Fact]
    public void Handle_RejectsMalformedRoomRequestsAndUnknownRoutes()
    {
        var fixture = new Fixture();
        Assert.Equal(400, fixture.Adapter.Handle(Request("POST", "/rooms", "{")).StatusCode);
        Assert.Equal(400, fixture.Adapter.Handle(Request("POST", "/rooms", "[]")).StatusCode);
        Assert.Equal(400, fixture.Adapter.Handle(Request("POST", "/rooms", "\"text\"")).StatusCode);
        Assert.Equal(404, fixture.Adapter.Handle(Request("GET", "/rooms")).StatusCode);
        Assert.Equal(404, fixture.Adapter.Handle(Request("POST", "/rooms/missing/join", "{}")).StatusCode);
        Assert.Equal(404, fixture.Adapter.Handle(Request("POST", "/rooms/missing/unknown")).StatusCode);

        var created = fixture.Adapter.Handle(Request("POST", "/rooms"));
        var roomId = GetString(created.Body, "roomId");
        var hostId = GetString(created.Body, "participantId");
        var hostToken = GetString(created.Body, "participantToken");
        Assert.Equal(400, fixture.Adapter.Handle(Request("POST", $"/rooms/{roomId}/join", "{")).StatusCode);
        Assert.Equal(400, fixture.Adapter.Handle(Request("POST", $"/rooms/{roomId}/join", "[]")).StatusCode);
        Assert.Equal(400, fixture.Adapter.Handle(Request("POST", $"/rooms/{roomId}/join", """{ "name": 5 }""")).StatusCode);
        Assert.Equal(404, fixture.Adapter.Handle(Request("GET", $"/rooms/{roomId}/join")).StatusCode);
        Assert.Equal(404, fixture.Adapter.Handle(AuthRequest("POST", "/rooms/missing/confirm", hostId, hostToken)).StatusCode);
        Assert.Equal(401, fixture.Adapter.Handle(Request("POST", $"/rooms/{roomId}/confirm")).StatusCode);
        Assert.Equal(401, fixture.Adapter.Handle(Request(
            "POST",
            $"/rooms/{roomId}/confirm",
            "",
            ("X-Participant-Id", hostId))).StatusCode);
        Assert.Equal(401, fixture.Adapter.Handle(Request(
            "POST",
            $"/rooms/{roomId}/confirm",
            "",
            ("X-Participant-Id", hostId),
            ("Authorization", "Basic abc"))).StatusCode);
        Assert.Equal(401, fixture.Adapter.Handle(Request(
            "POST",
            $"/rooms/{roomId}/confirm",
            "",
            ("X-Participant-Id", hostId),
            ("Authorization", "Bearer "))).StatusCode);
        Assert.Equal(401, fixture.Adapter.Handle(Request("POST", $"/rooms/{roomId}/start")).StatusCode);
        Assert.Equal(401, fixture.Adapter.Handle(Request("POST", $"/rooms/{roomId}/configuration", "{}")).StatusCode);
        Assert.Equal(401, fixture.Adapter.Handle(Request("POST", $"/rooms/{roomId}/leave")).StatusCode);
    }

    [Fact]
    public void Handle_AllowsOrdinaryJoinWhenGameIsNotRestricted()
    {
        var fixture = new Fixture();
        var snapshot = new GameSnapshot(0, new Dictionary<string, IReadOnlyDictionary<string, object?>>());
        var joined = new JoinedSession("session-1", "token-1", snapshot);
        fixture.GameEndpoint.Setup(service => service.JoinGame("ordinary-game")).Returns(joined);

        var response = fixture.Adapter.Handle(Request("POST", "/games/ordinary-game/join"));

        Assert.Equal(200, response.StatusCode);
        fixture.GameEndpoint.Verify(service => service.JoinGame("ordinary-game"), Times.Once);
    }

    [Fact]
    public void Handle_WithoutRoomService_ReturnsNotFoundForRoomRoutes()
    {
        var gameEndpoint = new Mock<IGameEndpoint>();
        var adapter = new ServerHttpAdapter(gameEndpoint.Object);

        Assert.Equal(404, adapter.Handle(Request("POST", "/rooms")).StatusCode);
        Assert.Equal(404, adapter.Handle(Request("GET", "/rooms/ROOM01")).StatusCode);
        Assert.Equal(404, adapter.Handle(Request("POST", "/rooms/ROOM01/join")).StatusCode);
    }

    [Fact]
    public void Handle_RealEndpointRoomLauncherCreatesClosedGameAndIssuesMemberSessions()
    {
        var builder = new GameSnapshotBuilder(
            new HashSet<string> { "Pos" },
            new DefaultSnapshotValueConverter());
        var sessions = new SessionService(builder, TimeSpan.FromMinutes(1), () => DateTimeOffset.UtcNow);
        var schemas = CommandSchemaRegistry.Build(
            typeof(MoveCommand).Assembly,
            new MetadataScanner(),
            new NamingConventions());
        var queue = new BoundedMessageQueue(100, 99);
        var endpoint = new EndpointService(sessions, schemas, new CommandPayloadConverter(), queue);
        var joinPolicy = new GameJoinPolicyRegistry();
        var launcher = new GameEndpointRoomLauncher(endpoint);
        var rooms = new RoomService(launcher, joinPolicyRegistry: joinPolicy);
        var adapter = new ServerHttpAdapter(
            endpoint,
            joinPolicy: joinPolicy,
            rooms: rooms);

        var created = adapter.Handle(Request("POST", "/rooms"));
        var roomId = GetString(created.Body, "roomId");
        var hostId = GetString(created.Body, "participantId");
        var hostToken = GetString(created.Body, "participantToken");
        var joined = adapter.Handle(Request("POST", $"/rooms/{roomId}/join", """{ "name": "Bob" }"""));
        var guestId = GetString(joined.Body, "participantId");
        var guestToken = GetString(joined.Body, "participantToken");
        adapter.Handle(AuthRequest("POST", $"/rooms/{roomId}/confirm", hostId, hostToken));
        adapter.Handle(AuthRequest("POST", $"/rooms/{roomId}/confirm", guestId, guestToken));
        var started = adapter.Handle(AuthRequest("POST", $"/rooms/{roomId}/start", hostId, hostToken));
        Assert.Equal(200, started.StatusCode);
        var gameId = GetString(started.Body, "gameId");

        Assert.Equal(403, adapter.Handle(Request("POST", $"/games/{gameId}/join")).StatusCode);

        var hostGameSession = adapter.Handle(AuthRequest(
            "POST", $"/rooms/{roomId}/game-session", hostId, hostToken));
        Assert.Equal(200, hostGameSession.StatusCode);
        var hostGameSessionId = GetString(hostGameSession.Body, "sessionId");
        var hostGameToken = GetString(hostGameSession.Body, "accessToken");
        var guestGameSession = adapter.Handle(AuthRequest(
            "POST", $"/rooms/{roomId}/game-session", guestId, guestToken));
        Assert.Equal(200, guestGameSession.StatusCode);

        var snapshot = endpoint.GetSnapshot(gameId, hostGameSessionId, hostGameToken);
        Assert.NotNull(snapshot);

        var ordinaryCreated = adapter.Handle(Request("POST", "/games"));
        var ordinaryGameId = GetString(ordinaryCreated.Body, "gameId");
        Assert.Equal(200, adapter.Handle(Request("POST", $"/games/{ordinaryGameId}/join")).StatusCode);
    }

    private static string GetSnapshotString(string body, string property)
    {
        using var document = JsonDocument.Parse(SnapshotJson(body));
        return document.RootElement.GetProperty(property).GetString()!;
    }

    private static string GetConfiguration(string body)
    {
        using var document = JsonDocument.Parse(body);
        return document.RootElement.GetProperty("configuration").GetRawText();
    }

    private static void AssertJsonEqual(string expected, string actual)
    {
        using var expectedDocument = JsonDocument.Parse(expected);
        using var actualDocument = JsonDocument.Parse(actual);
        Assert.True(JsonElement.DeepEquals(expectedDocument.RootElement, actualDocument.RootElement));
    }
}
