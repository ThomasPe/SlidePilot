using System.Buffers.Binary;

namespace DiaScan.Core.Protocol;

/// <summary>
/// Parsed 103-byte (0x67) READ_CALIBRATION_INFO (opcode 0xD7) firmware exposure/gain/ADC readout,
/// and serializer for 29-byte / 53-byte WRITE_GAIN_OFFSET_EXPOSURE (opcode 0xDC).
/// Verified in DD6000.dll 0x1000F940 and 0x1001A234..0x1001A347.
/// </summary>
public sealed class FirmwareCalibrationInfo
{
    public const int ReadLengthD7 = 0x67;   // 103 bytes
    public const int WriteLengthStandardDc = 0x1D; // 29 bytes
    public const int WriteLengthMultiExpDc = 0x35; // 53 bytes

    public uint[] IntegrationTime { get; init; } = [1000, 1000, 1000, 1000]; // R, G, B, IR
    public byte[] AdcOffset { get; init; } = [0, 0, 0, 0];                   // R, G, B, IR
    public byte[] Gain { get; init; } = [32, 32, 32, 32];                    // R, G, B, IR
    public ushort MinIntegrationTime { get; init; } = 100;
    public byte[] RawBytes { get; init; } = new byte[ReadLengthD7];

    public static FirmwareCalibrationInfo ParseD7(ReadOnlySpan<byte> data)
    {
        if (data.Length < ReadLengthD7)
        {
            throw new ArgumentException($"0xD7 buffer must be at least {ReadLengthD7} bytes.", nameof(data));
        }

        return new FirmwareCalibrationInfo
        {
            IntegrationTime =
            [
                BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(0x00, 2)),
                BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(0x02, 2)),
                BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(0x04, 2)),
                BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(0x26, 2))
            ],
            AdcOffset = [data[0x06], data[0x07], data[0x08], data[0x28]],
            Gain = [data[0x0C], data[0x0D], data[0x0E], data[0x2A]],
            MinIntegrationTime = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(0x3E, 2)),
            RawBytes = data[..ReadLengthD7].ToArray()
        };
    }

    public byte[] BuildDcPayload(bool multiExposure = false, uint[]? highExposureRgb = null, uint[]? lowExposureRgb = null)
    {
        byte[] buf = new byte[multiExposure ? WriteLengthMultiExpDc : WriteLengthStandardDc];

        // Low 16-bit IT for R, G, B (+0x00..+0x05) and high 16-bit IT (+0x17..+0x1C)
        for (int c = 0; c < 3; c++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(c * 2, 2), (ushort)(IntegrationTime[c] & 0xFFFF));
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0x17 + c * 2, 2), (ushort)((IntegrationTime[c] >> 16) & 0xFFFF));
            buf[0x06 + c] = AdcOffset[c];
            buf[0x0C + c] = Gain[c];
        }

        // IR IT (+0x12..+0x13) and IR Gain (+0x16)
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0x12, 2), (ushort)(IntegrationTime[3] & 0xFFFF));
        buf[0x16] = Gain[3];

        if (multiExposure)
        {
            for (int c = 0; c < 3; c++)
            {
                uint hi = highExposureRgb is { Length: >= 3 } ? highExposureRgb[c] : IntegrationTime[c] * 2;
                uint lo = lowExposureRgb is { Length: >= 3 } ? lowExposureRgb[c] : Math.Max(MinIntegrationTime, IntegrationTime[c] / 2);
                BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x1D + c * 4, 4), hi);
                BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x29 + c * 4, 4), lo);
            }
        }

        return buf;
    }
}
