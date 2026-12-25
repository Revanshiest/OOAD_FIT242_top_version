using System.Net;
using System.Text.Json;

namespace SpaceBattle.Server;

public sealed record HttpRequestData(
    string Method,
    string Path,
    IReadOnlyDictionary<string, string> Headers,
    string Body);

public sealed record HttpResponseData(int StatusCode, string Body);

/// <summary>
/// Pure HTTP-shaped routing layer. A socket host can feed real requests into
/// it without changing endpoint logic.
/// </summary>
public sealed class ServerHttpAdapter
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    };

    private readonly IReadOnlyList<IRouteHandler> _handlers;
    private readonly IReadOnlyList<(Type ExceptionType, Func<Exception, HttpResponseData> Handle)> _exceptionHandlers;
    private readonly int _maxMessageBytes;

    public ServerHttpAdapter(EndpointService service, int maxMessageBytes = 65536)
    {
        ArgumentNullException.ThrowIfNull(service);
        if (maxMessageBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxMessageBytes));
        }

        _maxMessageBytes = maxMessageBytes;
        _handlers =
        [
            new CreateGameHandler(service),
            new JoinGameHandler(service),
            new PostMessageHandler(service),
            new GetStateHandler(service)
        ];
        _exceptionHandlers =
        [
            (typeof(JsonException), ex => Respond(
                HttpStatusCode.BadRequest,
                new { error = $"Invalid JSON: {ex.Message}" })),
            (typeof(ServerEndpointException), ex => Respond(
                ToStatusCode(((ServerEndpointException)ex).Kind),
                new { error = ex.Message }))
        ];
    }

    public HttpResponseData Handle(HttpRequestData request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!string.IsNullOrEmpty(request.Body) &&
            System.Text.Encoding.UTF8.GetByteCount(request.Body) > _maxMessageBytes)
        {
            return Respond(
                HttpStatusCode.RequestEntityTooLarge,
                new { error = $"Request body exceeds maximum size of {_maxMessageBytes} bytes." });
        }

        try
        {
            var segments = SplitPath(request.Path, out var query);

            foreach (var handler in _handlers)
            {
                if (handler.CanHandle(request.Method, segments))
                {
                    return handler.Handle(request, segments, query);
                }
            }

            return Respond(HttpStatusCode.NotFound, new { error = "Route not found." });
        }
        catch (Exception ex)
        {
            foreach (var (exceptionType, handler) in _exceptionHandlers)
            {
                if (exceptionType.IsInstanceOfType(ex))
                {
                    return handler(ex);
                }
            }

            throw;
        }
    }

    private interface IRouteHandler
    {
        bool CanHandle(string method, string[] segments);

        HttpResponseData Handle(
            HttpRequestData request,
            string[] segments,
            IReadOnlyDictionary<string, string> query);
    }

    private sealed class CreateGameHandler(EndpointService service) : IRouteHandler
    {
        public bool CanHandle(string method, string[] segments)
        {
            return IsMethod(method, "POST") && segments.SequenceEqual(["games"]);
        }

        public HttpResponseData Handle(HttpRequestData request, string[] segments, IReadOnlyDictionary<string, string> query)
        {
            return Respond(HttpStatusCode.Created, service.CreateGame());
        }
    }

    private sealed class JoinGameHandler(EndpointService service) : IRouteHandler
    {
        public bool CanHandle(string method, string[] segments)
        {
            return IsMethod(method, "POST") && segments.Length == 3 &&
                   segments[0] == "games" && segments[2] == "join";
        }

        public HttpResponseData Handle(HttpRequestData request, string[] segments, IReadOnlyDictionary<string, string> query)
        {
            return Respond(HttpStatusCode.OK, service.JoinGame(segments[1]));
        }
    }

    private sealed class PostMessageHandler(EndpointService service) : IRouteHandler
    {
        public bool CanHandle(string method, string[] segments)
        {
            return IsMethod(method, "POST") && segments.SequenceEqual(["messages"]);
        }

        public HttpResponseData Handle(HttpRequestData request, string[] segments, IReadOnlyDictionary<string, string> query)
        {
            var (sessionId, token) = RequireSession(request);

            using var document = JsonDocument.Parse(request.Body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw BadRequest("Message body must be a JSON object.");
            }

            if (!root.TryGetProperty("args", out var args))
            {
                throw BadRequest("Field 'args' is required.");
            }

            var envelope = new MessageEnvelope(
                RequireString(root, "messageId"),
                RequireString(root, "gameId"),
                RequireString(root, "commandType"),
                args.Clone());

            return Respond(HttpStatusCode.Accepted, service.PostMessage(sessionId, token, envelope));
        }
    }

    private sealed class GetStateHandler(EndpointService service) : IRouteHandler
    {
        public bool CanHandle(string method, string[] segments)
        {
            return IsMethod(method, "GET") && segments.Length == 3 &&
                   segments[0] == "games" && segments[2] == "state";
        }

        public HttpResponseData Handle(HttpRequestData request, string[] segments, IReadOnlyDictionary<string, string> query)
        {
            long after = 0;
            if (query.TryGetValue("after", out var afterText) && !long.TryParse(afterText, out after))
            {
                throw BadRequest("Query parameter 'after' must be an integer version.");
            }

            var (sessionId, token) = RequireSession(request);
            var result = service.GetState(segments[1], sessionId, token, after);
            return result.Kind == StatePollKind.NotModified
                ? new HttpResponseData(304, "")
                : Respond(HttpStatusCode.OK, result);
        }
    }

    private static (string SessionId, string AccessToken) RequireSession(HttpRequestData request)
    {
        var sessionId = GetHeader(request, "X-Session-Id");
        var authorization = GetHeader(request, "Authorization");

        if (string.IsNullOrWhiteSpace(sessionId) ||
            string.IsNullOrWhiteSpace(authorization) ||
            !authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            throw new ServerEndpointException(
                ServerEndpointErrorKind.Unauthorized,
                "Session id and bearer token are required.");
        }

        var token = authorization["Bearer ".Length..].Trim();
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new ServerEndpointException(
                ServerEndpointErrorKind.Unauthorized,
                "Session id and bearer token are required.");
        }

        return (sessionId, token);
    }

    private static string? GetHeader(HttpRequestData request, string name)
    {
        foreach (var pair in request.Headers)
        {
            if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase))
            {
                return pair.Value;
            }
        }

        return null;
    }

    private static string RequireString(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var value) ||
            value.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(value.GetString()))
        {
            throw BadRequest($"Field '{propertyName}' must be a non-empty string.");
        }

        return value.GetString()!;
    }

    private static string[] SplitPath(string path, out Dictionary<string, string> query)
    {
        query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var queryIndex = path.IndexOf('?');
        var pathPart = queryIndex >= 0 ? path[..queryIndex] : path;

        if (queryIndex >= 0)
        {
            foreach (var pair in path[(queryIndex + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var separator = pair.IndexOf('=');
                if (separator < 0)
                {
                    query[Uri.UnescapeDataString(pair)] = "";
                }
                else
                {
                    query[Uri.UnescapeDataString(pair[..separator])] =
                        Uri.UnescapeDataString(pair[(separator + 1)..]);
                }
            }
        }

        return pathPart.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(Uri.UnescapeDataString)
            .ToArray();
    }

    private static bool IsMethod(string actual, string expected)
    {
        return string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);
    }

    private static HttpResponseData Respond(HttpStatusCode statusCode, object value)
    {
        return new HttpResponseData(
            (int)statusCode,
            JsonSerializer.Serialize(value, JsonOptions));
    }

    private static HttpStatusCode ToStatusCode(ServerEndpointErrorKind kind)
    {
        return kind switch
        {
            ServerEndpointErrorKind.BadRequest => HttpStatusCode.BadRequest,
            ServerEndpointErrorKind.Unauthorized => HttpStatusCode.Unauthorized,
            ServerEndpointErrorKind.NotFound => HttpStatusCode.NotFound,
            ServerEndpointErrorKind.RateLimited => HttpStatusCode.TooManyRequests,
            ServerEndpointErrorKind.Overloaded or _ => HttpStatusCode.ServiceUnavailable
        };
    }

    private static ServerEndpointException BadRequest(string message)
    {
        return new ServerEndpointException(ServerEndpointErrorKind.BadRequest, message);
    }
}
