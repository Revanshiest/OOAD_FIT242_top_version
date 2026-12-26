namespace SpaceBattle.Server;

public interface IMessageProducer
{
    bool TryEnqueue(CommandDescriptor command);

    bool IsSoftLimitReached { get; }

    int Count { get; }
}

public interface IMessageConsumer
{
    bool TryDequeue(out CommandDescriptor? command);
}

/// <summary>Non-blocking bounded queue between endpoint producers and a worker consumer.</summary>
public sealed class BoundedMessageQueue : IMessageProducer, IMessageConsumer
{
    private readonly object _gate = new();
    private readonly Queue<CommandDescriptor> _queue = new();
    private readonly int _capacity;
    private readonly int _softLimit;
    private readonly bool _trackInFlight;
    private readonly IGameStateSizeEstimator? _estimator;
    private int _activeCount;
    private long _estimatedBytes;

    public BoundedMessageQueue(
        int capacity,
        int softLimit,
        bool trackInFlight = false,
        IGameStateSizeEstimator? estimator = null)
    {
        if (capacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity));
        }

        if (softLimit < 0 || softLimit > capacity)
        {
            throw new ArgumentOutOfRangeException(nameof(softLimit));
        }

        _capacity = capacity;
        _softLimit = softLimit;
        _trackInFlight = trackInFlight;
        _estimator = estimator;
    }

    public long EstimatedBytes
    {
        get
        {
            lock (_gate)
            {
                return _estimatedBytes;
            }
        }
    }

    public bool IsSoftLimitReached
    {
        get
        {
            lock (_gate)
            {
                return CurrentLoad >= _softLimit;
            }
        }
    }

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _queue.Count;
            }
        }
    }

    public int ActiveCount
    {
        get
        {
            lock (_gate)
            {
                return _activeCount;
            }
        }
    }

    private int CurrentLoad => _trackInFlight ? _activeCount : _queue.Count;

    public bool TryEnqueue(CommandDescriptor command)
    {
        ArgumentNullException.ThrowIfNull(command);

        lock (_gate)
        {
            if (CurrentLoad >= _capacity)
            {
                return false;
            }

            _queue.Enqueue(command);
            _activeCount++;
            _estimatedBytes += _estimator?.EstimateCommand(command) ?? 0;
            return true;
        }
    }

    public bool TryDequeue(out CommandDescriptor? command)
    {
        lock (_gate)
        {
            if (_queue.Count == 0)
            {
                command = null;
                return false;
            }

            command = _queue.Dequeue();
            _estimatedBytes -= _estimator?.EstimateCommand(command) ?? 0;
            if (!_trackInFlight)
            {
                _activeCount--;
            }

            return true;
        }
    }

    public void Release()
    {
        lock (_gate)
        {
            if (_activeCount == 0)
            {
                throw new InvalidOperationException("No active commands to release.");
            }

            _activeCount--;
        }
    }
}
