using System.Text.Json;

namespace SpaceBattle.Server;

public enum GameRoomStatus
{
    Lobby,
    InProgress
}

public enum RoomPollKind
{
    NotModified,
    Snapshot
}

public sealed record RoomParticipantInfo(
    string ParticipantId,
    string? Name,
    bool IsHost,
    bool Confirmed);

public sealed record RoomSnapshot(
    string RoomId,
    long Version,
    GameRoomStatus Status,
    string HostParticipantId,
    IReadOnlyList<RoomParticipantInfo> Participants,
    JsonElement Configuration,
    string? GameId);

public sealed record CreatedRoom(
    string RoomId,
    string ParticipantId,
    string ParticipantToken,
    RoomSnapshot Snapshot);

public sealed record JoinedRoom(
    string ParticipantId,
    string ParticipantToken,
    RoomSnapshot Snapshot);

public sealed record RoomPollResult(
    RoomPollKind Kind,
    RoomSnapshot Snapshot);

/// <summary>
/// Transport-neutral room control plane. Room configuration is an opaque
/// JSON document; validation and admission rules are injected policies.
/// </summary>
public interface IRoomEndpoint
{
    CreatedRoom CreateRoom(JsonElement? configuration);

    JoinedRoom JoinRoom(string roomId, string? name);

    RoomPollResult GetRoom(string roomId, string participantId, string participantToken, long after);

    RoomSnapshot UpdateConfiguration(
        string roomId,
        string participantId,
        string participantToken,
        JsonElement configuration);

    RoomSnapshot ConfirmParticipant(string roomId, string participantId, string participantToken);

    RoomSnapshot StartRoom(string roomId, string participantId, string participantToken);

    JoinedSession CreateGameSession(string roomId, string participantId, string participantToken);

    void LeaveRoom(string roomId, string participantId, string participantToken);
}

public interface IRoomGameLauncher
{
    CreatedGame CreateGame(JsonElement configuration);

    JoinedSession JoinGame(string gameId);
}

public interface IRoomIdGenerator
{
    string NextId();
}

public interface IRoomConfigurationValidator
{
    void Validate(JsonElement configuration);
}

public interface IRoomJoinPolicy
{
    bool CanJoin(RoomSnapshot room);
}

public interface IRoomStartPolicy
{
    bool CanStart(RoomSnapshot room);
}

public interface IGameJoinPolicy
{
    bool IsJoinAllowed(string gameId);
}

public interface IGameJoinPolicyRegistry : IGameJoinPolicy
{
    void RestrictJoin(string gameId);
}
