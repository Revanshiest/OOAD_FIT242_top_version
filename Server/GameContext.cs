using SpaceBattle.Lib;

namespace SpaceBattle.Server;

/// <summary>
/// State of one isolated game: objects by server-issued id, its local command
/// queue and its last captured snapshot. Confined to one scheduler thread.
/// </summary>
public sealed class GameContext
{
    private readonly Dictionary<string, IUObject> _items = new(StringComparer.Ordinal);
    private readonly HashSet<string> _issuedObjectIds = new(StringComparer.Ordinal);
    private readonly Queue<CommandDescriptor> _queue = new();

    public GameContext(string gameId, object? scope = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);
        GameId = gameId;
        Scope = scope;
    }

    public string GameId { get; }

    public object? Scope { get; set; }

    public GameDiffLog DiffLog { get; } = new();

    public DateTimeOffset LastProgressAt { get; internal set; }

    public IReadOnlyDictionary<string, IUObject> Items => _items;

    public GameSnapshot? CurrentSnapshot { get; internal set; }

    public int PendingCount => _queue.Count;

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
        return objectId;
    }

    public bool RemoveObject(string objectId)
    {
        ArgumentNullException.ThrowIfNull(objectId);
        return _items.Remove(objectId);
    }

    public void Enqueue(CommandDescriptor command)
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

        _queue.Enqueue(command);
    }

    public bool TryDequeue(out CommandDescriptor? command)
    {
        if (_queue.Count == 0)
        {
            command = null;
            return false;
        }

        command = _queue.Dequeue();
        return true;
    }
}
