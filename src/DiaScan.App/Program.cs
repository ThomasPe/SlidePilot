using System.Diagnostics;
using System.Net;
using System.Text.Json.Serialization;
using DiaScan.App;
using DiaScan.App.Components;
using DiaScan.Engine;

var settingsStore = new AppSettingsStore(AppSettingsStore.DefaultPath);
var settings = settingsStore.Current;

string dataRoot = Environment.GetEnvironmentVariable("DIASCAN_DATA") ?? settings.DataRoot;
bool simulator = settings.UseSimulator
                 || args.Contains("--simulator")
                 || Environment.GetEnvironmentVariable("DIASCAN_SIMULATOR") == "1"
                 || !OperatingSystem.IsWindows();
string localUrl = $"http://localhost:{settings.Port}";

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseStaticWebAssets();
builder.WebHost.UseUrls($"http://{(settings.StatusboardInLan ? "0.0.0.0" : "localhost")}:{settings.Port}");

builder.Services.AddSingleton(settingsStore);
builder.Services.AddSingleton(settings.Engine);
builder.Services.AddSingleton(new RunInfo(simulator, localUrl, dataRoot));
builder.Services.AddSingleton(new OrderStore(dataRoot));
builder.Services.AddSingleton(new DurationStats(Path.Combine(dataRoot, "zeiten.json")));
builder.Services.AddSingleton(new EngineLog(Path.Combine(dataRoot, "protokoll")));
builder.Services.AddSingleton(new SimulatorOptions
{
    MagazineCapacity = settings.SimulatorCapacity,
    SlideDelay = TimeSpan.FromSeconds(Math.Max(0, settings.SimulatorSecondsPerSlide))
});
builder.Services.AddSingleton<IDeviceFactory>(sp =>
    simulator ? new SimulatorFactory(sp.GetRequiredService<SimulatorOptions>()) : new UsbDeviceFactory());
builder.Services.AddSingleton<HttpClient>();
builder.Services.AddSingleton<INotifier, WebhookNotifier>();
builder.Services.AddSingleton<ScanEngine>();
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddRazorComponents().AddInteractiveServerComponents();

var app = builder.Build();

// Everything except the status board is for the scan PC only.
app.Use(async (context, next) =>
{
    var remote = context.Connection.RemoteIpAddress;
    bool local = remote is null || IPAddress.IsLoopback(remote);
    // Commands need a custom header. A web page open in a browser on this PC cannot send it cross-site,
    // so it cannot stop a scan or move the magazine behind the user's back.
    if (HttpMethods.IsPost(context.Request.Method) && context.Request.Path.StartsWithSegments("/api")
        && !context.Request.Headers.ContainsKey(Api.CommandHeader))
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        await context.Response.WriteAsJsonAsync(new { error = $"Kopfzeile {Api.CommandHeader} fehlt." });
        return;
    }
    // Only answer local requests that were addressed to this PC by name. Closes the door on a foreign web
    // page that points its own host name at 127.0.0.1 to get past the header check above.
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

app.UseAntiforgery();
app.MapStaticAssets();
Api.Map(app);
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();

var log = app.Services.GetRequiredService<EngineLog>();
log.Add($"DiaScan gestartet. Daten: {dataRoot}. {(simulator ? "Simulator" : "Scanner über USB")}.");
if (settingsStore.LoadError is not null) log.Add(settingsStore.LoadError);
foreach (string error in app.Services.GetRequiredService<OrderStore>().LoadErrors) log.Add($"Auftrag nicht lesbar: {error}");

// Connect in the background so the UI is up even when the scanner is off.
_ = app.Services.GetRequiredService<ScanEngine>().ConnectAsync();

app.Lifetime.ApplicationStarted.Register(() =>
{
    if (!settings.OpenWindow || !OperatingSystem.IsWindows() || args.Contains("--no-window")) return;
    try
    {
        // Edge in app mode: a plain window without tabs or address bar.
        Process.Start(new ProcessStartInfo("msedge", $"--app={localUrl}") { UseShellExecute = true });
    }
    catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
    {
        log.Add($"Fenster konnte nicht geöffnet werden ({ex.Message}). Bitte {localUrl} im Browser öffnen.");
    }
});

app.Run();
