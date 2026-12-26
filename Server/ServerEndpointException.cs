namespace SpaceBattle.Server;

public enum ServerEndpointErrorKind
{
    BadRequest,
    Unauthorized,
    Forbidden,
    NotFound,
    Conflict,
    Overloaded,
    RateLimited
}

/// <summary>Transport-neutral endpoint failure mapped to HTTP by adapters.</summary>
public sealed class ServerEndpointException(
    ServerEndpointErrorKind kind,
    string message) : Exception(message)
{
    public ServerEndpointErrorKind Kind { get; } = kind;
}
