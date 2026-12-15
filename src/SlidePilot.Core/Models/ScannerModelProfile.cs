using SlidePilot.Core.Protocol;

namespace SlidePilot.Core.Models;

public sealed record ScannerModelProfile(
    string DisplayName,
    ushort VendorId,
    ushort ProductId,
    ushort? PieModelId,
    ushort MaxOpticalDpi,
    ushort[] SupportedDpis,
    bool HasSlideMagazine,
    bool HasInfraredChannel,
    bool InvertStepDirection,
    int DefaultRotationDegrees = 0,
    int MaxReportedSlideIndex = 100);

/// <summary>
/// Multi-model registry for Reflecta / Pacific Image Electronics USB scanners.
/// All USB VID/PIDs, model IDs, DPI tables, and quirks verified against PIEScanner.inf and DD6000.dll.
/// </summary>
public static class ScannerModelRegistry
{
    public const ushort GenesysVendorId = 0x05E3;

    public static readonly ScannerModelProfile DigitDia6000 = new(
        DisplayName: "Reflecta DigitDia 6000",
        VendorId: GenesysVendorId,
        ProductId: 0x0142,
        PieModelId: 0x003A,
        MaxOpticalDpi: 5000,
        SupportedDpis: [250, 500, 1000, 2500, 5000],
        HasSlideMagazine: true,
        HasInfraredChannel: true,
        InvertStepDirection: false,
        DefaultRotationDegrees: 270); // Verified live on DD6000 FW 1.16: raw CCD scan is 90° CW vs upright slides & CyberView X

    public static readonly ScannerModelProfile DigitDia5000 = new(
        DisplayName: "Reflecta DigitDia 5000",
        VendorId: GenesysVendorId,
        ProductId: 0x0142,
        PieModelId: 0x002F,
        MaxOpticalDpi: 3600,
        SupportedDpis: [300, 600, 900, 1200, 1800, 2400, 3600],
        HasSlideMagazine: true,
        HasInfraredChannel: true,
        InvertStepDirection: true, // Verified at DD6000.dll 0x10018D7E + 0x1001005E
        DefaultRotationDegrees: 270);

    public static readonly ScannerModelProfile PowerSlide5000 = new(
        DisplayName: "Pacific Image PowerSlide 5000",
        VendorId: GenesysVendorId,
        ProductId: 0x0142,
        PieModelId: 0x003C,
        MaxOpticalDpi: 5000,
        SupportedDpis: [320, 400, 800, 1600, 3200, 6400],
        HasSlideMagazine: true,
        HasInfraredChannel: true,
        InvertStepDirection: false,
        DefaultRotationDegrees: 270);

    public static readonly ScannerModelProfile DigitDia7000 = new(
        DisplayName: "Reflecta DigitDia 7000",
        VendorId: GenesysVendorId,
        ProductId: 0x0142,
        PieModelId: 0x0055,
        MaxOpticalDpi: 10000,
        SupportedDpis: [250, 500, 1000, 2500, 5000, 7500, 10000],
        HasSlideMagazine: true,
        HasInfraredChannel: true,
        InvertStepDirection: false,
        DefaultRotationDegrees: 270);

    // Additional PIE USB scanners observed in PIEScanner.inf (ready for future expansion)
    public static readonly ScannerModelProfile Rps7200 = new(
        DisplayName: "Reflecta RPS 7200 / PF7250 Pro3",
        VendorId: GenesysVendorId,
        ProductId: 0x0144,
        PieModelId: null,
        MaxOpticalDpi: 7200,
        SupportedDpis: [300, 600, 1200, 1800, 3600, 7200],
        HasSlideMagazine: false,
        HasInfraredChannel: true,
        InvertStepDirection: false);

    public static readonly ScannerModelProfile CrystalScan7200 = new(
        DisplayName: "Reflecta CrystalScan / ProScan 7200",
        VendorId: GenesysVendorId,
        ProductId: 0x0145,
        PieModelId: null,
        MaxOpticalDpi: 7200,
        SupportedDpis: [300, 600, 1200, 1800, 3600, 7200],
        HasSlideMagazine: false,
        HasInfraredChannel: true,
        InvertStepDirection: false);

    public static readonly ScannerModelProfile MediumFormat5000 = new(
        DisplayName: "Reflecta MF 5000 (120/135)",
        VendorId: GenesysVendorId,
        ProductId: 0x0146,
        PieModelId: null,
        MaxOpticalDpi: 3200,
        SupportedDpis: [200, 400, 800, 1600, 3200],
        HasSlideMagazine: false,
        HasInfraredChannel: true,
        InvertStepDirection: false);

    public static IReadOnlyList<ScannerModelProfile> AllProfiles { get; } =
    [
        DigitDia6000,
        DigitDia5000,
        PowerSlide5000,
        DigitDia7000,
        Rps7200,
        CrystalScan7200,
        MediumFormat5000
    ];

    public static bool IsSupportedUsbId(ushort vendorId, ushort productId) =>
        vendorId == GenesysVendorId && productId is >= 0x0142 and <= 0x014B;

    public static ScannerModelProfile Resolve(ushort vendorId, ushort productId, InquiryResponse inquiry)
    {
        if (vendorId == GenesysVendorId && productId == 0x0142)
        {
            return inquiry.PieModelId switch
            {
                0x002F => DigitDia5000,
                0x003A => DigitDia6000,
                0x003C => PowerSlide5000,
                0x0055 => inquiry.MaxOpticalDpi >= 10000
                    ? DigitDia7000
                    : DigitDia7000 with { MaxOpticalDpi = 5000, SupportedDpis = [250, 500, 1000, 2500, 5000] },
                _ => new ScannerModelProfile(
                    $"PIE Slide Scanner (0x{inquiry.PieModelId:X4})",
                    vendorId,
                    productId,
                    inquiry.PieModelId,
                    inquiry.MaxOpticalDpi > 0 ? inquiry.MaxOpticalDpi : (ushort)5000,
                    [250, 500, 1000, 2500, 5000],
                    HasSlideMagazine: true,
                    HasInfraredChannel: true,
                    InvertStepDirection: false,
                    DefaultRotationDegrees: 270)
            };
        }

        foreach (var profile in AllProfiles)
        {
            if (profile.VendorId == vendorId && profile.ProductId == productId)
            {
                return profile;
            }
        }

        return new ScannerModelProfile(
            $"{inquiry.Vendor} {inquiry.Product} (PID 0x{productId:X4})".Trim(),
            vendorId,
            productId,
            inquiry.PieModelId,
            inquiry.MaxOpticalDpi > 0 ? inquiry.MaxOpticalDpi : (ushort)3600,
            [300, 600, 1200, 2400, 3600],
            HasSlideMagazine: productId == 0x0142,
            HasInfraredChannel: true,
            InvertStepDirection: false);
    }
}
