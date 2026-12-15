using System.IO;
using System.Net.Http;
using System.Windows;
using SlidePilot.Engine;

namespace SlidePilot.App;

public partial class App : System.Windows.Application
{
    private AppSettingsStore? _settingsStore;
    private OrderStore? _orderStore;
    private DurationStats? _durationStats;
    private EngineLog? _log;
    private ScanEngine? _engine;
    private DesktopAlertService? _alerts;
    private SleepGuard? _sleepGuard;
    private LocalApiHost? _apiHost;
    private HttpClient? _http;
    private MainWindow? _mainWindow;
    private bool _exiting;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var args = e.Args;
        _settingsStore = new AppSettingsStore(AppSettingsStore.DefaultPath);
        var settings = _settingsStore.Current;

        string dataRoot = Environment.GetEnvironmentVariable("SLIDEPILOT_DATA")
                          ?? Environment.GetEnvironmentVariable("DIASCAN_DATA")
                          ?? settings.DataRoot;
        bool simulator = settings.UseSimulator
                         || args.Contains("--simulator")
                         || Environment.GetEnvironmentVariable("SLIDEPILOT_SIMULATOR") == "1"
                         || Environment.GetEnvironmentVariable("DIASCAN_SIMULATOR") == "1";
        string localUrl = $"http://localhost:{settings.Port}";
        var runInfo = new RunInfo(simulator, localUrl, dataRoot);

        _orderStore = new OrderStore(dataRoot);
        _durationStats = new DurationStats(Path.Combine(dataRoot, "zeiten.json"));
        _log = new EngineLog(Path.Combine(dataRoot, "protokoll"));
        _http = new HttpClient();
        _sleepGuard = new SleepGuard();

        var simOptions = new SimulatorOptions
        {
            MagazineCapacity = settings.SimulatorCapacity,
            SlideDelay = TimeSpan.FromSeconds(Math.Max(0, settings.SimulatorSecondsPerSlide))
        };
        IDeviceFactory factory = simulator ? new SimulatorFactory(simOptions) : new UsbDeviceFactory();

        _alerts = new DesktopAlertService(settings.Engine, ShowMainWindow, RequestExit);
        var ntfy = new NtfyNotifier(_http, settings.Engine, _log);
        var webhook = new WebhookNotifier(_http, settings.Engine, _log);
        var notifier = new CompositeNotifier(_alerts, ntfy, webhook);

        _engine = new ScanEngine(_orderStore, _durationStats, factory, notifier, settings.Engine, _log);
        _engine.Changed += OnEngineChanged;

        _log.Add($"SlidePilot gestartet (WPF). Daten: {dataRoot}. {(simulator ? "Simulator" : "Scanner über USB")}.");
        if (_settingsStore.LoadError is not null) _log.Add(_settingsStore.LoadError);
        foreach (string err in _orderStore.LoadErrors) _log.Add($"Journal nicht lesbar: {err}");

        try
        {
            _apiHost = LocalApiHost.Start(_settingsStore, runInfo, _orderStore, _engine, _log, simOptions);
            _log.Add($"Lokale API aktiv: {localUrl}{(settings.StatusboardInLan ? " (Statusboard im LAN unter /status)" : "")}.");
        }
        catch (Exception ex)
        {
            _log.Add($"Lokale HTTP-API konnte nicht gestartet werden: {ex.Message}");
        }

        // Connect in background so the window opens immediately even if the scanner is off.
        _ = _engine.ConnectAsync();

        if (!args.Contains("--no-window"))
        {
            _mainWindow = new MainWindow(_settingsStore, runInfo, _orderStore, _engine, _log, notifier, RequestExit);
            _alerts.AttachWindow(_mainWindow);
            MainWindow = _mainWindow;
            _mainWindow.Show();
        }
    }

    private void OnEngineChanged()
    {
        if (_engine is null) return;
        var st = _engine.GetStatus();
        _sleepGuard?.SetActive(st.State == EngineState.Scanning);
        _alerts?.UpdateStatus(st);
    }

    private void ShowMainWindow()
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_mainWindow is null) return;
            if (!_mainWindow.IsVisible) _mainWindow.Show();
            if (_mainWindow.WindowState == WindowState.Minimized) _mainWindow.WindowState = WindowState.Normal;
            _mainWindow.Activate();
        });
    }

    public void RequestExit()
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_exiting) return;
            if (_engine is not null && _engine.GetStatus().State != EngineState.Idle)
            {
                var res = System.Windows.MessageBox.Show(
                    "Es läuft oder pausiert gerade ein Magazin.\n\nWirklich beenden? (Bereits gescannte Dias bleiben gespeichert und können später fortgesetzt werden.)",
                    "SlidePilot beenden",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);
                if (res != MessageBoxResult.Yes) return;
            }
            _exiting = true;
            _mainWindow?.AllowClose();
            Shutdown();
        });
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _sleepGuard?.Dispose();
        if (_engine is not null)
        {
            _engine.Changed -= OnEngineChanged;
            _engine.Dispose();
        }
        if (_apiHost is not null)
        {
            try { _apiHost.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(3)); }
            catch { /* ignore */ }
        }
        _alerts?.Dispose();
        _http?.Dispose();
        base.OnExit(e);
    }
}
