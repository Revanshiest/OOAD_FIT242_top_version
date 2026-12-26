namespace SpaceBattle.Server;

/// <summary>
/// Serializable description of one client intent waiting in a game queue.
/// It intentionally contains no live game objects, commands or delegates.
/// </summary>
public sealed record CommandDescriptor(
    string GameId,
    string SessionId,
    string MessageId,
    string CommandType,
    IReadOnlyDictionary<string, object?> Args,
    CommandSchedule? Schedule = null)
{
    public const string CancelScheduleCommandType = "__cancel_schedule__";
}
