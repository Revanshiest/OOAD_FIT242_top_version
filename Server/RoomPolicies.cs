namespace SpaceBattle.Server;

public sealed class AllParticipantsConfirmedStartPolicy : IRoomStartPolicy
{
    public bool CanStart(RoomSnapshot room)
    {
        ArgumentNullException.ThrowIfNull(room);
        return room.Participants.Count > 0 && room.Participants.All(participant => participant.Confirmed);
    }
}

public sealed class GameJoinPolicyRegistry : IGameJoinPolicyRegistry
{
    private readonly object _gate = new();
    private readonly HashSet<string> _restrictedGames = new(StringComparer.Ordinal);

    public void RestrictJoin(string gameId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);
        lock (_gate)
        {
            _restrictedGames.Add(gameId);
        }
    }

    public bool IsJoinAllowed(string gameId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);
        lock (_gate)
        {
            return !_restrictedGames.Contains(gameId);
        }
    }
}
