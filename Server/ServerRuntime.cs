using System.Diagnostics;

namespace SpaceBattle.Server;

public sealed record DrainResult(bool IsDrained, bool TimedOut);

/// <summary>
/// Synchronous drain lifecycle: stop accepting, route and schedule until the
/// queues are empty or the soft-stop deadline passes (then hard stop).
/// A socket host owns any background loop that calls this periodically.
/// </summary>
public sealed class ServerRuntime
{
    private readonly BoundedMessageQueue _input;
    private readonly MessageRouter _router;
    private readonly GameScheduler _scheduler;
    private readonly EndpointService _endpoint;
    private readonly SessionService _sessions;

    public ServerRuntime(
        BoundedMessageQueue input,
        MessageRouter router,
        GameScheduler scheduler,
        EndpointService endpoint,
        SessionService sessions)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(router);
        ArgumentNullException.ThrowIfNull(scheduler);
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(sessions);

        _input = input;
        _router = router;
        _scheduler = scheduler;
        _endpoint = endpoint;
        _sessions = sessions;
    }

    public bool IsAccepting => _endpoint.IsAccepting;

    public bool IsHardStopped { get; private set; }

    public DrainResult Stop(TimeSpan softTimeout)
    {
        if (softTimeout < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(softTimeout));
        }

        _endpoint.StopAccepting();
        var stopwatch = Stopwatch.StartNew();

        while (true)
        {
            if (IsDrained())
            {
                return new DrainResult(IsDrained: true, TimedOut: false);
            }

            if (stopwatch.Elapsed >= softTimeout)
            {
                IsHardStopped = true;
                return new DrainResult(IsDrained: false, TimedOut: true);
            }

            _router.RoutePending();
            _scheduler.RunPass();
            Thread.Sleep(10);
        }
    }

    private bool IsDrained()
    {
        return _input.ActiveCount == 0 && _sessions.GetGames().All(game => game.PendingCount == 0);
    }
}
