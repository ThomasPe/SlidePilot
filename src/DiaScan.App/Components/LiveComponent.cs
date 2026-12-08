using DiaScan.Engine;
using Microsoft.AspNetCore.Components;

namespace DiaScan.App.Components;

/// <summary>Base for pages that follow the engine live and run commands with a visible error text.</summary>
public abstract class LiveComponent : ComponentBase, IDisposable
{
    [Inject] protected ScanEngine Engine { get; set; } = default!;
    [Inject] protected OrderStore Store { get; set; } = default!;

    /// <summary>Message of the last failed command, shown by the page.</summary>
    protected string? Error { get; set; }

    protected override void OnInitialized() => Engine.Changed += OnEngineChanged;

    private void OnEngineChanged() => _ = InvokeAsync(StateHasChanged);

    protected void Run(Action action)
    {
        try
        {
            Error = null;
            action();
        }
        catch (Exception ex) when (IsUserError(ex))
        {
            Error = ex.Message;
        }
    }

    protected async Task RunAsync(Func<Task> action)
    {
        try
        {
            Error = null;
            await action();
        }
        catch (Exception ex) when (IsUserError(ex))
        {
            Error = ex.Message;
        }
    }

    private static bool IsUserError(Exception ex) =>
        ex is ArgumentException or InvalidOperationException or TransportException or DeviceUnavailableException
            or ScanFailedException or IOException;

    public virtual void Dispose()
    {
        Engine.Changed -= OnEngineChanged;
        GC.SuppressFinalize(this);
    }
}

/// <summary>German display texts.</summary>
public static class Fmt
{
    public static string Clock(DateTimeOffset? t) => t is null ? "offen" : t.Value.ToLocalTime().ToString("HH:mm");

    public static string Duration(double? seconds)
    {
        if (seconds is null) return "noch keine Messung";
        double minutes = seconds.Value / 60.0;
        if (minutes < 1) return "unter 1 min";
        if (minutes < 90) return $"{Math.Round(minutes):0} min";
        return $"ca. {Math.Round(minutes / 60.0, minutes < 600 ? 1 : 0):0.#} Std.";
    }

    public static string PerSlide(double? seconds)
    {
        if (seconds is null) return "";
        var t = TimeSpan.FromSeconds(seconds.Value);
        return $"{(int)t.TotalMinutes}:{t.Seconds:00} min pro Dia";
    }

    public static string State(MagazineState s) => s switch
    {
        MagazineState.Open => "Offen",
        MagazineState.Running => "Läuft",
        MagazineState.Paused => "Pausiert",
        MagazineState.Interrupted => "Unterbrochen",
        MagazineState.NeedsReview => "Zu kontrollieren",
        _ => "Fertig"
    };

    public static string StateClass(MagazineState s) => s switch
    {
        MagazineState.Running => "badge run",
        MagazineState.Paused or MagazineState.NeedsReview or MagazineState.Interrupted => "badge warn",
        MagazineState.Done => "badge done",
        _ => "badge open"
    };

    public static string Dust(DustLevel d) => d switch
    {
        DustLevel.Off => "aus",
        DustLevel.Strong => "stark",
        _ => "normal"
    };

    public static string OnOff(bool b) => b ? "an" : "aus";

    public static string Number(int position) => position.ToString("D3");
}
