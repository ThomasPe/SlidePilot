using System.Net.Http.Json;
using SlidePilot.Engine.Imaging;

namespace SlidePilot.Engine;

/// <summary>Behaviour switches of the engine. One shared instance; the settings page edits it while the app runs.</summary>
public sealed class EngineOptions
{
    /// <summary>End a magazine early when the scanner reports "last frame". Switch off if the flag proves unreliable.</summary>
    public bool TrustLastFrame { get; set; } = true;

    /// <summary>
    /// Check the slot the scanner reports after every move and pause on a mismatch.
    /// Switch off only if the scanner's position report proves unreliable; the app then counts on its own.
    /// </summary>
    public bool VerifyPosition { get; set; } = true;

    /// <summary>End a magazine early when this many consecutive slots are empty (0 = off). Useful on DD6000 where LastFrame is never set.</summary>
    public int StopAfterConsecutiveEmpty { get; set; }

    /// <summary>A pause at least this long triggers a fresh calibration. Shorter pauses (a jam) do not.</summary>
    public int RecalibrateAfterPauseMinutes { get; set; } = 30;

    /// <summary>While paused because of a fault, repeat the notification this often.</summary>
    public int ReminderMinutes { get; set; } = 10;

    /// <summary>Pause before the next slide when less than this is free on the data drive.</summary>
    public long MinFreeBytes { get; set; } = 1L << 30;

    public int PreviewSide { get; set; } = 1400;
    public int ThumbSide { get; set; } = 320;

    /// <summary>Called for every event as JSON POST, e.g. by Home Assistant. Empty: no webhook.</summary>
    public string? WebhookUrl { get; set; }

    /// <summary>ntfy.sh (or self-hosted ntfy) topic URL for instant phone alerts, e.g. https://ntfy.sh/slidepilot-mein-thema.</summary>
    public string? NtfyUrl { get; set; }

    /// <summary>Show desktop tray notifications on pause/error/done.</summary>
    public bool DesktopAlerts { get; set; } = true;

    /// <summary>Play an audible alert on the scan PC when manual intervention is needed or a magazine finishes.</summary>
    public bool DesktopSound { get; set; } = true;

    public DevelopOptions Develop { get; set; } = new();
}

public sealed record EngineNotification(
    string Event, string Message, string? Customer, string? Magazine, int? Position, DateTimeOffset Time);

public interface INotifier
{
    Task NotifyAsync(EngineNotification notification, CancellationToken ct);
}

public sealed class NullNotifier : INotifier
{
    public Task NotifyAsync(EngineNotification notification, CancellationToken ct) => Task.CompletedTask;
}

/// <summary>Fans out every notification to multiple sinks (e.g. desktop alert + ntfy + webhook) without letting one failure block the others.</summary>
public sealed class CompositeNotifier(params INotifier[] notifiers) : INotifier
{
    public async Task NotifyAsync(EngineNotification notification, CancellationToken ct)
    {
        foreach (var n in notifiers)
        {
            try
            {
                await n.NotifyAsync(notification, ct);
            }
            catch (Exception)
            {
                // Individual notifiers log their own errors; never disrupt scanning.
            }
        }
    }
}

/// <summary>Posts plain-text push alerts to an ntfy topic URL (https://ntfy.sh/...) with priority and tags for urgent faults.</summary>
public sealed class NtfyNotifier(HttpClient http, EngineOptions options, EngineLog log) : INotifier
{
    public async Task NotifyAsync(EngineNotification notification, CancellationToken ct)
    {
        string? url = options.NtfyUrl;
        if (string.IsNullOrWhiteSpace(url)) return;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(10));
            bool urgent = notification.Event is "pausiert" or "pausiert_erinnerung" or "fehler";
            string title = notification.Event switch
            {
                "magazin_fertig" => $"SlidePilot fertig: {notification.Magazine ?? "Magazin"}",
                "pausiert_erinnerung" => $"SlidePilot wartet: Eingriff noetig ({notification.Magazine})",
                "pausiert" => $"SlidePilot pausiert: Eingriff noetig ({notification.Magazine})",
                _ => $"SlidePilot Fehler ({notification.Magazine ?? "Scanner"})"
            };
            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(notification.Message, System.Text.Encoding.UTF8, "text/plain")
            };
            req.Headers.TryAddWithoutValidation("Title", title);
            req.Headers.TryAddWithoutValidation("Priority", urgent ? "urgent" : "default");
            req.Headers.TryAddWithoutValidation("Tags", urgent ? "rotating_light,warning" : "white_check_mark");
            using var response = await http.SendAsync(req, cts.Token);
            if (!response.IsSuccessStatusCode) log.Add($"ntfy antwortet mit {(int)response.StatusCode}.");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or UriFormatException)
        {
            log.Add($"ntfy fehlgeschlagen: {ex.Message}");
        }
    }
}

/// <summary>Posts every notification as JSON to a configurable address.</summary>
public sealed class WebhookNotifier(HttpClient http, EngineOptions options, EngineLog log) : INotifier
{
    public async Task NotifyAsync(EngineNotification notification, CancellationToken ct)
    {
        string? url = options.WebhookUrl;
        if (string.IsNullOrWhiteSpace(url)) return;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(10));
            using var response = await http.PostAsJsonAsync(url, notification, Json.Options, cts.Token);
            if (!response.IsSuccessStatusCode) log.Add($"Webhook antwortet mit {(int)response.StatusCode}.");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or UriFormatException)
        {
            // A notification must never disturb the scan.
            log.Add($"Webhook fehlgeschlagen: {ex.Message}");
        }
    }
}

/// <summary>Running log: last lines in memory for the UI, everything appended to one file per day.</summary>
public sealed class EngineLog
{
    private const int Keep = 500;
    private readonly object _gate = new();
    private readonly LinkedList<string> _lines = new();
    private readonly string? _dir;

    public EngineLog(string? directory)
    {
        _dir = directory;
        if (directory is not null) Directory.CreateDirectory(directory);
    }

    public void Add(string message) => Write(message, inMemory: true);

    /// <summary>File only: low-level device traffic that would drown the visible log.</summary>
    public void AddDetail(string message) => Write("  " + message, inMemory: false);

    private void Write(string message, bool inMemory)
    {
        var now = DateTimeOffset.Now;
        string line = $"{now:HH:mm:ss} {message}";
        lock (_gate)
        {
            if (inMemory)
            {
                _lines.AddLast(line);
                if (_lines.Count > Keep) _lines.RemoveFirst();
            }
            if (_dir is null) return;
            try
            {
                File.AppendAllText(Path.Combine(_dir, $"{now:yyyy-MM-dd}.log"), line + Environment.NewLine);
            }
            catch (IOException)
            {
                // Logging must not stop the scan (disk full is handled by the engine itself).
            }
        }
    }

    public IReadOnlyList<string> Tail(int count)
    {
        lock (_gate) return _lines.Skip(Math.Max(0, _lines.Count - count)).ToList();
    }
}
