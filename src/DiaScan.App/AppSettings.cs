using DiaScan.Engine;

namespace DiaScan.App;

/// <summary>Everything the settings page edits. Stored as JSON outside the data folder.</summary>
public sealed class AppSettings
{
    /// <summary>Folder that holds "Aufträge". Change needs a restart.</summary>
    public string DataRoot { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "DiaScan");

    /// <summary>Change needs a restart.</summary>
    public int Port { get; set; } = 8080;

    /// <summary>True: the status board is reachable from other devices in the local network. Change needs a restart.</summary>
    public bool StatusboardInLan { get; set; } = true;

    /// <summary>Open the UI in an Edge app window at start (Windows only).</summary>
    public bool OpenWindow { get; set; } = true;

    /// <summary>Work without a scanner. Change needs a restart.</summary>
    public bool UseSimulator { get; set; }

    public int SimulatorCapacity { get; set; } = 50;
    public double SimulatorSecondsPerSlide { get; set; } = 2;

    /// <summary>Settings a new order starts with.</summary>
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
        AppSettings? loaded = null;
        if (File.Exists(path))
        {
            try
            {
                loaded = Json.Read<AppSettings>(path);
            }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or IOException)
            {
                // Unreadable settings: keep the file for inspection and start with defaults.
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
        Environment.GetEnvironmentVariable("DIASCAN_SETTINGS")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DiaScan", "einstellungen.json");
}

/// <summary>Facts about this run that pages show but cannot change.</summary>
public sealed record RunInfo(bool Simulator, string Url, string DataRoot);
