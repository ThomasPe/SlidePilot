using System.Buffers.Binary;

namespace DiaScan.Core.Protocol;

public enum ScanBitDepth
{
    Bits8 = 8,
    Bits16 = 16
}

public enum ScanColorMode
{
    Rgb = 0,
    RgbInfrared = 1
}

public enum ScanQuality
{
    Preview = 0,
    Normal = 1
}

public enum CalibrationMode
{
    /// <summary>Sets MODE SELECT[9] |= 0x08 so firmware skips emitting cal lines and uses 0xD7/0xDC exposure/gain.</summary>
    FirmwareExposureOnly = 0,

    /// <summary>Calibrates on slide 1 (dark/white lines -> host Q4.12 shading table), then caches &amp; reuses across batch slides.</summary>
    CalibrateOncePerBatch = 1,

    /// <summary>Runs dark/white shading calibration before every single slide.</summary>
    CalibrateEverySlide = 2
}

public readonly record struct ScanRectInches(double Left, double Top, double Right, double Bottom)
{
    /// <summary>Standard 35mm mounted slide aperture (~1.45" x 0.98").</summary>
    public static ScanRectInches Full35mmSlide => new(0.0, 0.0, 1.45, 0.98);
    public static ScanRectInches FullSquareMount => new(0.0, 0.0, 1.45, 1.45);
}

public sealed record ScanRequest(
    ushort Dpi,
    ScanBitDepth BitDepth,
    ScanColorMode ColorMode,
    ScanQuality Quality,
    ScanRectInches AreaInches,
    bool MultiExposure = false,
    byte MultiSamplePasses = 1,
    bool EnableShadingCorrection = true,
    ushort FocusPosition = 0,
    CalibrationMode Calibration = CalibrationMode.FirmwareExposureOnly);

public sealed record BatchScanRequest(
    int StartSlide,
    int EndSlide,
    string OutputDirectory,
    string FilePrefix,
    ScanRequest SlideSettings,
    bool StopOnLastFrame = true,
    bool MoveToStartSlideFirst = true,
    bool EjectAtEnd = false);

/// <summary>
/// Parsed 18-byte (0x12) GET_PARAM (opcode 0x0F) response returned by the scanner after MODE SELECT + SCAN.
/// Verified in DD6000.dll 0x1000F6E0.
/// </summary>
public sealed record ScannerGeometryParams(
    ushort WidthPx,
    ushort HeightLines,
    byte FilterOffset1,
    byte FilterOffset2,
    ushort BytesPerLine,
    byte[] RawBytes)
{
    public const int ExpectedLength = 0x12; // 18 bytes

    public int RingBufferDepth => FilterOffset1 + FilterOffset2 + 1;

    public static ScannerGeometryParams Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length < ExpectedLength)
        {
            throw new ArgumentException($"0x0F GET_PARAM buffer must be at least {ExpectedLength} bytes.", nameof(data));
        }

        return new ScannerGeometryParams(
            WidthPx: BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(0, 2)),
            HeightLines: BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(2, 2)),
            FilterOffset1: data[6],
            FilterOffset2: data[7],
            BytesPerLine: BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(14, 2)),
            RawBytes: data[..ExpectedLength].ToArray());
    }
}

/// <summary>
/// Calibration geometry entry parsed from the 128-byte 0x0A/0x95 hardware block (DD6000.dll 0x1000F62D).
/// </summary>
public readonly record struct CalibrationDescriptor(ushort WidthPx, ushort LineCount, ushort BitsPerPixel)
{
    public static CalibrationDescriptor ParseFromBlock95(ReadOnlySpan<byte> block128, byte modeSelector = 0x80)
    {
        if (block128.Length < 64)
        {
            return new CalibrationDescriptor(0, 0, 16);
        }

        // DD6000.dll 0x1000F630: 8 entries of 6 bytes starting at offset 8
        for (int i = 0; i < 8; i++)
        {
            int off = 8 + i * 6;
            if (off + 6 > block128.Length) break;
            if (block128[off] == modeSelector || (i == 0 && block128[off] != 0 && modeSelector == 0))
            {
                ushort lines = block128[off + 1];
                ushort width = BinaryPrimitives.ReadUInt16LittleEndian(block128.Slice(off + 2, 2));
                ushort bits = block128[off + 4];
                return new CalibrationDescriptor(width, lines, bits > 0 ? bits : (ushort)16);
            }
        }

        // Fallback to entry 0 if populated
        ushort fallbackLines = block128[9];
        ushort fallbackWidth = BinaryPrimitives.ReadUInt16LittleEndian(block128.Slice(10, 2));
        ushort fallbackBits = block128[12];
        return new CalibrationDescriptor(fallbackWidth, fallbackLines, fallbackBits > 0 ? fallbackBits : (ushort)16);
    }
}
