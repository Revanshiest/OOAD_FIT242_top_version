using SpaceBattle.Server;

namespace SpaceBattle.Lib.Test;

public class ServerHttpSchedulingTests
{
    private sealed record Fixture(
        ServerHttpAdapter Adapter,
        BoundedMessageQueue Queue,
        string GameId,
        string SessionId,
        string Token);

    private static Fixture CreateFixture()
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
        var service = new EndpointService(sessions, schemas, new CommandPayloadConverter(), queue);
        var adapter = new ServerHttpAdapter(service);
        var created = adapter.Handle(Request("POST", "/games"));
        var gameId = ExtractGameId(created.Body);
        var joined = adapter.Handle(Request("POST", $"/games/{gameId}/join"));
        var (sessionId, token) = ExtractSession(joined.Body);
        return new Fixture(adapter, queue, gameId, sessionId, token);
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

    private static HttpResponseData Post(Fixture fixture, string body)
    {
        return fixture.Adapter.Handle(Request(
            "POST",
            "/messages",
            body,
            ("X-Session-Id", fixture.SessionId),
            ("Authorization", $"Bearer {fixture.Token}")));
    }

    private static string ExtractGameId(string json)
    {
        using var document = System.Text.Json.JsonDocument.Parse(json);
        return document.RootElement.GetProperty("gameId").GetString()!;
    }

    private static (string SessionId, string Token) ExtractSession(string json)
    {
        using var document = System.Text.Json.JsonDocument.Parse(json);
        return (
            document.RootElement.GetProperty("sessionId").GetString()!,
            document.RootElement.GetProperty("accessToken").GetString()!);
    }

    [Fact]
    public void Handle_PostMessageWithScheduleQueuesDescriptorSchedule()
    {
        var fixture = CreateFixture();
        var body = $$"""
            {
              "messageId": "m1",
              "gameId": "{{fixture.GameId}}",
              "commandType": "SpaceBattle_Lib_MoveCommand",
              "args": { "targetId": "ship-1" },
              "schedule": { "delayTicks": 5, "everyTicks": 2, "repeatCount": 3 }
            }
            """;

        var response = Post(fixture, body);

        Assert.Equal(202, response.StatusCode);
        Assert.Equal(1, fixture.Queue.Count);
        Assert.True(fixture.Queue.TryDequeue(out var descriptor));
        Assert.Equal(new CommandSchedule(5, 2, 3), descriptor!.Schedule);
    }

    [Fact]
    public void Handle_PostMessageWithCancelMessageIdQueuesCancelIntent()
    {
        var fixture = CreateFixture();
        var body = $$"""
            {
              "messageId": "cancel-1",
              "gameId": "{{fixture.GameId}}",
              "cancelMessageId": "scheduled-1"
            }
            """;

        var response = Post(fixture, body);

        Assert.Equal(202, response.StatusCode);
        Assert.Equal(1, fixture.Queue.Count);
        Assert.True(fixture.Queue.TryDequeue(out var descriptor));
        Assert.Equal(CommandDescriptor.CancelScheduleCommandType, descriptor!.CommandType);
        Assert.Equal("cancel-1", descriptor.MessageId);
        Assert.Equal("scheduled-1", descriptor.Args["cancelMessageId"]);
    }

    [Fact]
    public void Handle_RejectsInvalidSchedulePayloadsWithBadRequest()
    {
        var fixture = CreateFixture();
        var bodies = new[]
        {
            """{ "messageId": "m1", "gameId": "G", "commandType": "SpaceBattle_Lib_MoveCommand", "args": { "targetId": "ship-1" }, "schedule": 42 }""",
            """{ "messageId": "m2", "gameId": "G", "commandType": "SpaceBattle_Lib_MoveCommand", "args": { "targetId": "ship-1" }, "schedule": "fast" }""",
            """{ "messageId": "m3", "gameId": "G", "commandType": "SpaceBattle_Lib_MoveCommand", "args": { "targetId": "ship-1" }, "schedule": { "delayTicks": "5" } }""",
            """{ "messageId": "m4", "gameId": "G", "commandType": "SpaceBattle_Lib_MoveCommand", "args": { "targetId": "ship-1" }, "schedule": { "delayTicks": 1.5 } }""",
            """{ "messageId": "m5", "gameId": "G", "commandType": "SpaceBattle_Lib_MoveCommand", "args": { "targetId": "ship-1" }, "schedule": { "delayTicks": 0 } }""",
            """{ "messageId": "m6", "gameId": "G", "commandType": "SpaceBattle_Lib_MoveCommand", "args": { "targetId": "ship-1" }, "schedule": { "delayTicks": 1, "repeatCount": 2 } }""",
            """{ "messageId": "m7", "gameId": "G", "commandType": "SpaceBattle_Lib_MoveCommand", "args": { "targetId": "ship-1" }, "schedule": { "delayTicks": 1, "repeatCount": "2" } }""",
            """{ "messageId": "m8", "gameId": "G", "commandType": "SpaceBattle_Lib_MoveCommand", "args": { "targetId": "ship-1" }, "schedule": { "everyTicks": 0 } }"""
        };

        foreach (var template in bodies)
        {
            var body = template.Replace("G", fixture.GameId);
            Assert.Equal(400, Post(fixture, body).StatusCode);
        }

        Assert.Equal(0, fixture.Queue.Count);
    }

    [Fact]
    public void Handle_RejectsMalformedCancelPayloadsWithBadRequest()
    {
        var fixture = CreateFixture();
        var bodies = new[]
        {
            $$"""{ "messageId": "both", "gameId": "{{fixture.GameId}}", "commandType": "SpaceBattle_Lib_MoveCommand", "args": { "targetId": "ship-1" }, "cancelMessageId": "m1" }""",
            $$"""{ "messageId": "none", "gameId": "{{fixture.GameId}}" }""",
            $$"""{ "messageId": "self", "gameId": "{{fixture.GameId}}", "cancelMessageId": "self" }""",
            $$"""{ "messageId": "with-args", "gameId": "{{fixture.GameId}}", "cancelMessageId": "m1", "args": { "targetId": "ship-1" } }""",
            $$"""{ "messageId": "with-schedule", "gameId": "{{fixture.GameId}}", "cancelMessageId": "m1", "schedule": { "delayTicks": 1 } }""",
            $$"""{ "messageId": "number-cancel", "gameId": "{{fixture.GameId}}", "cancelMessageId": 5 }""",
            $$"""{ "messageId": "blank-cancel", "gameId": "{{fixture.GameId}}", "cancelMessageId": " " }""",
            $$"""{ "messageId": "missing-args", "gameId": "{{fixture.GameId}}", "commandType": "SpaceBattle_Lib_MoveCommand" }"""
        };

        foreach (var body in bodies)
        {
            Assert.Equal(400, Post(fixture, body).StatusCode);
        }

        Assert.Equal(0, fixture.Queue.Count);
    }
}
