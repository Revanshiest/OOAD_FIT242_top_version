using System.Net;
using System.Text;
using System.Text.Json;
using SpaceBattle.Server;

namespace SpaceBattle.Server.Host;

/// <summary>
/// HTTP transport between the cluster gateway and worker node processes.
/// Uses built-in HttpClient and internal node endpoints.
/// </summary>
public sealed class HttpClusterTransport : IClusterNodeTransport, IDisposable
{
    private readonly HttpClient _client = new() { Timeout = TimeSpan.FromSeconds(30) };
    private readonly Dictionary<string, string> _baseUrls = new(StringComparer.Ordinal);

    public HttpClusterTransport(IEnumerable<ClusterNodeConfig> nodes)
    {
        foreach (var node in nodes)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(node.NodeId);
            ArgumentException.ThrowIfNullOrWhiteSpace(node.BaseUrl);
            if (!_baseUrls.TryAdd(node.NodeId, node.BaseUrl.TrimEnd('/')))
            {
                throw new ArgumentException($"Node '{node.NodeId}' is duplicated.");
            }
        }
    }

    public CreatedGame CreateGame(ShardAddress target, string gameId)
    {
        return Send<CreatedGame>(
            HttpMethod.Post,
            target,
            "/internal/games",
            new CreateGameRequest(gameId, target.ShardId));
    }

    public JoinedSession JoinGame(ShardAddress target, string gameId)
    {
        return Send<JoinedSession>(
            HttpMethod.Post,
            target,
            $"/internal/games/{Uri.EscapeDataString(gameId)}/join");
    }

    public PostMessageResult PostMessage(
        ShardAddress target,
        string sessionId,
        string accessToken,
        MessageEnvelope envelope)
    {
        return Send<PostMessageResult>(
            HttpMethod.Post,
            target,
            "/internal/messages",
            envelope,
            SessionHeaders(sessionId, accessToken));
    }

    public StatePollResult GetState(
        ShardAddress target,
        string gameId,
        string sessionId,
        string accessToken,
        long after)
    {
        return Send<StatePollResult>(
            HttpMethod.Get,
            target,
            $"/internal/games/{Uri.EscapeDataString(gameId)}/state?after={after}",
            headers: SessionHeaders(sessionId, accessToken));
    }

    public GameSnapshot GetSnapshot(
        ShardAddress target,
        string gameId,
        string sessionId,
        string accessToken)
    {
        return Send<GameSnapshot>(
            HttpMethod.Get,
            target,
            $"/internal/games/{Uri.EscapeDataString(gameId)}/snapshot",
            headers: SessionHeaders(sessionId, accessToken));
    }

    public GameStateSnapshot ExportGame(ShardAddress source, string gameId)
    {
        return Send<GameStateSnapshot>(
            HttpMethod.Post,
            source,
            $"/internal/games/{Uri.EscapeDataString(gameId)}/export");
    }

    public void ImportGame(ShardAddress target, GameStateSnapshot state)
    {
        SendNoContent(
            HttpMethod.Post,
            target,
            "/internal/games/import",
            new ImportGameRequest(target.ShardId, state));
    }

    public IReadOnlyList<ShardLoadSnapshot> GetShardLoads(string nodeId)
    {
        return Send<List<ShardLoadSnapshot>>(
            HttpMethod.Get,
            new ShardAddress(nodeId, 0),
            "/internal/loads");
    }

    public void Dispose()
    {
        _client.Dispose();
    }

    private T Send<T>(
        HttpMethod method,
        ShardAddress target,
        string path,
        object? body = null,
        IReadOnlyDictionary<string, string>? headers = null)
    {
        var content = Execute(method, target, path, body, headers);
        return string.IsNullOrEmpty(content)
            ? default!
            : JsonSerializer.Deserialize<T>(content, HostJson.Options)!;
    }

    private void SendNoContent(
        HttpMethod method,
        ShardAddress target,
        string path,
        object? body = null,
        IReadOnlyDictionary<string, string>? headers = null)
    {
        Execute(method, target, path, body, headers);
    }

    private string Execute(
        HttpMethod method,
        ShardAddress target,
        string path,
        object? body,
        IReadOnlyDictionary<string, string>? headers)
    {
        if (!_baseUrls.TryGetValue(target.NodeId, out var baseUrl))
        {
            throw new InvalidOperationException($"Node '{target.NodeId}' is not configured in the gateway.");
        }

        using var request = new HttpRequestMessage(method, new Uri(baseUrl + path));
        if (headers is not null)
        {
            foreach (var pair in headers)
            {
                request.Headers.TryAddWithoutValidation(pair.Key, pair.Value);
            }
        }

        if (body is not null)
        {
            request.Content = new StringContent(
                JsonSerializer.Serialize(body, HostJson.Options),
                Encoding.UTF8,
                "application/json");
        }

        using var response = _client.Send(request);
        var content = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        if (!response.IsSuccessStatusCode)
        {
            throw MapError(response.StatusCode, content);
        }

        return content;
    }

    private static Dictionary<string, string> SessionHeaders(string sessionId, string accessToken)
    {
        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["X-Session-Id"] = sessionId,
            ["Authorization"] = "Bearer " + accessToken
        };
    }

    private static Exception MapError(HttpStatusCode statusCode, string content)
    {
        var message = content;
        try
        {
            using var document = JsonDocument.Parse(content);
            if (document.RootElement.TryGetProperty("error", out var error))
            {
                message = error.GetString() ?? content;
            }
        }
        catch (JsonException)
        {
        }

        return statusCode switch
        {
            HttpStatusCode.BadRequest => new ServerEndpointException(ServerEndpointErrorKind.BadRequest, message),
            HttpStatusCode.Unauthorized => new ServerEndpointException(ServerEndpointErrorKind.Unauthorized, message),
            HttpStatusCode.Forbidden => new ServerEndpointException(ServerEndpointErrorKind.Forbidden, message),
            HttpStatusCode.NotFound => new ServerEndpointException(ServerEndpointErrorKind.NotFound, message),
            HttpStatusCode.Conflict => new ServerEndpointException(ServerEndpointErrorKind.Conflict, message),
            HttpStatusCode.TooManyRequests => new ServerEndpointException(ServerEndpointErrorKind.RateLimited, message),
            HttpStatusCode.ServiceUnavailable => new ServerEndpointException(ServerEndpointErrorKind.Overloaded, message),
            _ => new InvalidOperationException($"Node request failed with {(int)statusCode}: {message}")
        };
    }
}
