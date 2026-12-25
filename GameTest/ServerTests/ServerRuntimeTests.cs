using System.Text.Json;
using SpaceBattle.Server;

namespace SpaceBattle.Lib.Test;

public class ServerRuntimeTests
{
    private sealed class IncrementPosCommand(IUObject target, Action? reenqueue = null) : ICommand
    {
        public void Execute()
        {
            var pos = (Vector)target.getProperty("Pos");
            target.setProperty("Pos", pos + new Vector(1, 0));
            reenqueue?.Invoke();
        }
    }

    private sealed record Fixture(
        ServerRuntime Runtime,
        SessionService Sessions,
        EndpointService Endpoint,
        GameContext Game,
        PropertyBagObject Ship,
        string ShipId,
        JoinedSession Joined);

    private static Fixture CreateFixture(Action<GameContext, string>? onExecute = null)
    {
        var builder = new GameSnapshotBuilder(new HashSet<string> { "Pos" }, new DefaultSnapshotValueConverter());
        var sessions = new SessionService(builder, TimeSpan.FromMinutes(10), () => DateTimeOffset.UtcNow);
        var schemas = CommandSchemaRegistry.Build(typeof(MoveCommand).Assembly, new MetadataScanner(), new NamingConventions());
        var input = new BoundedMessageQueue(100, 90);
        var endpoint = new EndpointService(sessions, schemas, new CommandPayloadConverter(), input);
        var created = endpoint.CreateGame();
        var joined = endpoint.JoinGame(created.GameId);
        var game = sessions.FindGame(created.GameId)!;
        var ship = new PropertyBagObject();
        ship.setProperty("Pos", new Vector(0, 0));
        var shipId = game.AddObject(ship);
        sessions.CaptureGame(game);

        GameCommandExecutor? executor = null;
        executor = new GameCommandExecutor(schemas, (_, args) =>
            new IncrementPosCommand((IUObject)args[0]!, () => onExecute?.Invoke(game, shipId)));
        var router = new MessageRouter(input, sessions.FindGame, messagesPerPass: 64);
        var scheduler = new GameScheduler(sessions, executor, commandsPerGamePerPass: 1, _ => { });
        var runtime = new ServerRuntime(input, router, scheduler, endpoint, sessions);
        return new Fixture(runtime, sessions, endpoint, game, ship, shipId, joined);
    }

    private static MessageEnvelope Envelope(string gameId, string shipId, string messageId)
    {
        return new MessageEnvelope(
            messageId,
            gameId,
            "SpaceBattle_Lib_MoveCommand",
            JsonDocument.Parse($$"""{ "targetId": "{{shipId}}" }""").RootElement.Clone());
    }

    [Fact]
    public void Stop_DrainsQueuedWorkAndRejectsNewPosts()
    {
        var fixture = CreateFixture();
        fixture.Endpoint.PostMessage(
            fixture.Joined.SessionId,
            fixture.Joined.AccessToken,
            Envelope(fixture.Game.GameId, fixture.ShipId, "m1"));

        var result = fixture.Runtime.Stop(TimeSpan.FromSeconds(5));

        Assert.False(result.TimedOut);
        Assert.True(result.IsDrained);
        Assert.False(fixture.Runtime.IsAccepting);
        Assert.Equal(new Vector(1, 0), fixture.Ship.getProperty("Pos"));

        var ex = Assert.Throws<ServerEndpointException>(() => fixture.Endpoint.PostMessage(
            fixture.Joined.SessionId,
            fixture.Joined.AccessToken,
            Envelope(fixture.Game.GameId, fixture.ShipId, "m2")));
        Assert.Equal(ServerEndpointErrorKind.Overloaded, ex.Kind);
    }

    [Fact]
    public void Stop_TimesOutWhenWorkNeverDrains()
    {
        var fixture = CreateFixture((game, shipId) =>
            game.Enqueue(new CommandDescriptor(
                game.GameId,
                "session-1",
                Guid.NewGuid().ToString("D"),
                "SpaceBattle_Lib_MoveCommand",
                new Dictionary<string, object?> { ["targetId"] = shipId })));
        fixture.Endpoint.PostMessage(
            fixture.Joined.SessionId,
            fixture.Joined.AccessToken,
            Envelope(fixture.Game.GameId, fixture.ShipId, "m1"));

        var result = fixture.Runtime.Stop(TimeSpan.FromMilliseconds(120));

        Assert.True(result.TimedOut);
        Assert.True(fixture.Runtime.IsHardStopped);
    }

    [Fact]
    public void Stop_RejectsNegativeTimeout()
    {
        var fixture = CreateFixture();
        Assert.Throws<ArgumentOutOfRangeException>(() => fixture.Runtime.Stop(TimeSpan.FromSeconds(-1)));
    }

    [Fact]
    public void Runtime_RejectsNullDependencies()
    {
        var fixture = CreateFixture();
        Assert.Throws<ArgumentNullException>(() => new ServerRuntime(null!, null!, null!, null!, null!));
    }
}
