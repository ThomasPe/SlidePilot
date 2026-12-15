using System.Buffers.Binary;
using SlidePilot.Core.Imaging;
using SlidePilot.Core.Protocol;
using SlidePilot.Core.Transport;

namespace SlidePilot.Core.Models;

public readonly record struct ScanProgress(int CompletedRows, int TotalRows, string Stage, bool IsCalibrating = false)
{
    public double Fraction => TotalRows > 0 ? Math.Clamp((double)CompletedRows / TotalRows, 0.0, 1.0) : 0.0;
}

public enum BatchSlideState
{
    Advancing,
    Scanning,
    Saved,
    Failed,
    EndOfMagazineReached
}

public sealed record BatchSlideEvent(
    int SlideIndex,
    int CompletedCount,
    int TotalCount,
    BatchSlideState State,
    string Message,
    string? RgbTiffPath = null,
    string? IrTiffPath = null,
    ScannedSlideImage? PreviewImage = null,
    double SlideProgressFraction = 0.0);

public sealed record BatchScanSummary(
    int SlidesSaved,
    int SlidesFailed,
    bool StoppedAtEndOfMagazine,
    bool WasCancelled,
    TimeSpan Elapsed,
    IReadOnlyList<string> SavedFiles);

/// <summary>
/// High-level async, thread-safe scanner session for DigitDia 6000 and other PIE/Reflecta USB scanners.
/// Serializes all USB-SCSI operations cleanly through a SemaphoreSlim so UI interactions never collide on the bus.
/// </summary>
public sealed class PieScannerDevice : IDisposable
{
    private readonly IUsbBridgeTransport _transport;
    private readonly GenesysScsiBridge _bridge;
    private readonly PieScsiCommands _scsi;
    private readonly SemaphoreSlim _busLock = new(1, 1);
    private readonly Action<string>? _log;

    private ShadingCorrector? _cachedShading;

    public string DevicePath => _transport.DevicePath;
    public bool IsMock => _transport is MockDigitDiaTransport;
    public InquiryResponse Inquiry { get; }
    public ScannerModelProfile Profile { get; }
    public bool IsUsb2HighSpeed => _bridge.IsUsb2HighSpeed;
    public bool HasCachedShadingCalibration => _cachedShading is not null;

    private PieScannerDevice(
        IUsbBridgeTransport transport,
        GenesysScsiBridge bridge,
        PieScsiCommands scsi,
        InquiryResponse inquiry,
        ScannerModelProfile profile,
        Action<string>? log)
    {
        _transport = transport;
        _bridge = bridge;
        _scsi = scsi;
        Inquiry = inquiry;
        Profile = profile;
        _log = log;
    }

    public static PieScannerDevice ConnectUsbscan(string devicePath, Action<string>? log = null)
    {
        var transport = UsbscanTransport.Open(devicePath);
        return InitializeFromTransport(transport, skipDelays: false, log);
    }

    public static PieScannerDevice ConnectMock(ushort pieModelId = 0x003A, Action<string>? log = null)
    {
        var transport = new MockDigitDiaTransport(pieModelId: pieModelId);
        return InitializeFromTransport(transport, skipDelays: true, log);
    }

    public static PieScannerDevice InitializeFromTransport(IUsbBridgeTransport transport, bool skipDelays = false, Action<string>? log = null)
    {
        try
        {
            var bridge = new GenesysScsiBridge(transport, log) { SkipMechanicalDelays = skipDelays };
            var scsi = new PieScsiCommands(bridge, log);

            bridge.InitializeBridge();
            var inquiry = scsi.Inquiry();
            if (!inquiry.IsValidPieScanner)
            {
                throw new InvalidDataException($"Device at {transport.DevicePath} did not return PIE signature (got '{inquiry.Signature}').");
            }

            bridge.ConfigureUsb2AndDetectSpeed();
            var profile = ScannerModelRegistry.Resolve(transport.VendorId, transport.ProductId, inquiry);

            log?.Invoke($"Connected: {profile.DisplayName} | FW {inquiry.FirmwareVersion} | ModelId 0x{inquiry.PieModelId:X4} | MaxDPI {inquiry.MaxOpticalDpi}");
            return new PieScannerDevice(transport, bridge, scsi, inquiry, profile, log);
        }
        catch
        {
            transport.Dispose();
            throw;
        }
    }

    public void ClearCachedCalibration() => _cachedShading = null;

    public async Task<ScannerStatus> GetStatusAsync(CancellationToken ct = default)
    {
        await _busLock.WaitAsync(ct);
        try { return await Task.Run(() => _scsi.GetControlStatus(ct), ct); }
        finally { _busLock.Release(); }
    }

    public async Task<FirmwareCalibrationInfo> ReadCalibrationInfoAsync(CancellationToken ct = default)
    {
        await _busLock.WaitAsync(ct);
        try { return await Task.Run(() => _scsi.ReadCalibrationInfoD7(ct), ct); }
        finally { _busLock.Release(); }
    }

    /// <summary>Read-only query of the 128-byte 0x0A/0x95 hardware/shading descriptor block (no motor movement).</summary>
    public async Task<byte[]> ReadHardwareParamBlockAsync(CancellationToken ct = default)
    {
        await _busLock.WaitAsync(ct);
        try { return await Task.Run(() => _scsi.ReadHardwareParamBlock95(ct), ct); }
        finally { _busLock.Release(); }
    }

    // Verified on real Reflecta DigitDia 6000 (FW 1.16): 0x04 moves magazine forward (in), 0x05 backward (out).
    public Task<ScannerStatus> NextSlideAsync(ushort count = 1, CancellationToken ct = default) =>
        RunSlideTransportAsync(action: 0x04, param: count, "FilmNext", ct);

    public Task<ScannerStatus> PreviousSlideAsync(ushort count = 1, CancellationToken ct = default) =>
        RunSlideTransportAsync(action: 0x05, param: count, "FilmPrev", ct);

    public Task<ScannerStatus> EjectSlideLeftAsync(CancellationToken ct = default) =>
        RunSlideTransportAsync(action: 0x02, param: 0, "FilmEjectLeft", ct);

    public Task<ScannerStatus> EjectSlideRightAsync(CancellationToken ct = default) =>
        RunSlideTransportAsync(action: 0x03, param: 0, "FilmEjectRight", ct);

    public Task<ScannerStatus> StepSlideAsync(bool forward, ushort steps = 1, CancellationToken ct = default)
    {
        byte action = Profile.InvertStepDirection
            ? (forward ? (byte)0x01 : (byte)0x00)
            : (forward ? (byte)0x00 : (byte)0x01);
        return RunSlideTransportAsync(action, steps, forward ? "FilmNextStep" : "FilmPrevStep", ct);
    }

    /// <summary>
    /// Physically steps the magazine to <paramref name="slideIndex"/> one slide at a time.
    /// Verified on real DigitDia 6000: 0xD1 action 0x80 only overwrites the internal counter without moving the magazine.
    /// </summary>
    public async Task<ScannerStatus> GoToSlideAsync(ushort slideIndex, CancellationToken ct = default)
    {
        var cur = await GetStatusAsync(ct);
        while (cur.CurrentSlideIndex != slideIndex)
        {
            ct.ThrowIfCancellationRequested();
            int before = cur.CurrentSlideIndex;
            cur = slideIndex > before
                ? await NextSlideAsync(1, ct)
                : await PreviousSlideAsync(1, ct);

            if (slideIndex > before && cur.IsLastFrame && cur.CurrentSlideIndex < slideIndex)
            {
                break;
            }
            if (cur.CurrentSlideIndex == before)
            {
                break;
            }
        }
        return cur;
    }

    /// <summary>
    /// Sets the scanner's internal slide index counter via 0xD1 action 0x80 without moving the magazine physically.
    /// Converts 1-based <paramref name="slideIndex"/> (1..100) to the scanner's 0-based wire counter (0..99).
    /// </summary>
    public async Task<ScannerStatus> SetCurrentPositionAsync(ushort slideIndex, CancellationToken ct = default)
    {
        ushort wireIndex = slideIndex > 0 ? (ushort)(slideIndex - 1) : (ushort)0;
        await _busLock.WaitAsync(ct);
        try
        {
            return await Task.Run(() =>
            {
                _scsi.WaitUnitReady(ct: ct);
                _scsi.SendControlActionD1(0x80, wireIndex, 0, ct);
                _scsi.WaitUnitReady(ct: ct);
                return _scsi.GetControlStatus(ct);
            }, ct);
        }
        finally { _busLock.Release(); }
    }

    public async Task<ScannerStatus> ReloadMagazineAsync(CancellationToken ct = default)
    {
        await _busLock.WaitAsync(ct);
        try
        {
            return await Task.Run(() =>
            {
                _scsi.WaitUnitReady(ct: ct);
                _scsi.SendControlActionD1(0x40, 0, 0, ct);
                _scsi.WaitUnitReady(ct: ct);
                return _scsi.GetControlStatus(ct);
            }, ct);
        }
        finally { _busLock.Release(); }
    }

    /// <summary>
    /// Scans a single slide. Automatically handles cooperative firmware+host dark/white shading calibration
    /// when requested by <see cref="ScanRequest.Calibration"/>.
    /// </summary>
    public async Task<ScannedSlideImage> ScanSlideAsync(
        ScanRequest request,
        IProgress<ScanProgress>? progress = null,
        CancellationToken ct = default)
    {
        await _busLock.WaitAsync(ct);
        try
        {
            return await Task.Run(() => ExecuteScanCore(request, progress, ct), ct);
        }
        finally { _busLock.Release(); }
    }

    /// <summary>
    /// Full-magazine automated batch scan workflow:
    /// Optionally seeks to StartSlide, calibrates once (if CalibrateOncePerBatch), scans each slide,
    /// streams lossless 16-bit RGB (+ IR) TIFF directly to disk to keep memory flat, advances the magazine,
    /// and stops cleanly at EndSlide, LastFrame (0xDD bit 5), or user cancellation.
    /// </summary>
    public async Task<BatchScanSummary> BatchScanMagazineAsync(
        BatchScanRequest batch,
        IProgress<BatchSlideEvent>? progress = null,
        CancellationToken ct = default)
    {
        if (batch.StartSlide < 1 || batch.EndSlide < batch.StartSlide)
        {
            throw new ArgumentException("Invalid slide range.");
        }

        Directory.CreateDirectory(batch.OutputDirectory);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var savedFiles = new List<string>();
        int totalSlides = batch.EndSlide - batch.StartSlide + 1;
        int savedCount = 0;
        int failedCount = 0;
        bool stoppedAtEnd = false;
        bool cancelled = false;

        if (batch.SlideSettings.Calibration == CalibrationMode.CalibrateOncePerBatch)
        {
            ClearCachedCalibration();
        }

        try
        {
            if (Profile.HasSlideMagazine && batch.MoveToStartSlideFirst)
            {
                var cur = await GetStatusAsync(ct);
                if (cur.CurrentSlideIndex != batch.StartSlide)
                {
                    progress?.Report(new BatchSlideEvent(
                        batch.StartSlide, 0, totalSlides, BatchSlideState.Advancing,
                        $"Moving magazine to start slide #{batch.StartSlide}..."));
                    await GoToSlideAsync((ushort)batch.StartSlide, ct);
                }
            }

            for (int i = 0; i < totalSlides; i++)
            {
                ct.ThrowIfCancellationRequested();
                int slideNum = batch.StartSlide + i;

                if (i > 0 && Profile.HasSlideMagazine)
                {
                    progress?.Report(new BatchSlideEvent(
                        slideNum, savedCount, totalSlides, BatchSlideState.Advancing,
                        $"Advancing to slide #{slideNum}..."));

                    var st = await NextSlideAsync(1, ct);
                    if (batch.StopOnLastFrame && st.IsLastFrame && slideNum > st.CurrentSlideIndex)
                    {
                        stoppedAtEnd = true;
                        progress?.Report(new BatchSlideEvent(
                            st.CurrentSlideIndex, savedCount, totalSlides, BatchSlideState.EndOfMagazineReached,
                            $"End of magazine reported at slide #{st.CurrentSlideIndex}."));
                        break;
                    }
                }

                try
                {
                    var slideProg = new Progress<ScanProgress>(p =>
                    {
                        progress?.Report(new BatchSlideEvent(
                            slideNum, savedCount, totalSlides, BatchSlideState.Scanning,
                            $"Slide #{slideNum} ({i + 1}/{totalSlides}): {p.Stage}",
                            SlideProgressFraction: p.Fraction));
                    });

                    var image = await ScanSlideAsync(batch.SlideSettings, slideProg, ct);

                    string baseName = $"{batch.FilePrefix}_{slideNum:D3}";
                    string rgbPath = Path.Combine(batch.OutputDirectory, $"{baseName}.tif");
                    TiffWriter.SaveRgbTiff(rgbPath, image);
                    savedFiles.Add(rgbPath);

                    string? irPath = null;
                    if (image.HasInfrared)
                    {
                        irPath = Path.Combine(batch.OutputDirectory, $"{baseName}_ir.tif");
                        TiffWriter.SaveInfraredTiff(irPath, image);
                        savedFiles.Add(irPath);
                    }

                    savedCount++;
                    _log?.Invoke($"Batch: Saved slide #{slideNum} -> {rgbPath}");

                    progress?.Report(new BatchSlideEvent(
                        slideNum, savedCount, totalSlides, BatchSlideState.Saved,
                        $"Saved slide #{slideNum} ({savedCount}/{totalSlides})",
                        RgbTiffPath: rgbPath,
                        IrTiffPath: irPath,
                        PreviewImage: image,
                        SlideProgressFraction: 1.0));

                    if (batch.StopOnLastFrame && Profile.HasSlideMagazine && i < totalSlides - 1)
                    {
                        var postStatus = await GetStatusAsync(ct);
                        if (postStatus.IsLastFrame)
                        {
                            stoppedAtEnd = true;
                            progress?.Report(new BatchSlideEvent(
                                slideNum, savedCount, totalSlides, BatchSlideState.EndOfMagazineReached,
                                $"Reached last slide in magazine (#{slideNum})."));
                            break;
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    failedCount++;
                    _log?.Invoke($"Batch error on slide #{slideNum}: {ex.Message}");
                    progress?.Report(new BatchSlideEvent(
                        slideNum, savedCount, totalSlides, BatchSlideState.Failed,
                        $"Slide #{slideNum} failed: {ex.Message}"));
                }
            }

            if (batch.EjectAtEnd && Profile.HasSlideMagazine)
            {
                await EjectSlideLeftAsync(ct);
            }
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
            _log?.Invoke($"Batch scan cancelled after {savedCount} saved slide(s).");
        }

        sw.Stop();
        return new BatchScanSummary(savedCount, failedCount, stoppedAtEnd, cancelled, sw.Elapsed, savedFiles);
    }

    private ScannedSlideImage ExecuteScanCore(ScanRequest req, IProgress<ScanProgress>? progress, CancellationToken ct)
    {
        progress?.Report(new ScanProgress(0, 100, "Checking scanner status..."));
        var status = _scsi.GetControlStatus(ct);
        _scsi.WaitUnitReady(ct: ct);

        ushort optDpi = Inquiry.MaxOpticalDpi > 0 ? Inquiry.MaxOpticalDpi : Profile.MaxOpticalDpi;
        ushort maxW = Inquiry.MaxOpticalScanWidthPx > 0 ? Inquiry.MaxOpticalScanWidthPx : (ushort)(optDpi * 1.45);
        ushort x0 = (ushort)Math.Clamp((int)(req.AreaInches.Left * optDpi), 0, maxW);
        ushort y0 = (ushort)Math.Max(0, (int)(req.AreaInches.Top * optDpi));
        ushort x1 = (ushort)Math.Clamp((int)(req.AreaInches.Right * optDpi), x0 + 16, maxW);
        ushort y1 = (ushort)Math.Max(y0 + 16, (int)(req.AreaInches.Bottom * optDpi));

        progress?.Report(new ScanProgress(5, 100, "Configuring scan parameters..."));
        _scsi.SetChannelExposure(100, 100, 100, ct);
        // Highlight is fixed to 0x64 (100%) in PieScsiCommands; shadow must be < highlight (0 = default, 100 fails with 05/26/89).
        _scsi.SetChannelHighlightShadow(0, 0, 0, ct);
        byte[] block95 = _scsi.ReadHardwareParamBlock95(ct);
        var calDesc = CalibrationDescriptor.ParseFromBlock95(block95);
        _log?.Invoke($"Block95 calDesc: width={calDesc.WidthPx}, lines={calDesc.LineCount}, bits={calDesc.BitsPerPixel}, hwRev={Inquiry.HardwareRevision}, cap64=0x{Inquiry.CapabilityFlags:X2}");

        _scsi.SetScanFrame(x0, y0, x1, y1, ct);
        _scsi.SetScanOption(req.MultiSamplePasses, ct);
        _scsi.WaitUnitReady(ct: ct);

        progress?.Report(new ScanProgress(8, 100, "Applying initial exposure/gain (0xD7 -> 0xDC)..."));
        var initCal = _scsi.ReadCalibrationInfoD7(ct);
        byte insertState = req.InsertStateOverride ?? ComputeInsertState(req.Dpi, req.ColorMode == ScanColorMode.RgbInfrared);
        _log?.Invoke($"D7 CalInfo (init): IT=[{string.Join(",", initCal.IntegrationTime)}] Gain=[{string.Join(",", initCal.Gain)}] ADC=[{string.Join(",", initCal.AdcOffset)}] Light=0x{initCal.Light:X2} InsertState={insertState}");
        _scsi.WriteGainOffsetDc(initCal.BuildDcPayload(req.MultiExposure, insertState: insertState), ct);
        _scsi.WaitUnitReady(ct: ct);

        // Decide whether firmware should emit calibration lines after 0x1B (MODE SELECT[9] bit 3 == 0)
        bool runHardwareCalLines = req.Calibration switch
        {
            CalibrationMode.CalibrateEverySlide => true,
            CalibrationMode.CalibrateOncePerBatch => _cachedShading is null,
            _ => false
        };
        bool skipCalibrationBit = !runHardwareCalLines;

        byte capByte12 = ComputeModeSelectByte12(Inquiry.CapabilityFlags);
        _scsi.ModeSelect(
            dpi: req.Dpi,
            colorMode: req.ColorMode,
            bitDepth: req.BitDepth,
            quality: req.Quality,
            skipCalibration: skipCalibrationBit,
            multiExposure: req.MultiExposure,
            capabilityModeByte12: capByte12,
            multiSamplePasses: req.MultiSamplePasses,
            ct: ct);

        if (Profile.HasSlideMagazine || req.FocusPosition > 0)
        {
            // Verified on real DigitDia 6000 & SANE pieusb: SLIDE_INIT (0xD1 action=0x10) before 0x1B.
            ushort initParam = req.FocusPosition > 0 ? req.FocusPosition : (ushort)1;
            _scsi.SendControlActionD1(0x10, initParam, 0, ct);
            _scsi.WaitUnitReady(ct: ct);
        }

        progress?.Report(new ScanProgress(15, 100, runHardwareCalLines ? "Starting scan + shading calibration..." : "Starting scan..."));
        bool scanStarted = false;
        try
        {
            if (runHardwareCalLines)
            {
                progress?.Report(new ScanProgress(0, 100, "Kalibrierung läuft…", IsCalibrating: true));
            }
            bool mustCalibrate = _scsi.ScanStart(ct);
            scanStarted = true;
            _scsi.WaitUnitReady(ct: ct);

            if ((runHardwareCalLines || mustCalibrate) && calDesc.WidthPx > 0 && calDesc.LineCount > 0)
            {
                progress?.Report(new ScanProgress(20, 100, "Kalibrierung läuft…", IsCalibrating: true));
                var phase1Cal = _scsi.ReadCalibrationInfoD7(ct);
                _log?.Invoke($"D7 CalInfo (phase1): IT=[{string.Join(",", phase1Cal.IntegrationTime)}] Gain=[{string.Join(",", phase1Cal.Gain)}] ADC=[{string.Join(",", phase1Cal.AdcOffset)}] Light=0x{phase1Cal.Light:X2} InsertState={insertState}");
                _scsi.WriteGainOffsetDc(phase1Cal.BuildDcPayload(req.MultiExposure, insertState: insertState), ct);
                RunHostShadingCalibration(calDesc, progress, ct);
                _scsi.WaitUnitReady(ct: ct);
            }

            byte[]? ccdMask = calDesc.WidthPx > 0 ? _scsi.ReadCcdMask(calDesc.WidthPx, ct) : null;

            var geom = _scsi.GetGeometryParams(ct);
            int wireBpl = geom.WireBytesPerIndexedLine;
            _log?.Invoke($"GET_PARAM: {geom.WidthPx}x{geom.HeightLines} px, payloadBpl={geom.BytesPerLine}, wireBpl={wireBpl}, offsets=({geom.FilterOffset1},{geom.FilterOffset2}), raw={Convert.ToHexString(geom.RawBytes)}");
            _scsi.WaitUnitReady(ct: ct);

            bool hasIr = req.ColorMode == ScanColorMode.RgbInfrared;
            int channels = hasIr ? 4 : 3;
            int bits = req.BitDepth == ScanBitDepth.Bits16 ? 16 : 8;

            ShadingCorrector? activeShading = null;
            if (req.EnableShadingCorrection && _cachedShading is not null)
            {
                activeShading = ccdMask is not null && _cachedShading.Width != geom.WidthPx
                    ? _cachedShading.SubsampleByCcdMask(ccdMask, geom.WidthPx)
                    : (_cachedShading.Width == geom.WidthPx ? _cachedShading : null);
            }

            // Verified live on DigitDia 6000 FW 1.16: indexed lines arrive already vertically aligned by firmware (offset=0).
            var realigner = new CcdLineRealigner(geom.WidthPx, bits, hasIr, filterOffset1: 0, filterOffset2: 0, activeShading);
            int rot = Profile.DefaultRotationDegrees;
            bool swapAxes = rot is 90 or 270;
            int outWidth = swapAxes ? geom.HeightLines : geom.WidthPx;
            int outHeight = swapAxes ? geom.WidthPx : geom.HeightLines;
            var image = new ScannedSlideImage(outWidth, outHeight, bits, req.Dpi, status.CurrentSlideIndex, hasIr);

            int totalChannelLines = geom.HeightLines * channels;
            // Read ~1 MB per SCSI 0x08 READ (GenesysScsiBridge splits into <= 0xFFF0 bulk chunks automatically).
            // Avoids 1-line reads at 5000 DPI that caused scanner buffer-full backtracking and slow scans.
            const int targetReadBytes = 1024 * 1024;
            int maxLinesPerRead = Math.Clamp(
                Math.Max(channels, (targetReadBytes / Math.Max(1, wireBpl) / channels) * channels),
                channels,
                240);
            _log?.Invoke($"Streaming {totalChannelLines} ch-lines in batches of {maxLinesPerRead} ({maxLinesPerRead * wireBpl / 1024} KB/READ)");

            byte[] readBuf = new byte[maxLinesPerRead * wireBpl];
            int remainingChannelLines = totalChannelLines;
            bool loggedTags = false;

            while (remainingChannelLines > 0 && realigner.EmittedRows < geom.HeightLines)
            {
                ct.ThrowIfCancellationRequested();
                int batchLines = Math.Min(maxLinesPerRead, remainingChannelLines);
                Span<byte> batchSpan = readBuf.AsSpan(0, batchLines * wireBpl);

                _scsi.ReadChannelLines(batchLines, batchSpan, ct);
                remainingChannelLines -= batchLines;

                if (!loggedTags)
                {
                    loggedTags = true;
                    int sampleCount = Math.Min(16, batchLines);
                    var tags = new string[sampleCount];
                    for (int t = 0; t < sampleCount; t++)
                    {
                        var raw = batchSpan.Slice(t * wireBpl, Math.Min(2, wireBpl));
                        tags[t] = $"{(char)raw[0]}{(char)raw[1]}";
                    }
                    _log?.Invoke($"First {sampleCount} line tags: {string.Join(" ", tags)}");
                }

                for (int i = 0; i < batchLines; i++)
                {
                    ReadOnlySpan<byte> rawLine = batchSpan.Slice(i * wireBpl, wireBpl);
                    realigner.PushRawTaggedLine(rawLine, (y, r, g, b, ir) =>
                    {
                        if (y < geom.HeightLines)
                        {
                            image.WriteRowRotated(y, geom.WidthPx, geom.HeightLines, rot, r, g, b, ir);
                        }
                    });
                }

                progress?.Report(new ScanProgress(
                    realigner.EmittedRows,
                    geom.HeightLines,
                    $"Scanning {req.Dpi} DPI ({realigner.EmittedRows}/{geom.HeightLines} lines)..."));
            }

            _log?.Invoke($"Stream complete: emitted={realigner.EmittedRows}/{geom.HeightLines}, maxChannelLead={realigner.MaxBufferedLead}");
            progress?.Report(new ScanProgress(geom.HeightLines, geom.HeightLines, "Scan complete"));
            return image;
        }
        finally
        {
            if (scanStarted)
            {
                try { _scsi.Scan(start: false, CancellationToken.None); }
                catch (Exception ex) { _log?.Invoke($"Warning: SCAN STOP (0x1B 0x00) failed: {ex.Message}"); }
            }
        }
    }

    private void RunHostShadingCalibration(CalibrationDescriptor desc, IProgress<ScanProgress>? progress, CancellationToken ct)
    {
        // Verified live on DigitDia 6000 FW 1.16 & SANE pieusb:
        // Read first 4 shading lines -> WaitUnitReady -> read remaining (nLines*4 - 4) lines, then compute mean-normalized Q4.12 gains.
        progress?.Report(new ScanProgress(50, 100, $"Reading {desc.LineCount} shading calibration lines...", IsCalibrating: true));
        int widthPx = desc.WidthPx;
        int bytesPerLine = 2 + widthPx * 2;
        int totalChLines = desc.LineCount * 4;
        byte[] buf = new byte[totalChLines * bytesPerLine];

        int firstBatch = Math.Min(4, totalChLines);
        _scsi.ReadChannelLines(firstBatch, buf.AsSpan(0, firstBatch * bytesPerLine), ct);
        if (totalChLines > firstBatch)
        {
            _scsi.WaitUnitReady(ct: ct);
            _scsi.ReadChannelLines(totalChLines - firstBatch, buf.AsSpan(firstBatch * bytesPerLine), ct);
        }

        long[][] sums = [new long[widthPx], new long[widthPx], new long[widthPx], new long[widthPx]];
        int[] counts = new int[4];

        for (int i = 0; i < totalChLines; i++)
        {
            ReadOnlySpan<byte> line = buf.AsSpan(i * bytesPerLine, bytesPerLine);
            ushort tag = BinaryPrimitives.ReadUInt16LittleEndian(line[0..2]);
            if (!CcdLineRealigner.TryParseLineTag(tag, out var ch, out _)) continue;
            int c = (int)ch;
            counts[c]++;
            for (int x = 0; x < widthPx; x++)
            {
                sums[c][x] += BinaryPrimitives.ReadUInt16LittleEndian(line.Slice(2 + x * 2, 2));
            }
        }

        ushort[][] whiteAvg = new ushort[4][];
        for (int c = 0; c < 4; c++)
        {
            whiteAvg[c] = new ushort[widthPx];
            int n = Math.Max(1, counts[c]);
            for (int x = 0; x < widthPx; x++)
            {
                whiteAvg[c][x] = (ushort)(sums[c][x] / n);
            }
        }

        _cachedShading = ShadingCorrector.FromWhiteMean(whiteAvg);
        _log?.Invoke($"Calibration complete: computed Q4.12 shading table ({widthPx} px, {desc.LineCount} lines/ch)");
    }

    private async Task<ScannerStatus> RunSlideTransportAsync(byte action, ushort param, string label, CancellationToken ct)
    {
        await _busLock.WaitAsync(ct);
        try
        {
            return await Task.Run(() =>
            {
                _scsi.WaitUnitReady(ct: ct);
                var status = _scsi.GetControlStatus(ct);
                if (!status.IsSlideFeederReady)
                {
                    throw new InvalidOperationException(
                        $"{label} rejected: slide feeder not ready (0xDD flags=0x{status.StatusFlags:X2}, expected low 3 bits == 5).");
                }
                _scsi.SendControlActionD1(action, param, 0, ct);
                _scsi.WaitUnitReady(ct: ct);
                return _scsi.GetControlStatus(ct);
            }, ct);
        }
        finally { _busLock.Release(); }
    }

    private static byte ComputeModeSelectByte12(byte inquiryCap64)
    {
        byte masked = (byte)(inquiryCap64 & 0x06);
        return masked is 0x06 or 0x02 ? masked : (byte)0x00;
    }

    private static byte ComputeInsertState(ushort dpi, bool hasInfrared)
    {
        // Derived from DD6000.dll ScanStratagy (0x1001AC68..0x1001AC8A):
        // adds CCD wait states at high DPI to match USB transfer speed and avoid stepper backtracking.
        if (dpi >= 5000) return hasInfrared ? (byte)3 : (byte)2;
        if (dpi >= 2500) return hasInfrared ? (byte)1 : (byte)0;
        return 0;
    }

    public void Dispose()
    {
        _busLock.Dispose();
        _transport.Dispose();
    }
}
