using System.Globalization;
using System.Resources;
using System.Windows.Markup;

namespace SlidePilot.App;

/// <summary>
/// Localization helper backed by standard .resx resources (English default + German 'de').
/// Defaults to the OS UI culture unless overridden in settings ("system", "en", "de").
/// </summary>
public static class Loc
{
    private static readonly CultureInfo SystemUiCulture = CultureInfo.CurrentUICulture;
    private static readonly ResourceManager Rm = new("SlidePilot.App.Resources.Strings", typeof(Loc).Assembly);

    public static CultureInfo CurrentCulture { get; private set; } = SystemUiCulture;

    public static void Apply(string? language)
    {
        string code = (language ?? "system").Trim().ToLowerInvariant();
        CurrentCulture = code switch
        {
            "de" => CultureInfo.GetCultureInfo("de-DE"),
            "en" => CultureInfo.GetCultureInfo("en-US"),
            _ => SystemUiCulture
        };
        CultureInfo.CurrentUICulture = CurrentCulture;
        CultureInfo.DefaultThreadCurrentUICulture = CurrentCulture;
    }

    public static string Get(string key) => Rm.GetString(key, CurrentCulture) ?? key;

    public static string Fmt(string key, params object[] args) =>
        string.Format(CurrentCulture, Get(key), args);

    /// <summary>Maps known engine calibration reason codes/strings to localized display labels.</summary>
    public static string CalibrationReason(string reason) => reason switch
    {
        "Erstkalibrierung" => Get("CalibReasonInitial"),
        "Manuell angefordert" => Get("CalibReasonManual"),
        "Auflösung/IR geändert" or "Auflösung oder Infrarot geändert" => Get("CalibReasonSettingsChanged"),
        "Nach langer Pause" or "Nach Pause" => Get("CalibReasonAfterPause"),
        "Magazinstart" => Get("CalibReasonMagStart"),
        _ => reason
    };
}

/// <summary>XAML markup extension: <c>Text="{local:Loc QuickStartHeader}"</c>.</summary>
[MarkupExtensionReturnType(typeof(string))]
public sealed class LocExtension(string key) : MarkupExtension
{
    public string Key { get; set; } = key;

    public override object ProvideValue(IServiceProvider serviceProvider) => Loc.Get(Key);
}
