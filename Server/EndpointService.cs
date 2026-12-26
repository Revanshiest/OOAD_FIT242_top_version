using System.Text.Json;

namespace SpaceBattle.Server;

public sealed record MessageEnvelope(
    string MessageId,
    string GameId,
    string? CommandType,
    JsonElement? Args,
    CommandSchedule? Schedule = null,
    string? CancelMessageId = null);

public sealed record PostMessageResult(string MessageId, bool Duplicated);

public enum StatePollKind
{
    NotModified,
    Diff,
    Snapshot
}

public sealed record StatePollResult(
    StatePollKind Kind,
    long CurrentVersion,
    IReadOnlyList<GameDiff> Diffs,
    GameSnapshot? Snapshot);

/// <summary>
/// Transport-neutral write path: validates session and schema, deduplicates
/// client intents and offers descriptors to the bounded worker queue.
/// </summary>
public sealed class EndpointService : IGameEndpoint
{
    public const int DefaultMaxSeenMessages = 100_000;

    private readonly object _gate = new();
    private readonly SessionService _sessions;
    private readonly CommandSchemaRegistry _schemas;
    private readonly CommandPayloadConverter _converter;
    private readonly IMessageProducer _queue;
    private readonly RateLimiter? _rateLimiter;
    private readonly int _rateLimit;
    private readonly TimeSpan _rateWindow;
    private readonly int _maxSeenMessages;
    private readonly IGameLifecycle _lifecycle;
    private readonly HashSet<(string GameId, string SessionId, string MessageId)> _seenMessages = new();
    private readonly Queue<(string GameId, string SessionId, string MessageId)> _seenOrder = new();
    private volatile bool _isAccepting = true;

    public EndpointService(
        SessionService sessions,
        CommandSchemaRegistry schemas,
        CommandPayloadConverter converter,
        IMessageProducer queue,
        RateLimiter? rateLimiter = null,
        int rateLimit = 0,
        TimeSpan? rateWindow = null,
        int maxSeenMessages = DefaultMaxSeenMessages,
        IGameLifecycle? lifecycle = null)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(schemas);
        ArgumentNullException.ThrowIfNull(converter);
        ArgumentNullException.ThrowIfNull(queue);
        if (maxSeenMessages <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxSeenMessages));
        }
        if (rateLimiter is not null)
        {
            if (rateLimit <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(rateLimit));
            }

            if ((rateWindow ?? TimeSpan.Zero) <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(rateWindow));
            }
        }

        _sessions = sessions;
        _schemas = schemas;
        _converter = converter;
        _queue = queue;
        _rateLimiter = rateLimiter;
        _rateLimit = rateLimit;
        _rateWindow = rateWindow ?? TimeSpan.FromMinutes(1);
        _maxSeenMessages = maxSeenMessages;
        _lifecycle = lifecycle ?? new SessionGameLifecycle(sessions);
    }

    public bool IsAccepting => _isAccepting;

    public void StopAccepting() => _isAccepting = false;

    public void ResumeAccepting() => _isAccepting = true;

    public CreatedGame CreateGame() => _lifecycle.CreateGame();

    public JoinedSession JoinGame(string gameId) => _lifecycle.JoinGame(gameId);

    public PostMessageResult PostMessage(string sessionId, string accessToken, MessageEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        EnsureEnvelopeFields(envelope);
        EnsureAccepting();

        var session = _sessions.Validate(envelope.GameId, sessionId, accessToken);
        var isCancellation = envelope.CancelMessageId is not null;
        var schema = isCancellation ? null : RequireSchema(envelope);

        lock (_gate)
        {
            var key = (envelope.GameId, session.SessionId, envelope.MessageId);
            if (_seenMessages.Contains(key))
            {
                return new PostMessageResult(envelope.MessageId, Duplicated: true);
            }

            EnsureRateLimit(envelope, session);

            var descriptor = isCancellation
                ? new CommandDescriptor(
                    envelope.GameId,
                    session.SessionId,
                    envelope.MessageId,
                    CommandDescriptor.CancelScheduleCommandType,
                    new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["cancelMessageId"] = envelope.CancelMessageId!
                    })
                : new CommandDescriptor(
                    envelope.GameId,
                    session.SessionId,
                    envelope.MessageId,
                    envelope.CommandType!,
                    _converter.Convert(schema!, envelope.Args!.Value),
                    envelope.Schedule);

            EnqueueOrThrow(descriptor);

            RecordSeenMessage(key);
            return new PostMessageResult(envelope.MessageId, Duplicated: false);
        }
    }

    private void RecordSeenMessage((string GameId, string SessionId, string MessageId) key)
    {
        if (_seenMessages.Count >= _maxSeenMessages)
        {
            var oldest = _seenOrder.Dequeue();
            _seenMessages.Remove(oldest);
        }

        _seenMessages.Add(key);
        _seenOrder.Enqueue(key);
    }

    private static void EnsureEnvelopeFields(MessageEnvelope envelope)
    {
        if (string.IsNullOrWhiteSpace(envelope.MessageId) || string.IsNullOrWhiteSpace(envelope.GameId))
        {
            throw new ServerEndpointException(
                ServerEndpointErrorKind.BadRequest,
                "MessageId and GameId are required.");
        }

        if (envelope.CommandType is not null)
        {
            if (string.IsNullOrWhiteSpace(envelope.CommandType))
            {
                throw new ServerEndpointException(
                    ServerEndpointErrorKind.BadRequest,
                    "CommandType must be a non-empty string.");
            }

            if (envelope.CancelMessageId is not null)
            {
                throw new ServerEndpointException(
                    ServerEndpointErrorKind.BadRequest,
                    "Specify either CommandType or CancelMessageId, not both.");
            }

            if (envelope.Args is null)
            {
                throw new ServerEndpointException(
                    ServerEndpointErrorKind.BadRequest,
                    "Field 'args' is required.");
            }

            if (envelope.Schedule is not null)
            {
                EnsureValidSchedule(envelope.Schedule);
            }

            return;
        }

        if (envelope.CancelMessageId is null)
        {
            throw new ServerEndpointException(
                ServerEndpointErrorKind.BadRequest,
                "CommandType or CancelMessageId is required.");
        }

        if (string.IsNullOrWhiteSpace(envelope.CancelMessageId))
        {
            throw new ServerEndpointException(
                ServerEndpointErrorKind.BadRequest,
                "CancelMessageId must be a non-empty string.");
        }

        if (string.Equals(envelope.CancelMessageId, envelope.MessageId, StringComparison.Ordinal))
        {
            throw new ServerEndpointException(
                ServerEndpointErrorKind.BadRequest,
                "A cancellation message cannot cancel itself.");
        }

        if (envelope.Args is not null)
        {
            throw new ServerEndpointException(
                ServerEndpointErrorKind.BadRequest,
                "A cancellation message must not contain args.");
        }

        if (envelope.Schedule is not null)
        {
            throw new ServerEndpointException(
                ServerEndpointErrorKind.BadRequest,
                "A cancellation message must not contain schedule.");
        }
    }

    private static void EnsureValidSchedule(CommandSchedule schedule)
    {
        if (schedule.DelayTicks < 0)
        {
            throw new ServerEndpointException(
                ServerEndpointErrorKind.BadRequest,
                "Schedule delayTicks must be non-negative.");
        }

        if (schedule.EveryTicks is { } every && every <= 0)
        {
            throw new ServerEndpointException(
                ServerEndpointErrorKind.BadRequest,
                "Schedule everyTicks must be positive.");
        }

        if (schedule.RepeatCount is { } repeats && repeats <= 0)
        {
            throw new ServerEndpointException(
                ServerEndpointErrorKind.BadRequest,
                "Schedule repeatCount must be positive.");
        }

        if (schedule.EveryTicks is null)
        {
            if (schedule.DelayTicks == 0)
            {
                throw new ServerEndpointException(
                    ServerEndpointErrorKind.BadRequest,
                    "Schedule requires delayTicks > 0 or everyTicks.");
            }

            if (schedule.RepeatCount is not null)
            {
                throw new ServerEndpointException(
                    ServerEndpointErrorKind.BadRequest,
                    "Schedule repeatCount requires everyTicks.");
            }
        }
    }

    private void EnsureAccepting()
    {
        if (!_isAccepting)
        {
            throw new ServerEndpointException(
                ServerEndpointErrorKind.Overloaded,
                "Server is stopping and does not accept new messages.");
        }
    }

    private CommandSchema RequireSchema(MessageEnvelope envelope)
    {
        return _schemas.TryGet(envelope.CommandType!, out var schema)
            ? schema!
            : throw new ServerEndpointException(
                ServerEndpointErrorKind.BadRequest,
                $"Unknown command type '{envelope.CommandType}'.");
    }

    private void EnsureRateLimit(MessageEnvelope envelope, SessionInfo session)
    {
        if (_rateLimiter is not null &&
            !_rateLimiter.TryAcquire($"{envelope.GameId}:{session.SessionId}", _rateLimit, _rateWindow))
        {
            throw new ServerEndpointException(
                ServerEndpointErrorKind.RateLimited,
                "Too many messages from this session.");
        }
    }

    private void EnqueueOrThrow(CommandDescriptor descriptor)
    {
        if (!_queue.TryEnqueue(descriptor))
        {
            throw new ServerEndpointException(
                ServerEndpointErrorKind.Overloaded,
                "Message queue is full.");
        }
    }

    public GameSnapshot GetSnapshot(string gameId, string sessionId, string accessToken)
    {
        var session = _sessions.Validate(gameId, sessionId, accessToken);
        return RequireSnapshot(session.GameId);
    }

    public StatePollResult GetState(string gameId, string sessionId, string accessToken, long after)
    {
        if (after < 0)
        {
            throw new ServerEndpointException(
                ServerEndpointErrorKind.BadRequest,
                "Query parameter 'after' must be a non-negative version.");
        }

        var session = _sessions.Validate(gameId, sessionId, accessToken);
        var snapshot = RequireSnapshot(session.GameId);
        var currentVersion = snapshot.Version;

        if (after > currentVersion)
        {
            throw new ServerEndpointException(
                ServerEndpointErrorKind.BadRequest,
                "Query parameter 'after' is ahead of the current game version.");
        }

        if (after == currentVersion)
        {
            _sessions.AcknowledgeVersion(session, currentVersion);
            return new StatePollResult(StatePollKind.NotModified, currentVersion, [], null);
        }

        if (_sessions.Results.TryGetSince(session.GameId, after, currentVersion, out var diffs))
        {
            _sessions.AcknowledgeVersion(session, currentVersion);
            return new StatePollResult(StatePollKind.Diff, currentVersion, diffs!, null);
        }

        _sessions.AcknowledgeVersion(session, currentVersion);
        return new StatePollResult(StatePollKind.Snapshot, currentVersion, [], snapshot);
    }

    private GameSnapshot RequireSnapshot(string gameId)
    {
        return _sessions.Results.GetSnapshot(gameId)
            ?? throw new ServerEndpointException(
                ServerEndpointErrorKind.NotFound,
                $"Snapshot for game '{gameId}' was not found.");
    }
}
