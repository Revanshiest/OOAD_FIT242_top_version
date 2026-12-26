using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SpaceBattle.Server;

internal sealed class RoomParticipantState
{
    public required string ParticipantId { get; init; }

    public string? Name { get; init; }

    public required string Token { get; init; }

    public bool Confirmed { get; set; }
}

internal sealed class RoomState
{
    public required string RoomId { get; init; }

    public long Version { get; set; }

    public GameRoomStatus Status { get; set; } = GameRoomStatus.Lobby;

    public required string HostParticipantId { get; set; }

    public List<RoomParticipantState> Participants { get; } = [];

    public required JsonElement Configuration { get; set; }

    public string? GameId { get; set; }

    public DateTimeOffset LastActivityAt { get; set; }
}

/// <summary>
/// Thread-safe control-plane registry of game rooms. Room configuration is
/// treated as opaque data; all admission/start/validation behavior is
/// injected through policies so nothing game-specific is hardcoded here.
/// </summary>
public sealed class RoomService : IRoomEndpoint
{
    private const int MaxRoomIdAttempts = 128;

    private readonly object _gate = new();
    private readonly Dictionary<string, RoomState> _rooms = new(StringComparer.Ordinal);
    private readonly IRoomGameLauncher _gameLauncher;
    private readonly IRoomIdGenerator _roomIdGenerator;
    private readonly IReadOnlyList<IRoomConfigurationValidator> _configurationValidators;
    private readonly IRoomJoinPolicy? _joinPolicy;
    private readonly IRoomStartPolicy _startPolicy;
    private readonly IGameJoinPolicyRegistry _joinPolicyRegistry;
    private readonly Func<DateTimeOffset> _clock;
    private readonly TimeSpan _idleTimeout;

    public RoomService(
        IRoomGameLauncher gameLauncher,
        IRoomIdGenerator? roomIdGenerator = null,
        IEnumerable<IRoomConfigurationValidator>? configurationValidators = null,
        IRoomJoinPolicy? joinPolicy = null,
        IRoomStartPolicy? startPolicy = null,
        IGameJoinPolicyRegistry? joinPolicyRegistry = null,
        Func<DateTimeOffset>? clock = null,
        TimeSpan? idleTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(gameLauncher);
        var timeout = idleTimeout ?? TimeSpan.FromMinutes(30);
        if (timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(idleTimeout));
        }

        _gameLauncher = gameLauncher;
        _roomIdGenerator = roomIdGenerator ?? new ShortRoomIdGenerator();
        _configurationValidators = configurationValidators?.ToList() ?? [];
        _joinPolicy = joinPolicy;
        _startPolicy = startPolicy ?? new AllParticipantsConfirmedStartPolicy();
        _joinPolicyRegistry = joinPolicyRegistry ?? new GameJoinPolicyRegistry();
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _idleTimeout = timeout;
    }

    public CreatedRoom CreateRoom(JsonElement? configuration)
    {
        var effectiveConfiguration = configuration.HasValue
            ? configuration.Value.Clone()
            : EmptyConfiguration();
        ValidateConfiguration(effectiveConfiguration);

        lock (_gate)
        {
            var roomId = GenerateUniqueRoomId();
            var participantId = Guid.NewGuid().ToString("D");
            var token = CreateToken();
            var participant = new RoomParticipantState
            {
                ParticipantId = participantId,
                Name = null,
                Token = token,
                Confirmed = false
            };
            var room = new RoomState
            {
                RoomId = roomId,
                Version = 1,
                Status = GameRoomStatus.Lobby,
                HostParticipantId = participantId,
                Configuration = effectiveConfiguration,
                LastActivityAt = _clock()
            };
            room.Participants.Add(participant);
            _rooms.Add(roomId, room);
            return new CreatedRoom(roomId, participantId, token, BuildSnapshot(room));
        }
    }

    public JoinedRoom JoinRoom(string roomId, string? name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(roomId);
        lock (_gate)
        {
            var room = RequireRoom(roomId);
            if (room.Status != GameRoomStatus.Lobby)
            {
                throw new ServerEndpointException(
                    ServerEndpointErrorKind.Conflict,
                    "Room is not accepting participants.");
            }

            if (_joinPolicy is not null && !_joinPolicy.CanJoin(BuildSnapshot(room)))
            {
                throw new ServerEndpointException(
                    ServerEndpointErrorKind.Conflict,
                    "Room admission policy rejected the participant.");
            }

            var participantId = Guid.NewGuid().ToString("D");
            var token = CreateToken();
            room.Participants.Add(new RoomParticipantState
            {
                ParticipantId = participantId,
                Name = name,
                Token = token,
                Confirmed = false
            });
            room.Version++;
            Touch(room);
            return new JoinedRoom(participantId, token, BuildSnapshot(room));
        }
    }

    public RoomPollResult GetRoom(string roomId, string participantId, string participantToken, long after)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(roomId);
        ArgumentException.ThrowIfNullOrWhiteSpace(participantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(participantToken);

        lock (_gate)
        {
            var room = RequireRoom(roomId);
            Authenticate(room, participantId, participantToken);
            if (after < 0)
            {
                throw new ServerEndpointException(
                    ServerEndpointErrorKind.BadRequest,
                    "Query parameter 'after' must be a non-negative version.");
            }

            if (after > room.Version)
            {
                throw new ServerEndpointException(
                    ServerEndpointErrorKind.BadRequest,
                    "Query parameter 'after' is ahead of the room version.");
            }

            var kind = after == room.Version ? RoomPollKind.NotModified : RoomPollKind.Snapshot;
            Touch(room);
            return new RoomPollResult(kind, BuildSnapshot(room));
        }
    }

    public RoomSnapshot UpdateConfiguration(
        string roomId,
        string participantId,
        string participantToken,
        JsonElement configuration)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(roomId);
        ArgumentException.ThrowIfNullOrWhiteSpace(participantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(participantToken);
        var effectiveConfiguration = configuration.Clone();
        ValidateConfiguration(effectiveConfiguration);

        lock (_gate)
        {
            var room = RequireRoom(roomId);
            var participant = Authenticate(room, participantId, participantToken);
            EnsureLobby(room);
            EnsureHost(room, participant);
            if (JsonElement.DeepEquals(room.Configuration, effectiveConfiguration))
            {
                return BuildSnapshot(room);
            }

            room.Configuration = effectiveConfiguration;
            room.Version++;
            Touch(room);
            return BuildSnapshot(room);
        }
    }

    public RoomSnapshot ConfirmParticipant(string roomId, string participantId, string participantToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(roomId);
        ArgumentException.ThrowIfNullOrWhiteSpace(participantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(participantToken);

        lock (_gate)
        {
            var room = RequireRoom(roomId);
            var participant = Authenticate(room, participantId, participantToken);
            EnsureLobby(room);
            if (participant.Confirmed)
            {
                return BuildSnapshot(room);
            }

            participant.Confirmed = true;
            room.Version++;
            Touch(room);
            return BuildSnapshot(room);
        }
    }

    public RoomSnapshot StartRoom(string roomId, string participantId, string participantToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(roomId);
        ArgumentException.ThrowIfNullOrWhiteSpace(participantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(participantToken);

        lock (_gate)
        {
            var room = RequireRoom(roomId);
            var participant = Authenticate(room, participantId, participantToken);
            EnsureLobby(room);
            EnsureHost(room, participant);
            if (!_startPolicy.CanStart(BuildSnapshot(room)))
            {
                throw new ServerEndpointException(
                    ServerEndpointErrorKind.Conflict,
                    "Room start requirements are not met.");
            }

            var created = _gameLauncher.CreateGame(room.Configuration.Clone());
            _joinPolicyRegistry.RestrictJoin(created.GameId);
            room.GameId = created.GameId;
            room.Status = GameRoomStatus.InProgress;
            room.Version++;
            Touch(room);
            return BuildSnapshot(room);
        }
    }

    public JoinedSession CreateGameSession(string roomId, string participantId, string participantToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(roomId);
        ArgumentException.ThrowIfNullOrWhiteSpace(participantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(participantToken);

        lock (_gate)
        {
            var room = RequireRoom(roomId);
            var participant = Authenticate(room, participantId, participantToken);
            if (room.Status != GameRoomStatus.InProgress)
            {
                throw new ServerEndpointException(
                    ServerEndpointErrorKind.Conflict,
                    "The room game has not started.");
            }

            if (!participant.Confirmed)
            {
                throw new ServerEndpointException(
                    ServerEndpointErrorKind.Forbidden,
                    "Only confirmed room participants may enter the game.");
            }

            Touch(room);
            return _gameLauncher.JoinGame(room.GameId!);
        }
    }

    public void LeaveRoom(string roomId, string participantId, string participantToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(roomId);
        ArgumentException.ThrowIfNullOrWhiteSpace(participantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(participantToken);

        lock (_gate)
        {
            var room = RequireRoom(roomId);
            var participant = Authenticate(room, participantId, participantToken);
            EnsureLobby(room);
            room.Participants.Remove(participant);
            if (room.Participants.Count == 0)
            {
                _rooms.Remove(room.RoomId);
                return;
            }

            if (string.Equals(participant.ParticipantId, room.HostParticipantId, StringComparison.Ordinal))
            {
                room.HostParticipantId = room.Participants[0].ParticipantId;
            }

            room.Version++;
            Touch(room);
        }
    }

    public int PruneExpired()
    {
        lock (_gate)
        {
            var now = _clock();
            var expired = _rooms.Values
                .Where(room => now - room.LastActivityAt > _idleTimeout)
                .Select(room => room.RoomId)
                .ToList();
            foreach (var roomId in expired)
            {
                _rooms.Remove(roomId);
            }

            return expired.Count;
        }
    }

    private static JsonElement EmptyConfiguration()
    {
        using var document = JsonDocument.Parse("{}");
        return document.RootElement.Clone();
    }

    private static string CreateToken()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToBase64String(bytes)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
    }

    private static bool FixedTimeEquals(string expected, string actual)
    {
        if (expected.Length != actual.Length)
        {
            return false;
        }

        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        var actualBytes = Encoding.UTF8.GetBytes(actual);
        return CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);
    }

    private static void EnsureLobby(RoomState room)
    {
        if (room.Status != GameRoomStatus.Lobby)
        {
            throw new ServerEndpointException(
                ServerEndpointErrorKind.Conflict,
                "The room is no longer in the lobby.");
        }
    }

    private static void EnsureHost(RoomState room, RoomParticipantState participant)
    {
        if (!string.Equals(participant.ParticipantId, room.HostParticipantId, StringComparison.Ordinal))
        {
            throw new ServerEndpointException(
                ServerEndpointErrorKind.Forbidden,
                "Only the room host may perform this operation.");
        }
    }

    private static RoomParticipantState Authenticate(RoomState room, string participantId, string participantToken)
    {
        var participant = room.Participants.FirstOrDefault(item =>
            string.Equals(item.ParticipantId, participantId, StringComparison.Ordinal));
        if (participant is null || !FixedTimeEquals(participant.Token, participantToken))
        {
            throw new ServerEndpointException(
                ServerEndpointErrorKind.Unauthorized,
                "Unknown participant or invalid token.");
        }

        return participant;
    }

    private RoomState RequireRoom(string roomId)
    {
        return _rooms.TryGetValue(roomId, out var room)
            ? room
            : throw new ServerEndpointException(
                ServerEndpointErrorKind.NotFound,
                $"Room '{roomId}' was not found.");
    }

    private string GenerateUniqueRoomId()
    {
        for (var attempt = 0; attempt < MaxRoomIdAttempts; attempt++)
        {
            var candidate = _roomIdGenerator.NextId();
            if (string.IsNullOrWhiteSpace(candidate))
            {
                throw new InvalidOperationException("Room id generator returned an empty id.");
            }

            if (!_rooms.ContainsKey(candidate))
            {
                return candidate;
            }
        }

        throw new InvalidOperationException("Could not generate a unique room id.");
    }

    private void ValidateConfiguration(JsonElement configuration)
    {
        if (configuration.ValueKind != JsonValueKind.Object)
        {
            throw new ServerEndpointException(
                ServerEndpointErrorKind.BadRequest,
                "Room configuration must be a JSON object.");
        }

        foreach (var validator in _configurationValidators)
        {
            validator.Validate(configuration);
        }
    }

    private RoomSnapshot BuildSnapshot(RoomState room)
    {
        return new RoomSnapshot(
            room.RoomId,
            room.Version,
            room.Status,
            room.HostParticipantId,
            room.Participants.Select(participant => new RoomParticipantInfo(
                participant.ParticipantId,
                participant.Name,
                string.Equals(participant.ParticipantId, room.HostParticipantId, StringComparison.Ordinal),
                participant.Confirmed)).ToList(),
            room.Configuration.Clone(),
            room.GameId);
    }

    private void Touch(RoomState room)
    {
        room.LastActivityAt = _clock();
    }
}
