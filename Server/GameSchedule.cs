namespace SpaceBattle.Server;

/// <summary>
/// One serializable intent waiting in a game's schedule. The payload
/// descriptor never carries the schedule definition itself, so promoting it
/// into the game's FIFO executes it exactly once.
/// </summary>
public sealed record ScheduledGameCommand(
    string SessionId,
    string MessageId,
    long Sequence,
    long DueTick,
    CommandDescriptor Command,
    long? EveryTicks,
    int? RemainingRepeats);

/// <summary>
/// Deterministic per-game schedule ordered by (DueTick, Sequence). It stores
/// only descriptors and primitives so it can be exported and migrated.
/// </summary>
public sealed class GameSchedule
{
    private readonly List<ScheduledGameCommand> _entries = [];
    private long _nextSequence;

    public int Count => _entries.Count;

    public void Register(CommandDescriptor descriptor, long currentTick)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        if (descriptor.Schedule is null)
        {
            throw new ArgumentException("Scheduled command requires schedule metadata.", nameof(descriptor));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(descriptor.SessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(descriptor.MessageId);
        var schedule = descriptor.Schedule;
        ValidateSchedule(schedule);
        if (_entries.Any(entry =>
                string.Equals(entry.SessionId, descriptor.SessionId, StringComparison.Ordinal) &&
                string.Equals(entry.MessageId, descriptor.MessageId, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException(
                $"Schedule for message '{descriptor.MessageId}' in session '{descriptor.SessionId}' already exists.");
        }

        var firstOffset = schedule.DelayTicks > 0 ? schedule.DelayTicks : schedule.EveryTicks!.Value;
        var dueTick = checked(currentTick + firstOffset);
        var sequence = _nextSequence++;
        _entries.Add(new ScheduledGameCommand(
            descriptor.SessionId,
            descriptor.MessageId,
            sequence,
            dueTick,
            descriptor with { Schedule = null },
            schedule.EveryTicks,
            schedule.EveryTicks is null ? null : schedule.RepeatCount));
    }

    public IReadOnlyList<CommandDescriptor> PromoteDue(long tick)
    {
        var due = _entries
            .Where(entry => entry.DueTick <= tick)
            .OrderBy(entry => entry.DueTick)
            .ThenBy(entry => entry.Sequence)
            .ToList();
        var promoted = new List<CommandDescriptor>(due.Count);
        foreach (var entry in due)
        {
            promoted.Add(entry.Command);
            _entries.Remove(entry);
            if (entry.EveryTicks is not long every)
            {
                continue;
            }

            if (entry.RemainingRepeats is int remaining && remaining <= 1)
            {
                continue;
            }

            _entries.Add(entry with
            {
                DueTick = checked(entry.DueTick + every),
                RemainingRepeats = entry.RemainingRepeats is int repeats ? repeats - 1 : null
            });
        }

        return promoted;
    }

    public bool Cancel(string sessionId, string messageId)
    {
        var index = _entries.FindIndex(entry =>
            string.Equals(entry.SessionId, sessionId, StringComparison.Ordinal) &&
            string.Equals(entry.MessageId, messageId, StringComparison.Ordinal));
        if (index < 0)
        {
            return false;
        }

        _entries.RemoveAt(index);
        return true;
    }

    public IReadOnlyList<ScheduledGameCommand> Snapshot()
    {
        return _entries
            .OrderBy(entry => entry.DueTick)
            .ThenBy(entry => entry.Sequence)
            .ToList();
    }

    public void Restore(IEnumerable<ScheduledGameCommand> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        _entries.Clear();
        _nextSequence = 0;
        foreach (var entry in entries)
        {
            _entries.Add(entry);
            _nextSequence = Math.Max(_nextSequence, entry.Sequence + 1);
        }
    }

    private static void ValidateSchedule(CommandSchedule schedule)
    {
        if (schedule.DelayTicks < 0 ||
            schedule.EveryTicks is { } every && every <= 0 ||
            schedule.RepeatCount is { } repeats && repeats <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(schedule));
        }

        if (schedule.EveryTicks is null)
        {
            if (schedule.RepeatCount is not null)
            {
                throw new ArgumentException("Schedule repeatCount requires everyTicks.", nameof(schedule));
            }

            if (schedule.DelayTicks == 0)
            {
                throw new ArgumentException("Schedule requires delayTicks > 0 or everyTicks.", nameof(schedule));
            }
        }
    }
}
