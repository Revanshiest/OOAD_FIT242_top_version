using SpaceBattle.Lib;

namespace SpaceBattle.Server;

/// <summary>
/// State of one isolated game: objects by server-issued id, its local command
/// queue and its last captured snapshot. Confined to one scheduler thread.
/// </summary>
public sealed class GameContext
{
    private readonly object _queueGate = new();
    private readonly Dictionary<string, IUObject> _items = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _objectBytes = new(StringComparer.Ordinal);
    private readonly HashSet<string> _issuedObjectIds = new(StringComparer.Ordinal);
    private readonly Queue<CommandDescriptor> _queue = new();
    private readonly int _maxQueueLength;
    private readonly IGameStateSizeEstimator? _sizeEstimator;
    private long _lastProgressAtUtcTicks;
    private long _estimatedBytes;

    public GameContext(
        string gameId,
        object? scope = null,
        int maxQueueLength = int.MaxValue,
        IGameStateSizeEstimator? sizeEstimator = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);
        if (maxQueueLength <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxQueueLength));
        }

        GameId = gameId;
        Scope = scope;
        _maxQueueLength = maxQueueLength;
        _sizeEstimator = sizeEstimator;
    }

    public string GameId { get; }

    public object? Scope { get; set; }

    public long Tick { get; private set; }

    public GameSchedule Schedule { get; } = new();

    public long EstimatedBytes => _estimatedBytes + EstimateSchedule();

    public long AdvanceTick()
    {
        Tick = checked(Tick + 1);
        return Tick;
    }

    public void RestoreTick(long tick)
    {
        if (tick < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(tick));
        }

        Tick = tick;
    }

    public DateTimeOffset LastProgressAt
    {
        get => new(Volatile.Read(ref _lastProgressAtUtcTicks), TimeSpan.Zero);
        internal set => Volatile.Write(ref _lastProgressAtUtcTicks, value.UtcDateTime.Ticks);
    }

    public IReadOnlyDictionary<string, IUObject> Items => _items;

    public GameSnapshot? CurrentSnapshot { get; internal set; }

    public int PendingCount
    {
        get
        {
            lock (_queueGate)
            {
                return _queue.Count;
            }
        }
    }

    public string AddObject(IUObject obj)
    {
        ArgumentNullException.ThrowIfNull(obj);

        string objectId;
        do
        {
            objectId = Guid.NewGuid().ToString("D");
        }
        while (!_issuedObjectIds.Add(objectId));

        _items.Add(objectId, obj);
        var bytes = EstimateObject(obj);
        _objectBytes.Add(objectId, bytes);
        _estimatedBytes += bytes;
        return objectId;
    }

    public void RestoreObject(string objectId, IUObject obj)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(objectId);
        ArgumentNullException.ThrowIfNull(obj);
        _issuedObjectIds.Add(objectId);
        _items.Add(objectId, obj);
        var bytes = EstimateObject(obj);
        _objectBytes.Add(objectId, bytes);
        _estimatedBytes += bytes;
    }

    public bool RemoveObject(string objectId)
    {
        ArgumentNullException.ThrowIfNull(objectId);
        if (!_items.Remove(objectId))
        {
            return false;
        }

        var bytes = _objectBytes[objectId];
        _objectBytes.Remove(objectId);
        _estimatedBytes -= bytes;
        return true;
    }

    public void Enqueue(CommandDescriptor command)
    {
        if (!TryEnqueue(command))
        {
            throw new InvalidOperationException($"Game '{GameId}' queue is full.");
        }
    }

    public bool TryEnqueue(CommandDescriptor command)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentException.ThrowIfNullOrWhiteSpace(command.SessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(command.MessageId);
        ArgumentException.ThrowIfNullOrWhiteSpace(command.CommandType);
        ArgumentNullException.ThrowIfNull(command.Args);

        if (!string.Equals(command.GameId, GameId, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"Command belongs to game '{command.GameId}', not '{GameId}'.",
                nameof(command));
        }

        lock (_queueGate)
        {
            if (_queue.Count >= _maxQueueLength)
            {
                return false;
            }

            _queue.Enqueue(command);
            _estimatedBytes += _sizeEstimator?.EstimateCommand(command) ?? 0;
            return true;
        }
    }

    public bool TryDequeue(out CommandDescriptor? command)
    {
        lock (_queueGate)
        {
            if (_queue.Count == 0)
            {
                command = null;
                return false;
            }

            command = _queue.Dequeue();
            _estimatedBytes -= _sizeEstimator?.EstimateCommand(command) ?? 0;
            return true;
        }
    }

    private long EstimateObject(IUObject obj)
    {
        if (_sizeEstimator is null)
        {
            return 0;
        }

        return obj is PropertyBagObject bag
            ? 64 + _sizeEstimator.EstimateValue(bag.Properties)
            : _sizeEstimator.EstimateValue(obj);
    }

    private long EstimateSchedule()
    {
        if (_sizeEstimator is null)
        {
            return 0;
        }

        var total = 0L;
        foreach (var entry in Schedule.Snapshot())
        {
            total += _sizeEstimator.EstimateScheduledCommand(entry);
        }

        return total;
    }
}
