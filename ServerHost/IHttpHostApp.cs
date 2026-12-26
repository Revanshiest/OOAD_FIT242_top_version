using SpaceBattle.Server;

namespace SpaceBattle.Server.Host;

public interface IHttpHostApp : IDisposable
{
    void Start();

    HttpResponseData HandleHttp(HttpRequestData request);

    DrainResult Stop(TimeSpan? timeout = null);
}
