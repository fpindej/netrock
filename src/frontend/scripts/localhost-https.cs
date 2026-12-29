#:sdk Microsoft.NET.Sdk.Web
#:package Yarp.ReverseProxy@2.3.0
#:property PublishAot=false

using Yarp.ReverseProxy.Forwarder;

// Optional HTTPS for an already running local frontend. Kestrel uses the
// ASP.NET Core development certificate without exporting its private key.
if (args.Length != 1 || !int.TryParse(args[0], out var port) || port is < 1 or > 65522)
{
    Console.Error.WriteLine("Usage: dotnet run --file src/frontend/scripts/localhost-https.cs -- <frontend-port>");
    return 1;
}

var httpsPort = port + 13;
var origin = $"https://localhost:{httpsPort}";
var upstream = $"http://localhost:{port}";
var builder = WebApplication.CreateBuilder();
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.WebHost.ConfigureKestrel(server => server.ListenLocalhost(httpsPort, endpoint => endpoint.UseHttps()));
builder.Services.AddHttpForwarder();
var app = builder.Build();
var forwarder = app.Services.GetRequiredService<IHttpForwarder>();
using var client = new HttpMessageInvoker(new SocketsHttpHandler
{
    UseProxy = false,
    UseCookies = false,
    AllowAutoRedirect = false
});

app.UseWebSockets(); // Vite live reload
app.Run(async context =>
{
    var request = context.Request;
    var hasOrigin = request.Headers.ContainsKey("Origin");
    // Only translate our own origin for the HTTP dev server's same-origin checks.
    if (request.Host != new HostString("localhost", httpsPort) ||
        (hasOrigin && request.Headers.Origin != origin))
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }

    if (hasOrigin)
    {
        request.Headers.Origin = upstream;
    }
    await forwarder.SendAsync(context, upstream, client, ForwarderRequestConfig.Empty, HttpTransformer.Default);
});

app.Lifetime.ApplicationStarted.Register(() => Console.WriteLine($"Open {origin}/login"));
await app.RunAsync();
return 0;
