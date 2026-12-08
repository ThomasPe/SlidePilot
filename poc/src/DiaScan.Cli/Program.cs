using DiaScan.Core.Imaging;
using DiaScan.Core.Models;
using DiaScan.Core.Protocol;
using DiaScan.Core.Transport;

if (args.Length == 0 || args.Contains("--help") || args.Contains("-h"))
{
    Console.WriteLine("""
        DiaScan CLI — Reflecta DigitDia 6000 & PIE USB Scanner Tool (Windows usbscan.sys)

        Usage:
          DiaScan.Cli probe [--mock]                        Enumerate scanners and dump INQUIRY + 0xDD + 0xD7
          DiaScan.Cli slide <next|prev|reload|goto N> [--mock]
          DiaScan.Cli scan [--dpi 250] [--bits 16] [--ir] [--out slide.tif] [--mock]
          DiaScan.Cli batch [--from 1] [--to 50] [--dpi 2500] [--bits 16] [--ir] [--out-dir .\scans] [--prefix Mag01] [--mock]
        """);
    return 0;
}

bool useMock = args.Contains("--mock");
string cmd = args[0].ToLowerInvariant();

if (cmd == "probe" && !useMock)
{
    var devices = UsbscanTransport.EnumerateDevices(filterKnownOnly: false);
    Console.WriteLine($"Found {devices.Count} Windows usbscan.sys device(s):");
    foreach (var d in devices)
    {
        bool supported = ScannerModelRegistry.IsSupportedUsbId(d.VendorId, d.ProductId);
        Console.WriteLine($"  {d.DevicePath}: VID=0x{d.VendorId:X4} PID=0x{d.ProductId:X4} bcd=0x{d.BcdDevice:X4} {(supported ? "[PIE/Reflecta]" : "[Other]")}");
    }
    if (devices.Count == 0)
    {
        Console.WriteLine("No connected scanners found. Pass --mock to test against the DigitDia 6000 simulator.");
        return 0;
    }
}

using var scanner = OpenScanner(useMock);

switch (cmd)
{
    case "probe":
    {
        var inq = scanner.Inquiry;
        Console.WriteLine($"Model:         {scanner.Profile.DisplayName}");
        Console.WriteLine($"Device Path:   {scanner.DevicePath} ({(scanner.IsUsb2HighSpeed ? "USB 2.0" : "USB 1.1")})");
        Console.WriteLine($"Vendor/Prod:   '{inq.Vendor}' / '{inq.Product}' (Sig='{inq.Signature}')");
        Console.WriteLine($"Firmware:      {inq.FirmwareVersion} | PIE Model ID: 0x{inq.PieModelId:X4} | Cap[0x64]: 0x{inq.CapabilityFlags:X2}");
        Console.WriteLine($"Optical DPI:   {inq.MaxOpticalDpi} | Max Width: {inq.MaxOpticalScanWidthPx} px");
        Console.WriteLine($"Valid DPIs:    {string.Join(", ", scanner.Profile.SupportedDpis)}");

        var st = await scanner.GetStatusAsync();
        Console.WriteLine($"Status (0xDD): Slide={st.CurrentSlideIndex}, FeederReady={st.IsSlideFeederReady}, LastFrame={st.IsLastFrame}, Flags=0x{st.StatusFlags:X2}");

        var cal = await scanner.ReadCalibrationInfoAsync();
        Console.WriteLine($"Calib  (0xD7): IT=[{string.Join(",", cal.IntegrationTime)}] Gain=[{string.Join(",", cal.Gain)}] ADC=[{string.Join(",", cal.AdcOffset)}] MinIT={cal.MinIntegrationTime}");
        break;
    }

    case "slide":
    {
        string action = args.Length > 1 ? args[1].ToLowerInvariant() : "status";
        ScannerStatus st = action switch
        {
            "next" => await scanner.NextSlideAsync(),
            "prev" => await scanner.PreviousSlideAsync(),
            "reload" => await scanner.ReloadMagazineAsync(),
            "goto" when args.Length > 2 && ushort.TryParse(args[2], out ushort n) => await scanner.GoToSlideAsync(n),
            _ => await scanner.GetStatusAsync()
        };
        Console.WriteLine($"Slide={st.CurrentSlideIndex}, FeederReady={st.IsSlideFeederReady}, LastFrame={st.IsLastFrame}");
        break;
    }

    case "scan":
    {
        ushort dpi = ParseUShortArg(args, "--dpi", scanner.Profile.SupportedDpis[0]);
        int bits = ParseIntArg(args, "--bits", 16);
        bool ir = args.Contains("--ir");
        string outPath = ParseStringArg(args, "--out", $"slide_{dpi}dpi.tif");

        var req = new ScanRequest(
            Dpi: dpi,
            BitDepth: bits == 8 ? ScanBitDepth.Bits8 : ScanBitDepth.Bits16,
            ColorMode: ir ? ScanColorMode.RgbInfrared : ScanColorMode.Rgb,
            Quality: ScanQuality.Normal,
            AreaInches: ScanRectInches.Full35mmSlide);

        var prog = new Progress<ScanProgress>(p => Console.Write($"\r{p.Stage,-55} ({p.Fraction * 100:0.0}%)"));
        var img = await scanner.ScanSlideAsync(req, prog);
        Console.WriteLine();

        TiffWriter.SaveRgbTiff(outPath, img);
        Console.WriteLine($"Saved RGB TIFF: {Path.GetFullPath(outPath)} ({img.Width}x{img.Height}, {img.BitsPerChannel}-bit)");

        if (img.HasInfrared)
        {
            string irPath = Path.Combine(
                Path.GetDirectoryName(outPath) ?? ".",
                $"{Path.GetFileNameWithoutExtension(outPath)}_ir.tif");
            TiffWriter.SaveInfraredTiff(irPath, img);
            Console.WriteLine($"Saved IR  TIFF: {Path.GetFullPath(irPath)}");
        }
        break;
    }

    case "batch":
    {
        int from = ParseIntArg(args, "--from", 1);
        int to = ParseIntArg(args, "--to", 50);
        ushort dpi = ParseUShortArg(args, "--dpi", scanner.Profile.SupportedDpis[0]);
        int bits = ParseIntArg(args, "--bits", 16);
        bool ir = args.Contains("--ir");
        string outDir = ParseStringArg(args, "--out-dir", "scans");
        string prefix = ParseStringArg(args, "--prefix", "Mag01");

        var slideReq = new ScanRequest(
            Dpi: dpi,
            BitDepth: bits == 8 ? ScanBitDepth.Bits8 : ScanBitDepth.Bits16,
            ColorMode: ir ? ScanColorMode.RgbInfrared : ScanColorMode.Rgb,
            Quality: ScanQuality.Normal,
            AreaInches: ScanRectInches.Full35mmSlide,
            Calibration: CalibrationMode.CalibrateOncePerBatch);

        var batchReq = new BatchScanRequest(from, to, outDir, prefix, slideReq);
        var prog = new Progress<BatchSlideEvent>(ev => Console.WriteLine($"  [{ev.State}] {ev.Message}"));
        var summary = await scanner.BatchScanMagazineAsync(batchReq, prog);
        Console.WriteLine($"Batch done: {summary.SlidesSaved} saved, {summary.SlidesFailed} failed in {summary.Elapsed:mm\\:ss} -> {Path.GetFullPath(outDir)}");
        break;
    }

    default:
        Console.Error.WriteLine($"Unknown command '{cmd}'. Run with --help.");
        return 1;
}

return 0;

static PieScannerDevice OpenScanner(bool mock)
{
    if (mock)
    {
        return PieScannerDevice.ConnectMock(log: msg => Console.WriteLine($"[LOG] {msg}"));
    }

    var devices = UsbscanTransport.EnumerateDevices(filterKnownOnly: true);
    if (devices.Count == 0)
    {
        throw new InvalidOperationException("No supported PIE/Reflecta USB scanner found on \\\\.\\Usbscan0..15. Use --mock to run with the DigitDia 6000 simulator.");
    }
    return PieScannerDevice.ConnectUsbscan(devices[0].DevicePath, log: msg => Console.WriteLine($"[LOG] {msg}"));
}

static ushort ParseUShortArg(string[] a, string name, ushort fallback)
{
    int idx = Array.IndexOf(a, name);
    return idx >= 0 && idx + 1 < a.Length && ushort.TryParse(a[idx + 1], out ushort v) ? v : fallback;
}

static int ParseIntArg(string[] a, string name, int fallback)
{
    int idx = Array.IndexOf(a, name);
    return idx >= 0 && idx + 1 < a.Length && int.TryParse(a[idx + 1], out int v) ? v : fallback;
}

static string ParseStringArg(string[] a, string name, string fallback)
{
    int idx = Array.IndexOf(a, name);
    return idx >= 0 && idx + 1 < a.Length ? a[idx + 1] : fallback;
}
