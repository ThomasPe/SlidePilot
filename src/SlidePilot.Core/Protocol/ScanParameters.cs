using System.Buffers.Binary;

namespace SlidePilot.Core.Protocol;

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
    CalibrationMode Calibration = CalibrationMode.FirmwareExposureOnly,
    byte? InsertStateOverride = null);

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
/// Verified live on Reflecta DigitDia 6000 (FW 1.16) and SANE pieusb:
///   [0..1] WidthPx, [2..3] HeightLines, [4..5] BytesPerChannelLine (wire indexed line = +2),
///   [6] FilterOffset1, [7] FilterOffset2, [14..15] AvailableLines.
/// </summary>
public sealed record ScannerGeometryParams(
    ushort WidthPx,
    ushort HeightLines,
    byte FilterOffset1,
    byte FilterOffset2,
    ushort BytesPerLine,
    byte[] RawBytes,
    ushort AvailableLines = 0)
{
    public const int ExpectedLength = 0x12; // 18 bytes

    public int RingBufferDepth => FilterOffset1 + FilterOffset2 + 1;

    /// <summary>Wire bytes per line in line-indexed mode (2-byte ASCII tag + channel pixel payload).</summary>
    public int WireBytesPerIndexedLine => BytesPerLine + 2;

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
            BytesPerLine: BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(4, 2)),
            RawBytes: data[..ExpectedLength].ToArray(),
            AvailableLines: BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(14, 2)));
    }
}

/// <summary>
/// Calibration geometry entry parsed from the 128-byte 0x0A/0x95 hardware block.
/// Verified live on Reflecta DigitDia 6000 (FW 1.16): 6-byte entries starting at offset 8:
///   [+0] type (0x00/0x08/0x10/0x20), [+1] sendBits, [+2] receiveBits, [+3] nLines, [+4..+5] pixelsPerLine (u16_le).
/// </summary>
public readonly record struct CalibrationDescriptor(ushort WidthPx, ushort LineCount, ushort BitsPerPixel)
{
    public static CalibrationDescriptor ParseFromBlock95(ReadOnlySpan<byte> block128, byte modeSelector = 0x00)
    {
        if (block128.Length < 14)
        {
            return new CalibrationDescriptor(0, 0, 16);
        }

        int entrySize = block128[5] is >= 6 and <= 16 ? block128[5] : 6;
        int entryCount = block128[6] is >= 1 and <= 8 ? block128[6] : 4;

        for (int i = 0; i < entryCount; i++)
        {
            int off = 8 + i * entrySize;
            if (off + 6 > block128.Length) break;
            if (block128[off] == 0xFF) continue;

            ushort bits = block128[off + 2] > 0 ? block128[off + 2] : (ushort)16;
            ushort lines = block128[off + 3];
            ushort width = BinaryPrimitives.ReadUInt16LittleEndian(block128.Slice(off + 4, 2));
            if (lines > 0 && width > 0 && (i == 0 || block128[off] == modeSelector))
            {
                return new CalibrationDescriptor(width, lines, bits);
            }
        }

        return new CalibrationDescriptor(0, 0, 16);
    }
}
