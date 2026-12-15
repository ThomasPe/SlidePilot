using System.Buffers.Binary;

namespace SlidePilot.Core.Protocol;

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
    public byte Light { get; init; } = 0x05;
    public ushort MinIntegrationTime { get; init; } = 100;
    public byte[] RawBytes { get; init; } = new byte[ReadLengthD7];

    /// <summary>
    /// Parses the 103-byte 0xD7 response.
    /// Verified live on Reflecta DigitDia 6000 (FW 1.16):
    ///   +60..65 (0x3C): IT[R,G,B], +66..68 (0x42): Offset[R,G,B], +72..74 (0x48): Gain[R,G,B],
    ///   +75 (0x4B): Light, +98..99 (0x62): IT[IR], +100 (0x64): Offset[IR], +102 (0x66): Gain[IR].
    /// </summary>
    public static FirmwareCalibrationInfo ParseD7(ReadOnlySpan<byte> data)
    {
        if (data.Length < ReadLengthD7)
        {
            throw new ArgumentException($"0xD7 buffer must be at least {ReadLengthD7} bytes.", nameof(data));
        }

        ushort itR = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(60, 2));
        ushort itG = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(62, 2));
        ushort itB = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(64, 2));
        ushort itIr = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(98, 2));

        // Guard against a freshly cleared IR exposure if RGB has valid exposure
        if (itIr == 0 && itR > 0) itIr = itR;

        return new FirmwareCalibrationInfo
        {
            IntegrationTime = [itR, itG, itB, itIr],
            AdcOffset = [data[66], data[67], data[68], data[100]],
            Gain = [data[72], data[73], data[74], data[102]],
            Light = data[75],
            MinIntegrationTime = itR,
            RawBytes = data[..ReadLengthD7].ToArray()
        };
    }

    public byte[] BuildDcPayload(
        bool multiExposure = false,
        uint[]? highExposureRgb = null,
        uint[]? lowExposureRgb = null,
        byte insertState = 0,
        byte doubleSample = 0)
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

        buf[0x0F] = Light;
        // Observed in DD6000.dll ScanStratagy (0x1001AC53..0x1001AC93):
        // +0x10 = InsertState (adds CCD line wait cycles to match USB transfer rate and prevent stepper backtracking)
        // +0x11 = DoubleSample
        buf[0x10] = insertState;
        buf[0x11] = doubleSample;
        // IR IT (+0x12..+0x13), IR Offset (+0x14), and IR Gain (+0x16)
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0x12, 2), (ushort)(IntegrationTime[3] & 0xFFFF));
        buf[0x14] = AdcOffset[3];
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
