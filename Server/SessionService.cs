using System.Security.Cryptography;
using System.Text;

namespace SpaceBattle.Server;

public sealed record CreatedGame(string GameId, long Version);

public sealed record JoinedSession(string SessionId, string AccessToken, GameSnapshot Snapshot);

public sealed class SessionInfo
{
    internal SessionInfo(string gameId, string sessionId, string accessToken, GameContext game, DateTimeOffset lastSeen)
    {
        GameId = gameId;
        SessionId = sessionId;
        AccessToken = accessToken;
        Game = game;
        LastSeen = lastSeen;
    }

    public string GameId { get; }

    public string SessionId { get; }

    public GameContext Game { get; }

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

    public SessionService(
        GameSnapshotBuilder snapshotBuilder,
        TimeSpan idleTimeout,
        Func<DateTimeOffset> clock)
    {
        ArgumentNullException.ThrowIfNull(snapshotBuilder);
        ArgumentNullException.ThrowIfNull(clock);
        if (idleTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(idleTimeout));
        }

        _snapshotBuilder = snapshotBuilder;
        _idleTimeout = idleTimeout;
        _clock = clock;
    }

    public CreatedGame CreateGame()
    {
        var gameId = Guid.NewGuid().ToString("D");
        lock (_gate)
        {
            _games.Add(gameId, new GameContext(gameId));
        }

        return new CreatedGame(gameId, 0);
    }

    public JoinedSession JoinGame(string gameId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);

        GameContext game;
        lock (_gate)
        {
            if (!_games.TryGetValue(gameId, out game!))
            {
                throw new ServerEndpointException(ServerEndpointErrorKind.NotFound, $"Game '{gameId}' was not found.");
            }
        }

        var sessionId = Guid.NewGuid().ToString("D");
        var accessToken = CreateAccessToken();
        var now = _clock();

        lock (_gate)
        {
            _sessions.Add((gameId, sessionId), new SessionInfo(gameId, sessionId, accessToken, game, now));
        }

        _snapshotBuilder.Capture(game);
        return new JoinedSession(sessionId, accessToken, game.CurrentSnapshot!);
    }

    public SessionInfo Validate(string gameId, string sessionId, string accessToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);

        lock (_gate)
        {
            if (!_sessions.TryGetValue((gameId, sessionId), out var session))
            {
                throw new ServerEndpointException(ServerEndpointErrorKind.Unauthorized, "Unknown session.");
            }

            if (!FixedTimeEquals(session.AccessToken, accessToken))
            {
                throw new ServerEndpointException(ServerEndpointErrorKind.Unauthorized, "Invalid access token.");
            }

            var now = _clock();
            if (now - session.LastSeen > _idleTimeout)
            {
                _sessions.Remove((gameId, sessionId));
                throw new ServerEndpointException(ServerEndpointErrorKind.Unauthorized, "Session expired.");
            }

            session.LastSeen = now;
            return session;
        }
    }

    public GameSnapshot GetSnapshot(SessionInfo session)
    {
        ArgumentNullException.ThrowIfNull(session);
        _snapshotBuilder.Capture(session.Game);
        return session.Game.CurrentSnapshot!;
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
