using System.Text.Json;
using System.Text.Json.Serialization;
using App;
using SpaceBattle.Lib;
using SpaceBattle.Server;

namespace SpaceBattle.Server.Host;

public sealed record CreateGameRequest(string GameId, int ShardId);

public sealed record ImportGameRequest(int ShardId, GameStateSnapshot State);

public sealed record MigrateGameRequest(string GameId, string NodeId, int ShardId);

public static class HostJson
{
    public static readonly JsonSerializerOptions Options = Create();

    private static JsonSerializerOptions Create()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }
}

public sealed class NodeHostApp : IHttpHostApp
{
    private readonly GameNode _node;

    public NodeHostApp(ServerOptions options, string nodeId)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);
        var serverScope = HostComposition.InitializeServerScope();
        var snapshotBuilder = new GameSnapshotBuilder(
            HostComposition.DefaultAllowedProperties,
            new DefaultSnapshotValueConverter());
        var schemas = CommandSchemaRegistry.Build(
            typeof(MoveCommand).Assembly,
            new MetadataScanner(),
            new NamingConventions());
        var executor = new GameCommandExecutor(
            schemas,
            (key, args) => (SpaceBattle.Lib.ICommand)Ioc.Resolve<App.ICommand>(key, args!));
        var services = new ClusterNodeServices(
            SnapshotBuilder: snapshotBuilder,
            Schemas: schemas,
            PayloadConverter: new CommandPayloadConverter(),
            Executor: executor,
            Clock: () => DateTimeOffset.UtcNow,
            ActivateScope: HostComposition.SetCurrentScope,
            ScopeFactory: () => HostComposition.CreateGameScope(serverScope),
            GetCurrentScope: HostComposition.GetCurrentScope,
            ErrorSink: new BoundedCommandErrorLog());
        _node = new GameNode(nodeId, options, services);
    }

    public void Start()
    {
        _node.Start();
    }

    public HttpResponseData HandleHttp(HttpRequestData request)
    {
        ArgumentNullException.ThrowIfNull(request);
        try
        {
            return Route(request);
        }
        catch (Exception ex)
        {
            return InternalErrors.Map(ex);
        }
    }

    public DrainResult Stop(TimeSpan? timeout = null)
    {
        return _node.Stop(timeout ?? TimeSpan.FromSeconds(5));
    }

    public void Dispose()
    {
        _node.Stop(TimeSpan.FromSeconds(1));
        _node.Dispose();
    }

    private HttpResponseData Route(HttpRequestData request)
    {
        var segments = SplitPath(request.Path, out var query);
        if (segments.Length == 2 && segments[0] == "internal" && segments[1] == "loads" &&
            IsMethod(request, "GET"))
        {
            return Respond(200, _node.GetShardLoads());
        }

        if (segments.Length == 2 && segments[0] == "internal" && segments[1] == "games" &&
            IsMethod(request, "POST"))
        {
            var body = JsonSerializer.Deserialize<CreateGameRequest>(request.Body, HostJson.Options)!;
            return Respond(200, _node.CreateGame(body.GameId, body.ShardId));
        }

        if (segments.Length == 3 && segments[0] == "internal" && segments[1] == "games" &&
            segments[2] == "import" && IsMethod(request, "POST"))
        {
            var body = JsonSerializer.Deserialize<ImportGameRequest>(request.Body, HostJson.Options)!;
            _node.ImportGame(body.State, body.ShardId);
            return new HttpResponseData(204, "");
        }

        if (segments.Length == 2 && segments[0] == "internal" && segments[1] == "messages" &&
            IsMethod(request, "POST"))
        {
            var (sessionId, token) = RequireSession(request);
            var envelope = JsonSerializer.Deserialize<MessageEnvelope>(request.Body, HostJson.Options)!;
            return Respond(202, _node.PostMessage(sessionId, token, envelope));
        }

        if (segments.Length == 4 && segments[0] == "internal" && segments[1] == "games")
        {
            var gameId = segments[2];
            if (segments[3] == "join" && IsMethod(request, "POST"))
            {
                return Respond(200, _node.JoinGame(gameId));
            }

            if (segments[3] == "state" && IsMethod(request, "GET"))
            {
                var after = ParseAfter(query);
                var (sessionId, token) = RequireSession(request);
                return Respond(200, _node.GetState(gameId, sessionId, token, after));
            }

            if (segments[3] == "snapshot" && IsMethod(request, "GET"))
            {
                var (sessionId, token) = RequireSession(request);
                return Respond(200, _node.GetSnapshot(gameId, sessionId, token));
            }

            if (segments[3] == "export" && IsMethod(request, "POST"))
            {
                return Respond(200, _node.ExportGame(gameId));
            }
        }

        return new HttpResponseData(404, "{\"error\":\"Internal route not found.\"}");
    }

    private static (string SessionId, string Token) RequireSession(HttpRequestData request)
    {
        var sessionId = Header(request, "X-Session-Id");
        var authorization = Header(request, "Authorization");
        if (string.IsNullOrWhiteSpace(sessionId) ||
            authorization is null ||
            !authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            throw new ServerEndpointException(
                ServerEndpointErrorKind.Unauthorized,
                "Session id and bearer token are required.");
        }

        return (sessionId, authorization["Bearer ".Length..].Trim());
    }

    private static string? Header(HttpRequestData request, string name)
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

    private static long ParseAfter(IReadOnlyDictionary<string, string> query)
    {
        if (!query.TryGetValue("after", out var text))
        {
            return 0;
        }

        if (!long.TryParse(text, out var after))
        {
            throw new ServerEndpointException(
                ServerEndpointErrorKind.BadRequest,
                "Query parameter 'after' must be an integer version.");
        }

        return after;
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

    private static bool IsMethod(HttpRequestData request, string method)
    {
        return string.Equals(request.Method, method, StringComparison.OrdinalIgnoreCase);
    }

    private static HttpResponseData Respond(int statusCode, object value)
    {
        return new HttpResponseData(statusCode, JsonSerializer.Serialize(value, HostJson.Options));
    }
}

public static class InternalErrors
{
    public static HttpResponseData Map(Exception exception)
    {
        if (exception is ServerEndpointException endpointError)
        {
            var status = endpointError.Kind switch
            {
                ServerEndpointErrorKind.BadRequest => 400,
                ServerEndpointErrorKind.Unauthorized => 401,
                ServerEndpointErrorKind.Forbidden => 403,
                ServerEndpointErrorKind.NotFound => 404,
                ServerEndpointErrorKind.Conflict => 409,
                ServerEndpointErrorKind.RateLimited => 429,
                ServerEndpointErrorKind.Overloaded => 503,
                _ => 500
            };
            return new HttpResponseData(
                status,
                JsonSerializer.Serialize(new { error = endpointError.Message }, HostJson.Options));
        }

        var badRequest = exception is JsonException ||
                         exception is ArgumentException ||
                         exception is FormatException;
        return new HttpResponseData(
            badRequest ? 400 : 500,
            JsonSerializer.Serialize(new { error = exception.Message }, HostJson.Options));
    }
}
