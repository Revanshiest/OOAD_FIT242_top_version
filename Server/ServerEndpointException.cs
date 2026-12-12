namespace SpaceBattle.Server;

public enum ServerEndpointErrorKind
{
    BadRequest,
    Unauthorized,
    NotFound,
    Overloaded
}

/// <summary>Transport-neutral endpoint failure mapped to HTTP by adapters.</summary>
public sealed class ServerEndpointException(
    ServerEndpointErrorKind kind,
    string message) : Exception(message)
{
    public ServerEndpointErrorKind Kind { get; } = kind;
}
