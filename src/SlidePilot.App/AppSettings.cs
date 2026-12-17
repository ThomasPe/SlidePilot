using System.IO;
using SlidePilot.Engine;

namespace SlidePilot.App;

/// <summary>Application settings stored outside the data folder.</summary>
public sealed class AppSettings
{
    /// <summary>Folder that holds scanned batches. Change needs a restart.</summary>
    public string DataRoot { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "SlidePilot");

    /// <summary>Default batch folder/group name for quick-start scans.</summary>
    public string DefaultBatchGroup { get; set; } = "Stapel";

    /// <summary>Local HTTP API & statusboard port. Change needs a restart.</summary>
    public int Port { get; set; } = 8080;

    /// <summary>True: the read-only status board is reachable from other devices in the local network. Change needs a restart.</summary>
    public bool StatusboardInLan { get; set; } = true;

    /// <summary>Work without a scanner. Change needs a restart.</summary>
    public bool UseSimulator { get; set; }

    public int SimulatorCapacity { get; set; } = 50;
    public double SimulatorSecondsPerSlide { get; set; } = 1.5;

    /// <summary>UI language override: "system" (OS default), "en", or "de". Change needs a restart.</summary>
    public string Language { get; set; } = "system";

    /// <summary>Hide magazines marked as Done/Reviewed in the left magazine list.</summary>
    public bool HideDoneMagazines { get; set; }

    /// <summary>Default magazine capacity for quick-start scans.</summary>
    public int DefaultCapacity { get; set; } = 50;

    /// <summary>Default scan settings for new batches.</summary>
    public ScanSettings Defaults { get; set; } = new();

    public EngineOptions Engine { get; set; } = new();
}

public sealed class AppSettingsStore
{
    private readonly string _path;
    public AppSettings Current { get; }

    public AppSettingsStore(string path)
    {
        _path = path;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        if (!File.Exists(path))
        {
            string legacy = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DiaScan", "einstellungen.json");
            if (File.Exists(legacy) && !string.Equals(Path.GetFullPath(legacy), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
            {
                try { File.Copy(legacy, path, overwrite: false); }
                catch (IOException) { }
            }
        }
        AppSettings? loaded = null;
        if (File.Exists(path))
        {
            try
            {
                loaded = Json.Read<AppSettings>(path);
            }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or IOException)
            {
                LoadError = $"Einstellungen nicht lesbar ({ex.Message}). Es gelten die Standardwerte.";
                File.Copy(path, path + ".defekt", overwrite: true);
            }
        }
        Current = loaded ?? new AppSettings();
    }

    public string? LoadError { get; }
    public string FilePath => _path;

    public void Save() => Json.WriteAtomic(_path, Current);

    public static string DefaultPath =>
        Environment.GetEnvironmentVariable("SLIDEPILOT_SETTINGS")
        ?? Environment.GetEnvironmentVariable("DIASCAN_SETTINGS")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SlidePilot", "einstellungen.json");
}

public sealed record RunInfo(bool Simulator, string Url, string DataRoot);
