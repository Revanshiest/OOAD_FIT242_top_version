namespace SpaceBattle.Server;

/// <summary>
/// Transport-neutral lifecycle boundary used by the endpoint layer:
/// creating a game and joining it are delegated to the runtime that owns
/// the game's worker shard.
/// </summary>
public interface IGameLifecycle
{
    CreatedGame CreateGame();

    JoinedSession JoinGame(string gameId);
}

/// <summary>Transport-neutral endpoint operations used by the HTTP adapter.</summary>
public interface IGameEndpoint
{
    bool IsAccepting { get; }

    CreatedGame CreateGame();

    JoinedSession JoinGame(string gameId);

    PostMessageResult PostMessage(string sessionId, string accessToken, MessageEnvelope envelope);

    GameSnapshot GetSnapshot(string gameId, string sessionId, string accessToken);

    StatePollResult GetState(string gameId, string sessionId, string accessToken, long after);

    void StopAccepting();

    void ResumeAccepting();
}

internal sealed class SessionGameLifecycle(SessionService sessions) : IGameLifecycle
{
    public CreatedGame CreateGame() => sessions.CreateGame();

    public JoinedSession JoinGame(string gameId) => sessions.JoinGame(gameId);
}
