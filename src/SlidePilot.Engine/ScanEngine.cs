using System.Diagnostics;
using SlidePilot.Core.Imaging;
using SlidePilot.Engine.Imaging;

namespace SlidePilot.Engine;

public enum EngineState { Idle, Scanning, Paused }

public enum PauseReason { None, User, Transport, ScanError, DeviceLost, DiskFull }

public enum ResumeMode
{
    /// <summary>Try the position the engine stopped at again (moves transport if scanner counter != slot).</summary>
    RetryCurrent,
    /// <summary>The user pushed the jammed slide into the gate by hand: sync counter without moving and scan in place.</summary>
    ScanInPlace,
    /// <summary>Mark that position as failed and go on with the next one.</summary>
    SkipCurrent
}

/// <summary>Snapshot for UI, status board, CLI.</summary>
public sealed record EngineStatus(
    EngineState State,
    PauseReason PauseReason,
    string Message,
    string? OrderId,
    string? Customer,
    int? MagazineNumber,
    string? MagazineName,
    int Position,
    int Capacity,
    int Scanned,
    int Empty,
    double SlideProgress,
    DateTimeOffset? FinishAt,
    double? SecondsPerSlide,
    DateTimeOffset? PausedSince,
    bool DeviceConnected,
    string DeviceName,
    bool Simulator,
    int? LastScannedPosition,
    DateTimeOffset? LastCalibratedAt = null,
    int? ScannerPosition = null,
    bool IsCalibrating = false,
    string? PendingCalibrationReason = null,
    string? CalibratedKey = null);

/// <summary>The scan failed twice on the same slide while the scanner still answers.</summary>
public sealed class ScanFailedException(string message, Exception inner) : Exception(message, inner);

/// <summary>
/// The one place that talks to the scanner. Runs a magazine in the background, pauses instead of failing,
/// and writes the journal after every slide so any interruption can be resumed at the right slot.
/// </summary>
public sealed class ScanEngine : IDisposable
{
    private readonly object _gate = new();
    private readonly SemaphoreSlim _deviceGate = new(1, 1);
    private readonly OrderStore _store;
    private readonly DurationStats _stats;
    private readonly IDeviceFactory _factory;
    private readonly INotifier _notifier;
    private readonly EngineOptions _options;
    private readonly EngineLog _log;

    private IScannerDevice? _device;
    private bool _deviceFresh;
    private string? _calibratedKey;
    private string? _calibrationRequest;
    private DateTimeOffset? _lastCalibratedAt;
    private bool _isCalibrating;
    private int? _scannerPosition;
    /// <summary>Slot the engine last moved to itself. Only used when <see cref="EngineOptions.VerifyPosition"/> is off.</summary>
    private int? _assumedPosition;

    private EngineState _state = EngineState.Idle;
    private PauseReason _pauseReason;
    private string _message = "";
    private Order? _order;
    private Magazine? _magazine;
    private int _position;
    private double _slideProgress;
    private DateTimeOffset? _pausedSince;
    private int? _lastScanned;
    private double? _runAverage;
    private bool _pauseRequested;
    private Task _run = Task.CompletedTask;
    private CancellationTokenSource? _stop;
    private TaskCompletionSource<ResumeMode>? _resume;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Task _buttonPoller;
    private int _lastButtonState;
    private long _lastProgressTick;

    /// <summary>Raised on every visible change. Handlers must be quick and must not throw.</summary>
    public event Action? Changed;

    /// <summary>Raised when a physical hardware button on the scanner (0xDD[0..1]) is pressed (1 = SCAN, 2 = secondary).</summary>
    public event Action<int>? HardwareButtonPressed;

    public ScanEngine(OrderStore store, DurationStats stats, IDeviceFactory factory, INotifier notifier, EngineOptions options, EngineLog log)
    {
        _store = store;
        _stats = stats;
        _factory = factory;
        _notifier = notifier;
        _options = options;
        _log = log;
        _buttonPoller = Task.Run(() => RunButtonPollerAsync(_lifetime.Token));
    }

    public EngineOptions Options => _options;
    public Task Completion => _run;

    public EngineStatus GetStatus()
    {
        lock (_gate)
        {
            var mag = _magazine;
            double? perSlide = _order is null ? null : _stats.Median(_order.Settings.TimingKey) ?? _runAverage;
            DateTimeOffset? finish = null;
            if (_state == EngineState.Scanning && mag is not null && perSlide is not null)
            {
                int open = mag.Slides.Count(s => s.Position >= _position && s.Position <= mag.EffectiveCount
                                                 && s.State is SlideState.Pending or SlideState.Failed);
                finish = DateTimeOffset.Now.AddSeconds(Math.Max(0, open - _slideProgress) * perSlide.Value);
            }
            string? pendingCal = null;
            if (!_isCalibrating)
            {
                if (_calibrationRequest is not null) pendingCal = _calibrationRequest;
                else if (_device is not null && _deviceFresh) pendingCal = "Erstkalibrierung";
                else if (_state == EngineState.Paused && _pausedSince is { } ps
                         && (DateTimeOffset.Now - ps).TotalMinutes >= _options.RecalibrateAfterPauseMinutes)
                    pendingCal = "Nach langer Pause";
            }
            return new EngineStatus(
                _state, _pauseReason, _message, _order?.Id, _order?.Customer, mag?.Number, mag?.Name,
                _position, mag?.EffectiveCount ?? 0, mag?.ScannedCount ?? 0, mag?.EmptyCount ?? 0, _slideProgress,
                finish, perSlide, _pausedSince, _device is not null, _device?.Name ?? "Nicht verbunden",
                _device?.IsSimulator ?? false, _lastScanned, _lastCalibratedAt, _scannerPosition,
                _isCalibrating, pendingCal, _calibratedKey);
        }
    }

    /// <summary>Estimated scan seconds for everything still open in an order, or null without measurements.</summary>
    public double? EstimateRemainingSeconds(Order order)
    {
        double? perSlide = _stats.Median(order.Settings.TimingKey);
        lock (_gate) perSlide ??= _runAverage;
        if (perSlide is null) return null;
        int open = order.Magazines.Sum(m => m.Slides.Count(s => s.Position <= m.EffectiveCount && s.State is SlideState.Pending or SlideState.Failed));
        return open * perSlide.Value;
    }

    // ---------------------------------------------------------------- commands

    /// <summary>Starts or continues a magazine at its first open position.</summary>
    public void StartMagazine(string orderId, int magazineNumber, int? fromPosition = null)
    {
        lock (_gate)
        {
            if (_state != EngineState.Idle) throw new InvalidOperationException("Es läuft bereits ein Magazin.");
            var order = _store.Find(orderId) ?? throw new ArgumentException("Auftrag nicht gefunden.");
            var mag = order.Magazine(magazineNumber) ?? throw new ArgumentException("Magazin nicht gefunden.");
            int start = fromPosition ?? mag.FirstOpenPosition() ?? throw new InvalidOperationException("Dieses Magazin ist vollständig gescannt.");
            if (start < 1 || start > mag.Capacity) throw new ArgumentException("Position außerhalb des Magazins.");

            _order = order;
            _magazine = mag;
            _position = start;
            _slideProgress = 0;
            _lastScanned = mag.Slides.Where(s => s.State == SlideState.Scanned).Select(s => (int?)s.Position).LastOrDefault();
            _state = EngineState.Scanning;
            _pauseReason = PauseReason.None;
            _message = "";
            _pauseRequested = false;
            _runAverage = null;
            _stop = new CancellationTokenSource();
            mag.State = MagazineState.Running;
            mag.StartedAt ??= DateTimeOffset.Now;
            mag.FinishedAt = null;
            _store.Save(order);
            var token = _stop.Token;
            _run = Task.Run(() => RunGuardedAsync(order, mag, start, token));
        }
        _log.Add($"Start: {_order!.Customer} / {_magazine!.Name} ab Fach {_position}.");
        RaiseChanged();
    }

    /// <summary>Pauses before the next slide. The current slide is finished first.</summary>
    public void RequestPause()
    {
        lock (_gate)
        {
            if (_state != EngineState.Scanning) return;
            _pauseRequested = true;
            _message = "Pause nach diesem Dia.";
        }
        RaiseChanged();
    }

    public void Resume(ResumeMode mode)
    {
        TaskCompletionSource<ResumeMode>? tcs;
        lock (_gate)
        {
            if (_state != EngineState.Paused) throw new InvalidOperationException("Es ist nichts pausiert.");
            tcs = _resume;
        }
        tcs?.TrySetResult(mode);
    }

    /// <summary>Stops the running or paused magazine. Finished slides stay, the magazine can be continued later.</summary>
    public void Stop()
    {
        CancellationTokenSource? cts;
        lock (_gate)
        {
            if (_state == EngineState.Idle) return;
            cts = _stop;
        }
        cts?.Cancel();
    }

    /// <summary>The next slide scanned will be calibrated first.</summary>
    public void RequestCalibration()
    {
        lock (_gate) _calibrationRequest = "Manuell angefordert";
        RaiseChanged();
    }

    /// <summary>Connects to the scanner if not connected. Returns an error text or null.</summary>
    public async Task<string?> ConnectAsync()
    {
        await _deviceGate.WaitAsync();
        try
        {
            var dev = EnsureDevice();
            try
            {
                var st = await dev.GetStatusAsync(CancellationToken.None);
                lock (_gate) _scannerPosition = st.CurrentSlide;
            }
            catch (Exception) { }
            return null;
        }
        catch (DeviceUnavailableException ex)
        {
            return ex.Message;
        }
        finally
        {
            _deviceGate.Release();
            RaiseChanged();
        }
    }

    /// <summary>Manual transport command from the device panel. Not allowed while a slide is being scanned.</summary>
    public async Task<DeviceStatus> DeviceCommandAsync(Func<IScannerDevice, CancellationToken, Task> command, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (_state == EngineState.Scanning) throw new InvalidOperationException("Während des Scans ist die manuelle Steuerung gesperrt.");
        }
        await _deviceGate.WaitAsync(ct);
        try
        {
            var dev = EnsureDevice();
            _assumedPosition = null;
            await command(dev, ct);
            var st = await dev.GetStatusAsync(ct);
            lock (_gate) _scannerPosition = st.CurrentSlide;
            return st;
        }
        finally
        {
            _deviceGate.Release();
            RaiseChanged();
        }
    }

    /// <summary>Scans one slot again (review step), moving the magazine to that slot first. Only while no magazine is running.</summary>
    public Task RescanAsync(string orderId, int magazineNumber, int position, bool keepIfEmpty, CancellationToken ct = default) =>
        ScanSingleSlotCoreAsync(orderId, magazineNumber, position, moveToSlot: true, overrideSettings: null, keepIfEmpty, ct);

    /// <summary>Scans whichever slide is currently positioned in the scanner (without moving the magazine) into the given magazine slot.</summary>
    public Task ScanCurrentSlideAsync(
        string orderId, int magazineNumber, int position, ScanSettings? overrideSettings = null, bool keepIfEmpty = true, CancellationToken ct = default) =>
        ScanSingleSlotCoreAsync(orderId, magazineNumber, position, moveToSlot: false, overrideSettings, keepIfEmpty, ct);

    private async Task ScanSingleSlotCoreAsync(
        string orderId, int magazineNumber, int position, bool moveToSlot, ScanSettings? overrideSettings, bool keepIfEmpty, CancellationToken ct)
    {
        Order order;
        Magazine mag;
        lock (_gate)
        {
            if (_state != EngineState.Idle) throw new InvalidOperationException("Einzelscan geht nur, wenn kein Magazin läuft.");
            order = _store.Find(orderId) ?? throw new ArgumentException("Auftrag nicht gefunden.");
            mag = order.Magazine(magazineNumber) ?? throw new ArgumentException("Magazin nicht gefunden.");
            if (position < 1 || position > mag.Capacity) throw new ArgumentException("Position außerhalb des Magazins.");
            _state = EngineState.Scanning;
            _order = order;
            _magazine = mag;
            _position = position;
            _slideProgress = 0;
            _lastScanned = mag.Slides.Where(s => s.State == SlideState.Scanned).Select(s => (int?)s.Position).LastOrDefault();
            _message = moveToSlot ? $"Fach {position} wird nachgescannt." : $"Aktuelles Dia wird als Fach {position} gescannt.";
        }
        RaiseChanged();
        try
        {
            var settings = (overrideSettings ?? order.Settings).Clone();
            var rec = mag.Slide(position);
            var sw = Stopwatch.StartNew();
            ScannedSlideImage? image;
            await _deviceGate.WaitAsync(ct);
            try
            {
                var dev = EnsureDevice();
                _assumedPosition = null;
                if (moveToSlot)
                {
                    if (await MoveToAsync(dev, position, ct)) throw new TransportException($"Fach {position} liegt hinter dem Magazinende.");
                    _assumedPosition = null;
                }
                string? cal = TakeCalibrationReason(settings);
                image = await ScanWithRetryAsync(dev, settings, cal is not null, position, ct);
                if (cal is not null) MarkCalibrated(settings);
            }
            finally
            {
                _deviceGate.Release();
            }
            await Task.Run(() => ProcessSlide(order, mag, rec, image, settings, keepIfEmpty), ct);
            image = null;
            rec.DurationSeconds = Math.Round(sw.Elapsed.TotalSeconds, 1);
            if (rec.State == SlideState.Scanned)
            {
                lock (_gate) _lastScanned = position;
            }
            _store.Save(order);
            _log.Add($"{(moveToSlot ? "Nachgescannt" : "Einzeldia gescannt")}: {mag.Name} Fach {position} ({rec.State}).");
        }
        finally
        {
            lock (_gate)
            {
                _state = EngineState.Idle;
                _message = "";
                _slideProgress = 0;
            }
            RaiseChanged();
        }
    }

    /// <summary>Develops a slide again from its raw file, e.g. after a rotation or changed order settings.</summary>
    public async Task RedevelopAsync(string orderId, int magazineNumber, int position, int? rotation = null)
    {
        var order = _store.Find(orderId) ?? throw new ArgumentException("Auftrag nicht gefunden.");
        var mag = order.Magazine(magazineNumber) ?? throw new ArgumentException("Magazin nicht gefunden.");
        var rec = mag.Slide(position);
        if (rec.State != SlideState.Scanned) throw new InvalidOperationException("Dieses Fach hat kein Bild.");
        if (!rec.HasRaw || !File.Exists(_store.RawPath(order, mag, position)))
        {
            throw new InvalidOperationException("Für dieses Dia gibt es keine Rohdatei mehr. Bitte nachscannen.");
        }
        var settings = order.Settings.Clone();
        await Task.Run(() =>
        {
            var image = TiffReader.ReadSlide(_store.RawPath(order, mag, position), _store.InfraredPath(order, mag, position), position);
            if (rotation is not null)
            {
                rec.Rotation = ((rotation.Value % 360) + 360) % 360;
                rec.AutoRotated = false;
                rec.AutoRotatedFrom = null;
            }
            WriteDeveloped(order, mag, rec, image, settings);
        });
        _store.Save(order);
        RaiseChanged();
    }

    /// <summary>
    /// Rotates a scanned slide clockwise by <paramref name="deltaDegrees"/> (multiple of 90).
    /// Redevelops losslessly from the 16-bit raw TIFF when <see cref="SlideRecord.HasRaw"/> is true;
    /// otherwise falls back to rotating the saved JPEG and regenerating its preview and thumbnail.
    /// </summary>
    public async Task<int> RotateSlideAsync(string orderId, int magazineNumber, int position, int deltaDegrees, bool autoRotated = false)
    {
        var order = _store.Find(orderId) ?? throw new ArgumentException("Auftrag nicht gefunden.");
        var mag = order.Magazine(magazineNumber) ?? throw new ArgumentException("Magazin nicht gefunden.");
        if (position < 1 || position > mag.Capacity) throw new ArgumentException($"Ungültige Fachnummer {position}.");
        var rec = mag.Slide(position);
        if (rec.State != SlideState.Scanned) throw new InvalidOperationException("Dieses Fach hat kein Bild.");

        int delta = NormalizeRightAngle(deltaDegrees);
        if (delta == 0) return rec.Rotation;

        int next = (rec.Rotation + delta) % 360;
        if (autoRotated)
        {
            if (!rec.AutoRotated) rec.AutoRotatedFrom = rec.Rotation;
            rec.AutoRotated = true;
        }
        else
        {
            rec.AutoRotated = false;
            rec.AutoRotatedFrom = null;
        }

        await ApplyRotationAsync(order, mag, rec, delta, next);
        _store.Save(order);
        RaiseChanged();
        return rec.Rotation;
    }

    /// <summary>Rotates multiple slides in a single batch (used by MCP/AI and local auto-orientation passes).</summary>
    public async Task<BatchRotateResult> RotateBatchAsync(
        string orderId, int magazineNumber, IReadOnlyList<SlideRotationItem> items, bool autoRotated = false)
    {
        var order = _store.Find(orderId) ?? throw new ArgumentException("Auftrag nicht gefunden.");
        var mag = order.Magazine(magazineNumber) ?? throw new ArgumentException("Magazin nicht gefunden.");
        var rotated = new List<int>();

        foreach (var item in items)
        {
            if (item.Position < 1 || item.Position > mag.Capacity)
                throw new ArgumentException($"Ungültige Fachnummer {item.Position}.");
            var rec = mag.Slide(item.Position);
            if (rec.State != SlideState.Scanned) continue;

            int delta = NormalizeRightAngle(item.Delta);
            if (delta == 0) continue;

            int next = (rec.Rotation + delta) % 360;
            if (autoRotated)
            {
                if (!rec.AutoRotated) rec.AutoRotatedFrom = rec.Rotation;
                rec.AutoRotated = true;
            }
            else
            {
                rec.AutoRotated = false;
                rec.AutoRotatedFrom = null;
            }

            await ApplyRotationAsync(order, mag, rec, delta, next);
            rotated.Add(item.Position);
            _store.Save(order);
        }

        if (rotated.Count > 0)
        {
            _log.Add($"Batch-Drehung ({mag.Name}): {rotated.Count} Dias{(autoRotated ? " (auto)" : "")}.");
            RaiseChanged();
        }
        return new BatchRotateResult(rotated.Count, rotated);
    }

    /// <summary>Reverts auto-rotation for one slide (if <paramref name="position"/> is set) or the whole magazine.</summary>
    public async Task<BatchRotateResult> UndoAutoRotationAsync(string orderId, int magazineNumber, int? position = null)
    {
        var order = _store.Find(orderId) ?? throw new ArgumentException("Auftrag nicht gefunden.");
        var mag = order.Magazine(magazineNumber) ?? throw new ArgumentException("Magazin nicht gefunden.");

        IEnumerable<SlideRecord> targets = position is { } p
            ? (p >= 1 && p <= mag.Capacity ? [mag.Slide(p)] : throw new ArgumentException($"Ungültige Fachnummer {p}."))
            : mag.Slides.Where(s => s.State == SlideState.Scanned && s.AutoRotated);

        var reverted = new List<int>();
        foreach (var rec in targets.ToList())
        {
            if (rec.State != SlideState.Scanned || !rec.AutoRotated) continue;
            int targetRot = ((rec.AutoRotatedFrom ?? 0) % 360 + 360) % 360;
            int delta = ((targetRot - rec.Rotation) % 360 + 360) % 360;
            rec.AutoRotated = false;
            rec.AutoRotatedFrom = null;
            if (delta != 0)
            {
                await ApplyRotationAsync(order, mag, rec, delta, targetRot);
            }
            reverted.Add(rec.Position);
            _store.Save(order);
        }

        if (reverted.Count > 0)
        {
            _log.Add($"Auto-Drehung rückgängig ({mag.Name}): {reverted.Count} Dias.");
            RaiseChanged();
        }
        return new BatchRotateResult(reverted.Count, reverted);
    }

    private async Task ApplyRotationAsync(Order order, Magazine mag, SlideRecord rec, int delta, int nextRotation)
    {
        var settings = (rec.Settings ?? order.Settings).Clone();
        string rawPath = _store.RawPath(order, mag, rec.Position);
        if (rec.HasRaw && File.Exists(rawPath))
        {
            await Task.Run(() =>
            {
                var image = TiffReader.ReadSlide(rawPath, _store.InfraredPath(order, mag, rec.Position), rec.Position);
                rec.Rotation = nextRotation;
                WriteDeveloped(order, mag, rec, image, settings);
            });
            return;
        }

        string jpegPath = _store.JpegPath(order, mag, rec.Position);
        if (!File.Exists(jpegPath))
            throw new InvalidOperationException("Weder Rohdatei noch JPEG für dieses Dia gefunden.");

        await Task.Run(() =>
        {
            var decoded = JpegDecoder.Load(jpegPath);
            var rotated = ImageOps.Rotate(decoded.Image, delta);
            Directory.CreateDirectory(_store.MagazineDir(order, mag));
            Directory.CreateDirectory(_store.PreviewDir(order, mag));
            JpegEncoder.Save(jpegPath, rotated, settings.JpegQuality, decoded.Dpi > 0 ? decoded.Dpi : settings.Dpi, settings.JpegSubsampling);
            var preview = ImageOps.Downscale(rotated, _options.PreviewSide);
            JpegEncoder.Save(_store.PreviewPath(order, mag, rec.Position), preview, 85, 96, JpegSubsampling.Yuv420);
            JpegEncoder.Save(_store.ThumbPath(order, mag, rec.Position), ImageOps.Downscale(preview, _options.ThumbSide), 80, 96, JpegSubsampling.Yuv420);
            rec.Rotation = nextRotation;
        });
    }

    private static int NormalizeRightAngle(int degrees)
    {
        int n = ((degrees % 360) + 360) % 360;
        if (n is not (0 or 90 or 180 or 270))
            throw new ArgumentException($"Drehwinkel muss ein Vielfaches von 90° sein (erhalten: {degrees}°).");
        return n;
    }

    public void MarkEmpty(string orderId, int magazineNumber, int position)
    {
        var order = _store.Find(orderId) ?? throw new ArgumentException("Auftrag nicht gefunden.");
        var mag = order.Magazine(magazineNumber) ?? throw new ArgumentException("Magazin nicht gefunden.");
        var rec = mag.Slide(position);
        _store.DeleteSlideFiles(order, mag, position);
        rec.State = SlideState.Empty;
        rec.Flags = [];
        rec.Error = null;
        rec.AutoRotated = false;
        rec.AutoRotatedFrom = null;
        rec.HasRaw = rec.HasInfrared = false;
        _store.Save(order);
        RaiseChanged();
    }

    public void SetReviewed(string orderId, int magazineNumber, bool done)
    {
        var order = _store.Find(orderId) ?? throw new ArgumentException("Auftrag nicht gefunden.");
        var mag = order.Magazine(magazineNumber) ?? throw new ArgumentException("Magazin nicht gefunden.");
        if (mag.State is not (MagazineState.NeedsReview or MagazineState.Done)) throw new InvalidOperationException("Das Magazin ist noch nicht fertig gescannt.");
        mag.State = done ? MagazineState.Done : MagazineState.NeedsReview;
        _store.Save(order);
        RaiseChanged();
    }

    /// <summary>Renames a non-active magazine (folder, JPEGs, raw/preview cache, and journal).</summary>
    public string RenameMagazine(string orderId, int magazineNumber, string newName)
    {
        lock (_gate)
        {
            if (_state != EngineState.Idle && _order?.Id == orderId && _magazine?.Number == magazineNumber)
                throw new InvalidOperationException("Das aktuell laufende oder pausierte Magazin kann nicht umbenannt werden.");
        }
        var order = _store.Find(orderId) ?? throw new ArgumentException("Auftrag nicht gefunden.");
        var mag = order.Magazine(magazineNumber) ?? throw new ArgumentException("Magazin nicht gefunden.");
        string oldName = mag.Name;
        _store.RenameMagazine(order, magazineNumber, newName);
        _log.Add($"Magazin umbenannt: {oldName} → {mag.Name}.");
        RaiseChanged();
        return mag.Name;
    }

    /// <summary>Removes a non-active magazine from the journal list without deleting its JPEG folder on disk.</summary>
    public void RemoveMagazineFromList(string orderId, int magazineNumber)
    {
        lock (_gate)
        {
            if (_state != EngineState.Idle && _order?.Id == orderId && _magazine?.Number == magazineNumber)
                throw new InvalidOperationException("Das aktuell laufende oder pausierte Magazin kann nicht entfernt werden.");
        }
        var order = _store.Find(orderId) ?? throw new ArgumentException("Auftrag nicht gefunden.");
        var mag = order.Magazine(magazineNumber) ?? throw new ArgumentException("Magazin nicht gefunden.");
        string name = mag.Name;
        _store.RemoveFromList(order, magazineNumber);
        lock (_gate)
        {
            if (_order?.Id == orderId && _magazine?.Number == magazineNumber)
            {
                _magazine = null;
                _lastScanned = null;
            }
        }
        _log.Add($"Aus Liste entfernt (Dateien behalten): {name}.");
        RaiseChanged();
    }

    /// <summary>Deletes raw TIFFs (<c>_roh</c>) and optionally preview cache (<c>_vorschau</c>) for a magazine, keeping all JPEGs.</summary>
    public PurgeResult PurgeRawFiles(string orderId, int magazineNumber, bool includePreviews = true)
    {
        lock (_gate)
        {
            if (_state != EngineState.Idle && _order?.Id == orderId && _magazine?.Number == magazineNumber)
                throw new InvalidOperationException("Rohdaten des aktuell laufenden oder pausierten Magazins können nicht gelöscht werden.");
        }
        var order = _store.Find(orderId) ?? throw new ArgumentException("Auftrag nicht gefunden.");
        var mag = order.Magazine(magazineNumber) ?? throw new ArgumentException("Magazin nicht gefunden.");
        var result = _store.PurgeRawFiles(order, mag, includePreviews);
        double mb = result.BytesFreed / (1024.0 * 1024.0);
        _log.Add($"Rohdaten bereinigt ({mag.Name}): {result.FilesDeleted} Dateien, {mb:0.1} MB freigegeben.");
        RaiseChanged();
        return result;
    }

    // ---------------------------------------------------------------- scan loop

    private async Task RunGuardedAsync(Order order, Magazine mag, int start, CancellationToken ct)
    {
        string endMessage = "";
        try
        {
            await RunMagazineAsync(order, mag, start, ct);
            mag.State = MagazineState.NeedsReview;
            mag.FinishedAt = DateTimeOffset.Now;
            _log.Add($"Magazin fertig: {mag.Name}, {mag.ScannedCount} Dias, {mag.EmptyCount} leer, {mag.FailedCount} fehlgeschlagen.");
            await NotifyAsync("magazin_fertig", $"Magazin „{mag.Name}“ ist fertig: {mag.ScannedCount} Dias.", order, mag, null);
        }
        catch (OperationCanceledException)
        {
            mag.State = mag.HandledCount == 0 ? MagazineState.Open : MagazineState.Interrupted;
            _log.Add($"Gestoppt: {mag.Name} bei Fach {_position}.");
        }
        catch (Exception ex)
        {
            // Anything unforeseen: keep what is on disk, leave the magazine resumable, say what happened.
            mag.State = MagazineState.Interrupted;
            endMessage = $"Unerwarteter Fehler: {ex.Message}";
            _log.Add($"{endMessage} ({ex.GetType().Name})");
            await NotifyAsync("fehler", endMessage, order, mag, _position);
        }
        finally
        {
            try
            {
                _store.Save(order);
            }
            catch (IOException ex)
            {
                _log.Add($"Journal konnte nicht gespeichert werden: {ex.Message}");
            }
            lock (_gate)
            {
                _state = EngineState.Idle;
                _pauseReason = PauseReason.None;
                _message = endMessage;
                _slideProgress = 0;
                _pausedSince = null;
                _resume = null;
            }
            RaiseChanged();
        }
    }

    private async Task RunMagazineAsync(Order order, Magazine mag, int start, CancellationToken ct)
    {
        RequestCalibrationInternal("Magazinstart");
        _assumedPosition = null;
        var durations = new List<double>();
        int pos = start;
        int consecutiveEmpty = 0;
        bool syncFreshStartAtSlot1 = start == 1 && mag.HandledCount == 0;
        bool scanInPlace = false;
        bool needsReconnectGuard = false;

        while (pos <= mag.EffectiveCount)
        {
            ct.ThrowIfCancellationRequested();
            var rec = mag.Slide(pos);
            if (rec.State is SlideState.Scanned or SlideState.Empty)
            {
                pos++;
                continue;
            }

            lock (_gate)
            {
                _position = pos;
                _slideProgress = 0;
            }

            bool pause;
            lock (_gate)
            {
                pause = _pauseRequested;
                _pauseRequested = false;
            }
            if (pause)
            {
                var mode = await PauseAsync(order, mag, pos, PauseReason.User, "Pausiert.", ct);
                if (mode == ResumeMode.SkipCurrent)
                {
                    MarkFailed(order, rec, "Übersprungen");
                    pos++;
                    scanInPlace = false;
                }
                else
                {
                    scanInPlace = mode == ResumeMode.ScanInPlace;
                }
                continue;
            }

            if (!HasDiskSpace())
            {
                var mode = await PauseAsync(order, mag, pos, PauseReason.DiskFull, "Zu wenig freier Speicherplatz. Platz schaffen, dann fortsetzen.", ct);
                scanInPlace = mode == ResumeMode.ScanInPlace;
                continue;
            }

            RaiseChanged();
            var settings = order.Settings.Clone();
            var sw = Stopwatch.StartNew();
            bool lastFrame;
            try
            {
                ScannedSlideImage? image;
                await _deviceGate.WaitAsync(ct);
                try
                {
                    var dev = EnsureDevice();
                    if (scanInPlace)
                    {
                        // User manually pushed the jammed slide into the scan gate or power-cycled the scanner
                        // while the tray stayed at 'pos': sync the scanner's internal counter via 0xD1 0x80
                        // (no motor movement) and scan directly.
                        scanInPlace = false;
                        syncFreshStartAtSlot1 = false;
                        needsReconnectGuard = false;
                        if (pos <= dev.MaxReportedSlideIndex)
                        {
                            await dev.SetPositionCounterAsync(pos, ct);
                        }
                        _assumedPosition = pos;
                    }
                    else
                    {
                        if (syncFreshStartAtSlot1)
                        {
                            // A freshly inserted magazine is already physically aligned at slot 1, while the DD6000's
                            // internal counter (0xDD[2]) is 0 or leftover from the previous tray. Sync the counter to 1
                            // via 0xD1 0x80 without moving so slot 1 is never skipped.
                            await dev.SetPositionCounterAsync(1, ct);
                            _assumedPosition = 1;
                            syncFreshStartAtSlot1 = false;
                        }
                        bool guardJump = needsReconnectGuard;
                        needsReconnectGuard = false;
                        if (await MoveToAsync(dev, pos, ct, guardReconnectJump: guardJump))
                        {
                            // The scanner ran out of slides before the entered magazine size.
                            mag.ActualCount = pos - 1;
                            _log.Add($"Magazinende nach Fach {pos - 1} (erfasst waren {mag.Capacity}).");
                            break;
                        }
                    }
                    string? calibration = TakeCalibrationReason(settings);
                    image = await ScanWithRetryAsync(dev, settings, calibration is not null, pos, ct);
                    if (calibration is not null)
                    {
                        MarkCalibrated(settings);
                        // New list instead of Add: the UI thread may serialise the order at the same moment.
                        mag.Calibrations = [.. mag.Calibrations, new CalibrationEvent { Position = pos, Time = DateTimeOffset.Now, Reason = calibration }];
                        _log.Add($"Kalibriert vor Fach {pos}: {calibration}.");
                    }
                    lastFrame = (await StatusOrLostAsync(dev, ct)).LastFrame;
                }
                finally
                {
                    _deviceGate.Release();
                }
                var currentImage = image;
                image = null;
                await Task.Run(() => ProcessSlide(order, mag, rec, currentImage, settings, keepIfEmpty: false), ct);
                currentImage = null;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                var (reason, text) = Classify(ex, pos);
                _log.Add($"Fach {pos}: {text} ({ex.GetType().Name}: {ex.Message})");
                if (reason == PauseReason.DeviceLost)
                {
                    needsReconnectGuard = true;
                    await _deviceGate.WaitAsync(ct);
                    try
                    {
                        DropDevice();
                    }
                    finally
                    {
                        _deviceGate.Release();
                    }
                }
                var resumeMode = await PauseAsync(order, mag, pos, reason, text, ct);
                if (resumeMode == ResumeMode.SkipCurrent)
                {
                    MarkFailed(order, rec, text);
                    pos++;
                    scanInPlace = false;
                }
                else
                {
                    scanInPlace = resumeMode == ResumeMode.ScanInPlace;
                }
                continue;
            }

            sw.Stop();
            rec.DurationSeconds = Math.Round(sw.Elapsed.TotalSeconds, 1);
            durations.Add(sw.Elapsed.TotalSeconds);
            _stats.Add(settings.TimingKey, sw.Elapsed.TotalSeconds);
            lock (_gate)
            {
                _runAverage = durations.Average();
                if (rec.State == SlideState.Scanned) _lastScanned = pos;
                _slideProgress = 0;
            }
            _store.Save(order);
            RaiseChanged();

            if (rec.State == SlideState.Empty)
            {
                consecutiveEmpty++;
                if (_options.StopAfterConsecutiveEmpty > 0 && consecutiveEmpty >= _options.StopAfterConsecutiveEmpty && pos < mag.Capacity)
                {
                    mag.ActualCount = Math.Max(0, pos - consecutiveEmpty);
                    _log.Add($"{consecutiveEmpty} leere Fächer in Folge ab Fach {mag.ActualCount + 1} – Magazin bei {mag.ActualCount} beendet.");
                    break;
                }
            }
            else
            {
                consecutiveEmpty = 0;
            }

            if (_options.TrustLastFrame && lastFrame && pos < mag.Capacity)
            {
                mag.ActualCount = pos;
                _log.Add($"Scanner meldet letztes Dia bei Fach {pos} (erfasst waren {mag.Capacity}).");
                break;
            }
            pos++;
        }
    }

    /// <summary>Moves the magazine to <paramref name="pos"/>. Returns true if the magazine ended before that position.</summary>
    private async Task<bool> MoveToAsync(IScannerDevice dev, int pos, CancellationToken ct, bool guardReconnectJump = false)
    {
        if (!_options.VerifyPosition)
        {
            if (_assumedPosition == pos) return false;
            if (_assumedPosition == pos - 1) await dev.NextSlideAsync(ct);
            else await dev.GoToSlideAsync(pos, ct);
            _assumedPosition = pos;
            return false;
        }

        int maxReported = dev.MaxReportedSlideIndex;
        var st = await StatusOrLostAsync(dev, ct);

        // After a USB disconnect + scanner power-cycle, the DigitDia firmware resets its volatile counter
        // (0xDD[2]) back to slot 1 even though the physical tray is still at 'pos'. Never blindly fast-forward
        // across multiple slots on reconnect; pause so the user can either sync in place or confirm fast-forward.
        if (guardReconnectJump && pos <= maxReported && Math.Abs(pos - st.CurrentSlide) > 1)
        {
            throw new TransportException(
                $"Scanner neu verbunden (meldet Fach {st.CurrentSlide}, Ziel: Fach {pos}). "
                + $"Steht das Magazin physisch schon bei Fach {pos}, bitte „Dia liegt drin → scannen“ klicken; "
                + $"nur wenn es wieder bei Fach {st.CurrentSlide} steht, erneut „Vorschub wiederholen“.");
        }

        // Verified live on Reflecta DigitDia 6000 FW 1.16: 0xDD[2] saturates at 99 even when
        // 0xD1 0x04 physically advances cleanly into slot 100+. Once above maxReported, rely on
        // _assumedPosition plus SCSI transport success (mechanical jams still return 09/30/01).
        if (pos > maxReported && st.CurrentSlide >= maxReported)
        {
            if (_assumedPosition == pos) return false;
            if (_assumedPosition == pos - 1 || (_assumedPosition is null && st.CurrentSlide == pos - 1))
            {
                await dev.NextSlideAsync(ct);
                st = await StatusOrLostAsync(dev, ct);
                if (_options.TrustLastFrame && st.LastFrame && st.CurrentSlide < maxReported) return true;
                _assumedPosition = pos;
                return false;
            }
        }

        if (st.CurrentSlide == pos)
        {
            _assumedPosition = pos;
            return false;
        }
        if (st.CurrentSlide == pos - 1) await dev.NextSlideAsync(ct);
        else await dev.GoToSlideAsync(pos, ct);

        st = await StatusOrLostAsync(dev, ct);
        if (st.CurrentSlide == pos || (pos > maxReported && st.CurrentSlide >= maxReported))
        {
            _assumedPosition = pos;
            return false;
        }
        if (_options.TrustLastFrame && st.LastFrame && st.CurrentSlide < pos) return true;
        throw new TransportException($"Der Scanner steht auf Fach {st.CurrentSlide} statt {pos}.");
    }

    private async Task<ScannedSlideImage> ScanWithRetryAsync(IScannerDevice dev, ScanSettings settings, bool calibrate, int pos, CancellationToken ct)
    {
        var progress = new DirectProgress<ScanStepProgress>(p => OnSlideProgress(p, settings));
        for (int attempt = 1; ; attempt++)
        {
            if (calibrate)
            {
                lock (_gate)
                {
                    _isCalibrating = true;
                    _slideProgress = 0;
                }
                RaiseChanged();
            }
            try
            {
                return await dev.ScanAsync(settings, calibrate, progress, ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _log.Add($"Fach {pos}: Scanversuch {attempt} fehlgeschlagen: {ex.Message}");
                // Does the scanner still answer? If not, a retry is pointless.
                await StatusOrLostAsync(dev, ct);
                if (attempt >= 2) throw new ScanFailedException($"Fach {pos}: Der Scan ist zweimal fehlgeschlagen.", ex);
            }
            finally
            {
                bool changed;
                lock (_gate)
                {
                    changed = _isCalibrating;
                    _isCalibrating = false;
                }
                if (changed) RaiseChanged();
            }
        }
    }

    private async Task<DeviceStatus> StatusOrLostAsync(IScannerDevice dev, CancellationToken ct)
    {
        try
        {
            var st = await dev.GetStatusAsync(ct);
            lock (_gate) _scannerPosition = st.CurrentSlide;
            return st;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new DeviceUnavailableException("Der Scanner antwortet nicht mehr.", ex);
        }
    }

    private static (PauseReason Reason, string Text) Classify(Exception ex, int pos) => ex switch
    {
        TransportException => (PauseReason.Transport, $"Pausiert bei Fach {pos}: Der Transport hängt. {ex.Message}"),
        DeviceUnavailableException => (PauseReason.DeviceLost, $"Pausiert bei Fach {pos}: {ex.Message}"),
        ScanFailedException => (PauseReason.ScanError, ex.Message),
        IOException or UnauthorizedAccessException => (PauseReason.ScanError, $"Fach {pos}: Speichern fehlgeschlagen. {ex.Message}"),
        _ => (PauseReason.ScanError, $"Fach {pos}: {ex.Message}")
    };

    private async Task<ResumeMode> PauseAsync(Order order, Magazine mag, int pos, PauseReason reason, string message, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<ResumeMode>(TaskCreationOptions.RunContinuationsAsynchronously);
        var since = DateTimeOffset.Now;
        lock (_gate)
        {
            _state = EngineState.Paused;
            _pauseReason = reason;
            _message = message;
            _pausedSince = since;
            _resume = tcs;
            _slideProgress = 0;
        }
        mag.State = MagazineState.Paused;
        _store.Save(order);
        RaiseChanged();
        if (reason != PauseReason.User) await NotifyAsync("pausiert", message, order, mag, pos);

        using (ct.Register(() => tcs.TrySetCanceled(ct)))
        {
            while (!tcs.Task.IsCompleted)
            {
                var reminder = Task.Delay(TimeSpan.FromMinutes(Math.Max(1, _options.ReminderMinutes)), ct);
                if (await Task.WhenAny(tcs.Task, reminder) == tcs.Task) break;
                if (reminder.IsCompletedSuccessfully && reason != PauseReason.User)
                {
                    await NotifyAsync("pausiert_erinnerung", message, order, mag, pos);
                }
            }
        }
        var mode = await tcs.Task;

        // Someone may have moved slides by hand during the pause: find the position again.
        _assumedPosition = null;
        var pausedFor = DateTimeOffset.Now - since;
        if (pausedFor.TotalMinutes >= _options.RecalibrateAfterPauseMinutes)
        {
            RequestCalibrationInternal($"Pause von {pausedFor.TotalMinutes:0} min");
        }
        lock (_gate)
        {
            _state = EngineState.Scanning;
            _pauseReason = PauseReason.None;
            _message = "";
            _pausedSince = null;
            _resume = null;
        }
        mag.State = MagazineState.Running;
        _store.Save(order);
        string modeLabel = mode switch
        {
            ResumeMode.SkipCurrent => "überspringen",
            ResumeMode.ScanInPlace => "Dia liegt drin",
            _ => "erneut"
        };
        _log.Add($"Fortgesetzt bei Fach {pos} ({modeLabel}).");
        RaiseChanged();
        return mode;
    }

    // ---------------------------------------------------------------- per slide

    private void ProcessSlide(Order order, Magazine mag, SlideRecord rec, ScannedSlideImage image, ScanSettings settings, bool keepIfEmpty)
    {
        var analysis = SlideAnalyzer.Analyze(image, _options.Develop);
        _store.DeleteSlideFiles(order, mag, rec.Position);
        rec.ScannedAt = DateTimeOffset.Now;
        rec.Error = null;
        rec.AutoRotated = false;
        rec.AutoRotatedFrom = null;

        if (analysis.IsEmpty && !keepIfEmpty)
        {
            rec.State = SlideState.Empty;
            rec.Flags = [];
            rec.HasRaw = rec.HasInfrared = false;
            rec.Settings = null;
            return;
        }

        rec.HasRaw = rec.HasInfrared = false;
        if (settings.KeepRaw)
        {
            Directory.CreateDirectory(_store.RawDir(order, mag));
            TiffWriter.SaveRgbTiff(_store.RawPath(order, mag, rec.Position), image);
            rec.HasRaw = true;
            if (image.HasInfrared)
            {
                TiffWriter.SaveInfraredTiff(_store.InfraredPath(order, mag, rec.Position), image);
                rec.HasInfrared = true;
            }
        }

        var flags = new List<string>();
        if (analysis.IsDark) flags.Add("sehr dunkel");
        if (analysis.IsEmpty) flags.Add("sieht leer aus");
        rec.Flags = flags;
        WriteDeveloped(order, mag, rec, image, settings);
        rec.State = SlideState.Scanned;
    }

    /// <summary>Develops and writes the delivery JPEG plus preview and thumbnail.</summary>
    private void WriteDeveloped(Order order, Magazine mag, SlideRecord rec, ScannedSlideImage image, ScanSettings settings)
    {
        Directory.CreateDirectory(_store.MagazineDir(order, mag));
        Directory.CreateDirectory(_store.PreviewDir(order, mag));
        var developed = Developer.Develop(image, settings, rec.Rotation, _options.Develop);

        const string dustSkipped = "Staubkorrektur ausgelassen";
        rec.Flags = rec.Flags.Where(f => f != dustSkipped).ToList();
        if (developed.DustPixels < 0) rec.Flags = [.. rec.Flags, dustSkipped];

        JpegEncoder.Save(_store.JpegPath(order, mag, rec.Position), developed.Image, settings.JpegQuality, image.Dpi, settings.JpegSubsampling);
        var preview = ImageOps.Downscale(developed.Image, _options.PreviewSide);
        JpegEncoder.Save(_store.PreviewPath(order, mag, rec.Position), preview, 85, 96, JpegSubsampling.Yuv420);
        JpegEncoder.Save(_store.ThumbPath(order, mag, rec.Position), ImageOps.Downscale(preview, _options.ThumbSide), 80, 96, JpegSubsampling.Yuv420);
        rec.Settings = settings;
    }

    private void MarkFailed(Order order, SlideRecord rec, string error)
    {
        rec.State = SlideState.Failed;
        rec.Error = error;
        _store.Save(order);
    }

    // ---------------------------------------------------------------- helpers

    private IScannerDevice EnsureDevice()
    {
        if (_device is not null) return _device;
        _device = _factory.Connect(_log.AddDetail);
        _deviceFresh = true;
        _log.Add($"Verbunden: {_device.Name}.");
        return _device;
    }

    private void DropDevice()
    {
        try
        {
            _device?.Dispose();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            _log.Add($"Trennen fehlgeschlagen: {ex.Message}");
        }
        _device = null;
        _assumedPosition = null;
        lock (_gate) _scannerPosition = null;
    }

    private void RequestCalibrationInternal(string reason)
    {
        lock (_gate) _calibrationRequest ??= reason;
    }

    /// <summary>Decides whether the next scan calibrates first. Returns the reason, or null for "no".</summary>
    private string? TakeCalibrationReason(ScanSettings settings)
    {
        lock (_gate)
        {
            string? reason = _calibrationRequest;
            if (reason is null && _deviceFresh) reason = "Scanner neu verbunden";
            if (reason is null && _calibratedKey != settings.CalibrationKey) reason = "Auflösung oder Infrarot geändert";
            return reason;
        }
    }

    private void MarkCalibrated(ScanSettings settings)
    {
        lock (_gate)
        {
            _calibrationRequest = null;
            _deviceFresh = false;
            _calibratedKey = settings.CalibrationKey;
            _lastCalibratedAt = DateTimeOffset.Now;
        }
    }

    private bool HasDiskSpace()
    {
        try
        {
            string root = Path.GetPathRoot(Path.GetFullPath(_store.Root)) ?? _store.Root;
            return new DriveInfo(root).AvailableFreeSpace >= _options.MinFreeBytes;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            // Unknown free space (e.g. network share): do not block the scan on a failed check.
            return true;
        }
    }

    private void OnSlideProgress(ScanStepProgress p, ScanSettings settings)
    {
        long now = Environment.TickCount64;
        bool stateFlip;
        lock (_gate)
        {
            bool finishedCal = _isCalibrating && !p.IsCalibrating;
            stateFlip = _isCalibrating != p.IsCalibrating;
            _isCalibrating = p.IsCalibrating;
            if (finishedCal)
            {
                _calibrationRequest = null;
                _deviceFresh = false;
                _calibratedKey = settings.CalibrationKey;
                _lastCalibratedAt = DateTimeOffset.Now;
            }
            _slideProgress = p.IsCalibrating ? 0 : Math.Clamp(p.Fraction, 0, 1);
            if (!stateFlip && now - _lastProgressTick < 300) return;
            _lastProgressTick = now;
        }
        RaiseChanged();
    }

    private Task NotifyAsync(string type, string message, Order order, Magazine mag, int? pos) =>
        _notifier.NotifyAsync(new EngineNotification(type, message, order.Customer, mag.Name, pos, DateTimeOffset.Now), CancellationToken.None);

    private void RaiseChanged()
    {
        try
        {
            Changed?.Invoke();
        }
        catch (Exception ex)
        {
            // A broken listener (a closed browser tab) must not take the scan down.
            _log.Add($"Anzeige-Aktualisierung fehlgeschlagen: {ex.Message}");
        }
    }

    /// <summary>
    /// Non-blocking single poll of the scanner's physical button register (0xDD[0..1]).
    /// Fires <see cref="HardwareButtonPressed"/> on rising edge (0 -> non-zero) and never blocks active scans.
    /// </summary>
    public async Task<int> PollHardwareButtonOnceAsync(CancellationToken ct = default)
    {
        if (!await _deviceGate.WaitAsync(0, ct)) return 0;
        try
        {
            IScannerDevice? dev;
            lock (_gate)
            {
                if (_state == EngineState.Scanning) return 0;
                dev = _device;
            }
            if (dev is null) return 0;

            var st = await dev.GetStatusAsync(ct);
            bool posChanged;
            lock (_gate)
            {
                posChanged = _scannerPosition != st.CurrentSlide;
                _scannerPosition = st.CurrentSlide;
            }
            if (posChanged) RaiseChanged();

            int cur = st.ButtonState;
            if (cur != 0 && cur != _lastButtonState)
            {
                _lastButtonState = cur;
                _log.Add($"Hardware-Taste am Scanner gedrückt (Code {cur}, 0xDD={st.RawHex}).");
                try { HardwareButtonPressed?.Invoke(cur); }
                catch (Exception ex) { _log.Add($"Hardware-Tasten-Handler fehlgeschlagen: {ex.Message}"); }
                return cur;
            }
            if (cur == 0) _lastButtonState = 0;
            return 0;
        }
        finally
        {
            _deviceGate.Release();
        }
    }

    private async Task RunButtonPollerAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(800, ct);
                IScannerDevice? dev;
                bool canPoll;
                lock (_gate)
                {
                    dev = _device;
                    canPoll = dev is not null && !dev.IsSimulator && _state != EngineState.Scanning;
                }
                if (!canPoll) continue;
                await PollHardwareButtonOnceAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception)
            {
                // Ignore transient USB errors while idle; next tick will retry.
            }
        }
    }

    public void Dispose()
    {
        _lifetime.Cancel();
        try { _buttonPoller.Wait(TimeSpan.FromSeconds(2)); }
        catch (AggregateException) { }
        _lifetime.Dispose();

        Stop();
        try
        {
            _run.Wait(TimeSpan.FromSeconds(10));
        }
        catch (AggregateException)
        {
            // The run task reports its own errors; nothing to add on shutdown.
        }
        DropDevice();
        _deviceGate.Dispose();
    }
}
