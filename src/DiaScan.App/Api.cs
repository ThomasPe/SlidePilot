using DiaScan.Engine;

namespace DiaScan.App;

public sealed record StatusDto(
    string State, string PauseReason, string Message, string? OrderId, string? Customer, int? MagazineNumber, string? Magazine,
    int Position, int Capacity, int Scanned, int Empty, double SlideProgress, DateTimeOffset? FinishAt, int? RemainingMinutes,
    double? SecondsPerSlide, bool DeviceConnected, string Device, bool Simulator, int OrderDone, int OrderTotal,
    int? LastPosition, DateTimeOffset Time);

public sealed record NewOrderRequest(string Customer, int? Dpi);
public sealed record NewMagazineRequest(string Name, int Capacity);

/// <summary>Local HTTP interface for the CLI, scripts and the status board.</summary>
public static class Api
{
    /// <summary>Required on every POST to /api.</summary>
    public const string CommandHeader = "X-DiaScan";

    /// <summary>Paths other devices in the network may read. Everything else is loopback only.</summary>
    public static bool IsPublic(PathString path) =>
        path == "/status" || path == "/api/status" || path == "/api/status/bild";

    public static StatusDto BuildStatus(ScanEngine engine, OrderStore store)
    {
        var s = engine.GetStatus();
        var order = s.OrderId is null ? null : store.Find(s.OrderId);
        int? minutes = s.FinishAt is null ? null : (int)Math.Ceiling(Math.Max(0, (s.FinishAt.Value - DateTimeOffset.Now).TotalMinutes));
        return new StatusDto(
            s.State.ToString(), s.PauseReason.ToString(), s.Message, s.OrderId, s.Customer, s.MagazineNumber, s.MagazineName,
            s.Position, s.Capacity, s.Scanned, s.Empty, Math.Round(s.SlideProgress, 2), s.FinishAt, minutes,
            s.SecondsPerSlide, s.DeviceConnected, s.DeviceName, s.Simulator, order?.HandledSlots ?? 0, order?.TotalSlots ?? 0,
            s.LastScannedPosition, DateTimeOffset.Now);
    }

    public static void Map(WebApplication app)
    {
        app.MapGet("/status", () => Results.Content(Statusboard.Html, "text/html; charset=utf-8"));
        app.MapGet("/api/status", (ScanEngine engine, OrderStore store) => BuildStatus(engine, store));
        app.MapGet("/api/status/bild", (ScanEngine engine, OrderStore store) =>
        {
            var s = engine.GetStatus();
            var order = s.OrderId is null ? null : store.Find(s.OrderId);
            var mag = s.MagazineNumber is null ? null : order?.Magazine(s.MagazineNumber.Value);
            if (order is null || mag is null || s.LastScannedPosition is null) return Results.NotFound();
            string path = store.PreviewPath(order, mag, s.LastScannedPosition.Value);
            return File.Exists(path) ? Results.File(path, "image/jpeg") : Results.NotFound();
        });

        app.MapGet("/api/orders", (OrderStore store) => store.Orders.Select(Summary));
        app.MapGet("/api/orders/{id}", (string id, OrderStore store) =>
            store.Find(id) is { } o ? Results.Ok(o) : Results.NotFound(new { error = "Auftrag nicht gefunden." }));
        app.MapPost("/api/orders", (NewOrderRequest req, OrderStore store, AppSettingsStore settings) => Try(() =>
        {
            var s = settings.Current.Defaults.Clone();
            if (req.Dpi is not null) s.Dpi = ValidDpi(req.Dpi.Value);
            return Summary(store.Create(req.Customer, s));
        }));
        app.MapPost("/api/orders/{id}/magazines", (string id, NewMagazineRequest req, OrderStore store) => Try(() =>
        {
            var order = store.Find(id) ?? throw new ArgumentException("Auftrag nicht gefunden.");
            var mag = store.AddMagazine(order, req.Name, req.Capacity);
            return new { mag.Number, mag.Name, mag.Capacity };
        }));
        app.MapPost("/api/orders/{id}/magazines/{number:int}/start", (string id, int number, ScanEngine engine) => Try(() =>
        {
            engine.StartMagazine(id, number);
            return new { ok = true };
        }));
        app.MapPost("/api/orders/{id}/magazines/{number:int}/slides/{position:int}/rescan",
            (string id, int number, int position, ScanEngine engine) => TryAsync(async () =>
            {
                await engine.RescanAsync(id, number, position, keepIfEmpty: false);
                return new { ok = true };
            }));

        app.MapPost("/api/scan/pause", (ScanEngine engine) => Try(() =>
        {
            engine.RequestPause();
            return new { ok = true };
        }));
        app.MapPost("/api/scan/resume", (string? mode, ScanEngine engine) => Try(() =>
        {
            engine.Resume(mode == "skip" ? ResumeMode.SkipCurrent : ResumeMode.RetryCurrent);
            return new { ok = true };
        }));
        app.MapPost("/api/scan/stop", (ScanEngine engine) => Try(() =>
        {
            engine.Stop();
            return new { ok = true };
        }));

        app.MapPost("/api/device/connect", async (ScanEngine engine) =>
            await engine.ConnectAsync() is { } error ? Results.BadRequest(new { error }) : Results.Ok(new { ok = true }));
        app.MapPost("/api/device/next", (ScanEngine engine) => TryAsync(() => engine.DeviceCommandAsync((d, ct) => d.NextSlideAsync(ct))));
        app.MapPost("/api/device/prev", (ScanEngine engine) => TryAsync(() => engine.DeviceCommandAsync((d, ct) => d.PreviousSlideAsync(ct))));
        app.MapPost("/api/device/goto", (int pos, ScanEngine engine) => TryAsync(() => engine.DeviceCommandAsync((d, ct) => d.GoToSlideAsync(pos, ct))));
        app.MapPost("/api/device/reload", (ScanEngine engine) => TryAsync(() => engine.DeviceCommandAsync((d, ct) => d.ReloadMagazineAsync(ct))));
        app.MapPost("/api/device/calibrate", (ScanEngine engine) => Try(() =>
        {
            engine.RequestCalibration();
            return new { ok = true };
        }));
        app.MapGet("/api/log", (EngineLog log, int? lines) => log.Tail(Math.Clamp(lines ?? 100, 1, 500)));

        // Fault injection for the simulator, so every error path can be played through without a scanner.
        app.MapPost("/api/sim/{kind}", (string kind, int pos, RunInfo run, SimulatorOptions sim) => Try(() =>
        {
            if (!run.Simulator) throw new InvalidOperationException("Nur im Simulator verfügbar.");
            var set = kind switch
            {
                "stau" => sim.JamAt,
                "lesefehler" => sim.ScanErrorAt,
                "leer" => sim.EmptyAt,
                "dunkel" => sim.DarkAt,
                _ => throw new ArgumentException("Unbekannt. Möglich: stau, lesefehler, leer, dunkel.")
            };
            lock (sim) set.Add(pos);
            return new { ok = true };
        }));

        app.MapGet("/media/{id}/{number:int}/{position:int}/{kind}", (string id, int number, int position, string kind, OrderStore store) =>
        {
            var order = store.Find(id);
            var mag = order?.Magazine(number);
            if (order is null || mag is null || position < 1 || position > mag.Capacity) return Results.NotFound();
            string path = kind switch
            {
                "klein" => store.ThumbPath(order, mag, position),
                "vorschau" => store.PreviewPath(order, mag, position),
                "voll" => store.JpegPath(order, mag, position),
                _ => ""
            };
            return path.Length > 0 && File.Exists(path) ? Results.File(path, "image/jpeg") : Results.NotFound();
        });
    }

    public static int ValidDpi(int dpi) =>
        dpi is 250 or 500 or 1000 or 2500 or 5000 ? dpi : throw new ArgumentException("Auflösung muss 250, 500, 1000, 2500 oder 5000 dpi sein.");

    private static object Summary(Order o) => new
    {
        o.Id,
        o.Customer,
        o.CreatedAt,
        o.Settings.Dpi,
        Slots = o.TotalSlots,
        Done = o.HandledSlots,
        Files = o.FileCount,
        Magazines = o.Magazines.Select(m => new
        {
            m.Number, m.Name, m.Capacity, State = m.State.ToString(), Scanned = m.ScannedCount, Empty = m.EmptyCount, Failed = m.FailedCount
        })
    };

    private static IResult Try<T>(Func<T> action)
    {
        try
        {
            return Results.Ok(action());
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
    }

    private static async Task<IResult> TryAsync<T>(Func<Task<T>> action)
    {
        try
        {
            return Results.Ok(await action());
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or TransportException or DeviceUnavailableException or ScanFailedException)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
    }
}

/// <summary>Read-only status page for phones in the local network. Plain HTML, polls /api/status.</summary>
public static class Statusboard
{
    public const string Html = """
        <!doctype html>
        <html lang="de">
        <head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <title>DiaScan Status</title>
        <style>
        body{margin:0;background:#111417;color:#E8ECF1;font:16px/1.4 system-ui,"Segoe UI",sans-serif}
        main{max-width:560px;margin:0 auto;padding:20px 16px;display:flex;flex-direction:column;gap:16px}
        h1{margin:0;font-size:20px}
        .card{background:#1C2127;border:1px solid #2A313A;border-radius:10px;padding:16px;display:flex;flex-direction:column;gap:8px}
        .muted{color:#A3ADBA;font-size:14px}
        .big{font-size:44px;font-weight:700;line-height:1.05}
        .bar{height:8px;border-radius:4px;background:#2A313A}.bar div{height:8px;border-radius:4px;background:#6CB4FF;width:0}
        .badge{align-self:flex-start;padding:4px 12px;border-radius:999px;font-weight:600;font-size:14px;background:#2A313A}
        .run{background:#6CB4FF;color:#0B1620}.pause{background:#33270F;color:#FFE0A3;border:1px solid #6B5220}
        .alert{background:#33270F;border-color:#6B5220;color:#FFE0A3}
        img{width:100%;border-radius:8px;display:none;background:#0A0C0E}
        .row{display:flex;gap:16px}.row .card{flex:1}
        </style>
        </head>
        <body>
        <main>
        <h1>DiaScan</h1>
        <span id="badge" class="badge">lädt</span>
        <div id="alert" class="card alert" hidden></div>
        <div class="card"><span class="muted" id="where">Kein Magazin aktiv</span>
        <div class="big"><span id="pos">–</span> <span class="muted" id="cap"></span></div>
        <div class="bar"><div id="bar"></div></div><span class="muted" id="counts"></span></div>
        <div class="row"><div class="card"><span class="muted">Magazin fertig um</span><div class="big" id="finish">–</div><span class="muted" id="left"></span></div></div>
        <div class="card"><span class="muted">Letztes Dia</span><img id="img" alt="Zuletzt gescanntes Dia"></div>
        <div class="card"><span class="muted">Auftrag</span><span id="order">–</span><span class="muted" id="device"></span></div>
        </main>
        <script>
        const $ = id => document.getElementById(id);
        let lastImg = "";
        async function tick() {
          try {
            const s = await (await fetch("/api/status", {cache: "no-store"})).json();
            const run = s.state === "Scanning", pause = s.state === "Paused";
            $("badge").textContent = run ? "läuft" : pause ? "pausiert" : "bereit";
            $("badge").className = "badge" + (run ? " run" : pause ? " pause" : "");
            $("alert").hidden = !(pause && s.message);
            $("alert").textContent = s.message || "";
            const active = run || pause;
            $("where").textContent = active ? `${s.customer} · ${s.magazine}` : "Kein Magazin aktiv";
            $("pos").textContent = active ? s.position : "–";
            $("cap").textContent = active ? `von ${s.capacity}` : "";
            const done = s.scanned + s.empty;
            $("bar").style.width = active && s.capacity ? Math.round(100 * (done + s.slideProgress) / s.capacity) + "%" : "0";
            $("counts").textContent = active ? `${s.scanned} Dias gesichert · ${s.empty} leer` : "";
            $("finish").textContent = s.finishAt ? new Date(s.finishAt).toLocaleTimeString("de-DE", {hour: "2-digit", minute: "2-digit"}) : "–";
            $("left").textContent = s.remainingMinutes != null ? `noch ${s.remainingMinutes} min` : pause ? "Schätzung läuft nach dem Fortsetzen weiter" : "";
            $("order").textContent = s.customer ? `${s.customer}: ${s.orderDone} von ${s.orderTotal} Fächern` : "–";
            $("device").textContent = (s.deviceConnected ? "Scanner verbunden: " : "Scanner: ") + s.device;
            const key = `${s.orderId}/${s.magazineNumber}/${s.lastPosition}`;
            if (s.lastPosition && key !== lastImg) { lastImg = key; $("img").src = "/api/status/bild?" + encodeURIComponent(key); $("img").style.display = "block"; }
          } catch { $("badge").textContent = "keine Verbindung"; $("badge").className = "badge pause"; }
        }
        tick(); setInterval(tick, 2000);
        </script>
        </body>
        </html>
        """;
}
