using SlidePilot.Core.Imaging;
using SlidePilot.Core.Models;
using SlidePilot.Core.Protocol;
using SlidePilot.Core.Transport;

namespace SlidePilot.Engine;

public sealed record DeviceStatus(int CurrentSlide, bool FeederReady, bool LastFrame, string RawHex, int ButtonState = 0);

/// <summary>Progress update emitted during a single slide scan (calibration phase + line streaming).</summary>
public readonly record struct ScanStepProgress(double Fraction, bool IsCalibrating = false);

/// <summary>What the scan engine needs from a scanner. Keeps the engine independent of USB and testable.</summary>
public interface IScannerDevice : IDisposable
{
    string Name { get; }
    bool IsSimulator { get; }
    /// <summary>Highest 1-based slide index the scanner firmware reports before saturating (100 on DigitDia 6000: wire 0..99).</summary>
    int MaxReportedSlideIndex => 100;
    Task<DeviceStatus> GetStatusAsync(CancellationToken ct);
    Task NextSlideAsync(CancellationToken ct);
    Task PreviousSlideAsync(CancellationToken ct);
    Task GoToSlideAsync(int position, CancellationToken ct);
    /// <summary>Updates the scanner's internal slide counter (0xD1 0x80) without physically moving the magazine.</summary>
    Task SetPositionCounterAsync(int position, CancellationToken ct);
    Task ReloadMagazineAsync(CancellationToken ct);
    /// <param name="calibrate">True: run a fresh dark/white calibration before this slide.</param>
    /// <param name="progress">Receives scan/calibration progress.</param>
    Task<ScannedSlideImage> ScanAsync(ScanSettings settings, bool calibrate, IProgress<ScanStepProgress>? progress, CancellationToken ct);
}

public interface IDeviceFactory
{
    /// <summary>Connects to the scanner. Throws <see cref="DeviceUnavailableException"/> if none is reachable.</summary>
    IScannerDevice Connect(Action<string> log);
}

public sealed class DeviceUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Raised for a failed magazine move (jam, feeder not ready, timeout while moving).</summary>
public sealed class TransportException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Adapter over the PIE/DigitDia driver from SlidePilot.Core.</summary>
public sealed class PieScannerAdapter(PieScannerDevice device) : IScannerDevice
{
    public string Name => device.Profile.DisplayName;
    public bool IsSimulator => device.IsMock;
    public int MaxReportedSlideIndex => device.Profile.MaxReportedSlideIndex;

    public async Task<DeviceStatus> GetStatusAsync(CancellationToken ct) => Map(await device.GetStatusAsync(ct));

    public Task NextSlideAsync(CancellationToken ct) => Move(() => device.NextSlideAsync(1, ct));
    public Task PreviousSlideAsync(CancellationToken ct) => Move(() => device.PreviousSlideAsync(1, ct));
    public Task GoToSlideAsync(int position, CancellationToken ct) => Move(() => device.GoToSlideAsync((ushort)position, ct));
    public Task SetPositionCounterAsync(int position, CancellationToken ct) => Move(() => device.SetCurrentPositionAsync((ushort)position, ct));
    public Task ReloadMagazineAsync(CancellationToken ct) => Move(() => device.ReloadMagazineAsync(ct));

    public Task<ScannedSlideImage> ScanAsync(ScanSettings s, bool calibrate, IProgress<ScanStepProgress>? progress, CancellationToken ct)
    {
        if (calibrate) device.ClearCachedCalibration();
        var request = new ScanRequest(
            Dpi: (ushort)s.Dpi,
            BitDepth: ScanBitDepth.Bits16,
            ColorMode: s.Infrared ? ScanColorMode.RgbInfrared : ScanColorMode.Rgb,
            Quality: ScanQuality.Normal,
            AreaInches: ScanRectInches.FullSquareMount,
            // Calibrates when no cached table exists and reuses it otherwise.
            Calibration: CalibrationMode.CalibrateOncePerBatch);
        IProgress<ScanProgress>? p = progress is null
            ? null
            : new DirectProgress<ScanProgress>(x => progress.Report(new ScanStepProgress(x.Fraction, x.IsCalibrating)));
        return device.ScanSlideAsync(request, p, ct);
    }

    /// <summary>Every failure of a move command is a transport problem for the engine, whatever the driver threw.</summary>
    private static async Task Move(Func<Task> move)
    {
        try
        {
            await move();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new TransportException(ex.Message, ex);
        }
    }

    private static DeviceStatus Map(ScannerStatus s) =>
        new(s.CurrentSlideIndex, s.IsSlideFeederReady, s.IsLastFrame, Convert.ToHexString(s.RawBytes), s.ButtonState);

    public void Dispose() => device.Dispose();
}

/// <summary>Reports synchronously. <see cref="Progress{T}"/> would post to the thread pool and can reorder values.</summary>
public sealed class DirectProgress<T>(Action<T> handler) : IProgress<T>
{
    public void Report(T value) => handler(value);
}

/// <summary>Connects to the first known scanner on usbscan.sys.</summary>
public sealed class UsbDeviceFactory : IDeviceFactory
{
    public IScannerDevice Connect(Action<string> log)
    {
        if (!OperatingSystem.IsWindows()) throw new DeviceUnavailableException("Der Scanner ist nur unter Windows erreichbar.");
        try
        {
            var found = UsbscanTransport.EnumerateDevices();
            if (found.Count == 0) throw new DeviceUnavailableException("Kein Scanner gefunden. Ist der DigitDia eingeschaltet und per USB verbunden?");
            return new PieScannerAdapter(PieScannerDevice.ConnectUsbscan(found[0].DevicePath, log));
        }
        catch (Exception ex) when (ex is not DeviceUnavailableException)
        {
            throw new DeviceUnavailableException($"Verbindung zum Scanner fehlgeschlagen: {ex.Message}", ex);
        }
    }
}

/// <summary>Switches for the simulator. Can be changed while it runs (tests, CLI, coding agents).</summary>
public sealed class SimulatorOptions
{
    public int MagazineCapacity { get; set; } = 50;
    /// <summary>Extra wait per slide so the UI has something to show.</summary>
    public TimeSpan SlideDelay { get; set; } = TimeSpan.FromSeconds(2);
    /// <summary>Scan resolution the simulator really uses, whatever the order says. Keeps test images small.</summary>
    public int Dpi { get; set; } = 250;
    /// <summary>Positions that jam once when the magazine moves onto them.</summary>
    public HashSet<int> JamAt { get; } = [];
    /// <summary>Positions that fail once in the middle of the scan.</summary>
    public HashSet<int> ScanErrorAt { get; } = [];
    /// <summary>Positions where the simulated USB connection drops mid-scan (forces reconnect with counter reset to 1).</summary>
    public HashSet<int> DisconnectAt { get; } = [];
    /// <summary>Slots without a slide.</summary>
    public HashSet<int> EmptyAt { get; } = [];
    /// <summary>Slides that come out very dark.</summary>
    public HashSet<int> DarkAt { get; } = [];
    /// <summary>Simulated physical scanner button state in 0xDD[0..1] (0 = none, 1 = SCAN, 2 = secondary).</summary>
    public ushort ButtonState { get; set; }
    /// <summary>Maximum 1-based slide index reported by 0xDD[2]+1 (default 100, matching real DigitDia 6000 wire 0..99).</summary>
    public int MaxReportedSlideIndex { get; set; } = 100;
}

/// <summary>
/// Simulator: the wire-level DigitDia mock from SlidePilot.Core does the protocol work, this wrapper adds
/// pictures worth looking at, pacing, and faults on demand.
/// </summary>
public sealed class SimulatedScanner : IScannerDevice
{
    private readonly MockDigitDiaTransport _transport;
    private readonly PieScannerAdapter _inner;
    private readonly SimulatorOptions _options;
    private bool _disconnected;

    public SimulatedScanner(SimulatorOptions options, Action<string> log)
    {
        _options = options;
        _transport = new MockDigitDiaTransport(magazineCapacity: options.MagazineCapacity)
        {
            MaxReportedSlideIndex = options.MaxReportedSlideIndex
        };
        _inner = new PieScannerAdapter(PieScannerDevice.InitializeFromTransport(_transport, skipDelays: true, log));
    }

    public string Name => "Simulator (DigitDia 6000)";
    public bool IsSimulator => true;
    public int MaxReportedSlideIndex => _options.MaxReportedSlideIndex;

    public Task<DeviceStatus> GetStatusAsync(CancellationToken ct)
    {
        if (_disconnected) throw new IOException("Simulierter USB-Verbindungsverlust.");
        _transport.SimulatedButtonState = _options.ButtonState;
        return _inner.GetStatusAsync(ct);
    }
    public Task PreviousSlideAsync(CancellationToken ct) => _inner.PreviousSlideAsync(ct);
    public Task ReloadMagazineAsync(CancellationToken ct) => _inner.ReloadMagazineAsync(ct);

    public async Task NextSlideAsync(CancellationToken ct)
    {
        var st = await _inner.GetStatusAsync(ct);
        ThrowIfJammed(st.CurrentSlide + 1);
        await _inner.NextSlideAsync(ct);
    }

    public Task GoToSlideAsync(int position, CancellationToken ct)
    {
        ThrowIfJammed(position);
        return _inner.GoToSlideAsync(position, ct);
    }

    public Task SetPositionCounterAsync(int position, CancellationToken ct) => _inner.SetPositionCounterAsync(position, ct);

    private void ThrowIfJammed(int position)
    {
        lock (_options)
        {
            if (_options.JamAt.Remove(position)) throw new TransportException($"Simulierter Stau vor Fach {position}.");
        }
    }

    public async Task<ScannedSlideImage> ScanAsync(ScanSettings settings, bool calibrate, IProgress<ScanStepProgress>? progress, CancellationToken ct)
    {
        var st = await _inner.GetStatusAsync(ct);
        int pos = st.CurrentSlide;

        if (calibrate) progress?.Report(new ScanStepProgress(0.0, IsCalibrating: true));

        var small = settings.Clone();
        small.Dpi = _options.Dpi;
        var image = await _inner.ScanAsync(small, calibrate, null, ct);

        int steps = Math.Max(1, (int)(_options.SlideDelay.TotalMilliseconds / 100));
        for (int i = 1; i <= steps; i++)
        {
            await Task.Delay(_options.SlideDelay / steps, ct);
            progress?.Report(new ScanStepProgress((double)i / steps, IsCalibrating: false));
            bool fail, disconnect;
            lock (_options)
            {
                disconnect = _options.DisconnectAt.Remove(pos);
                fail = !disconnect && i == steps / 2 + 1 && _options.ScanErrorAt.Remove(pos);
            }
            if (disconnect)
            {
                _disconnected = true;
                throw new IOException($"Simulierter USB-Verbindungsverlust in Fach {pos}.");
            }
            if (fail) throw new IOException($"Simulierter Lesefehler in Fach {pos}.");
        }

        bool empty, dark;
        lock (_options)
        {
            empty = _options.EmptyAt.Contains(pos);
            dark = _options.DarkAt.Contains(pos);
        }
        Paint(image, pos, empty, dark);
        return image;
    }

    /// <summary>Replaces the mock's pixels with a recognisable picture: colour depends on the slot, plus dust that shows in IR.</summary>
    private static void Paint(ScannedSlideImage img, int position, bool empty, bool dark)
    {
        int w = img.Width, h = img.Height;
        var rnd = new Random(position * 7919);
        double hue = position * 47 % 360 / 360.0;
        var (cr, cg, cb) = HueToRgb(hue);
        double level = dark ? 0.02 : 1.0;

        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int i = (y * w + x) * 3;
                if (empty)
                {
                    img.RgbSamples[i] = img.RgbSamples[i + 1] = img.RgbSamples[i + 2] = 62000;
                    continue;
                }
                // Linear light: sky gradient at the top, coloured "ground" below, a bright disc as subject.
                double fy = (double)y / h, fx = (double)x / w;
                double sky = 0.55 - 0.35 * fy;
                double r = fy < 0.6 ? sky * 0.6 : 0.25 * cr + 0.05;
                double g = fy < 0.6 ? sky * 0.75 : 0.25 * cg + 0.05;
                double b = fy < 0.6 ? sky : 0.25 * cb + 0.05;
                double dx = fx - 0.7, dy = (fy - 0.3) * h / w;
                if (dx * dx + dy * dy < 0.01)
                {
                    r = 0.6 + 0.3 * cr;
                    g = 0.6 + 0.3 * cg;
                    b = 0.6 + 0.3 * cb;
                }
                img.RgbSamples[i] = (ushort)(Math.Clamp(r * level, 0, 1) * 60000);
                img.RgbSamples[i + 1] = (ushort)(Math.Clamp(g * level, 0, 1) * 60000);
                img.RgbSamples[i + 2] = (ushort)(Math.Clamp(b * level, 0, 1) * 60000);
            }
        }

        if (img.InfraredSamples is null) return;
        Array.Fill(img.InfraredSamples, (ushort)52000);
        if (empty) return;
        for (int n = 0; n < 12; n++)
        {
            int cx = rnd.Next(4, w - 4), cy = rnd.Next(4, h - 4), radius = rnd.Next(1, 3);
            for (int y = cy - radius; y <= cy + radius; y++)
            {
                for (int x = cx - radius; x <= cx + radius; x++)
                {
                    int i = y * w + x;
                    img.InfraredSamples[i] = 9000;
                    img.RgbSamples[i * 3] = img.RgbSamples[i * 3 + 1] = img.RgbSamples[i * 3 + 2] = 1500;
                }
            }
        }
    }

    private static (double R, double G, double B) HueToRgb(double h)
    {
        double r = Math.Abs(h * 6 - 3) - 1, g = 2 - Math.Abs(h * 6 - 2), b = 2 - Math.Abs(h * 6 - 4);
        return (Math.Clamp(r, 0, 1), Math.Clamp(g, 0, 1), Math.Clamp(b, 0, 1));
    }

    public void Dispose() => _inner.Dispose();
}

public sealed class SimulatorFactory(SimulatorOptions options) : IDeviceFactory
{
    public SimulatorOptions Options => options;
    public IScannerDevice Connect(Action<string> log) => new SimulatedScanner(options, log);
}
