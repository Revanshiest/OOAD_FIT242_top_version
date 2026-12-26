using System.Security.Cryptography;
using System.Text;

namespace SpaceBattle.Server;

public sealed record CreatedGame(string GameId, long Version);

public sealed record JoinedSession(string SessionId, string AccessToken, GameSnapshot Snapshot);

public sealed class SessionInfo
{
    internal SessionInfo(
        string gameId,
        string sessionId,
        string accessToken,
        DateTimeOffset lastSeen,
        long cursorVersion)
    {
        GameId = gameId;
        SessionId = sessionId;
        AccessToken = accessToken;
        LastSeen = lastSeen;
        CursorVersion = cursorVersion;
    }

    public string GameId { get; }

    public string SessionId { get; }

    public long CursorVersion { get; internal set; }

    internal string AccessToken { get; }

    internal DateTimeOffset LastSeen { get; set; }
}

/// <summary>
/// Owns game creation and client subscriptions. A session is only a
/// subscription for diffs and command attribution, not a player or avatar.
/// </summary>
public sealed class SessionService
{
    private readonly object _gate = new();
    private readonly Dictionary<string, GameContext> _games = new(StringComparer.Ordinal);
    private readonly Dictionary<(string GameId, string SessionId), SessionInfo> _sessions = new();
    private readonly GameSnapshotBuilder _snapshotBuilder;
    private readonly TimeSpan _idleTimeout;
    private readonly Func<DateTimeOffset> _clock;
    private readonly int _diffRetention;
    private readonly Func<object?>? _scopeFactory;
    private readonly GamePlacementService? _placement;
    private readonly IGameStateSizeEstimator _sizeEstimator;
    private readonly GameResultStore _results;

    public SessionService(
        GameSnapshotBuilder snapshotBuilder,
        TimeSpan idleTimeout,
        Func<DateTimeOffset> clock,
        int diffRetention = 1000,
        Func<object?>? scopeFactory = null,
        GamePlacementService? placement = null,
        GameResultStore? results = null,
        IGameStateSizeEstimator? sizeEstimator = null,
        long maxDiffBytesPerGame = 0)
    {
        ArgumentNullException.ThrowIfNull(snapshotBuilder);
        ArgumentNullException.ThrowIfNull(clock);
        if (idleTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(idleTimeout));
        }

        if (diffRetention <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(diffRetention));
        }

        _snapshotBuilder = snapshotBuilder;
        _idleTimeout = idleTimeout;
        _clock = clock;
        _diffRetention = diffRetention;
        _scopeFactory = scopeFactory;
        _placement = placement;
        _sizeEstimator = sizeEstimator ?? new DefaultGameStateSizeEstimator();
        _results = results ?? new GameResultStore(_sizeEstimator, maxDiffBytesPerGame);
    }

    public IGameStateSizeEstimator SizeEstimator => _sizeEstimator;

    public GameResultStore Results => _results;

    public CreatedGame CreateGame()
    {
        var gameId = Guid.NewGuid().ToString("D");
        _placement?.Assign(gameId);
        AddGame(CreateGameContext(gameId));
        return new CreatedGame(gameId, 0);
    }

    public GameContext CreateGameContext(string gameId, int maxQueueLength = int.MaxValue)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);
        return new GameContext(gameId, _scopeFactory?.Invoke(), maxQueueLength, _sizeEstimator)
        {
            LastProgressAt = _clock()
        };
    }

    public void AddGame(GameContext game)
    {
        ArgumentNullException.ThrowIfNull(game);
        lock (_gate)
        {
            if (_games.ContainsKey(game.GameId))
            {
                throw new InvalidOperationException($"Game '{game.GameId}' already exists.");
            }

            _games.Add(game.GameId, game);
        }
    }

    public JoinedSession JoinGame(string gameId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);
        var game = RequireGame(gameId);
        var snapshot = CaptureGame(game);
        return CreateSession(gameId, snapshot);
    }

    public JoinedSession CreateSession(string gameId, GameSnapshot baseline)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);
        ArgumentNullException.ThrowIfNull(baseline);
        _ = RequireGame(gameId);
        var sessionId = Guid.NewGuid().ToString("D");
        var accessToken = CreateAccessToken();
        var now = _clock();

        lock (_gate)
        {
            _sessions.Add(
                (gameId, sessionId),
                new SessionInfo(gameId, sessionId, accessToken, now, baseline.Version));
        }

        return new JoinedSession(sessionId, accessToken, baseline);
    }

    public SessionInfo Validate(string gameId, string sessionId, string accessToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);

        lock (_gate)
        {
            var session = RequireSessionLocked(gameId, sessionId);
            EnsureTokenMatches(session, accessToken);
            EnsureSessionNotExpired(session);
            return session;
        }
    }

    public GameSnapshot GetSnapshot(SessionInfo session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return _results.GetSnapshot(session.GameId)
            ?? throw new ServerEndpointException(
                ServerEndpointErrorKind.NotFound,
                $"Snapshot for game '{session.GameId}' was not found.");
    }

    public GameSnapshot CaptureGame(GameContext game)
    {
        ArgumentNullException.ThrowIfNull(game);
        game.LastProgressAt = _clock();
        var diff = _snapshotBuilder.Capture(game);
        if (diff is not null)
        {
            _results.Publish(game.GameId, game.CurrentSnapshot!, diff, _diffRetention);
        }

        return game.CurrentSnapshot!;
    }

    public GameContext? FindGame(string gameId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);
        lock (_gate)
        {
            return _games.TryGetValue(gameId, out var game) ? game : null;
        }
    }

    public bool RemoveGame(string gameId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);
        lock (_gate)
        {
            var removedSessions = _sessions.Keys
                .Where(key => string.Equals(key.GameId, gameId, StringComparison.Ordinal))
                .ToList();
            foreach (var key in removedSessions)
            {
                _sessions.Remove(key);
            }

            var removed = _games.Remove(gameId);
            if (removed)
            {
                _placement?.Release(gameId);
                _results.Remove(gameId);
            }

            return removed;
        }
    }

    public IReadOnlyList<GameContext> GetGames()
    {
        lock (_gate)
        {
            return _games.Values.ToList();
        }
    }

    public void AcknowledgeVersion(SessionInfo session, long version)
    {
        ArgumentNullException.ThrowIfNull(session);
        lock (_gate)
        {
            AdvanceCursor(session, version);
            TrimDiffLogLocked(session.GameId);
        }
    }

    private GameContext RequireGame(string gameId)
    {
        lock (_gate)
        {
            if (!_games.TryGetValue(gameId, out var game))
            {
                throw new ServerEndpointException(ServerEndpointErrorKind.NotFound, $"Game '{gameId}' was not found.");
            }

            return game;
        }
    }

    private SessionInfo RequireSessionLocked(string gameId, string sessionId)
    {
        return _sessions.TryGetValue((gameId, sessionId), out var session)
            ? session
            : throw new ServerEndpointException(ServerEndpointErrorKind.Unauthorized, "Unknown session.");
    }

    private static void EnsureTokenMatches(SessionInfo session, string accessToken)
    {
        if (!FixedTimeEquals(session.AccessToken, accessToken))
        {
            throw new ServerEndpointException(ServerEndpointErrorKind.Unauthorized, "Invalid access token.");
        }
    }

    private void EnsureSessionNotExpired(SessionInfo session)
    {
        var now = _clock();
        if (now - session.LastSeen > _idleTimeout)
        {
            _sessions.Remove((session.GameId, session.SessionId));
            throw new ServerEndpointException(ServerEndpointErrorKind.Unauthorized, "Session expired.");
        }

        session.LastSeen = now;
    }

    private static void AdvanceCursor(SessionInfo session, long version)
    {
        if (version > session.CursorVersion)
        {
            session.CursorVersion = version;
        }
    }

    public IReadOnlyList<GameSessionState> ExportSessions(string gameId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);
        lock (_gate)
        {
            var keys = _sessions.Keys
                .Where(key => string.Equals(key.GameId, gameId, StringComparison.Ordinal))
                .ToList();
            var exported = new List<GameSessionState>(keys.Count);
            foreach (var key in keys)
            {
                var session = _sessions[key];
                _sessions.Remove(key);
                exported.Add(new GameSessionState(
                    session.GameId,
                    session.SessionId,
                    session.AccessToken,
                    session.CursorVersion,
                    session.LastSeen));
            }

            return exported;
        }
    }

    public void ImportSessions(IReadOnlyList<GameSessionState> sessions)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        lock (_gate)
        {
            foreach (var session in sessions)
            {
                _sessions.Add(
                    (session.GameId, session.SessionId),
                    new SessionInfo(
                        session.GameId,
                        session.SessionId,
                        session.AccessToken,
                        session.LastSeen,
                        session.CursorVersion));
            }
        }
    }

    private void TrimDiffLogLocked(string gameId)
    {
        var cursors = _sessions.Values
            .Where(session => string.Equals(session.GameId, gameId, StringComparison.Ordinal))
            .Select(session => session.CursorVersion)
            .ToList();
        if (cursors.Count == 0)
        {
            return;
        }

        _results.TrimToWatermark(gameId, cursors.Min());
    }

    private static string CreateAccessToken()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToBase64String(bytes)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
    }

    private static bool FixedTimeEquals(string expected, string actual)
    {
        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        var actualBytes = Encoding.UTF8.GetBytes(actual);
        return expectedBytes.Length == actualBytes.Length &&
               CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);
    }
}
