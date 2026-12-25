using System.Text;
using SpaceBattle.Server;
using SpaceBattle.Server.Host;

var builder = WebApplication.CreateBuilder(args);

var options = builder.Configuration.GetSection("Server").Get<ServerOptions>() ?? ServerOptions.Default;
var hostApp = new ServerHostApp(options);

builder.Services.AddSingleton(hostApp);
builder.WebHost.ConfigureKestrel(kestrel =>
{
    kestrel.Limits.MaxRequestBodySize = options.Limits.MaxMessageBytes;
});

var app = builder.Build();
hostApp.Start();

app.Lifetime.ApplicationStopping.Register(() => hostApp.Stop());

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
