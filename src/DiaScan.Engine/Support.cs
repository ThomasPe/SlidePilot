using System.Net.Http.Json;
using DiaScan.Engine.Imaging;

namespace DiaScan.Engine;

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

    /// <summary>A pause at least this long triggers a fresh calibration. Shorter pauses (a jam) do not.</summary>
    public int RecalibrateAfterPauseMinutes { get; set; } = 30;

    /// <summary>While paused because of a fault, repeat the notification this often.</summary>
    public int ReminderMinutes { get; set; } = 10;

    /// <summary>Pause before the next slide when less than this is free on the data drive.</summary>
    public long MinFreeBytes { get; set; } = 1L << 30;

    public int PreviewSide { get; set; } = 1400;
    public int ThumbSide { get; set; } = 320;

    /// <summary>Called for every event, e.g. by Home Assistant. Empty: no webhook.</summary>
    public string? WebhookUrl { get; set; }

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
