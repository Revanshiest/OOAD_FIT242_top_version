using System.Text.Json;
using System.Text.Json.Serialization;
using Moq;
using SpaceBattle.Server;

namespace SpaceBattle.Lib.Test;

public class RoomPrimitivesTests
{
    private static JsonElement EmptyConfiguration()
    {
        return JsonDocument.Parse("{}").RootElement.Clone();
    }

    private static RoomSnapshot Snapshot(params RoomParticipantInfo[] participants)
    {
        return new RoomSnapshot(
            "room-1",
            1,
            GameRoomStatus.Lobby,
            participants.FirstOrDefault()?.ParticipantId ?? "",
            participants,
            EmptyConfiguration(),
            null);
    }

    [Fact]
    public void ShortRoomIdGenerator_GeneratesConfiguredLengthFromUnambiguousAlphabet()
    {
        var generator = new ShortRoomIdGenerator();
        var ids = Enumerable.Range(0, 200).Select(_ => generator.NextId()).ToList();

        Assert.All(ids, id =>
        {
            Assert.Equal(ShortRoomIdGenerator.DefaultLength, id.Length);
            Assert.All(id, character => Assert.Contains(character, ShortRoomIdGenerator.Alphabet));
        });
        Assert.Equal(ids.Count, ids.Distinct(StringComparer.Ordinal).Count());

        Assert.Equal(8, new ShortRoomIdGenerator(8).NextId().Length);
        Assert.Throws<ArgumentOutOfRangeException>(() => new ShortRoomIdGenerator(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ShortRoomIdGenerator(-1));
    }

    [Fact]
    public void GameJoinPolicyRegistry_RestrictsOnlyRegisteredGames()
    {
        var registry = new GameJoinPolicyRegistry();

        Assert.True(registry.IsJoinAllowed("game-1"));
        registry.RestrictJoin("game-1");
        registry.RestrictJoin("game-1");

        Assert.False(registry.IsJoinAllowed("game-1"));
        Assert.True(registry.IsJoinAllowed("game-2"));
        Assert.Throws<ArgumentNullException>(() => registry.RestrictJoin(null!));
        Assert.Throws<ArgumentException>(() => registry.RestrictJoin(" "));
        Assert.Throws<ArgumentNullException>(() => registry.IsJoinAllowed(null!));
        Assert.Throws<ArgumentException>(() => registry.IsJoinAllowed(""));
    }

    [Fact]
    public void AllParticipantsConfirmedStartPolicy_RequiresNonEmptyAndAllConfirmed()
    {
        var policy = new AllParticipantsConfirmedStartPolicy();

        Assert.False(policy.CanStart(Snapshot()));
        Assert.False(policy.CanStart(Snapshot(new RoomParticipantInfo("p1", "Host", true, false))));
        Assert.True(policy.CanStart(Snapshot(new RoomParticipantInfo("p1", "Host", true, true))));
        Assert.False(policy.CanStart(Snapshot(
            new RoomParticipantInfo("p1", "Host", true, true),
            new RoomParticipantInfo("p2", null, false, false))));
        Assert.True(policy.CanStart(Snapshot(
            new RoomParticipantInfo("p1", "Host", true, true),
            new RoomParticipantInfo("p2", null, false, true))));
        Assert.Throws<ArgumentNullException>(() => policy.CanStart(null!));
    }

    [Fact]
    public void GameEndpointRoomLauncher_DelegatesGameCreationAndJoin()
    {
        var endpoint = new Mock<IGameEndpoint>();
        var created = new CreatedGame("game-1", 0);
        var snapshot = new GameSnapshot(0, new Dictionary<string, IReadOnlyDictionary<string, object?>>());
        var joined = new JoinedSession("session-1", "token-1", snapshot);
        endpoint.Setup(service => service.CreateGame()).Returns(created);
        endpoint.Setup(service => service.JoinGame("game-1")).Returns(joined);
        var launcher = new GameEndpointRoomLauncher(endpoint.Object);
        var configuration = JsonDocument.Parse("""{ "any": [1, true, "x"] }""").RootElement.Clone();

        Assert.Same(created, launcher.CreateGame(configuration));
        Assert.Same(joined, launcher.JoinGame("game-1"));
        endpoint.Verify(service => service.CreateGame(), Times.Once);
        endpoint.Verify(service => service.JoinGame("game-1"), Times.Once);
        Assert.Throws<ArgumentNullException>(() => new GameEndpointRoomLauncher(null!));
    }
}
