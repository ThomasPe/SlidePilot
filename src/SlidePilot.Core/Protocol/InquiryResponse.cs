using System.Buffers.Binary;
using System.Text;

namespace SlidePilot.Core.Protocol;

/// <summary>
/// Parsed 164-byte (0xA4) PIE SCSI INQUIRY response (opcode 0x12).
/// Offsets directly verified in DD6000.dll (0x10018BA0 and 0x1000EE55).
/// </summary>
public sealed record InquiryResponse(
    string Vendor,
    string Product,
    string FirmwareVersion,
    ushort MaxOpticalDpi,
    ushort MaxOpticalScanWidthPx,
    byte HardwareRevision,
    byte CapabilityFlags,
    ushort PieModelId,
    string Signature,
    byte[] RawBytes)
{
    public const int ExpectedLength = 0xA4; // 164 bytes

    public bool IsValidPieScanner => Signature == "PIE";

    public static InquiryResponse Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length < ExpectedLength)
        {
            throw new ArgumentException($"INQUIRY buffer must be at least {ExpectedLength} bytes.", nameof(data));
        }

        string vendor = Encoding.ASCII.GetString(data.Slice(0x08, 8)).TrimEnd('\0', ' ');
        string product = Encoding.ASCII.GetString(data.Slice(0x10, 16)).TrimEnd('\0', ' ');

        // DD6000.dll copies [0x60..0x63] into [0x20..0x23] and prints %c%c%c%c
        string fw60 = Encoding.ASCII.GetString(data.Slice(0x60, 4)).TrimEnd('\0', ' ');
        string fw20 = Encoding.ASCII.GetString(data.Slice(0x20, 4)).TrimEnd('\0', ' ');
        string firmware = !string.IsNullOrWhiteSpace(fw60) ? fw60 : fw20;

        ushort maxDpi = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(0x24, 2));
        ushort maxWidthPx = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(0x2A, 2));
        byte hwRev = data[0x35];
        byte capFlags = data[0x64];
        ushort modelId = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(0x74, 2));
        string sig = Encoding.ASCII.GetString(data.Slice(0x78, 3));

        return new InquiryResponse(
            vendor,
            product,
            firmware,
            maxDpi,
            maxWidthPx,
            hwRev,
            capFlags,
            modelId,
            sig,
            data[..ExpectedLength].ToArray());
    }
}
