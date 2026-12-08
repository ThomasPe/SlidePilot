using System.Buffers.Binary;
using DiaScan.Core.Imaging;
using DiaScan.Core.Protocol;
using DiaScan.Core.Transport;

namespace DiaScan.Core.Models;

public readonly record struct ScanProgress(int CompletedRows, int TotalRows, string Stage)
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

    public Task<ScannerStatus> NextSlideAsync(ushort count = 1, CancellationToken ct = default) =>
        RunSlideTransportAsync(action: 0x05, param: count, "FilmNext", ct);

    public Task<ScannerStatus> PreviousSlideAsync(ushort count = 1, CancellationToken ct = default) =>
        RunSlideTransportAsync(action: 0x04, param: count, "FilmPrev", ct);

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

    public async Task<ScannerStatus> GoToSlideAsync(ushort slideIndex, CancellationToken ct = default)
    {
        await _busLock.WaitAsync(ct);
        try
        {
            return await Task.Run(() =>
            {
                _scsi.WaitUnitReady(ct: ct);
                _scsi.SendControlActionD1(0x80, slideIndex, 0, ct);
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
        _scsi.SetChannelHighlightShadow(100, 100, 100, ct);
        byte[] block95 = _scsi.ReadHardwareParamBlock95(ct);
        byte modeSelector = req.ColorMode == ScanColorMode.RgbInfrared ? (byte)0x90 : (byte)0x80;
        var calDesc = CalibrationDescriptor.ParseFromBlock95(block95, modeSelector);

        _scsi.SetScanFrame(x0, y0, x1, y1, ct);
        _scsi.SetScanOption(req.MultiSamplePasses, ct);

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

        _scsi.WaitUnitReady(ct: ct);

        if (req.FocusPosition > 0)
        {
            _scsi.SendControlActionD1(0x10, req.FocusPosition, 0, ct);
            _scsi.WaitUnitReady(ct: ct);
        }

        progress?.Report(new ScanProgress(10, 100, "Applying firmware exposure/gain (0xD7 -> 0xDC)..."));
        var calInfo = _scsi.ReadCalibrationInfoD7(ct);
        _scsi.WriteGainOffsetDc(calInfo.BuildDcPayload(req.MultiExposure), ct);

        progress?.Report(new ScanProgress(15, 100, runHardwareCalLines ? "Starting scan + dark/white calibration..." : "Starting scan..."));
        bool scanStarted = false;
        try
        {
            _scsi.Scan(start: true, ct);
            scanStarted = true;

            if (runHardwareCalLines && calDesc.WidthPx > 0 && calDesc.LineCount > 0)
            {
                RunHostShadingCalibration(calDesc, capByte12, progress, ct);
            }

            var geom = _scsi.GetGeometryParams(ct);
            _log?.Invoke($"GET_PARAM: {geom.WidthPx}x{geom.HeightLines} px, {geom.BytesPerLine} B/line, offsets=({geom.FilterOffset1},{geom.FilterOffset2})");

            bool hasIr = req.ColorMode == ScanColorMode.RgbInfrared;
            int channels = hasIr ? 4 : 3;
            int bits = req.BitDepth == ScanBitDepth.Bits16 ? 16 : 8;

            ShadingCorrector? activeShading = null;
            if (req.EnableShadingCorrection)
            {
                activeShading = _cachedShading is not null && _cachedShading.Width == geom.WidthPx
                    ? _cachedShading
                    : ShadingCorrector.CreateUnity(geom.WidthPx, channels);
            }

            var realigner = new CcdLineRealigner(geom.WidthPx, bits, hasIr, geom.FilterOffset1, geom.FilterOffset2, activeShading);
            var image = new ScannedSlideImage(geom.WidthPx, geom.HeightLines, bits, req.Dpi, status.CurrentSlideIndex, hasIr);

            int totalPhysicalRows = geom.HeightLines + geom.FilterOffset1 + geom.FilterOffset2;
            int totalChannelLines = totalPhysicalRows * channels;

            int maxLinesPerRead = Math.Clamp(Math.Max(channels, (65520 * 2) / Math.Max(1, (int)geom.BytesPerLine)), channels, 240);
            maxLinesPerRead = (maxLinesPerRead / channels) * channels;

            byte[] readBuf = new byte[maxLinesPerRead * geom.BytesPerLine];
            int remainingChannelLines = totalChannelLines;

            while (remainingChannelLines > 0 && realigner.EmittedRows < geom.HeightLines)
            {
                ct.ThrowIfCancellationRequested();
                int batchLines = Math.Min(maxLinesPerRead, remainingChannelLines);
                Span<byte> batchSpan = readBuf.AsSpan(0, batchLines * geom.BytesPerLine);

                _scsi.ReadChannelLines(batchLines, batchSpan, ct);
                remainingChannelLines -= batchLines;

                for (int i = 0; i < batchLines; i++)
                {
                    ReadOnlySpan<byte> rawLine = batchSpan.Slice(i * geom.BytesPerLine, geom.BytesPerLine);
                    realigner.PushRawTaggedLine(rawLine, (y, r, g, b, ir) =>
                    {
                        if (y < geom.HeightLines)
                        {
                            image.WriteRow(y, r, g, b, ir);
                        }
                    });
                }

                progress?.Report(new ScanProgress(
                    realigner.EmittedRows,
                    geom.HeightLines,
                    $"Scanning {req.Dpi} DPI ({realigner.EmittedRows}/{geom.HeightLines} lines)..."));
            }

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

    private void RunHostShadingCalibration(CalibrationDescriptor desc, byte capByte12, IProgress<ScanProgress>? progress, CancellationToken ct)
    {
        // Mirrors DD6000.dll 0x10023226..0x10023311:
        // DigitDia 6000 (0x3A) reads dark lines first when capByte12 in {2, 6, 0x12} or Inquiry[0x35] != 8,
        // then always reads white shading lines, averages per pixel, and computes Q4.12 shading gains.
        bool needsDarkPass = Inquiry.PieModelId == 0x003A &&
                             (capByte12 is 0x02 or 0x06 or 0x12 || Inquiry.HardwareRevision != 8);

        ushort[][]? darkAvg = null;
        if (needsDarkPass)
        {
            progress?.Report(new ScanProgress(18, 100, $"Reading {desc.LineCount} dark calibration lines..."));
            darkAvg = ReadAveragedCalibrationPass(desc.WidthPx, desc.LineCount, ct);
        }

        progress?.Report(new ScanProgress(22, 100, $"Reading {desc.LineCount} white shading lines..."));
        ushort[][] whiteAvg = ReadAveragedCalibrationPass(desc.WidthPx, desc.LineCount, ct);

        _cachedShading = ShadingCorrector.FromCalibrationLines(whiteAvg, darkAvg);
        _log?.Invoke($"Calibration complete: computed Q4.12 shading table ({desc.WidthPx} px, darkPass={needsDarkPass})");
    }

    private ushort[][] ReadAveragedCalibrationPass(int widthPx, int lineCount, CancellationToken ct)
    {
        int bytesPerLine = 2 + widthPx * 2; // 16-bit self-tagged RR/GG/BB/II
        int totalChLines = lineCount * 4;
        byte[] buf = new byte[totalChLines * bytesPerLine];
        _scsi.ReadChannelLines(totalChLines, buf, ct);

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

        ushort[][] avg = new ushort[4][];
        for (int c = 0; c < 4; c++)
        {
            avg[c] = new ushort[widthPx];
            int n = Math.Max(1, counts[c]);
            for (int x = 0; x < widthPx; x++)
            {
                avg[c][x] = (ushort)(sums[c][x] / n);
            }
        }
        return avg;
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

    public void Dispose()
    {
        _busLock.Dispose();
        _transport.Dispose();
    }
}
