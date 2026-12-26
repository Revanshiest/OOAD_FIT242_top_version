using System.Text;
using SpaceBattle.Server;
using SpaceBattle.Server.Host;

var builder = WebApplication.CreateBuilder(args);

var options = builder.Configuration.GetSection("Server").Get<ServerOptions>() ?? ServerOptions.Default;
var clusterConfig = builder.Configuration.GetSection("Cluster").Get<ClusterConfig>() ?? new ClusterConfig();
IHttpHostApp hostApp;
if (string.Equals(clusterConfig.Mode, "Node", StringComparison.OrdinalIgnoreCase))
{
    hostApp = new NodeHostApp(options, clusterConfig.NodeId);
}
else if (string.Equals(clusterConfig.Mode, "Gateway", StringComparison.OrdinalIgnoreCase))
{
    hostApp = new GatewayHostApp(clusterConfig, options);
}
else
{
    hostApp = new ServerHostApp(options);
}

builder.Services.AddSingleton<IHttpHostApp>(hostApp);
builder.WebHost.ConfigureKestrel(kestrel =>
{
    kestrel.Limits.MaxRequestBodySize = Math.Max(options.Limits.MaxMessageBytes, 16 * 1024 * 1024);
});

var app = builder.Build();
hostApp.Start();

app.Lifetime.ApplicationStopping.Register(() => hostApp.Stop());
app.Lifetime.ApplicationStopped.Register(hostApp.Dispose);

app.MapFallback(async context =>
{
    string body;
    using (var reader = new StreamReader(context.Request.Body, Encoding.UTF8))
    {
        body = await reader.ReadToEndAsync(context.RequestAborted);
    }

    var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    foreach (var header in context.Request.Headers)
    {
        headers[header.Key] = header.Value.ToString();
    }

    var path = context.Request.Path.Value + context.Request.QueryString.Value;
    var response = hostApp.HandleHttp(new HttpRequestData(context.Request.Method, path, headers, body));

    context.Response.StatusCode = response.StatusCode;
    if (!string.IsNullOrEmpty(response.Body))
    {
        context.Response.ContentType = "application/json; charset=utf-8";
        await context.Response.WriteAsync(response.Body, Encoding.UTF8, context.RequestAborted);
    }
});

await app.RunAsync();

public partial class Program;
