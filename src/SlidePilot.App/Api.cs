using System.IO;
using SlidePilot.Engine;
using SlidePilot.Engine.Imaging;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace SlidePilot.App;

public sealed record StatusSettingsDto(
    int Dpi, string Dust, int JpegQuality, string JpegSubsampling,
    bool AutoExposure, bool AutoContrast, bool AutoBalance, bool AutoCrop, bool KeepRaw);

public sealed record StatusDto(
    string State, string PauseReason, string Message, string? OrderId, string? Customer, int? MagazineNumber, string? Magazine,
    int Position, int Capacity, int Scanned, int Empty, double SlideProgress, DateTimeOffset? FinishAt, int? RemainingMinutes,
    double? SecondsPerSlide, bool DeviceConnected, string Device, bool Simulator, int OrderDone, int OrderTotal,
    int? LastPosition, DateTimeOffset? LastCalibratedAt, int? ScannerPosition, bool IsCalibrating, string? PendingCalibrationReason,
    StatusSettingsDto Settings, string Language, DateTimeOffset Time);

public sealed record NewOrderRequest(string Customer, int? Dpi);
public sealed record NewMagazineRequest(string Name, int Capacity);
public sealed record RenameMagazineRequest(string Name);
public sealed record RotateBatchRequest(List<SlideRotationItem> Items, bool AutoRotated = false);

public sealed record StartBatchRequest(
    string? Name,
    int Capacity,
    string? Group = null,
    int? Dpi = null,
    string? Dust = null,
    int? JpegQuality = null,
    string? JpegSubsampling = null,
    bool? AutoExposure = null,
    bool? AutoContrast = null,
    bool? AutoBalance = null,
    bool? AutoCrop = null,
    bool? KeepRaw = null);

/// <summary>Local HTTP interface for the CLI, MCP server, scripts and the LAN status board.</summary>
public static class Api
{
    /// <summary>Required on every POST to /api.</summary>
    public const string CommandHeader = "X-SlidePilot";
    public const string LegacyCommandHeader = "X-DiaScan";

    /// <summary>Paths other devices in the network may read. Everything else is loopback only.</summary>
    public static bool IsPublic(PathString path) =>
        path == "/status" || path == "/api/status" || path == "/api/status/bild" || path == "/favicon.ico";

    public static StatusDto BuildStatus(ScanEngine engine, OrderStore store, AppSettingsStore? settingsStore = null)
    {
        var s = engine.GetStatus();
        var order = s.OrderId is null ? null : store.Find(s.OrderId);
        var activeSettings = order?.Settings ?? settingsStore?.Current.Defaults ?? new ScanSettings();
        var settingsDto = new StatusSettingsDto(
            activeSettings.Dpi,
            activeSettings.Dust.ToString(),
            activeSettings.JpegQuality,
            activeSettings.JpegSubsampling.ToString(),
            activeSettings.AutoExposure,
            activeSettings.AutoContrast,
            activeSettings.AutoBalance,
            activeSettings.AutoCrop,
            activeSettings.KeepRaw);
        string language = settingsStore?.Current.Language ?? "system";
        int? minutes = s.FinishAt is null ? null : (int)Math.Ceiling(Math.Max(0, (s.FinishAt.Value - DateTimeOffset.Now).TotalMinutes));
        return new StatusDto(
            s.State.ToString(), s.PauseReason.ToString(), s.Message, s.OrderId, s.Customer, s.MagazineNumber, s.MagazineName,
            s.Position, s.Capacity, s.Scanned, s.Empty, Math.Round(s.SlideProgress, 2), s.FinishAt, minutes,
            s.SecondsPerSlide, s.DeviceConnected, s.DeviceName, s.Simulator, order?.HandledSlots ?? 0, order?.TotalSlots ?? 0,
            s.LastScannedPosition, s.LastCalibratedAt, s.ScannerPosition, s.IsCalibrating, s.PendingCalibrationReason,
            settingsDto, language, DateTimeOffset.Now);
    }

    public static void Map(WebApplication app)
    {
        app.MapGet("/", () => Results.Redirect("/status"));
        app.MapGet("/favicon.ico", () =>
        {
            var res = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Assets/SlidePilot.ico", UriKind.Absolute));
            if (res is null) return Results.NotFound();
            using var s = res.Stream;
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            return Results.File(ms.ToArray(), "image/x-icon");
        });
        app.MapGet("/status", () => Results.Content(Statusboard.Html, "text/html; charset=utf-8"));
        app.MapGet("/api/status", (ScanEngine engine, OrderStore store, AppSettingsStore settingsStore) =>
            BuildStatus(engine, store, settingsStore));
        app.MapGet("/api/status/bild", (ScanEngine engine, OrderStore store) =>
        {
            var s = engine.GetStatus();
            var order = s.OrderId is null ? null : store.Find(s.OrderId);
            var mag = s.MagazineNumber is null ? null : order?.Magazine(s.MagazineNumber.Value);
            if (order is null || mag is null || s.LastScannedPosition is null) return Results.NotFound();
            string path = store.PreviewPath(order, mag, s.LastScannedPosition.Value);
            return File.Exists(path) ? Results.File(path, "image/jpeg") : Results.NotFound();
        });

        // Batch-first endpoints (for CLI, MCP, scripts)
        app.MapGet("/api/magazines", (OrderStore store) =>
            store.Orders.SelectMany(o => o.Magazines.OrderByDescending(m => m.Number).Select(m => new
            {
                OrderId = o.Id,
                Group = o.Customer,
                m.Number,
                m.Name,
                m.Capacity,
                EffectiveCount = m.EffectiveCount,
                State = m.State.ToString(),
                Scanned = m.ScannedCount,
                Empty = m.EmptyCount,
                Failed = m.FailedCount,
                AutoRotated = m.AutoRotatedCount,
                HasRaw = m.HasAnyRaw,
                Dpi = o.Settings.Dpi,
                Dust = o.Settings.Dust.ToString(),
                Folder = store.MagazineDir(o, m),
                m.StartedAt,
                m.FinishedAt
            })));

        app.MapPost("/api/batch/start", (StartBatchRequest req, OrderStore store, AppSettingsStore settingsStore, ScanEngine engine) => Try(() =>
        {
            string group = string.IsNullOrWhiteSpace(req.Group) ? settingsStore.Current.DefaultBatchGroup : req.Group.Trim();
            var scanSettings = settingsStore.Current.Defaults.Clone();
            if (req.Dpi is not null) scanSettings.Dpi = ValidDpi(req.Dpi.Value);
            if (!string.IsNullOrWhiteSpace(req.Dust) && Enum.TryParse<DustLevel>(req.Dust, true, out var d)) scanSettings.Dust = d;
            if (req.JpegQuality is not null) scanSettings.JpegQuality = Math.Clamp(req.JpegQuality.Value, 1, 100);
            if (!string.IsNullOrWhiteSpace(req.JpegSubsampling)) scanSettings.JpegSubsampling = ParseSubsampling(req.JpegSubsampling);
            if (req.AutoExposure is not null) scanSettings.AutoExposure = req.AutoExposure.Value;
            if (req.AutoContrast is not null) scanSettings.AutoContrast = req.AutoContrast.Value;
            if (req.AutoBalance is not null) scanSettings.AutoBalance = req.AutoBalance.Value;
            if (req.AutoCrop is not null) scanSettings.AutoCrop = req.AutoCrop.Value;
            if (req.KeepRaw is not null) scanSettings.KeepRaw = req.KeepRaw.Value;

            var order = store.GetOrCreateBatchGroup(group, scanSettings);
            order.Settings = scanSettings;
            store.Save(order);

            string magName = string.IsNullOrWhiteSpace(req.Name) ? store.SuggestNextMagazineName(group) : req.Name.Trim();
            int cap = req.Capacity > 0 ? req.Capacity : Math.Clamp(settingsStore.Current.DefaultCapacity, 1, 200);
            settingsStore.Current.Defaults = scanSettings.Clone();
            settingsStore.Current.DefaultCapacity = Math.Clamp(cap, 1, 200);
            settingsStore.Save();
            var mag = store.AddMagazine(order, magName, cap);
            engine.StartMagazine(order.Id, mag.Number);
            return new
            {
                OrderId = order.Id,
                Group = order.Customer,
                mag.Number,
                mag.Name,
                mag.Capacity,
                Folder = store.MagazineDir(order, mag)
            };
        }));

        app.MapGet("/api/orders", (OrderStore store) => store.Orders.Select(Summary));
        app.MapGet("/api/orders/{id}", (string id, OrderStore store) =>
            store.Find(id) is { } o ? Results.Ok(o) : Results.NotFound(new { error = "Stapel nicht gefunden." }));
        app.MapPost("/api/orders", (NewOrderRequest req, OrderStore store, AppSettingsStore settings) => Try(() =>
        {
            var s = settings.Current.Defaults.Clone();
            if (req.Dpi is not null) s.Dpi = ValidDpi(req.Dpi.Value);
            return Summary(store.Create(req.Customer, s));
        }));
        app.MapPost("/api/orders/{id}/magazines", (string id, NewMagazineRequest req, OrderStore store) => Try(() =>
        {
            var order = store.Find(id) ?? throw new ArgumentException("Stapel nicht gefunden.");
            var mag = store.AddMagazine(order, req.Name, req.Capacity);
            return new { mag.Number, mag.Name, mag.Capacity };
        }));
        app.MapPost("/api/orders/{id}/magazines/{number:int}/start", (string id, int number, ScanEngine engine) => Try(() =>
        {
            engine.StartMagazine(id, number);
            return new { ok = true };
        }));
        app.MapPost("/api/orders/{id}/magazines/{number:int}/review", (string id, int number, bool? done, ScanEngine engine) => Try(() =>
        {
            engine.SetReviewed(id, number, done ?? true);
            return new { ok = true, done = done ?? true };
        }));
        app.MapPost("/api/orders/{id}/magazines/{number:int}/purge-raw", (string id, int number, bool? includePreviews, ScanEngine engine) => Try(() =>
        {
            var res = engine.PurgeRawFiles(id, number, includePreviews ?? true);
            return new { ok = true, filesDeleted = res.FilesDeleted, bytesFreed = res.BytesFreed };
        }));
        app.MapPost("/api/orders/{id}/magazines/{number:int}/rename", (string id, int number, RenameMagazineRequest req, OrderStore store, ScanEngine engine) => Try(() =>
        {
            string renamed = engine.RenameMagazine(id, number, req.Name);
            var order = store.Find(id)!;
            var mag = order.Magazine(number)!;
            return new { ok = true, number, name = renamed, folder = store.MagazineDir(order, mag) };
        }));
        app.MapPost("/api/orders/{id}/magazines/{number:int}/remove-from-list", (string id, int number, ScanEngine engine) => Try(() =>
        {
            engine.RemoveMagazineFromList(id, number);
            return new { ok = true };
        }));
        app.MapDelete("/api/orders/{id}/magazines/{number:int}", (string id, int number, ScanEngine engine) => Try(() =>
        {
            engine.RemoveMagazineFromList(id, number);
            return new { ok = true };
        }));
        app.MapGet("/api/orders/{id}/magazines/{number:int}/slides", (string id, int number, OrderStore store) =>
        {
            var order = store.Find(id);
            var mag = order?.Magazine(number);
            if (order is null || mag is null) return Results.NotFound(new { error = "Magazin nicht gefunden." });
            return Results.Ok(mag.Slides.Select(sl => new
            {
                sl.Position,
                State = sl.State.ToString(),
                sl.Rotation,
                sl.AutoRotated,
                sl.AutoRotatedFrom,
                sl.Flags,
                sl.Error,
                sl.HasRaw,
                sl.HasInfrared,
                sl.DurationSeconds,
                JpegExists = File.Exists(store.JpegPath(order, mag, sl.Position))
            }));
        });
        app.MapPost("/api/orders/{id}/magazines/{number:int}/slides/{position:int}/rescan",
            (string id, int number, int position, bool? keepIfEmpty, ScanEngine engine) => TryAsync(async () =>
            {
                await engine.RescanAsync(id, number, position, keepIfEmpty ?? false);
                return new { ok = true };
            }));
        app.MapPost("/api/orders/{id}/magazines/{number:int}/slides/{position:int}/scan-current",
            (string id, int number, int position, bool? keepIfEmpty, ScanEngine engine) => TryAsync(async () =>
            {
                await engine.ScanCurrentSlideAsync(id, number, position, keepIfEmpty: keepIfEmpty ?? true);
                return new { ok = true };
            }));
        app.MapGet("/api/orders/{id}/magazines/{number:int}/contact-sheet",
            (string id, int number, int? page, int? perPage, int? cellSize, OrderStore store, HttpResponse response) =>
            {
                var order = store.Find(id);
                var mag = order?.Magazine(number);
                if (order is null || mag is null) return Results.NotFound(new { error = "Magazin nicht gefunden." });
                var sheet = ContactSheetRenderer.Render(store, order, mag, page ?? 1, perPage ?? ContactSheetRenderer.DefaultPerPage, cellSize ?? 220);
                response.Headers["X-Page"] = sheet.Page.ToString();
                response.Headers["X-Total-Pages"] = sheet.TotalPages.ToString();
                response.Headers["X-First-Position"] = sheet.FirstPosition.ToString();
                response.Headers["X-Last-Position"] = sheet.LastPosition.ToString();
                response.Headers["X-Scanned-Positions"] = string.Join(",", sheet.ScannedPositions);
                return Results.File(sheet.JpegBytes, "image/jpeg");
            });
        app.MapPost("/api/orders/{id}/magazines/{number:int}/slides/rotate-batch",
            (string id, int number, RotateBatchRequest req, ScanEngine engine) => TryAsync(async () =>
            {
                if (req.Items is null || req.Items.Count == 0)
                    return new { ok = true, rotated = 0, positions = Array.Empty<int>() };
                var res = await engine.RotateBatchAsync(id, number, req.Items, req.AutoRotated);
                return new { ok = true, rotated = res.RotatedCount, positions = res.Positions.ToArray() };
            }));
        app.MapPost("/api/orders/{id}/magazines/{number:int}/slides/undo-auto-rotate",
            (string id, int number, int? position, ScanEngine engine) => TryAsync(async () =>
            {
                var res = await engine.UndoAutoRotationAsync(id, number, position);
                return new { ok = true, reverted = res.RotatedCount, positions = res.Positions.ToArray() };
            }));
        app.MapPost("/api/orders/{id}/magazines/{number:int}/slides/{position:int}/rotate",
            (string id, int number, int position, int? delta, bool? autoRotated, ScanEngine engine) => TryAsync(async () =>
            {
                int next = await engine.RotateSlideAsync(id, number, position, delta ?? 90, autoRotated ?? false);
                return new { ok = true, rotation = next };
            }));
        app.MapPost("/api/orders/{id}/magazines/{number:int}/slides/{position:int}/empty",
            (string id, int number, int position, ScanEngine engine) => Try(() =>
            {
                engine.MarkEmpty(id, number, position);
                return new { ok = true };
            }));
        app.MapPost("/api/orders/{id}/magazines/{number:int}/slides/{position:int}/redevelop",
            (string id, int number, int position, ScanEngine engine) => TryAsync(async () =>
            {
                await engine.RedevelopAsync(id, number, position);
                return new { ok = true };
            }));

        app.MapPost("/api/scan/pause", (ScanEngine engine) => Try(() =>
        {
            engine.RequestPause();
            return new { ok = true };
        }));
        app.MapPost("/api/scan/resume", (string? mode, ScanEngine engine) => Try(() =>
        {
            var resumeMode = (mode ?? "").Trim().ToLowerInvariant() switch
            {
                "skip" => ResumeMode.SkipCurrent,
                "in-place" or "inplace" or "scan-in-place" => ResumeMode.ScanInPlace,
                _ => ResumeMode.RetryCurrent
            };
            engine.Resume(resumeMode);
            return new { ok = true, mode = resumeMode.ToString() };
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
        app.MapPost("/api/device/set-position", (int pos, ScanEngine engine) => TryAsync(() => engine.DeviceCommandAsync((d, ct) => d.SetPositionCounterAsync(pos, ct))));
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

    public static JpegSubsampling ParseSubsampling(string value) => value.Trim().ToLowerInvariant() switch
    {
        "444" or "4:4:4" or "yuv444" => JpegSubsampling.Yuv444,
        "420" or "4:2:0" or "yuv420" => JpegSubsampling.Yuv420,
        _ => throw new ArgumentException("Farb-Subsampling muss 444 (Yuv444) oder 420 (Yuv420) sein.")
    };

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
        <html lang="en">
        <head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <title>SlidePilot Status</title>
        <style>
        body{margin:0;background:#111417;color:#E8ECF1;font:16px/1.4 system-ui,"Segoe UI",sans-serif}
        main{max-width:560px;margin:0 auto;padding:20px 16px;display:flex;flex-direction:column;gap:16px}
        h1{margin:0;font-size:20px}
        .card{background:#1C2127;border:1px solid #2A313A;border-radius:10px;padding:16px;display:flex;flex-direction:column;gap:8px}
        [hidden]{display:none!important}
        .muted{color:#A3ADBA;font-size:14px}
        .big{font-size:44px;font-weight:700;line-height:1.05}
        .bar{height:8px;border-radius:4px;background:#2A313A}.bar div{height:8px;border-radius:4px;background:#6CB4FF;width:0}
        .badge{align-self:flex-start;padding:4px 12px;border-radius:999px;font-weight:600;font-size:14px;background:#2A313A}
        .run{background:#6CB4FF;color:#0B1620}.pause{background:#33270F;color:#FFE0A3;border:1px solid #6B5220}
        .alert{background:#33270F;border-color:#6B5220;color:#FFE0A3}
        img{width:100%;border-radius:8px;display:none;background:#0A0C0E}
        .row{display:flex;gap:16px}.row .card{flex:1}
        .chips{display:flex;flex-wrap:wrap;gap:6px}
        .chip{background:#252C35;border:1px solid #323B47;border-radius:6px;padding:3px 9px;font-size:13px;color:#DCE3EC}
        .chip.off{opacity:0.45}
        </style>
        </head>
        <body>
        <main>
        <h1>SlidePilot</h1>
        <span id="badge" class="badge">…</span>
        <div id="alert" class="card alert" hidden></div>
        <div class="card"><span class="muted" id="where"></span>
        <div class="big"><span id="pos">–</span> <span class="muted" id="cap"></span></div>
        <div class="bar"><div id="bar"></div></div><span class="muted" id="counts"></span></div>
        <div class="row"><div class="card"><span class="muted" id="finishLbl"></span><div class="big" id="finish">–</div><span class="muted" id="left"></span></div></div>
        <div class="card"><span class="muted" id="lastSlideLbl"></span><span class="muted" id="imgEmpty"></span><img id="img" alt=""></div>
        <div class="card"><span class="muted" id="settingsLbl"></span><div class="chips" id="settingsChips"></div></div>
        <div class="card"><span class="muted">Scanner</span><span id="device">–</span></div>
        </main>
        <script>
        const $ = id => document.getElementById(id);
        const I18N = {
          en: {
            calibrating: "calibrating…", running: "running", paused: "PAUSED – action needed", ready: "ready",
            offline: "connection lost", noMag: "No magazine active", of: n => `of ${n}`,
            counts: (sc, em) => `${sc} slides saved · ${em} empty`,
            finishLbl: "Magazine finishes at", left: m => `~${m} min left`,
            estPaused: "Estimate resumes after continuing",
            lastSlide: "Last slide", lastSlidePos: p => `Last slide · Slot ${String(p).padStart(3, "0")}`,
            lastSlideAlt: "Last scanned slide", noSlideYet: "No slide scanned yet…",
            settingsLbl: "Scan settings",
            dust: { Off: "Dust (IR): Off", Normal: "Dust (IR): Normal", Strong: "Dust (IR): Strong" },
            sub: { Yuv444: "4:4:4", Yuv420: "4:2:0" },
            autoExp: "Auto Exposure", autoCrop: "Auto Crop", autoContrast: "Auto Contrast",
            autoBalance: "Auto Balance", keepRaw: "Raw TIFF",
            conn: "Connected: ", disconn: "Disconnected: ", locale: "en-GB"
          },
          de: {
            calibrating: "kalibriert…", running: "läuft", paused: "PAUSIERT – Eingriff nötig", ready: "bereit",
            offline: "keine Verbindung", noMag: "Kein Magazin aktiv", of: n => `von ${n}`,
            counts: (sc, em) => `${sc} Dias gesichert · ${em} leer`,
            finishLbl: "Magazin fertig um", left: m => `noch ${m} min`,
            estPaused: "Schätzung läuft nach dem Fortsetzen weiter",
            lastSlide: "Letztes Dia", lastSlidePos: p => `Letztes Dia · Fach ${String(p).padStart(3, "0")}`,
            lastSlideAlt: "Zuletzt gescanntes Dia", noSlideYet: "Noch kein Dia gescannt…",
            settingsLbl: "Scan-Einstellungen",
            dust: { Off: "Staub (IR): Aus", Normal: "Staub (IR): Normal", Strong: "Staub (IR): Stark" },
            sub: { Yuv444: "4:4:4", Yuv420: "4:2:0" },
            autoExp: "Auto Exposure", autoCrop: "Auto-Zuschnitt", autoContrast: "Auto Kontrast",
            autoBalance: "Auto Balance", keepRaw: "Rohdaten (TIFF)",
            conn: "Verbunden: ", disconn: "Nicht verbunden: ", locale: "de-DE"
          }
        };
        const qpLang = (new URLSearchParams(location.search).get("lang") || "").toLowerCase();
        const pickLang = appLang => {
          const pref = qpLang || (appLang || "").toLowerCase();
          if (pref === "de") return "de";
          if (pref === "en") return "en";
          return (navigator.language || "").toLowerCase().startsWith("de") ? "de" : "en";
        };
        let curLang = pickLang("system");
        let lastImg = "";
        const imgEl = $("img");
        imgEl.onload = () => { imgEl.style.display = "block"; $("imgEmpty").hidden = true; };
        imgEl.onerror = () => { imgEl.style.display = "none"; $("imgEmpty").hidden = false; lastImg = ""; };
        function applyStatic(t) {
          document.documentElement.lang = curLang;
          $("finishLbl").textContent = t.finishLbl;
          $("settingsLbl").textContent = t.settingsLbl;
          $("imgEmpty").textContent = t.noSlideYet;
          imgEl.alt = t.lastSlideAlt;
        }
        function renderSettings(cfg, t) {
          if (!cfg) return;
          const chips = [
            { text: `${cfg.dpi} dpi`, on: true },
            { text: (t.dust[cfg.dust] || `IR: ${cfg.dust}`), on: cfg.dust !== "Off" },
            { text: `JPEG ${cfg.jpegQuality}% · ${t.sub[cfg.jpegSubsampling] || cfg.jpegSubsampling}`, on: true },
            { text: t.autoExp, on: !!cfg.autoExposure },
            { text: t.autoCrop, on: !!cfg.autoCrop },
            { text: t.autoContrast, on: !!cfg.autoContrast },
            { text: t.autoBalance, on: !!cfg.autoBalance },
            { text: t.keepRaw, on: !!cfg.keepRaw }
          ];
          const el = $("settingsChips");
          el.textContent = "";
          for (const c of chips) {
            const span = document.createElement("span");
            span.className = "chip" + (c.on ? "" : " off");
            span.textContent = c.text;
            el.appendChild(span);
          }
        }
        applyStatic(I18N[curLang]);
        $("lastSlideLbl").textContent = I18N[curLang].lastSlide;
        async function tick() {
          try {
            const s = await (await fetch("/api/status", {cache: "no-store"})).json();
            curLang = pickLang(s.language);
            const t = I18N[curLang];
            applyStatic(t);
            const run = s.state === "Scanning", pause = s.state === "Paused";
            $("badge").textContent = s.isCalibrating ? t.calibrating : run ? t.running : pause ? t.paused : t.ready;
            $("badge").className = "badge" + (run ? " run" : pause ? " pause" : "");
            $("alert").hidden = !(pause && s.message);
            $("alert").textContent = s.message || "";
            const active = run || pause;
            $("where").textContent = active ? `${s.magazine}` : t.noMag;
            $("pos").textContent = active ? s.position : "–";
            $("cap").textContent = active ? t.of(s.capacity) : "";
            const done = s.scanned + s.empty;
            $("bar").style.width = active && s.capacity ? Math.round(100 * (done + s.slideProgress) / s.capacity) + "%" : "0";
            $("counts").textContent = active ? t.counts(s.scanned, s.empty) : "";
            $("finish").textContent = s.finishAt ? new Date(s.finishAt).toLocaleTimeString(t.locale, {hour: "2-digit", minute: "2-digit"}) : "–";
            $("left").textContent = s.remainingMinutes != null ? t.left(s.remainingMinutes) : pause ? t.estPaused : "";
            renderSettings(s.settings, t);
            $("device").textContent = (s.deviceConnected ? t.conn : t.disconn) + s.device;
            if (s.lastPosition) {
              $("lastSlideLbl").textContent = t.lastSlidePos(s.lastPosition);
              const key = `${s.orderId}/${s.magazineNumber}/${s.lastPosition}`;
              if (key !== lastImg) { lastImg = key; imgEl.src = "/api/status/bild?" + encodeURIComponent(key); }
            } else {
              $("lastSlideLbl").textContent = t.lastSlide;
              lastImg = "";
              imgEl.removeAttribute("src");
              imgEl.style.display = "none";
              $("imgEmpty").hidden = false;
            }
          } catch { $("badge").textContent = I18N[curLang].offline; $("badge").className = "badge pause"; }
        }
        tick(); setInterval(tick, 2000);
        </script>
        </body>
        </html>
        """;
}
