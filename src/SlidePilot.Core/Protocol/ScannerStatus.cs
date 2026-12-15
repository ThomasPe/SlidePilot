using System.Buffers.Binary;

namespace SlidePilot.Core.Protocol;

/// <summary>
/// Parsed 12-byte (0x0C) GET_CONTROL_BIT_LIST (opcode 0xDD) response.
/// Verified against DD6000.dll 0x1000FD40..0x10010330 and 0x10014BC7..0x10014C26.
/// </summary>
public sealed record ScannerStatus(
    ushort ButtonState,
    byte RawSlideIndex,
    byte MagazineStatus,
    byte SlideLoadedFlag,
    byte StatusFlags,
    byte[] RawBytes)
{
    public const int ExpectedLength = 12;

    /// <summary>
    /// 1-based slide slot number (1..100). Verified live on Reflecta DigitDia 6000 FW 1.16:
    /// the scanner firmware stores a 0-based counter (0..99) in 0xDD[2], where 0 = slot 1 and 99 = slot 100.
    /// </summary>
    public int CurrentSlideIndex => RawSlideIndex + 1;

    /// <summary>(buf[6] & 0x07) == 5 indicates DigitDia slide feeder ready for 0xD1 transport commands.</summary>
    public bool IsSlideFeederReady => (StatusFlags & 0x07) == 5;

    public bool IsFeederPresent => (StatusFlags & 0x04) != 0;

    /// <summary>Bit 5 (0x20) of buf[6] indicates end-of-magazine / last frame (GetStatusLastFrame).</summary>
    public bool IsLastFrame => (StatusFlags & 0x20) != 0;

    /// <summary>Verified in DD6000.dll (0x10014C2C): buf[0..1] == 1 indicates the physical SCAN button was pressed.</summary>
    public bool IsScanButtonPressed => ButtonState == 1;

    /// <summary>Verified in DD6000.dll (0x10014C3A): buf[0..1] == 2 indicates the secondary hardware button was pressed.</summary>
    public bool IsSecondaryButtonPressed => ButtonState == 2;

    public static ScannerStatus Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length < ExpectedLength)
        {
            throw new ArgumentException($"0xDD status buffer must be at least {ExpectedLength} bytes.", nameof(data));
        }

        return new ScannerStatus(
            ButtonState: BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(0, 2)),
            RawSlideIndex: data[2],
            MagazineStatus: data[3],
            SlideLoadedFlag: data[4],
            StatusFlags: data[6],
            RawBytes: data[..ExpectedLength].ToArray());
    }
}
