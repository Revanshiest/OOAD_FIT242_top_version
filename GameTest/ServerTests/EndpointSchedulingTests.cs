using System.Text.Json;
using SpaceBattle.Server;

namespace SpaceBattle.Lib.Test;

public class EndpointSchedulingTests
{
    private sealed record Fixture(
        EndpointService Service,
        BoundedMessageQueue Queue,
        JoinedSession Joined,
        GameContext Game);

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
        var created = service.CreateGame();
        var joined = service.JoinGame(created.GameId);
        var game = sessions.FindGame(created.GameId)!;
        return new Fixture(service, queue, joined, game);
    }

    private static JsonElement Args()
    {
        return JsonDocument.Parse("""{ "targetId": "ship-1" }""").RootElement.Clone();
    }

    private static MessageEnvelope CommandEnvelope(string gameId, string messageId, CommandSchedule? schedule = null)
    {
        return new MessageEnvelope(messageId, gameId, "SpaceBattle_Lib_MoveCommand", Args(), schedule);
    }

    private static MessageEnvelope CancelEnvelope(string gameId, string messageId, string cancelMessageId)
    {
        return new MessageEnvelope(messageId, gameId, null, null, null, cancelMessageId);
    }

    private static void AssertBadRequest(Fixture fixture, MessageEnvelope envelope)
    {
        var exception = Assert.Throws<ServerEndpointException>(() =>
            fixture.Service.PostMessage(fixture.Joined.SessionId, fixture.Joined.AccessToken, envelope));
        Assert.Equal(ServerEndpointErrorKind.BadRequest, exception.Kind);
    }

    [Fact]
    public void PostMessage_WithValidScheduleQueuesDescriptorMetadata()
    {
        var fixture = CreateFixture();
        var schedule = new CommandSchedule(DelayTicks: 5, EveryTicks: 2, RepeatCount: 3);

        var result = fixture.Service.PostMessage(
            fixture.Joined.SessionId,
            fixture.Joined.AccessToken,
            CommandEnvelope(fixture.Game.GameId, "m1", schedule));

        Assert.False(result.Duplicated);
        Assert.Equal(1, fixture.Queue.Count);
        Assert.True(fixture.Queue.TryDequeue(out var descriptor));
        Assert.Equal(schedule, descriptor!.Schedule);
        Assert.Equal("SpaceBattle_Lib_MoveCommand", descriptor.CommandType);
        Assert.Equal("ship-1", descriptor.Args["targetId"]);
    }

    [Fact]
    public void PostMessage_RejectsInvalidScheduleCombinationsBeforeQueueing()
    {
        var fixture = CreateFixture();
        var invalidSchedules = new[]
        {
            new CommandSchedule(DelayTicks: 0),
            new CommandSchedule(DelayTicks: -1),
            new CommandSchedule(EveryTicks: 0),
            new CommandSchedule(EveryTicks: -2),
            new CommandSchedule(EveryTicks: 1, RepeatCount: 0),
            new CommandSchedule(EveryTicks: 1, RepeatCount: -1),
            new CommandSchedule(DelayTicks: 1, RepeatCount: 2)
        };

        for (var index = 0; index < invalidSchedules.Length; index++)
        {
            AssertBadRequest(fixture, CommandEnvelope(fixture.Game.GameId, $"m{index}", invalidSchedules[index]));
        }

        Assert.Equal(0, fixture.Queue.Count);
    }

    [Fact]
    public void PostMessage_ValidCancelIntentIsQueuedWithCancelTarget()
    {
        var fixture = CreateFixture();

        var result = fixture.Service.PostMessage(
            fixture.Joined.SessionId,
            fixture.Joined.AccessToken,
            CancelEnvelope(fixture.Game.GameId, "cancel-1", "scheduled-1"));

        Assert.False(result.Duplicated);
        Assert.Equal("cancel-1", result.MessageId);
        Assert.Equal(1, fixture.Queue.Count);
        Assert.True(fixture.Queue.TryDequeue(out var descriptor));
        Assert.Equal(CommandDescriptor.CancelScheduleCommandType, descriptor!.CommandType);
        Assert.Equal(fixture.Game.GameId, descriptor.GameId);
        Assert.Equal(fixture.Joined.SessionId, descriptor.SessionId);
        Assert.Equal("cancel-1", descriptor.MessageId);
        Assert.Equal("scheduled-1", descriptor.Args["cancelMessageId"]);
        Assert.Null(descriptor.Schedule);
    }

    [Fact]
    public void PostMessage_CancelIsDeduplicatedByItsOwnMessageId()
    {
        var fixture = CreateFixture();
        var envelope = CancelEnvelope(fixture.Game.GameId, "cancel-1", "scheduled-1");

        var first = fixture.Service.PostMessage(fixture.Joined.SessionId, fixture.Joined.AccessToken, envelope);
        var duplicate = fixture.Service.PostMessage(fixture.Joined.SessionId, fixture.Joined.AccessToken, envelope);

        Assert.False(first.Duplicated);
        Assert.True(duplicate.Duplicated);
        Assert.Equal(1, fixture.Queue.Count);
    }

    [Fact]
    public void PostMessage_RejectsMalformedCancelEnvelopesBeforeQueueing()
    {
        var fixture = CreateFixture();
        var gameId = fixture.Game.GameId;
        var malformed = new[]
        {
            new MessageEnvelope("both", gameId, "SpaceBattle_Lib_MoveCommand", Args(), null, "scheduled-1"),
            new MessageEnvelope("neither", gameId, null, null, null, null),
            new MessageEnvelope("self", gameId, null, null, null, "self"),
            new MessageEnvelope("cancel-with-schedule", gameId, null, null, new CommandSchedule(DelayTicks: 1), "scheduled-1"),
            new MessageEnvelope("cancel-with-args", gameId, null, Args(), null, "scheduled-1"),
            new MessageEnvelope("blank-cancel", gameId, null, null, null, " "),
            new MessageEnvelope("blank-command", gameId, " ", Args()),
            new MessageEnvelope("missing-args", gameId, "SpaceBattle_Lib_MoveCommand", null)
        };

        foreach (var envelope in malformed)
        {
            AssertBadRequest(fixture, envelope);
        }

        Assert.Equal(0, fixture.Queue.Count);
    }

    [Fact]
    public void PostMessage_CancelRequiresValidSessionToken()
    {
        var fixture = CreateFixture();

        var exception = Assert.Throws<ServerEndpointException>(() =>
            fixture.Service.PostMessage(
                fixture.Joined.SessionId,
                "wrong-token",
                CancelEnvelope(fixture.Game.GameId, "cancel-1", "scheduled-1")));

        Assert.Equal(ServerEndpointErrorKind.Unauthorized, exception.Kind);
        Assert.Equal(0, fixture.Queue.Count);
    }
}
