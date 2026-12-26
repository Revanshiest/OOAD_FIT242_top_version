namespace SpaceBattle.Server;

public interface ICommandErrorSink
{
    IReadOnlyList<ExecutionFailure> Failures { get; }

    void Record(ExecutionFailure failure);
}

/// <summary>
/// Thread-safe bounded ring-like log of command execution failures.
/// Oldest entries are dropped once the configured capacity is reached.
/// </summary>
public sealed class BoundedCommandErrorLog : ICommandErrorSink
{
    public const int DefaultCapacity = 1024;

    private readonly object _gate = new();
    private readonly List<ExecutionFailure> _failures = [];
    private readonly int _capacity;

    public BoundedCommandErrorLog(int capacity = DefaultCapacity)
    {
        if (capacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity));
        }

        _capacity = capacity;
    }

    public IReadOnlyList<ExecutionFailure> Failures
    {
        get
        {
            lock (_gate)
            {
                return _failures.ToArray();
            }
        }
    }

    public long TotalRecorded
    {
        get
        {
            lock (_gate)
            {
                return _totalRecorded;
            }
        }
    }

    private long _totalRecorded;

    public void Record(ExecutionFailure failure)
    {
        ArgumentNullException.ThrowIfNull(failure);

        lock (_gate)
        {
            if (_failures.Count >= _capacity)
            {
                _failures.RemoveAt(0);
            }

            _failures.Add(failure);
            _totalRecorded++;
        }
    }
}
