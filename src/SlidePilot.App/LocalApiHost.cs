using System.Net;
using System.Text.Json.Serialization;
using SlidePilot.Engine;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace SlidePilot.App;

/// <summary>
/// Ultra-light embedded Kestrel host (no Blazor, no SignalR) serving the local command API
/// for CLI / MCP automation and the read-only LAN status board at /status.
/// </summary>
public sealed class LocalApiHost : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly Task _runTask;

    private LocalApiHost(WebApplication app, Task runTask)
    {
        _app = app;
        _runTask = runTask;
    }

    public static LocalApiHost Start(
        AppSettingsStore settingsStore,
        RunInfo runInfo,
        OrderStore orderStore,
        ScanEngine engine,
        EngineLog log,
        SimulatorOptions simulatorOptions)
    {
        var settings = settingsStore.Current;
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls($"http://{(settings.StatusboardInLan ? "0.0.0.0" : "localhost")}:{settings.Port}");

        builder.Services.AddSingleton(settingsStore);
        builder.Services.AddSingleton(settings.Engine);
        builder.Services.AddSingleton(runInfo);
        builder.Services.AddSingleton(orderStore);
        builder.Services.AddSingleton(engine);
        builder.Services.AddSingleton(log);
        builder.Services.AddSingleton(simulatorOptions);
        builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));

        var app = builder.Build();

        app.Use(async (context, next) =>
        {
            var remote = context.Connection.RemoteIpAddress;
            bool local = remote is null || IPAddress.IsLoopback(remote);
            if (HttpMethods.IsPost(context.Request.Method) && context.Request.Path.StartsWithSegments("/api")
                && !context.Request.Headers.ContainsKey(Api.CommandHeader)
                && !context.Request.Headers.ContainsKey(Api.LegacyCommandHeader))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsJsonAsync(new { error = $"Kopfzeile {Api.CommandHeader} fehlt." });
                return;
            }
            bool localHost = context.Request.Host.Host is "localhost" or "127.0.0.1" or "[::1]" or "::1";
            if ((local && localHost) || Api.IsPublic(context.Request.Path))
            {
                await next();
                return;
            }
            if (context.Request.Path == "/")
            {
                context.Response.Redirect("/status");
                return;
            }
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            context.Response.ContentType = "text/plain; charset=utf-8";
            await context.Response.WriteAsync("Nur am Scan-PC verfügbar. Das Statusboard liegt unter /status.");
        });

        Api.Map(app);
        var runTask = app.RunAsync();
        return new LocalApiHost(app, runTask);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await _app.StopAsync(cts.Token);
            await _runTask;
        }
        catch (Exception)
        {
            // Ignore shutdown cancellation noise.
        }
        await _app.DisposeAsync();
    }
}
