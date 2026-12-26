using System.Text.Json;
using SpaceBattle.Server;

namespace SpaceBattle.Lib.Test;

public class RoomServiceTests
{
    private sealed class FakeLauncher : IRoomGameLauncher
    {
        public Func<JsonElement, CreatedGame> OnCreate { get; set; } =
            _ => new CreatedGame("room-game-1", 0);

        public Func<string, JoinedSession> OnJoin { get; set; } = gameId =>
            new JoinedSession(
                $"session-{gameId}",
                $"token-{gameId}",
                new GameSnapshot(0, new Dictionary<string, IReadOnlyDictionary<string, object?>>()));

        public List<string> CreatedConfigurations { get; } = [];

        public List<string> JoinedGameIds { get; } = [];

        public int CreateCalls { get; private set; }

        public CreatedGame CreateGame(JsonElement configuration)
        {
            CreateCalls++;
            CreatedConfigurations.Add(configuration.GetRawText());
            return OnCreate(configuration);
        }

        public JoinedSession JoinGame(string gameId)
        {
            JoinedGameIds.Add(gameId);
            return OnJoin(gameId);
        }
    }

    private sealed class SequenceRoomIdGenerator(IEnumerable<string> ids) : IRoomIdGenerator
    {
        private readonly Queue<string> _ids = new(ids);

        public string NextId() => _ids.Dequeue();
    }

    private sealed class CountingJoinPolicy(int maxParticipants) : IRoomJoinPolicy
    {
        public int Calls { get; private set; }

        public bool CanJoin(RoomSnapshot room)
        {
            Calls++;
            return room.Participants.Count < maxParticipants;
        }
    }

    private sealed class FixedStartPolicy(bool result) : IRoomStartPolicy
    {
        public int Calls { get; private set; }

        public bool CanStart(RoomSnapshot room)
        {
            Calls++;
            return result;
        }
    }

    private sealed class RecordingValidator(Action<JsonElement> validate) : IRoomConfigurationValidator
    {
        public int Calls { get; private set; }

        public void Validate(JsonElement configuration)
        {
            Calls++;
            validate(configuration);
        }
    }

    private static JsonElement Config(string json)
    {
        return JsonDocument.Parse(json).RootElement.Clone();
    }

    private static RoomService CreateService(
        FakeLauncher? launcher = null,
        IRoomIdGenerator? ids = null,
        IEnumerable<IRoomConfigurationValidator>? validators = null,
        IRoomJoinPolicy? joinPolicy = null,
        IRoomStartPolicy? startPolicy = null,
        IGameJoinPolicyRegistry? joinRegistry = null,
        Func<DateTimeOffset>? clock = null,
        TimeSpan? idleTimeout = null)
    {
        return new RoomService(
            launcher ?? new FakeLauncher(),
            roomIdGenerator: ids,
            configurationValidators: validators,
            joinPolicy: joinPolicy,
            startPolicy: startPolicy,
            joinPolicyRegistry: joinRegistry,
            clock: clock,
            idleTimeout: idleTimeout);
    }

    [Fact]
    public void CreateRoom_ReturnsHostCredentialsAndOpaqueConfiguration()
    {
        var service = CreateService();
        var configuration = Config("""{ "x": 1, "nested": { "flag": true } }""");

        var created = service.CreateRoom(configuration);

        Assert.Equal(ShortRoomIdGenerator.DefaultLength, created.RoomId.Length);
        Assert.NotEmpty(created.ParticipantId);
        Assert.NotEmpty(created.ParticipantToken);
        Assert.Equal(created.RoomId, created.Snapshot.RoomId);
        Assert.Equal(1, created.Snapshot.Version);
        Assert.Equal(GameRoomStatus.Lobby, created.Snapshot.Status);
        Assert.Equal(created.ParticipantId, created.Snapshot.HostParticipantId);
        Assert.Null(created.Snapshot.GameId);
        Assert.Equal(JsonValueKind.Object, created.Snapshot.Configuration.ValueKind);
        Assert.Equal(configuration.GetRawText(), created.Snapshot.Configuration.GetRawText());
        var participant = Assert.Single(created.Snapshot.Participants);
        Assert.Equal(created.ParticipantId, participant.ParticipantId);
        Assert.Null(participant.Name);
        Assert.True(participant.IsHost);
        Assert.False(participant.Confirmed);
        var snapshotJson = JsonSerializer.Serialize(created.Snapshot);
        Assert.DoesNotContain(created.ParticipantToken, snapshotJson, StringComparison.Ordinal);
        Assert.DoesNotContain("participantToken", snapshotJson, StringComparison.OrdinalIgnoreCase);

        var empty = service.CreateRoom(null);
        Assert.Equal(JsonValueKind.Object, empty.Snapshot.Configuration.ValueKind);
        Assert.Empty(empty.Snapshot.Configuration.EnumerateObject());
    }

    [Fact]
    public void CreateRoom_RejectsNonObjectConfigurationAndRunsValidators()
    {
        var service = CreateService();
        foreach (var json in new[] { "[]", "\"text\"", "1", "true" })
        {
            var exception = Assert.Throws<ServerEndpointException>(() => service.CreateRoom(Config(json)));
            Assert.Equal(ServerEndpointErrorKind.BadRequest, exception.Kind);
        }

        var validator = new RecordingValidator(configuration =>
        {
            if (!configuration.TryGetProperty("required", out _))
            {
                throw new ServerEndpointException(ServerEndpointErrorKind.BadRequest, "required is missing");
            }
        });
        var validated = CreateService(validators: [validator]);

        var rejected = Assert.Throws<ServerEndpointException>(() =>
            validated.CreateRoom(Config("""{ "other": true }""")));
        Assert.Equal(ServerEndpointErrorKind.BadRequest, rejected.Kind);
        Assert.Equal(1, validator.Calls);

        var accepted = validated.CreateRoom(Config("""{ "required": { "anything": [1, 2] } }"""));
        Assert.Equal(2, validator.Calls);
        Assert.True(JsonElement.DeepEquals(
            Config("""{"required":{"anything":[1,2]}}"""),
            accepted.Snapshot.Configuration));
    }

    [Fact]
    public void CreateRoom_RetriesShortIdCollisionsAndRejectsInvalidGeneratedIds()
    {
        var collisionService = CreateService(ids: new SequenceRoomIdGenerator(["AAAAAA", "AAAAAA", "BBBBBB"]));
        var first = collisionService.CreateRoom(null);
        var second = collisionService.CreateRoom(null);
        Assert.Equal("AAAAAA", first.RoomId);
        Assert.Equal("BBBBBB", second.RoomId);

        var exhausted = CreateService(ids: new SequenceRoomIdGenerator(Enumerable.Repeat("AAAAAA", 256)));
        var collision = exhausted.CreateRoom(null);
        Assert.Equal("AAAAAA", collision.RoomId);
        var exhaustedException = Assert.Throws<InvalidOperationException>(() => exhausted.CreateRoom(null));
        Assert.Contains("generate", exhaustedException.Message, StringComparison.OrdinalIgnoreCase);

        var blank = CreateService(ids: new SequenceRoomIdGenerator([" "]));
        Assert.Throws<InvalidOperationException>(() => blank.CreateRoom(null));
    }

    [Fact]
    public void JoinRoom_AddsParticipantWithNameAndRejectsUnknownRoom()
    {
        var service = CreateService();
        var created = service.CreateRoom(null);

        var joined = service.JoinRoom(created.RoomId, "Bob");
        Assert.NotEqual(created.ParticipantId, joined.ParticipantId);
        Assert.NotEmpty(joined.ParticipantToken);
        Assert.Equal(2, joined.Snapshot.Version);
        Assert.Equal(2, joined.Snapshot.Participants.Count);
        Assert.Equal("Bob", joined.Snapshot.Participants[1].Name);
        Assert.False(joined.Snapshot.Participants[1].IsHost);
        Assert.False(joined.Snapshot.Participants[1].Confirmed);
        Assert.Equal(created.Snapshot.RoomId, joined.Snapshot.RoomId);

        var missing = Assert.Throws<ServerEndpointException>(() => service.JoinRoom("MISSING", null));
        Assert.Equal(ServerEndpointErrorKind.NotFound, missing.Kind);
    }

    [Fact]
    public void JoinRoom_UsesInjectedPolicyAtomically()
    {
        var policy = new CountingJoinPolicy(maxParticipants: 2);
        var service = CreateService(joinPolicy: policy);
        var created = service.CreateRoom(null);

        var conflicts = 0;
        var joined = 0;
        var tasks = Enumerable.Range(0, 2).Select(index => Task.Run(() =>
        {
            try
            {
                service.JoinRoom(created.RoomId, $"Guest-{index}");
                Interlocked.Increment(ref joined);
            }
            catch (ServerEndpointException exception) when (exception.Kind == ServerEndpointErrorKind.Conflict)
            {
                Interlocked.Increment(ref conflicts);
            }
        })).ToArray();
        Task.WaitAll(tasks);

        Assert.Equal(1, joined);
        Assert.Equal(1, conflicts);
        var snapshot = service.GetRoom(created.RoomId, created.ParticipantId, created.ParticipantToken, 0).Snapshot;
        Assert.Equal(2, snapshot.Participants.Count);
        Assert.Equal(2, snapshot.Version);
    }

    [Fact]
    public void GetRoom_SupportsVersionPollingAndValidatesCredentialsAndCursors()
    {
        var service = CreateService(ids: new SequenceRoomIdGenerator(["ROOM01"]));
        var created = service.CreateRoom(null);
        var joined = service.JoinRoom(created.RoomId, "Bob");

        var older = service.GetRoom(created.RoomId, created.ParticipantId, created.ParticipantToken, 0);
        Assert.Equal(RoomPollKind.Snapshot, older.Kind);
        Assert.Equal(2, older.Snapshot.Version);
        var current = service.GetRoom(created.RoomId, created.ParticipantId, created.ParticipantToken, 2);
        Assert.Equal(RoomPollKind.NotModified, current.Kind);
        Assert.Equal(2, current.Snapshot.Version);

        Assert.Equal(ServerEndpointErrorKind.BadRequest,
            Assert.Throws<ServerEndpointException>(() => service.GetRoom(created.RoomId, created.ParticipantId, created.ParticipantToken, -1)).Kind);
        Assert.Equal(ServerEndpointErrorKind.BadRequest,
            Assert.Throws<ServerEndpointException>(() => service.GetRoom(created.RoomId, created.ParticipantId, created.ParticipantToken, 3)).Kind);
        Assert.Equal(ServerEndpointErrorKind.NotFound,
            Assert.Throws<ServerEndpointException>(() => service.GetRoom("MISSING", created.ParticipantId, created.ParticipantToken, 0)).Kind);
        Assert.Equal(ServerEndpointErrorKind.Unauthorized,
            Assert.Throws<ServerEndpointException>(() => service.GetRoom(created.RoomId, created.ParticipantId, "wrong", 0)).Kind);
        Assert.Equal(ServerEndpointErrorKind.Unauthorized,
            Assert.Throws<ServerEndpointException>(() => service.GetRoom(created.RoomId, "unknown", created.ParticipantToken, 0)).Kind);
        Assert.Equal(ServerEndpointErrorKind.Unauthorized,
            Assert.Throws<ServerEndpointException>(() => service.GetRoom(created.RoomId, joined.ParticipantId, created.ParticipantToken, 0)).Kind);
    }

    [Fact]
    public void UpdateConfiguration_RequiresHostLobbyAndValidObject()
    {
        var service = CreateService(ids: new SequenceRoomIdGenerator(["ROOM02"]));
        var created = service.CreateRoom(Config("""{ "a": 1 }"""));
        var joined = service.JoinRoom(created.RoomId, "Bob");

        Assert.Equal(ServerEndpointErrorKind.Forbidden,
            Assert.Throws<ServerEndpointException>(() => service.UpdateConfiguration(
                created.RoomId, joined.ParticipantId, joined.ParticipantToken, Config("""{ "b": 2 }"""))).Kind);

        var updated = service.UpdateConfiguration(created.RoomId, created.ParticipantId, created.ParticipantToken, Config("""{ "b": 2 }"""));
        Assert.Equal(3, updated.Version);
        Assert.True(JsonElement.DeepEquals(Config("""{"b":2}"""), updated.Configuration));

        var same = service.UpdateConfiguration(created.RoomId, created.ParticipantId, created.ParticipantToken, Config("""{ "b": 2 }"""));
        Assert.Equal(3, same.Version);
        Assert.Equal(ServerEndpointErrorKind.BadRequest,
            Assert.Throws<ServerEndpointException>(() => service.UpdateConfiguration(
                created.RoomId, created.ParticipantId, created.ParticipantToken, Config("[1]"))).Kind);
    }

    [Fact]
    public void UpdateConfiguration_RejectsValidatorFailuresWithoutChangingRoom()
    {
        var validator = new RecordingValidator(configuration =>
        {
            if (configuration.TryGetProperty("forbidden", out _))
            {
                throw new ServerEndpointException(ServerEndpointErrorKind.BadRequest, "forbidden key");
            }
        });
        var service = CreateService(ids: new SequenceRoomIdGenerator(["ROOM03"]), validators: [validator]);
        var created = service.CreateRoom(Config("""{ "ok": true }"""));

        Assert.Equal(ServerEndpointErrorKind.BadRequest,
            Assert.Throws<ServerEndpointException>(() => service.UpdateConfiguration(
                created.RoomId, created.ParticipantId, created.ParticipantToken, Config("""{ "forbidden": true }"""))).Kind);
        var snapshot = service.GetRoom(created.RoomId, created.ParticipantId, created.ParticipantToken, 0).Snapshot;
        Assert.Equal(1, snapshot.Version);
        Assert.True(JsonElement.DeepEquals(Config("""{"ok":true}"""), snapshot.Configuration));
    }

    [Fact]
    public void ConfirmParticipant_IsIdempotentAndValidatesCredentials()
    {
        var service = CreateService(ids: new SequenceRoomIdGenerator(["ROOM04"]));
        var created = service.CreateRoom(null);
        var joined = service.JoinRoom(created.RoomId, "Bob");

        var confirmedHost = service.ConfirmParticipant(created.RoomId, created.ParticipantId, created.ParticipantToken);
        Assert.Equal(3, confirmedHost.Version);
        Assert.True(confirmedHost.Participants.Single(participant => participant.ParticipantId == created.ParticipantId).Confirmed);
        Assert.False(confirmedHost.Participants.Single(participant => participant.ParticipantId == joined.ParticipantId).Confirmed);

        var hostAgain = service.ConfirmParticipant(created.RoomId, created.ParticipantId, created.ParticipantToken);
        Assert.Equal(3, hostAgain.Version);

        var confirmedGuest = service.ConfirmParticipant(created.RoomId, joined.ParticipantId, joined.ParticipantToken);
        Assert.Equal(4, confirmedGuest.Version);
        Assert.All(confirmedGuest.Participants, participant => Assert.True(participant.Confirmed));
        Assert.Equal(ServerEndpointErrorKind.Unauthorized,
            Assert.Throws<ServerEndpointException>(() => service.ConfirmParticipant(created.RoomId, joined.ParticipantId, "wrong")).Kind);
    }

    [Fact]
    public void StartRoom_RequiresHostPolicyAndConfigurationReachesLauncher()
    {
        var launcher = new FakeLauncher();
        var joinRegistry = new GameJoinPolicyRegistry();
        var service = CreateService(
            launcher: launcher,
            ids: new SequenceRoomIdGenerator(["ROOM05"]),
            joinRegistry: joinRegistry);
        var created = service.CreateRoom(Config("""{ "mode": "anything", "rules": { "x": [1, 2] } }"""));
        var joined = service.JoinRoom(created.RoomId, "Bob");

        Assert.Equal(ServerEndpointErrorKind.NotFound,
            Assert.Throws<ServerEndpointException>(() => service.StartRoom("MISSING", created.ParticipantId, created.ParticipantToken)).Kind);
        Assert.Equal(ServerEndpointErrorKind.Conflict,
            Assert.Throws<ServerEndpointException>(() => service.StartRoom(created.RoomId, created.ParticipantId, created.ParticipantToken)).Kind);
        Assert.Equal(0, launcher.CreateCalls);

        service.ConfirmParticipant(created.RoomId, created.ParticipantId, created.ParticipantToken);
        service.ConfirmParticipant(created.RoomId, joined.ParticipantId, joined.ParticipantToken);
        Assert.Equal(ServerEndpointErrorKind.Forbidden,
            Assert.Throws<ServerEndpointException>(() => service.StartRoom(created.RoomId, joined.ParticipantId, joined.ParticipantToken)).Kind);

        var started = service.StartRoom(created.RoomId, created.ParticipantId, created.ParticipantToken);
        Assert.Equal(GameRoomStatus.InProgress, started.Status);
        Assert.Equal("room-game-1", started.GameId);
        Assert.Equal(5, started.Version);
        Assert.Equal(1, launcher.CreateCalls);
        Assert.True(JsonElement.DeepEquals(
            Config("""{"mode":"anything","rules":{"x":[1,2]}}"""),
            Config(launcher.CreatedConfigurations.Single())));
        Assert.False(joinRegistry.IsJoinAllowed("room-game-1"));
        Assert.Equal(ServerEndpointErrorKind.Conflict,
            Assert.Throws<ServerEndpointException>(() => service.StartRoom(created.RoomId, created.ParticipantId, created.ParticipantToken)).Kind);
        Assert.Equal(1, launcher.CreateCalls);
    }

    [Fact]
    public void StartRoom_CustomPolicyFailureAndLauncherFailureRollBackToLobby()
    {
        var launcher = new FakeLauncher
        {
            OnCreate = _ => throw new ServerEndpointException(ServerEndpointErrorKind.Overloaded, "game creation failed")
        };
        var service = CreateService(launcher: launcher, ids: new SequenceRoomIdGenerator(["ROOM07"]));
        var created = service.CreateRoom(null);
        var joined = service.JoinRoom(created.RoomId, "Bob");
        service.ConfirmParticipant(created.RoomId, created.ParticipantId, created.ParticipantToken);
        service.ConfirmParticipant(created.RoomId, joined.ParticipantId, joined.ParticipantToken);
        var versionBeforeStart = service.GetRoom(created.RoomId, created.ParticipantId, created.ParticipantToken, 0).Snapshot.Version;

        var failure = Assert.Throws<ServerEndpointException>(() =>
            service.StartRoom(created.RoomId, created.ParticipantId, created.ParticipantToken));
        Assert.Equal(ServerEndpointErrorKind.Overloaded, failure.Kind);
        var afterFailure = service.GetRoom(created.RoomId, created.ParticipantId, created.ParticipantToken, 0).Snapshot;
        Assert.Equal(GameRoomStatus.Lobby, afterFailure.Status);
        Assert.Null(afterFailure.GameId);
        Assert.Equal(versionBeforeStart, afterFailure.Version);

        launcher.OnCreate = _ => new CreatedGame("room-game-2", 0);
        var started = service.StartRoom(created.RoomId, created.ParticipantId, created.ParticipantToken);
        Assert.Equal(GameRoomStatus.InProgress, started.Status);
        Assert.Equal("room-game-2", started.GameId);
        Assert.Equal(2, launcher.CreateCalls);

        var denyPolicy = new FixedStartPolicy(false);
        var deniedService = CreateService(
            ids: new SequenceRoomIdGenerator(["ROOM08"]),
            startPolicy: denyPolicy);
        var deniedCreated = deniedService.CreateRoom(null);
        deniedService.ConfirmParticipant(deniedCreated.RoomId, deniedCreated.ParticipantId, deniedCreated.ParticipantToken);
        Assert.Equal(ServerEndpointErrorKind.Conflict,
            Assert.Throws<ServerEndpointException>(() => deniedService.StartRoom(
                deniedCreated.RoomId, deniedCreated.ParticipantId, deniedCreated.ParticipantToken)).Kind);
        Assert.Equal(1, denyPolicy.Calls);
    }

    [Fact]
    public void CreateGameSession_OnlyForConfirmedParticipantsAfterStart()
    {
        var launcher = new FakeLauncher();
        var policy = new FixedStartPolicy(true);
        var service = CreateService(
            launcher: launcher,
            ids: new SequenceRoomIdGenerator(["ROOM09"]),
            startPolicy: policy);
        var created = service.CreateRoom(null);
        var joined = service.JoinRoom(created.RoomId, "Bob");

        Assert.Equal(ServerEndpointErrorKind.Conflict,
            Assert.Throws<ServerEndpointException>(() => service.CreateGameSession(
                created.RoomId, created.ParticipantId, created.ParticipantToken)).Kind);

        service.ConfirmParticipant(created.RoomId, created.ParticipantId, created.ParticipantToken);
        service.StartRoom(created.RoomId, created.ParticipantId, created.ParticipantToken);
        Assert.Equal(1, policy.Calls);

        var hostSession = service.CreateGameSession(created.RoomId, created.ParticipantId, created.ParticipantToken);
        Assert.Equal("session-room-game-1", hostSession.SessionId);
        Assert.Equal("token-room-game-1", hostSession.AccessToken);
        Assert.Equal(["room-game-1"], launcher.JoinedGameIds);

        Assert.Equal(ServerEndpointErrorKind.Forbidden,
            Assert.Throws<ServerEndpointException>(() => service.CreateGameSession(
                created.RoomId, joined.ParticipantId, joined.ParticipantToken)).Kind);
        Assert.Single(launcher.JoinedGameIds);
        Assert.Equal(ServerEndpointErrorKind.Unauthorized,
            Assert.Throws<ServerEndpointException>(() => service.CreateGameSession(
                created.RoomId, joined.ParticipantId, "wrong")).Kind);
        Assert.Equal(ServerEndpointErrorKind.NotFound,
            Assert.Throws<ServerEndpointException>(() => service.CreateGameSession(
                "MISSING", created.ParticipantId, created.ParticipantToken)).Kind);
    }

    [Fact]
    public void LeaveRoom_TransfersHostAndRemovesEmptyRoom()
    {
        var service = CreateService(ids: new SequenceRoomIdGenerator(["ROOM10"]));
        var created = service.CreateRoom(null);
        var joined = service.JoinRoom(created.RoomId, "Bob");

        service.LeaveRoom(created.RoomId, created.ParticipantId, created.ParticipantToken);
        var transferred = service.GetRoom(created.RoomId, joined.ParticipantId, joined.ParticipantToken, 0).Snapshot;
        Assert.Equal(3, transferred.Version);
        Assert.Equal(joined.ParticipantId, transferred.HostParticipantId);
        Assert.Equal(joined.ParticipantId, Assert.Single(transferred.Participants).ParticipantId);
        Assert.True(transferred.Participants.Single().IsHost);

        service.LeaveRoom(created.RoomId, joined.ParticipantId, joined.ParticipantToken);
        Assert.Equal(ServerEndpointErrorKind.NotFound,
            Assert.Throws<ServerEndpointException>(() => service.JoinRoom(created.RoomId, null)).Kind);

        var guestLeaves = CreateService(ids: new SequenceRoomIdGenerator(["ROOM11"]));
        var created2 = guestLeaves.CreateRoom(null);
        var joined2 = guestLeaves.JoinRoom(created2.RoomId, "Bob");
        guestLeaves.LeaveRoom(created2.RoomId, joined2.ParticipantId, joined2.ParticipantToken);
        var stillHosted = guestLeaves.GetRoom(created2.RoomId, created2.ParticipantId, created2.ParticipantToken, 0).Snapshot;
        Assert.Equal(created2.ParticipantId, stillHosted.HostParticipantId);
        Assert.Equal(3, stillHosted.Version);
    }

    [Fact]
    public void LeaveRoom_IsLobbyOnlyAndRequiresAuthentication()
    {
        var launcher = new FakeLauncher();
        var service = CreateService(launcher: launcher, ids: new SequenceRoomIdGenerator(["ROOM12"]));
        var created = service.CreateRoom(null);
        var joined = service.JoinRoom(created.RoomId, "Bob");
        service.ConfirmParticipant(created.RoomId, created.ParticipantId, created.ParticipantToken);
        service.ConfirmParticipant(created.RoomId, joined.ParticipantId, joined.ParticipantToken);
        service.StartRoom(created.RoomId, created.ParticipantId, created.ParticipantToken);

        Assert.Equal(ServerEndpointErrorKind.Conflict,
            Assert.Throws<ServerEndpointException>(() => service.LeaveRoom(
                created.RoomId, created.ParticipantId, created.ParticipantToken)).Kind);
        Assert.Equal(ServerEndpointErrorKind.Unauthorized,
            Assert.Throws<ServerEndpointException>(() => service.LeaveRoom(
                created.RoomId, created.ParticipantId, "wrong")).Kind);
        Assert.Equal(ServerEndpointErrorKind.NotFound,
            Assert.Throws<ServerEndpointException>(() => service.LeaveRoom("MISSING", created.ParticipantId, created.ParticipantToken)).Kind);
    }

    [Fact]
    public void PruneExpired_RemovesOnlyStrictlyExpiredRooms()
    {
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var service = CreateService(
            ids: new SequenceRoomIdGenerator(["ROOM13"]),
            clock: () => now,
            idleTimeout: TimeSpan.FromMinutes(5));
        var created = service.CreateRoom(null);

        now = now.AddMinutes(4).AddSeconds(59);
        Assert.Equal(0, service.PruneExpired());
        now = now.AddSeconds(1);
        Assert.Equal(0, service.PruneExpired());
        now = now.AddSeconds(1);
        Assert.Equal(1, service.PruneExpired());
        Assert.Equal(ServerEndpointErrorKind.NotFound,
            Assert.Throws<ServerEndpointException>(() => service.GetRoom(
                created.RoomId, created.ParticipantId, created.ParticipantToken, 0)).Kind);
        Assert.Equal(0, service.PruneExpired());
    }

    [Fact]
    public void RoomService_RejectsInvalidConstructorAndMethodArguments()
    {
        Assert.Throws<ArgumentNullException>(() => new RoomService(null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RoomService(new FakeLauncher(), idleTimeout: TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RoomService(new FakeLauncher(), idleTimeout: TimeSpan.FromSeconds(-1)));

        var service = CreateService();
        Assert.Throws<ArgumentException>(() => service.JoinRoom(" ", null));
        Assert.Throws<ArgumentException>(() => service.GetRoom(" ", "p", "t", 0));
        Assert.Throws<ArgumentException>(() => service.GetRoom("r", " ", "t", 0));
        Assert.Throws<ArgumentException>(() => service.GetRoom("r", "p", " ", 0));
        Assert.Throws<ArgumentException>(() => service.UpdateConfiguration(" ", "p", "t", Config("{}")));
        Assert.Throws<ArgumentException>(() => service.UpdateConfiguration("r", " ", "t", Config("{}")));
        Assert.Throws<ArgumentException>(() => service.UpdateConfiguration("r", "p", " ", Config("{}")));
        Assert.Throws<ArgumentException>(() => service.ConfirmParticipant(" ", "p", "t"));
        Assert.Throws<ArgumentException>(() => service.ConfirmParticipant("r", " ", "t"));
        Assert.Throws<ArgumentException>(() => service.ConfirmParticipant("r", "p", " "));
        Assert.Throws<ArgumentException>(() => service.StartRoom(" ", "p", "t"));
        Assert.Throws<ArgumentException>(() => service.StartRoom("r", " ", "t"));
        Assert.Throws<ArgumentException>(() => service.StartRoom("r", "p", " "));
        Assert.Throws<ArgumentException>(() => service.CreateGameSession(" ", "p", "t"));
        Assert.Throws<ArgumentException>(() => service.CreateGameSession("r", " ", "t"));
        Assert.Throws<ArgumentException>(() => service.CreateGameSession("r", "p", " "));
        Assert.Throws<ArgumentException>(() => service.LeaveRoom(" ", "p", "t"));
        Assert.Throws<ArgumentException>(() => service.LeaveRoom("r", " ", "t"));
        Assert.Throws<ArgumentException>(() => service.LeaveRoom("r", "p", " "));
    }

    [Fact]
    public void RoomService_AllowsStartWithUnconfirmedParticipantsWhenPolicyAllows()
    {
        var service = CreateService(
            ids: new SequenceRoomIdGenerator(["ROOM14"]),
            startPolicy: new FixedStartPolicy(true));
        var created = service.CreateRoom(null);

        var started = service.StartRoom(created.RoomId, created.ParticipantId, created.ParticipantToken);
        Assert.Equal(GameRoomStatus.InProgress, started.Status);
        Assert.Equal(ServerEndpointErrorKind.Forbidden,
            Assert.Throws<ServerEndpointException>(() => service.CreateGameSession(
                created.RoomId, created.ParticipantId, created.ParticipantToken)).Kind);
        Assert.Equal(ServerEndpointErrorKind.Conflict,
            Assert.Throws<ServerEndpointException>(() => service.ConfirmParticipant(
                created.RoomId, created.ParticipantId, created.ParticipantToken)).Kind);
        Assert.Equal(ServerEndpointErrorKind.Conflict,
            Assert.Throws<ServerEndpointException>(() => service.UpdateConfiguration(
                created.RoomId, created.ParticipantId, created.ParticipantToken, Config("{}"))).Kind);
        Assert.Equal(ServerEndpointErrorKind.Conflict,
            Assert.Throws<ServerEndpointException>(() => service.JoinRoom(created.RoomId, "late")).Kind);
    }
}
