using System.Buffers.Binary;

namespace SlidePilot.Core.Protocol;

/// <summary>
/// Low-level 6-byte SCSI command builders and executors for PIE / Reflecta scanners.
/// All opcodes and payload layouts directly observed in DD6000.dll.
/// </summary>
public sealed class PieScsiCommands
{
    private readonly GenesysScsiBridge _bridge;
    private readonly Action<string>? _log;

    public PieScsiCommands(GenesysScsiBridge bridge, Action<string>? log = null)
    {
        _bridge = bridge;
        _log = log;
    }

    /// <summary>Opcode 0x00: TEST UNIT READY. Polls until unit is idle (retries BUSY and 02/04/01 Becoming Ready).</summary>
    public void WaitUnitReady(int maxPolls = 60, CancellationToken ct = default)
    {
        Span<byte> cdb = [0x00, 0x00, 0x00, 0x00, 0x00, 0x00];
        for (int i = 0; i < maxPolls; i++)
        {
            ct.ThrowIfCancellationRequested();
            var (status, sense) = _bridge.ExecuteScsi(cdb, ScsiDirection.None, Span<byte>.Empty, ct: ct);
            if (status == 0x00)
            {
                return;
            }
            if (status == 0x02 && sense is { IsBecomingReady: true })
            {
                if (!_bridge.SkipMechanicalDelays) Thread.Sleep(1000);
                continue;
            }
            throw new ScsiException("TEST UNIT READY failed", status, sense);
        }
        throw new TimeoutException("Scanner did not become ready within timeout.");
    }

    /// <summary>Opcode 0x12: INQUIRY (164 bytes IN).</summary>
    public InquiryResponse Inquiry(CancellationToken ct = default)
    {
        Span<byte> cdb = [0x12, 0x00, 0x00, 0x00, InquiryResponse.ExpectedLength, 0x00];
        byte[] buf = new byte[InquiryResponse.ExpectedLength];
        ExecuteChecked(cdb, ScsiDirection.In, buf, "INQUIRY (0x12)", ct: ct);
        return InquiryResponse.Parse(buf);
    }

    /// <summary>Opcode 0xDD: GET_CONTROL_BIT_LIST (12 bytes IN) — slide index, feeder ready, last-frame flag.</summary>
    public ScannerStatus GetControlStatus(CancellationToken ct = default)
    {
        Span<byte> cdb = [0xDD, 0x00, 0x00, 0x00, ScannerStatus.ExpectedLength, 0x00];
        byte[] buf = new byte[ScannerStatus.ExpectedLength];
        ExecuteChecked(cdb, ScsiDirection.In, buf, "GET_CONTROL_BIT_LIST (0xDD)", ct: ct);
        return ScannerStatus.Parse(buf);
    }

    /// <summary>Opcode 0xD1: 4-byte Slide / Magazine / Focus / Reset hardware command.</summary>
    public void SendControlActionD1(byte action, ushort param = 0, byte flags = 0, CancellationToken ct = default)
    {
        Span<byte> cdb = [0xD1, 0x00, 0x00, 0x00, 0x04, 0x00];
        Span<byte> payload = stackalloc byte[4];
        payload[0] = action;
        BinaryPrimitives.WriteUInt16LittleEndian(payload.Slice(1, 2), param);
        payload[3] = flags;

        _log?.Invoke($"SCSI 0xD1: action=0x{action:X2} param={param} flags=0x{flags:X2}");
        ExecuteChecked(cdb, ScsiDirection.Out, payload, $"CONTROL_ACTION (0xD1 action=0x{action:X2})", ct: ct);
    }

    /// <summary>Opcode 0xF2: Pre-position / release command before scan.</summary>
    public void PrePositionF2(CancellationToken ct = default)
    {
        Span<byte> cdb = [0xF2, 0x00, 0x00, 0x00, 0x06, 0x00];
        ExecuteChecked(cdb, ScsiDirection.None, Span<byte>.Empty, "PRE_POSITION (0xF2)", ct: ct);
        if (!_bridge.SkipMechanicalDelays) Thread.Sleep(2000);
    }

    /// <summary>Opcode 0x0A subcmd 0x0012 (14 B OUT): Set Scan Frame in optical DPI pixels.</summary>
    public void SetScanFrame(ushort x0, ushort y0, ushort x1, ushort y1, CancellationToken ct = default)
    {
        Span<byte> cdb = [0x0A, 0x00, 0x00, 0x00, 0x0E, 0x00];
        Span<byte> payload = stackalloc byte[14];
        BinaryPrimitives.WriteUInt16LittleEndian(payload[0..2], 0x0012);
        BinaryPrimitives.WriteUInt16LittleEndian(payload[2..4], 0x000A);
        BinaryPrimitives.WriteUInt16LittleEndian(payload[4..6], 0x0080);
        BinaryPrimitives.WriteUInt16LittleEndian(payload[6..8], x0);
        BinaryPrimitives.WriteUInt16LittleEndian(payload[8..10], y0);
        BinaryPrimitives.WriteUInt16LittleEndian(payload[10..12], x1);
        BinaryPrimitives.WriteUInt16LittleEndian(payload[12..14], y1);

        _log?.Invoke($"SCSI 0x0A/0x0012 SetScanFrame: ({x0}, {y0}) -> ({x1}, {y1}) optical px");
        ExecuteChecked(cdb, ScsiDirection.Out, payload, "SET_SCAN_FRAME (0x0A/0x12)", ct: ct);
    }

    /// <summary>Opcode 0x0A subcmd 0x0013 (8 B OUT x3): Set per-channel exposure (R=0x02, G=0x04, B=0x08).</summary>
    public void SetChannelExposure(ushort red, ushort green, ushort blue, CancellationToken ct = default)
    {
        Span<byte> cdb = [0x0A, 0x00, 0x00, 0x00, 0x08, 0x00];
        ReadOnlySpan<(byte Ch, ushort Val)> items = [(0x02, red), (0x04, green), (0x08, blue)];
        Span<byte> payload = stackalloc byte[8];

        foreach (var (ch, val) in items)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(payload[0..2], 0x0013);
            BinaryPrimitives.WriteUInt16LittleEndian(payload[2..4], 0x0004);
            payload[4] = ch;
            payload[5] = 0x00;
            BinaryPrimitives.WriteUInt16LittleEndian(payload[6..8], val);
            ExecuteChecked(cdb, ScsiDirection.Out, payload, $"SET_EXPOSURE (0x0A/0x13 ch=0x{ch:X2})", ct: ct);
        }
    }

    /// <summary>Opcode 0x0A subcmd 0x0014 (8 B OUT x3): Set per-channel highlight/shadow.</summary>
    public void SetChannelHighlightShadow(byte red, byte green, byte blue, CancellationToken ct = default)
    {
        Span<byte> cdb = [0x0A, 0x00, 0x00, 0x00, 0x08, 0x00];
        ReadOnlySpan<(byte Ch, byte Val)> items = [(0x02, red), (0x04, green), (0x08, blue)];
        Span<byte> payload = stackalloc byte[8];

        foreach (var (ch, val) in items)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(payload[0..2], 0x0014);
            BinaryPrimitives.WriteUInt16LittleEndian(payload[2..4], 0x0004);
            payload[4] = ch;
            payload[5] = 0x00;
            payload[6] = 0x64;
            payload[7] = val;
            ExecuteChecked(cdb, ScsiDirection.Out, payload, $"SET_HIGHLIGHT_SHADOW (0x0A/0x14 ch=0x{ch:X2})", ct: ct);
        }
    }

    /// <summary>Opcode 0x0A subcmd 0x0017 (6 B OUT): Set scan option / multi-sample count.</summary>
    public void SetScanOption(byte option = 1, CancellationToken ct = default)
    {
        Span<byte> cdb = [0x0A, 0x00, 0x00, 0x00, 0x06, 0x00];
        Span<byte> payload = [0x17, 0x00, 0x02, 0x00, option, 0x00];
        ExecuteChecked(cdb, ScsiDirection.Out, payload, "SET_SCAN_OPTION (0x0A/0x17)", ct: ct);
    }

    /// <summary>Opcode 0x0A subcmd 0x0095 + 0x08 READ (128 B IN): Query hardware info block.</summary>
    public byte[] ReadHardwareParamBlock95(CancellationToken ct = default)
    {
        Span<byte> writeCdb = [0x0A, 0x00, 0x00, 0x00, 0x06, 0x00];
        Span<byte> writePayload = [0x95, 0x00, 0x00, 0x00, 0x00, 0x00];
        ExecuteChecked(writeCdb, ScsiDirection.Out, writePayload, "REQ_HW_BLOCK (0x0A/0x95)", ct: ct);

        if (!_bridge.SkipMechanicalDelays) Thread.Sleep(500);

        Span<byte> readCdb = [0x08, 0x00, 0x00, 0x00, 0x80, 0x00];
        byte[] buf = new byte[0x80];
        ExecuteChecked(readCdb, ScsiDirection.In, buf, "READ_HW_BLOCK (0x08/0x80)", ct: ct);
        return buf;
    }

    /// <summary>
    /// Opcode 0x15: MODE SELECT (16 bytes OUT).
    /// Layout verified in DD6000.dll 0x1001B980, 0x10022E66..0x10022FC3, and 0x100231D0 (byte[9] bit 3 = skip calibration).
    /// </summary>
    public void ModeSelect(
        ushort dpi,
        ScanColorMode colorMode,
        ScanBitDepth bitDepth,
        ScanQuality quality,
        bool skipCalibration = true,
        bool multiExposure = false,
        byte capabilityModeByte12 = 0,
        byte multiSamplePasses = 1,
        bool reverseDirection = false,
        CancellationToken ct = default)
    {
        Span<byte> cdb = [0x15, 0x00, 0x00, 0x00, 0x10, 0x00];
        Span<byte> payload = stackalloc byte[16];
        payload.Clear();

        payload[0] = 0x00;
        payload[1] = 0x0F;
        BinaryPrimitives.WriteUInt16LittleEndian(payload[2..4], dpi);
        payload[4] = colorMode == ScanColorMode.RgbInfrared ? (byte)0x90 : (byte)0x80;
        payload[5] = bitDepth == ScanBitDepth.Bits16 ? (byte)0x20 : (byte)0x04;
        payload[6] = 0x04; // Line-indexed (RR/GG/BB/II self-tagged lines)
        payload[7] = 0x00;
        payload[8] = 0x01; // Little-endian 16-bit pixel samples
        // DD6000.dll 0x100231D0: test byte ptr [ebx+0x185], 8 -> bit 3 skips calibration lines after 0x1B!
        byte qualityByte = quality == ScanQuality.Normal ? (byte)0x01 : (byte)0x00;
        if (skipCalibration) qualityByte |= 0x08;
        payload[9] = qualityByte;
        payload[10] = multiExposure ? (byte)0x04 : (byte)0x00;
        payload[11] = 0x00;
        payload[12] = capabilityModeByte12;
        payload[13] = 0x80; // Threshold = 128
        payload[14] = (byte)((reverseDirection ? 0x20 : 0x10) | (multiSamplePasses & 0x0F));
        payload[15] = 0x00;

        _log?.Invoke($"SCSI 0x15 MODE_SELECT: {dpi} DPI, {colorMode}, {bitDepth}, mask=0x{payload[4]:X2}, depth=0x{payload[5]:X2}, qual=0x{payload[9]:X2} (skipCal={skipCalibration})");
        ExecuteChecked(cdb, ScsiDirection.Out, payload, "MODE_SELECT (0x15)", ct: ct);
    }

    /// <summary>Opcode 0x1B: SCAN (start=true -> 0x01, stop/park=false -> 0x00).</summary>
    public void Scan(bool start, CancellationToken ct = default)
    {
        Span<byte> cdb = [0x1B, 0x00, 0x00, 0x00, start ? (byte)0x01 : (byte)0x00, 0x00];
        _log?.Invoke($"SCSI 0x1B SCAN: {(start ? "START" : "STOP/PARK")}");
        ExecuteChecked(cdb, ScsiDirection.None, Span<byte>.Empty, start ? "SCAN_START (0x1B)" : "SCAN_STOP (0x1B)", ct: ct);
    }

    /// <summary>
    /// Starts a scan (0x1B 0x01). Retries warming-up (02/04/01) and returns true if the scanner
    /// returned 06/82/00 (Calibration disable not granted -> calibration phase MUST be executed).
    /// </summary>
    public bool ScanStart(CancellationToken ct = default)
    {
        Span<byte> cdb = [0x1B, 0x00, 0x00, 0x00, 0x01, 0x00];
        _log?.Invoke("SCSI 0x1B SCAN: START");
        for (int i = 0; i < 30; i++)
        {
            ct.ThrowIfCancellationRequested();
            var (status, sense) = _bridge.ExecuteScsi(cdb, ScsiDirection.None, Span<byte>.Empty, ct: ct);
            if (status == 0x00) return false;
            if (status == 0x02 && sense is { SenseKey: 0x06, Asc: 0x82, Ascq: 0x00 })
            {
                _log?.Invoke("SCSI 0x1B SCAN: scanner requested calibration phase (06/82/00)");
                return true;
            }
            if (status == 0x02 && sense is { IsBecomingReady: true })
            {
                if (!_bridge.SkipMechanicalDelays) Thread.Sleep(3000);
                continue;
            }
            throw new ScsiException("SCAN_START (0x1B) failed", status, sense);
        }
        throw new TimeoutException("Scanner did not finish warming up before SCAN_START.");
    }

    /// <summary>Opcode 0x18: SCSI_COPY — reads the active-pixel CCD mask (0x00 = active pixel, 0x70 = skipped).</summary>
    public byte[] ReadCcdMask(int widthPx, CancellationToken ct = default)
    {
        Span<byte> cdb =
        [
            0x18,
            0x00,
            (byte)((widthPx >> 16) & 0xFF),
            (byte)((widthPx >> 8) & 0xFF),
            (byte)(widthPx & 0xFF),
            0x00
        ];
        byte[] mask = new byte[widthPx];
        ExecuteChecked(cdb, ScsiDirection.In, mask, $"READ_CCD_MASK (0x18 len={widthPx})", ct: ct);
        return mask;
    }

    /// <summary>Opcode 0x0F: GET_PARAM (18 bytes IN) — exact scan width, height, bytes/line, CCD line offsets.</summary>
    public ScannerGeometryParams GetGeometryParams(CancellationToken ct = default)
    {
        Span<byte> cdb = [0x0F, 0x00, 0x00, 0x00, ScannerGeometryParams.ExpectedLength, 0x00];
        byte[] buf = new byte[ScannerGeometryParams.ExpectedLength];
        ExecuteChecked(cdb, ScsiDirection.In, buf, "GET_PARAM (0x0F)", ct: ct);
        return ScannerGeometryParams.Parse(buf);
    }

    /// <summary>Opcode 0xD7: READ_CALIBRATION_INFO (103 bytes IN).</summary>
    public FirmwareCalibrationInfo ReadCalibrationInfoD7(CancellationToken ct = default)
    {
        Span<byte> cdb = [0xD7, 0x00, 0x00, 0x00, FirmwareCalibrationInfo.ReadLengthD7, 0x00];
        byte[] buf = new byte[FirmwareCalibrationInfo.ReadLengthD7];
        ExecuteChecked(cdb, ScsiDirection.In, buf, "READ_CALIBRATION_INFO (0xD7)", ct: ct);
        return FirmwareCalibrationInfo.ParseD7(buf);
    }

    /// <summary>Opcode 0xDC: WRITE_GAIN_OFFSET_EXPOSURE (29 or 53 bytes OUT).</summary>
    public void WriteGainOffsetDc(ReadOnlySpan<byte> payload, CancellationToken ct = default)
    {
        if (payload.Length is not (FirmwareCalibrationInfo.WriteLengthStandardDc or FirmwareCalibrationInfo.WriteLengthMultiExpDc))
        {
            throw new ArgumentException("0xDC payload must be 29 (standard) or 53 (multi-exposure) bytes.", nameof(payload));
        }

        Span<byte> cdb = [0xDC, 0x00, 0x00, 0x00, (byte)payload.Length, 0x00];
        Span<byte> copy = stackalloc byte[payload.Length];
        payload.CopyTo(copy);
        ExecuteChecked(cdb, ScsiDirection.Out, copy, $"WRITE_GAIN_OFFSET (0xDC len={payload.Length})", ct: ct);
    }

    /// <summary>
    /// Opcode 0x08: READ channel-lines.
    /// IMPORTANT: CDB[2..4] (big-endian 24-bit) is the CHANNEL-LINE COUNT (e.g. 4 = 1 RGBI line),
    /// while destination.Length is channelLines * bytesPerLine.
    /// </summary>
    public void ReadChannelLines(int channelLineCount, Span<byte> destination, CancellationToken ct = default)
    {
        Span<byte> cdb =
        [
            0x08,
            0x00,
            (byte)((channelLineCount >> 16) & 0xFF),
            (byte)((channelLineCount >> 8) & 0xFF),
            (byte)(channelLineCount & 0xFF),
            0x00
        ];

        ExecuteChecked(cdb, ScsiDirection.In, destination, $"READ (0x08 lines={channelLineCount})", fastBusyPoll: true, ct: ct);
    }

    private void ExecuteChecked(
        ReadOnlySpan<byte> cdb,
        ScsiDirection direction,
        Span<byte> buffer,
        string opName,
        bool fastBusyPoll = false,
        CancellationToken ct = default)
    {
        var (status, sense) = _bridge.ExecuteScsi(cdb, direction, buffer, fastBusyPoll: fastBusyPoll, ct: ct);
        if (status != 0x00)
        {
            throw new ScsiException($"{opName} failed", status, sense);
        }
    }
}
