namespace SpaceBattle.Server;

/// <summary>
/// Moves queued descriptors into per-game local queues without executing them.
/// Unknown games are counted as orphans and dropped by this simple router.
/// </summary>
public sealed class MessageRouter
{
    private readonly IMessageConsumer _input;
    private readonly Func<string, GameContext?> _gameLookup;
    private readonly int _messagesPerPass;
    private readonly Action? _onDropped;

    public MessageRouter(
        IMessageConsumer input,
        Func<string, GameContext?> gameLookup,
        int messagesPerPass,
        Action? onDropped = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(gameLookup);
        if (messagesPerPass <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(messagesPerPass));
        }

        _input = input;
        _gameLookup = gameLookup;
        _messagesPerPass = messagesPerPass;
        _onDropped = onDropped;
    }

    public long RoutedCount { get; private set; }

    public long OrphanCount { get; private set; }

    public long DroppedCount { get; private set; }

    public int RoutePending()
    {
        var routed = 0;
        for (var processed = 0; processed < _messagesPerPass; processed++)
        {
            if (!_input.TryDequeue(out var descriptor))
            {
                break;
            }

            var game = _gameLookup(descriptor!.GameId);
            if (game is null)
            {
                OrphanCount++;
                NotifyDropped();
                continue;
            }

            if (!game.TryEnqueue(descriptor))
            {
                DroppedCount++;
                NotifyDropped();
                continue;
            }

            RoutedCount++;
            routed++;
        }

        return routed;
    }

    private void NotifyDropped() => _onDropped?.Invoke();
}
