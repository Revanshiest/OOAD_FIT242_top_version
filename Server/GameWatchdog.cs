namespace SpaceBattle.Server;

/// <summary>
/// Removes games that still have pending work but have made no progress for
/// longer than the configured timeout.
/// </summary>
public sealed class GameWatchdog
{
    private readonly SessionService _sessions;
    private readonly TimeSpan _timeout;
    private readonly Func<DateTimeOffset> _clock;

    public GameWatchdog(SessionService sessions, TimeSpan timeout, Func<DateTimeOffset> clock)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(clock);
        if (timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout));
        }

        _sessions = sessions;
        _timeout = timeout;
        _clock = clock;
    }

    public IReadOnlyList<string> Check()
    {
        var now = _clock();
        var lost = _sessions.GetGames()
            .Where(game => game.PendingCount > 0 && now - game.LastProgressAt > _timeout)
            .Select(game => game.GameId)
            .ToList();

        foreach (var gameId in lost)
        {
            _sessions.RemoveGame(gameId);
        }

        return lost;
    }
}
