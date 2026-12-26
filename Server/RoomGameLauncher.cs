using System.Text.Json;

namespace SpaceBattle.Server;

/// <summary>
/// Default launcher for the initial room slice. Configuration is part of the
/// port contract so the applied game layer can consume it through another
/// implementation without changing room code.
/// </summary>
public sealed class GameEndpointRoomLauncher : IRoomGameLauncher
{
    private readonly IGameEndpoint _endpoint;

    public GameEndpointRoomLauncher(IGameEndpoint endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        _endpoint = endpoint;
    }

    public CreatedGame CreateGame(JsonElement configuration)
    {
        return _endpoint.CreateGame();
    }

    public JoinedSession JoinGame(string gameId)
    {
        return _endpoint.JoinGame(gameId);
    }
}
