using SpaceBattle.Server;

namespace SpaceBattle.Lib.Test;

public class ServerHttpAdapterTests
{
    private static ServerHttpAdapter CreateAdapter(out BoundedMessageQueue queue, int capacity = 10, RateLimiter? rateLimiter = null, int rateLimit = 0)
    {
        var builder = new GameSnapshotBuilder(
            new HashSet<string> { "Pos" },
            new DefaultSnapshotValueConverter());
        var sessions = new SessionService(builder, TimeSpan.FromMinutes(1), () => DateTimeOffset.UtcNow);
        var schemas = CommandSchemaRegistry.Build(
            typeof(MoveCommand).Assembly,
            new MetadataScanner(),
            new NamingConventions());
        queue = new BoundedMessageQueue(capacity, Math.Max(0, capacity - 1));
        var service = new EndpointService(sessions, schemas, new CommandPayloadConverter(), queue, rateLimiter, rateLimit, TimeSpan.FromMinutes(1));
        return new ServerHttpAdapter(service);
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

    [Fact]
    public void Handle_CreateJoinPostAndGetState()
    {
        var adapter = CreateAdapter(out var queue);

        var created = adapter.Handle(Request("POST", "/games"));
        Assert.Equal(201, created.StatusCode);
        var gameId = ExtractGameId(created.Body);

        var joined = adapter.Handle(Request("POST", $"/games/{gameId}/join"));
        Assert.Equal(200, joined.StatusCode);
        var (sessionId, token) = ExtractSession(joined.Body);

        var posted = adapter.Handle(Request(
            "POST",
            "/messages",
            $$"""
            { "messageId": "m1", "gameId": "{{gameId}}", "commandType": "SpaceBattle_Lib_MoveCommand", "args": { "targetId": "ship-1" } }
            """,
            ("X-Session-Id", sessionId),
            ("Authorization", $"Bearer {token}")));
        Assert.Equal(202, posted.StatusCode);
        Assert.Equal(1, queue.Count);

        var state = adapter.Handle(Request(
            "GET",
            $"/games/{gameId}/state?after=0",
            "",
            ("X-Session-Id", sessionId),
            ("Authorization", $"Bearer {token}")));
        Assert.Equal(200, state.StatusCode);
        Assert.Contains("\"currentVersion\"", state.Body);

        var notModified = adapter.Handle(Request(
            "GET",
            $"/games/{gameId}/state?after={ExtractVersion(state.Body)}",
            "",
            ("X-Session-Id", sessionId),
            ("Authorization", $"Bearer {token}")));
        Assert.Equal(304, notModified.StatusCode);
    }

    [Fact]
    public void Handle_ReturnsErrorsForUnknownRouteMalformedJsonAndMissingHeaders()
    {
        var adapter = CreateAdapter(out _);

        Assert.Equal(404, adapter.Handle(Request("GET", "/unknown")).StatusCode);
        Assert.Equal(400, adapter.Handle(Request(
            "POST",
            "/messages",
            "{",
            ("X-Session-Id", "session"),
            ("Authorization", "Bearer token"))).StatusCode);

        var created = adapter.Handle(Request("POST", "/games"));
        var gameId = ExtractGameId(created.Body);
        var missingHeaders = adapter.Handle(Request(
            "POST",
            "/messages",
            $$"""{ "messageId": "m1", "gameId": "{{gameId}}", "commandType": "SpaceBattle_Lib_MoveCommand", "args": { "targetId": "ship-1" } }"""));
        Assert.Equal(401, missingHeaders.StatusCode);
    }

    [Fact]
    public void Handle_Returns404ForWrongMethodRoutes()
    {
        var adapter = CreateAdapter(out _);

        Assert.Equal(404, adapter.Handle(Request("GET", "/games")).StatusCode);
        Assert.Equal(404, adapter.Handle(Request("GET", "/messages")).StatusCode);
        Assert.Equal(404, adapter.Handle(Request("POST", "/games/game-1/state")).StatusCode);
        Assert.Equal(404, adapter.Handle(Request("POST", "/games/game-1/unknown")).StatusCode);
    }

    [Fact]
    public void Handle_ReturnsBadRequestForInvalidAfterRootArgsAndRequiredFields()
    {
        var adapter = CreateAdapter(out _);
        var created = adapter.Handle(Request("POST", "/games"));
        var gameId = ExtractGameId(created.Body);
        var joined = adapter.Handle(Request("POST", $"/games/{gameId}/join"));
        var (sessionId, token) = ExtractSession(joined.Body);

        Assert.Equal(400, adapter.Handle(Request(
            "GET",
            $"/games/{gameId}/state?after=abc",
            "",
            ("X-Session-Id", sessionId),
            ("Authorization", $"Bearer {token}"))).StatusCode);
        Assert.Equal(400, adapter.Handle(Request(
            "POST",
            "/messages",
            "[]",
            ("X-Session-Id", sessionId),
            ("Authorization", $"Bearer {token}"))).StatusCode);
        Assert.Equal(400, adapter.Handle(Request(
            "POST",
            "/messages",
            $$"""{ "messageId": "m1", "gameId": "{{gameId}}", "commandType": "SpaceBattle_Lib_MoveCommand" }""",
            ("X-Session-Id", sessionId),
            ("Authorization", $"Bearer {token}"))).StatusCode);
        Assert.Equal(400, adapter.Handle(Request(
            "POST",
            "/messages",
            $$"""{ "gameId": "{{gameId}}", "commandType": "SpaceBattle_Lib_MoveCommand", "args": { "targetId": "ship-1" } }""",
            ("X-Session-Id", sessionId),
            ("Authorization", $"Bearer {token}"))).StatusCode);
        Assert.Equal(401, adapter.Handle(Request(
            "POST",
            "/messages",
            $$"""{ "messageId": "m1", "gameId": "{{gameId}}", "commandType": "SpaceBattle_Lib_MoveCommand", "args": { "targetId": "ship-1" } }""",
            ("X-Session-Id", sessionId),
            ("Authorization", "Bearer "))).StatusCode);
        Assert.Equal(404, adapter.Handle(Request("GET", "/unknown?flag")).StatusCode);
        Assert.Equal(404, adapter.Handle(Request("POST", "/games/missing/join")).StatusCode);
    }

    [Fact]
    public void Handle_ReturnsServiceUnavailableWhenQueueIsFull()
    {
        var adapter = CreateAdapter(out _, capacity: 1);
        var created = adapter.Handle(Request("POST", "/games"));
        var gameId = ExtractGameId(created.Body);
        var joined = adapter.Handle(Request("POST", $"/games/{gameId}/join"));
        var (sessionId, token) = ExtractSession(joined.Body);

        HttpRequestData Post(string messageId) => Request(
            "POST",
            "/messages",
            $$"""{ "messageId": "{{messageId}}", "gameId": "{{gameId}}", "commandType": "SpaceBattle_Lib_MoveCommand", "args": { "targetId": "ship-1" } }""",
            ("X-Session-Id", sessionId),
            ("Authorization", $"Bearer {token}"));

        Assert.Equal(202, adapter.Handle(Post("m1")).StatusCode);
        Assert.Equal(503, adapter.Handle(Post("m2")).StatusCode);
    }

    [Fact]
    public void Handle_RethrowsUnhandledExceptions()
    {
        var adapter = CreateAdapter(out _);
        var request = new HttpRequestData(
            "GET",
            null!,
            new Dictionary<string, string>(),
            "");

        Assert.Throws<NullReferenceException>(() => adapter.Handle(request));
    }

    [Fact]
    public void Handle_RejectsOversizedRequestBodyBeforeParsing()
    {
        var builder = new GameSnapshotBuilder(new HashSet<string> { "Pos" }, new DefaultSnapshotValueConverter());
        var sessions = new SessionService(builder, TimeSpan.FromMinutes(1), () => DateTimeOffset.UtcNow);
        var schemas = CommandSchemaRegistry.Build(typeof(MoveCommand).Assembly, new MetadataScanner(), new NamingConventions());
        var service = new EndpointService(sessions, schemas, new CommandPayloadConverter(), new BoundedMessageQueue(10, 9));
        var adapter = new ServerHttpAdapter(service, maxMessageBytes: 16);

        var response = adapter.Handle(Request("POST", "/messages", new string('a', 17)));

        Assert.Equal(413, response.StatusCode);
        Assert.Throws<ArgumentOutOfRangeException>(() => new ServerHttpAdapter(service, maxMessageBytes: 0));
    }

    [Fact]
    public void Handle_ReturnsTooManyRequestsWhenRateLimited()
    {
        var adapter = CreateAdapter(out _, rateLimiter: new RateLimiter(() => DateTimeOffset.UtcNow), rateLimit: 1);
        var created = adapter.Handle(Request("POST", "/games"));
        var gameId = ExtractGameId(created.Body);
        var joined = adapter.Handle(Request("POST", $"/games/{gameId}/join"));
        var (sessionId, token) = ExtractSession(joined.Body);

        HttpRequestData Post(string messageId) => Request(
            "POST",
            "/messages",
            $$"""{ "messageId": "{{messageId}}", "gameId": "{{gameId}}", "commandType": "SpaceBattle_Lib_MoveCommand", "args": { "targetId": "ship-1" } }""",
            ("X-Session-Id", sessionId),
            ("Authorization", $"Bearer {token}"));

        Assert.Equal(202, adapter.Handle(Post("m1")).StatusCode);
        Assert.Equal(429, adapter.Handle(Post("m2")).StatusCode);
    }

    private static long ExtractVersion(string json)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("currentVersion").GetInt64();
    }

    private static string ExtractGameId(string json)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("gameId").GetString()!;
    }

    private static (string SessionId, string Token) ExtractSession(string json)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        return (
            doc.RootElement.GetProperty("sessionId").GetString()!,
            doc.RootElement.GetProperty("accessToken").GetString()!);
    }
}
