using System.Buffers.Binary;
using SlidePilot.Core.Transport;

namespace SlidePilot.Core.Protocol;

public enum ScsiDirection
{
    None = 0,
    In = 1,
    Out = 2
}

public readonly record struct ScsiSenseData(byte SenseKey, byte Asc, byte Ascq, byte[] RawSense)
{
    public bool IsBecomingReady => SenseKey == 0x02 && Asc == 0x04 && Ascq == 0x01;
    public bool IsNotReady => SenseKey == 0x02;
    public override string ToString() => $"SenseKey=0x{SenseKey:X2} ASC=0x{Asc:X2} ASCQ=0x{Ascq:X2} Raw={Convert.ToHexString(RawSense)}";
}

public sealed class ScsiException : IOException
{
    public byte ScsiStatus { get; }
    public ScsiSenseData? Sense { get; }

    public ScsiException(string message, byte scsiStatus, ScsiSenseData? sense = null)
        : base(sense is null ? $"{message} (SCSI status=0x{scsiStatus:X2})" : $"{message} (SCSI status=0x{scsiStatus:X2}, {sense})")
    {
        ScsiStatus = scsiStatus;
        Sense = sense;
    }
}

/// <summary>
/// Implements the Genesys Logic USB-to-SCSI bridge framing observed in DD6000.dll (CUSBInterface):
/// - Knock sequences (0x30 reset, 0x00 select, 0xE0 command attention)
/// - 0x84 SCSI bus phase/status state machine (0x00 DATA OUT, 0x01 DATA IN, 0x03 STATUS)
/// - Mandatory 0xFFF0 (65,520-byte) bulk chunking with 8-byte wValue=0x82 framing headers
/// - Automatic BUSY (0x08) retry and CHECK CONDITION (0x02) -> REQUEST SENSE (0x03)
/// - Non-destructive protocol desync recovery (unlike CyberView X's fatal CloseHandle + MessageBox)
/// </summary>
public sealed class GenesysScsiBridge
{
    public const int MaxBulkChunkBytes = 0xFFF0; // 65,520 bytes (observed in 0x1002D2E0 & 0x1002E6A0)

    private const uint RegBulkHeader = 0x82;
    private const uint RegPhaseOrStatus = 0x84;
    private const uint RegCommandByte = 0x85;
    private const uint RegControlStrobe = 0x87;
    private const uint RegAttentionPort = 0x88;
    private const uint RegUsb2Mode = 0x8C;
    private const uint RegUsbSpeed = 0x8E;

    private const byte PhaseDataOut = 0x00;
    private const byte PhaseDataIn = 0x01;
    private const byte PhaseStatus = 0x03;

    private const byte ScsiStatusGood = 0x00;
    private const byte ScsiStatusCheckCondition = 0x02;
    private const byte ScsiStatusBusy = 0x08;

    private static readonly byte[] KnockPrefix = [0xFF, 0xAA, 0x55, 0x00, 0xFF, 0x87, 0x78];

    private readonly IUsbBridgeTransport _transport;
    private readonly Action<string>? _log;

    public bool IsUsb2HighSpeed { get; private set; }
    public bool SkipMechanicalDelays { get; set; }

    public GenesysScsiBridge(IUsbBridgeTransport transport, Action<string>? log = null)
    {
        _transport = transport;
        _log = log;
    }

    /// <summary>
    /// Runs the bridge initialization handshake observed at DD6000.dll 0x1002F933..0x1002FB8A.
    /// </summary>
    public void InitializeBridge()
    {
        _log?.Invoke("Bridge: WriteReg(0x87, 0x04) + Knock(0x30) x2 + Knock(0x00)");
        WriteByte(RegControlStrobe, 0x04);
        SendKnock(0x30);
        SendKnock(0x30);
        SendKnock(0x00);
    }

    /// <summary>
    /// Enables USB 2.0 mode on the Genesys bridge and reads the speed flag from register 0x8E.
    /// </summary>
    public bool ConfigureUsb2AndDetectSpeed()
    {
        Span<byte> modeByte = [0x84];
        _transport.WriteRegister(RegUsb2Mode, modeByte, index: 0x10);

        byte speedReg = ReadByte(RegUsbSpeed);
        IsUsb2HighSpeed = (speedReg & 0x08) != 0;
        _log?.Invoke($"Bridge: USB speed reg 0x8E=0x{speedReg:X2} -> {(IsUsb2HighSpeed ? "USB 2.0" : "USB 1.1")}");
        return IsUsb2HighSpeed;
    }

    public void SendKnock(byte mode)
    {
        foreach (byte b in KnockPrefix)
        {
            WriteByte(RegAttentionPort, b);
        }
        WriteByte(RegAttentionPort, mode);
        WriteByte(RegControlStrobe, 0x05);
        WriteByte(RegControlStrobe, 0x04);
        WriteByte(RegAttentionPort, 0xFF);
    }

    public void RecoverBus()
    {
        _log?.Invoke("Bridge: Running desync recovery (0x88: 00, 01, 02 + Knock 0x30)");
        WriteByte(RegAttentionPort, 0x00);
        WriteByte(RegAttentionPort, 0x01);
        WriteByte(RegAttentionPort, 0x02);
        SendKnock(0x30);
    }

    /// <summary>
    /// Executes a 6-byte SCSI command over the Genesys bridge.
    /// Returns the SCSI status byte (0x00 = GOOD) and optional sense data on CHECK CONDITION.
    /// </summary>
    public (byte Status, ScsiSenseData? Sense) ExecuteScsi(
        ReadOnlySpan<byte> cdb,
        ScsiDirection direction,
        Span<byte> dataBuffer,
        bool fastBusyPoll = false,
        int maxBusyRetries = 60,
        CancellationToken ct = default)
    {
        if (cdb.Length != 6)
        {
            throw new ArgumentException("PIE scanners use 6-byte SCSI CDBs.", nameof(cdb));
        }

        byte opcode = cdb[0];
        bool isResetMagazine = opcode == 0xD1 && direction == ScsiDirection.Out && dataBuffer.Length >= 1 && dataBuffer[0] == 0x40;
        var busyTimer = System.Diagnostics.Stopwatch.StartNew();
        TimeSpan busyTimeout = TimeSpan.FromSeconds(Math.Max(90, maxBusyRetries * 1.5));

        for (int attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();

            // 1. Pre-CDB attention knock (0xE0)
            SendKnock(0xE0);

            // 2. Send 6-byte CDB byte-by-byte via register 0x85
            for (int i = 0; i < cdb.Length; i++)
            {
                WriteByte(RegCommandByte, cdb[i]);
            }

            // 3. Read bus phase
            byte phase = ReadByte(RegPhaseOrStatus);

            if (phase == PhaseDataIn && direction == ScsiDirection.In)
            {
                ChunkedBulkRead(dataBuffer);
                phase = PollForStatusPhase(ct);
            }
            else if (phase == PhaseDataOut && direction == ScsiDirection.Out)
            {
                SendDataOut(dataBuffer);

                if (!SkipMechanicalDelays)
                {
                    if (opcode == 0xE5)
                    {
                        Thread.Sleep(1000);
                    }
                    else if (isResetMagazine)
                    {
                        _log?.Invoke("Bridge: Reset/ReloadMagazine (0xD1 0x40) — waiting 6000ms after DATA OUT");
                        Thread.Sleep(6000);
                    }
                }

                phase = ReadByte(RegPhaseOrStatus);
            }
            else if (phase != PhaseStatus)
            {
                RecoverBus();
                throw new IOException(
                    $"Unexpected USB-SCSI bus phase 0x{phase:X2} for opcode 0x{opcode:X2} (expected dir={direction}).");
            }

            if (phase != PhaseStatus)
            {
                RecoverBus();
                throw new IOException(
                    $"Failed to reach STATUS phase (0x03) for opcode 0x{opcode:X2}; got 0x{phase:X2}.");
            }

            // 4. Read SCSI status byte
            byte status = ReadByte(RegPhaseOrStatus);

            if (isResetMagazine && !SkipMechanicalDelays)
            {
                _log?.Invoke("Bridge: Reset/ReloadMagazine (0xD1 0x40) — waiting 4000ms after STATUS");
                Thread.Sleep(4000);
            }

            if (status == ScsiStatusBusy)
            {
                bool timedOut = SkipMechanicalDelays
                    ? attempt >= maxBusyRetries
                    : busyTimer.Elapsed >= busyTimeout;
                if (timedOut)
                {
                    return (status, null);
                }

                // Match DD6000.dll (0x10031DF4): 1 ms poll during bulk image streaming to prevent scanner FIFO backtracking.
                int delayMs = SkipMechanicalDelays ? 1 : (fastBusyPoll ? (attempt < 50 ? 1 : 10) : 1500);
                Thread.Sleep(delayMs);
                continue;
            }

            if (status == ScsiStatusCheckCondition)
            {
                var sense = ExecuteRequestSense();
                return (status, sense);
            }

            return (status, null);
        }
    }

    private ScsiSenseData ExecuteRequestSense()
    {
        Span<byte> cdb = [0x03, 0x00, 0x00, 0x00, 0x0E, 0x00];
        byte[] senseBuf = new byte[14];

        SendKnock(0xE0);
        for (int i = 0; i < cdb.Length; i++)
        {
            WriteByte(RegCommandByte, cdb[i]);
        }

        byte phase = ReadByte(RegPhaseOrStatus);
        if (phase != PhaseDataIn)
        {
            RecoverBus();
            throw new IOException($"REQUEST SENSE expected DATA IN phase (0x01), got 0x{phase:X2}.");
        }

        ChunkedBulkRead(senseBuf);
        byte statusPhase = ReadByte(RegPhaseOrStatus);
        if (statusPhase != PhaseStatus)
        {
            RecoverBus();
            throw new IOException($"REQUEST SENSE expected STATUS phase (0x03), got 0x{statusPhase:X2}.");
        }

        _ = ReadByte(RegPhaseOrStatus); // Consume GOOD status of REQUEST SENSE
        return new ScsiSenseData(senseBuf[2], senseBuf[12], senseBuf[13], senseBuf);
    }

    private byte PollForStatusPhase(CancellationToken ct)
    {
        byte phase = ReadByte(RegPhaseOrStatus);
        for (int i = 0; i < 6 && phase != PhaseStatus; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (!SkipMechanicalDelays)
            {
                Thread.Sleep(500);
            }
            phase = ReadByte(RegPhaseOrStatus);
        }
        return phase;
    }

    private void SendDataOut(ReadOnlySpan<byte> data)
    {
        // Observed in DD6000.dll 0x1002E070:
        // < 256 bytes: send every byte via register 0x85.
        // >= 256 bytes: send byte 0 via 0x85, then bulk-write the remaining bytes in <= 0xFFF0 chunks.
        if (data.Length < 256)
        {
            for (int i = 0; i < data.Length; i++)
            {
                WriteByte(RegCommandByte, data[i]);
            }
        }
        else
        {
            WriteByte(RegCommandByte, data[0]);
            ChunkedBulkWrite(data[1..]);
        }
    }

    private void ChunkedBulkRead(Span<byte> destination)
    {
        int offset = 0;
        Span<byte> header = stackalloc byte[8];
        while (offset < destination.Length)
        {
            int chunk = Math.Min(MaxBulkChunkBytes, destination.Length - offset);
            BinaryPrimitives.WriteUInt32LittleEndian(header[0..4], 0u); // 0 = Bulk IN
            BinaryPrimitives.WriteUInt32LittleEndian(header[4..8], (uint)chunk);
            _transport.WriteRegister(RegBulkHeader, header);

            int read = _transport.BulkReadRaw(destination.Slice(offset, chunk));
            if (read != chunk)
            {
                throw new IOException($"Short Bulk IN transfer: expected {chunk} bytes, got {read}.");
            }
            offset += chunk;
        }
    }

    private void ChunkedBulkWrite(ReadOnlySpan<byte> data)
    {
        int offset = 0;
        Span<byte> header = stackalloc byte[8];
        while (offset < data.Length)
        {
            int chunk = Math.Min(MaxBulkChunkBytes, data.Length - offset);
            BinaryPrimitives.WriteUInt32LittleEndian(header[0..4], 1u); // 1 = Bulk OUT
            BinaryPrimitives.WriteUInt32LittleEndian(header[4..8], (uint)chunk);
            _transport.WriteRegister(RegBulkHeader, header);

            int written = _transport.BulkWriteRaw(data.Slice(offset, chunk));
            if (written != chunk)
            {
                throw new IOException($"Short Bulk OUT transfer: expected {chunk} bytes, wrote {written}.");
            }
            offset += chunk;
        }
    }

    private void WriteByte(uint register, byte value)
    {
        Span<byte> b = [value];
        _transport.WriteRegister(register, b);
    }

    private byte ReadByte(uint register)
    {
        Span<byte> b = stackalloc byte[1];
        _transport.ReadRegister(register, b);
        return b[0];
    }
}
