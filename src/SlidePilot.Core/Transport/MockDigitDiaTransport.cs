using System.Buffers.Binary;
using System.Text;

namespace SlidePilot.Core.Transport;

/// <summary>
/// Full wire-level simulator of a Reflecta DigitDia 6000 (VID 0x05E3 / PID 0x0142, PIE Model 0x003A)
/// at the Genesys Logic USB-to-SCSI bridge level. Lets you test the entire bridge, SCSI command layer,
/// 0xFFF0 bulk chunking, CCD line realignment, Q4.12 shading, TIFF output, and WinUI 3 app offline.
/// </summary>
public sealed class MockDigitDiaTransport : IUsbBridgeTransport
{
    private enum BridgeState { Idle, CollectCdb, DataOut, DataIn, StatusReady, StatusPending }

    private readonly ushort _pieModelId;
    private readonly ushort _maxOpticalDpi;
    private readonly int _magazineCapacity;

    private readonly List<byte> _knockWindow = [];
    private readonly byte[] _cdb = new byte[6];
    private int _cdbPos;

    private BridgeState _state = BridgeState.Idle;
    private byte[] _dataOutBuf = [];
    private int _dataOutPos;
    private byte[] _dataInBuf = [];
    private int _dataInPos;
    private byte _nextScsiStatus;

    private uint _pendingBulkDir;
    private uint _pendingBulkLen;

    // Simulated hardware state
    private int _currentSlide = 0; // 0-based wire counter (0..99 -> 1-based slots 1..100)
    private bool _slideLoaded = true;
    private ushort _focusPos = 128;
    private ushort _scanDpi = 250;
    private byte _colorMask = 0x90;
    private byte _bitDepthCode = 0x20; // 16-bit
    private byte _qualityByte = 0x09;  // bit 3 = skip calibration
    private ushort _frameX0, _frameY0, _frameX1 = 7250, _frameY1 = 4900;
    private byte[] _calStreamBytes = [];
    private int _calStreamPos;
    private byte[] _scanStreamBytes = [];
    private int _scanStreamPos;
    private int _lastWidthPx;
    private int _lastHeightLines;
    private int _lastBytesPerLine;
    private const byte SimFilterOffset1 = 4;
    private const byte SimFilterOffset2 = 4;
    private const ushort SimCalWidth = 360;
    private const byte SimCalLines = 4;

    public string DevicePath => @"\\.\MockDigitDia6000";
    public ushort VendorId => 0x05E3;
    public ushort ProductId => 0x0142;
    /// <summary>Maximum 1-based slide index reported by 0xDD[2]+1 before saturating (100 on DigitDia 6000: wire 0..99).</summary>
    public int MaxReportedSlideIndex { get; set; } = 100;

    /// <summary>Simulated physical scanner button value returned in 0xDD[0..1] (1 = SCAN button, 2 = secondary). Cleared after read if auto-clear is true.</summary>
    public ushort SimulatedButtonState { get; set; }

    public bool IsOpen { get; private set; } = true;

    public int CurrentSlide => _currentSlide;
    public ushort FocusPosition => _focusPos;
    public int ObservedMaxBulkChunk { get; private set; }
    public List<byte> ObservedOpcodes { get; } = [];

    public MockDigitDiaTransport(ushort pieModelId = 0x003A, ushort maxOpticalDpi = 5000, int magazineCapacity = 50)
    {
        _pieModelId = pieModelId;
        _maxOpticalDpi = maxOpticalDpi;
        _magazineCapacity = magazineCapacity;
    }

    public void WriteRegister(uint offset, ReadOnlySpan<byte> data, uint index = 0)
    {
        switch (offset)
        {
            case 0x88: // Knock sequence
                foreach (byte b in data)
                {
                    _knockWindow.Add(b);
                    if (_knockWindow.Count > 8) _knockWindow.RemoveAt(0);
                }
                break;

            case 0x87: // Strobe: when 0x04 follows knock ending in 0xE0, enter CollectCdb
                if (data.Length == 1 && data[0] == 0x04 && _knockWindow.Count == 8 &&
                    _knockWindow[0] == 0xFF && _knockWindow[1] == 0xAA && _knockWindow[2] == 0x55 &&
                    _knockWindow[3] == 0x00 && _knockWindow[4] == 0xFF && _knockWindow[5] == 0x87 &&
                    _knockWindow[6] == 0x78)
                {
                    byte mode = _knockWindow[7];
                    if (mode == 0xE0)
                    {
                        _state = BridgeState.CollectCdb;
                        _cdbPos = 0;
                    }
                    else
                    {
                        _state = BridgeState.Idle;
                    }
                }
                break;

            case 0x85: // CDB or small DATA OUT byte
                foreach (byte b in data)
                {
                    if (_state == BridgeState.CollectCdb)
                    {
                        _cdb[_cdbPos++] = b;
                        if (_cdbPos == 6)
                        {
                            PrepareCommand();
                        }
                    }
                    else if (_state == BridgeState.DataOut)
                    {
                        if (_dataOutPos < _dataOutBuf.Length)
                        {
                            _dataOutBuf[_dataOutPos++] = b;
                        }
                        if (_dataOutPos >= _dataOutBuf.Length)
                        {
                            CompleteDataOutCommand();
                        }
                    }
                }
                break;

            case 0x82: // Bulk header: [dir_le32, len_le32]
                if (data.Length != 8) throw new IOException("Expected 8-byte bulk header on reg 0x82.");
                _pendingBulkDir = BinaryPrimitives.ReadUInt32LittleEndian(data[0..4]);
                _pendingBulkLen = BinaryPrimitives.ReadUInt32LittleEndian(data[4..8]);
                if (_pendingBulkLen > 0xFFF0)
                {
                    throw new IOException($"Simulated bridge fault: chunk {_pendingBulkLen} exceeds 0xFFF0 hardware limit!");
                }
                ObservedMaxBulkChunk = Math.Max(ObservedMaxBulkChunk, (int)_pendingBulkLen);
                break;

            case 0x8C: // USB 2.0 mode select
                break;
        }
    }

    public void ReadRegister(uint offset, Span<byte> destination, uint index = 0)
    {
        if (destination.Length < 1) return;

        switch (offset)
        {
            case 0x8E: // USB 2.0 speed bit 3 (0x08) set
                destination[0] = 0x08;
                break;

            case 0x84: // Phase or SCSI Status
                destination[0] = _state switch
                {
                    BridgeState.DataOut => 0x00,
                    BridgeState.DataIn => 0x01,
                    BridgeState.StatusReady => AdvanceToStatusByte(),
                    BridgeState.StatusPending => ConsumeStatusByte(),
                    _ => 0x03
                };
                break;

            default:
                destination.Clear();
                break;
        }
    }

    private byte AdvanceToStatusByte()
    {
        _state = BridgeState.StatusPending;
        return 0x03; // STATUS phase
    }

    private byte ConsumeStatusByte()
    {
        _state = BridgeState.Idle;
        return _nextScsiStatus;
    }

    public int BulkReadRaw(Span<byte> destination)
    {
        if (_pendingBulkDir != 0) throw new IOException("BulkReadRaw called without dir=0 header on reg 0x82.");
        int len = Math.Min(destination.Length, Math.Min((int)_pendingBulkLen, _dataInBuf.Length - _dataInPos));
        _dataInBuf.AsSpan(_dataInPos, len).CopyTo(destination);
        _dataInPos += len;
        if (_dataInPos >= _dataInBuf.Length)
        {
            _state = BridgeState.StatusReady;
        }
        return len;
    }

    public int BulkWriteRaw(ReadOnlySpan<byte> data)
    {
        if (_pendingBulkDir != 1) throw new IOException("BulkWriteRaw called without dir=1 header on reg 0x82.");
        int len = Math.Min(data.Length, _dataOutBuf.Length - _dataOutPos);
        data[..len].CopyTo(_dataOutBuf.AsSpan(_dataOutPos));
        _dataOutPos += len;
        if (_dataOutPos >= _dataOutBuf.Length)
        {
            CompleteDataOutCommand();
        }
        return len;
    }

    private void PrepareCommand()
    {
        byte op = _cdb[0];
        ObservedOpcodes.Add(op);
        _nextScsiStatus = 0x00;

        switch (op)
        {
            case 0x00: // TEST UNIT READY
            case 0xF2: // Pre-position
                _state = BridgeState.StatusReady;
                break;

            case 0x1B: // SCAN start/stop
                if (_cdb[4] == 0x01)
                {
                    GenerateSyntheticScanStream();
                    if ((_qualityByte & 0x08) == 0)
                    {
                        GenerateSyntheticCalibrationStream();
                    }
                    else
                    {
                        _calStreamBytes = [];
                        _calStreamPos = 0;
                    }
                }
                else
                {
                    _calStreamBytes = [];
                    _calStreamPos = 0;
                    _scanStreamBytes = [];
                    _scanStreamPos = 0;
                }
                _state = BridgeState.StatusReady;
                break;

            case 0x12: // INQUIRY (164 bytes)
                _dataInBuf = BuildInquiryBytes();
                _dataInPos = 0;
                _state = BridgeState.DataIn;
                break;

            case 0xDD: // GET_CONTROL_BIT_LIST (12 bytes)
                _dataInBuf = new byte[12];
                BinaryPrimitives.WriteUInt16LittleEndian(_dataInBuf.AsSpan(0, 2), SimulatedButtonState);
                int maxWire = Math.Max(0, MaxReportedSlideIndex - 1);
                _dataInBuf[2] = (byte)Math.Min(_currentSlide, maxWire);
                _dataInBuf[3] = 0x01;
                _dataInBuf[4] = _slideLoaded ? (byte)1 : (byte)0;
                _dataInBuf[6] = (byte)(0x05 | (_currentSlide >= _magazineCapacity - 1 ? 0x20 : 0x00)); // feeder ready (5) + last frame bit
                _dataInPos = 0;
                _state = BridgeState.DataIn;
                break;

            case 0xD7: // READ_CALIBRATION_INFO (103 bytes, real DD6000 offsets)
                _dataInBuf = new byte[103];
                BinaryPrimitives.WriteUInt16LittleEndian(_dataInBuf.AsSpan(60, 2), 4100); // IT R
                BinaryPrimitives.WriteUInt16LittleEndian(_dataInBuf.AsSpan(62, 2), 4100); // IT G
                BinaryPrimitives.WriteUInt16LittleEndian(_dataInBuf.AsSpan(64, 2), 4100); // IT B
                _dataInBuf[66] = 46; _dataInBuf[67] = 51; _dataInBuf[68] = 52;            // ADC Offset R/G/B
                _dataInBuf[72] = 44; _dataInBuf[73] = 25; _dataInBuf[74] = 33;            // Gain R/G/B
                _dataInBuf[75] = 0x05;                                                    // Light
                BinaryPrimitives.WriteUInt16LittleEndian(_dataInBuf.AsSpan(98, 2), 4100); // IT IR
                _dataInBuf[100] = 51;                                                     // ADC Offset IR
                _dataInBuf[102] = 36;                                                     // Gain IR
                _dataInPos = 0;
                _state = BridgeState.DataIn;
                break;

            case 0x18: // SCSI_COPY: CCD mask (0x00 = active pixel)
            {
                int maskLen = (_cdb[2] << 16) | (_cdb[3] << 8) | _cdb[4];
                _dataInBuf = new byte[Math.Max(1, maskLen)];
                _dataInPos = 0;
                _state = BridgeState.DataIn;
                break;
            }

            case 0x0F: // GET_PARAM (18 bytes, real DD6000 offsets: [4..5] = payload bytes/line)
                _dataInBuf = new byte[18];
                BinaryPrimitives.WriteUInt16LittleEndian(_dataInBuf.AsSpan(0, 2), (ushort)_lastWidthPx);
                BinaryPrimitives.WriteUInt16LittleEndian(_dataInBuf.AsSpan(2, 2), (ushort)_lastHeightLines);
                BinaryPrimitives.WriteUInt16LittleEndian(_dataInBuf.AsSpan(4, 2), (ushort)(_lastBytesPerLine - 2));
                _dataInBuf[6] = SimFilterOffset1;
                _dataInBuf[7] = SimFilterOffset2;
                BinaryPrimitives.WriteUInt16LittleEndian(_dataInBuf.AsSpan(14, 2), 0);
                _dataInPos = 0;
                _state = BridgeState.DataIn;
                break;

            case 0x08: // READ (128-byte HW block 0x95, calibration lines, or image channel-lines)
                int count = (_cdb[2] << 16) | (_cdb[3] << 8) | _cdb[4];
                if (_scanStreamBytes.Length == 0 && _calStreamBytes.Length == 0 && count == 0x80)
                {
                    _dataInBuf = BuildHwBlock95();
                }
                else if (_calStreamPos < _calStreamBytes.Length)
                {
                    int calLineBytes = 2 + SimCalWidth * 2;
                    int reqBytes = count * calLineBytes;
                    _dataInBuf = new byte[reqBytes];
                    int avail = Math.Min(reqBytes, _calStreamBytes.Length - _calStreamPos);
                    if (avail > 0)
                    {
                        _calStreamBytes.AsSpan(_calStreamPos, avail).CopyTo(_dataInBuf);
                        _calStreamPos += avail;
                    }
                }
                else
                {
                    int reqBytes = count * _lastBytesPerLine;
                    _dataInBuf = new byte[reqBytes];
                    int avail = Math.Min(reqBytes, _scanStreamBytes.Length - _scanStreamPos);
                    if (avail > 0)
                    {
                        _scanStreamBytes.AsSpan(_scanStreamPos, avail).CopyTo(_dataInBuf);
                        _scanStreamPos += avail;
                    }
                }
                _dataInPos = 0;
                _state = BridgeState.DataIn;
                break;

            case 0x0A: // WRITE subcommand
            case 0x15: // MODE SELECT
            case 0xD1: // Slide / Focus / Reset
            case 0xDC: // Gain / Offset / Exposure
                int outLen = (_cdb[2] << 16) | (_cdb[3] << 8) | _cdb[4];
                _dataOutBuf = new byte[outLen];
                _dataOutPos = 0;
                _state = BridgeState.DataOut;
                break;

            default:
                _state = BridgeState.StatusReady;
                break;
        }
    }

    private void CompleteDataOutCommand()
    {
        byte op = _cdb[0];
        if (op == 0xD1 && _dataOutBuf.Length >= 4)
        {
            byte action = _dataOutBuf[0];
            ushort param = BinaryPrimitives.ReadUInt16LittleEndian(_dataOutBuf.AsSpan(1, 2));
            switch (action)
            {
                case 0x02: _slideLoaded = false; break;                                                // Eject Left
                case 0x03: _slideLoaded = true; break;                                                 // Eject/Load Right
                case 0x04: _currentSlide = Math.Min(_magazineCapacity - 1, _currentSlide + Math.Max(1, (int)param)); break; // Next Slide (0-based wire counter)
                case 0x05: _currentSlide = Math.Max(0, _currentSlide - Math.Max(1, (int)param)); break;                     // Prev Slide (0-based wire counter)
                case 0x10: _focusPos = param; break;                                                                        // Focus
                case 0x40: _currentSlide = 0; _slideLoaded = true; break;                                                   // Reset / Reload Magazine -> slot 1 (wire 0)
                case 0x80: _currentSlide = Math.Clamp((int)param, 0, Math.Max(0, MaxReportedSlideIndex - 1)); break;        // Set Current Position counter (0-based wire 0..99)
            }
        }
        else if (op == 0x15 && _dataOutBuf.Length >= 16)
        {
            _scanDpi = BinaryPrimitives.ReadUInt16LittleEndian(_dataOutBuf.AsSpan(2, 2));
            _colorMask = _dataOutBuf[4];
            _bitDepthCode = _dataOutBuf[5];
            _qualityByte = _dataOutBuf[9];
        }
        else if (op == 0x0A && _dataOutBuf.Length >= 14)
        {
            ushort sub = BinaryPrimitives.ReadUInt16LittleEndian(_dataOutBuf.AsSpan(0, 2));
            if (sub == 0x0012)
            {
                _frameX0 = BinaryPrimitives.ReadUInt16LittleEndian(_dataOutBuf.AsSpan(6, 2));
                _frameY0 = BinaryPrimitives.ReadUInt16LittleEndian(_dataOutBuf.AsSpan(8, 2));
                _frameX1 = BinaryPrimitives.ReadUInt16LittleEndian(_dataOutBuf.AsSpan(10, 2));
                _frameY1 = BinaryPrimitives.ReadUInt16LittleEndian(_dataOutBuf.AsSpan(12, 2));
            }
        }

        _state = BridgeState.StatusReady;
    }

    private byte[] BuildInquiryBytes()
    {
        byte[] buf = new byte[164];
        Encoding.ASCII.GetBytes("PIE     ").CopyTo(buf, 0x08);
        Encoding.ASCII.GetBytes("DigitDia 6000   ").CopyTo(buf, 0x10);
        Encoding.ASCII.GetBytes("1.14").CopyTo(buf, 0x20);
        Encoding.ASCII.GetBytes("1.14").CopyTo(buf, 0x60);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0x24, 2), _maxOpticalDpi);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0x2A, 2), (ushort)(_maxOpticalDpi * 1.45));
        buf[0x35] = 0x08;
        buf[0x64] = 0x06;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0x74, 2), _pieModelId);
        Encoding.ASCII.GetBytes("PIE").CopyTo(buf, 0x78);
        return buf;
    }

    private static byte[] BuildHwBlock95()
    {
        byte[] buf = new byte[0x80];
        // Real DigitDia 6000 0x95 layout: header [95 00 1C 00 04 06 04 00] + 4x 6-byte entries [type, sendBits, recvBits, nLines, width_le16]
        buf[0] = 0x95; buf[2] = 0x1C; buf[4] = 4; buf[5] = 6; buf[6] = 4;
        byte[] types = [0x00, 0x08, 0x10, 0x20];
        for (int i = 0; i < 4; i++)
        {
            int off = 8 + i * 6;
            buf[off] = types[i];
            buf[off + 1] = 16;
            buf[off + 2] = 16;
            buf[off + 3] = SimCalLines;
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(off + 4, 2), SimCalWidth);
        }
        return buf;
    }

    private void GenerateSyntheticCalibrationStream()
    {
        // Single white shading pass (SimCalLines * 4 channels), 16-bit self-tagged RR/GG/BB/II
        int lineBytes = 2 + SimCalWidth * 2;
        ushort[] tags = [0x5252, 0x4747, 0x4242, 0x4949];
        using var ms = new MemoryStream(SimCalLines * 4 * lineBytes);
        byte[] line = new byte[lineBytes];

        for (int l = 0; l < SimCalLines; l++)
        {
            for (int c = 0; c < 4; c++)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(line.AsSpan(0, 2), tags[c]);
                for (int x = 0; x < SimCalWidth; x++)
                {
                    double nx = (x - SimCalWidth / 2.0) / (SimCalWidth / 2.0);
                    ushort white = (ushort)(62500 - 4500 * nx * nx);
                    BinaryPrimitives.WriteUInt16LittleEndian(line.AsSpan(2 + x * 2, 2), white);
                }
                ms.Write(line);
            }
        }

        _calStreamBytes = ms.ToArray();
        _calStreamPos = 0;
    }

    private void GenerateSyntheticScanStream()
    {
        // Keep simulated resolution fast & crisp while honoring requested DPI proportions
        double scale = (double)_scanDpi / _maxOpticalDpi;
        int w = Math.Clamp((int)Math.Round(Math.Max(100, _frameX1 - _frameX0) * scale), 64, 1200);
        int h = Math.Clamp((int)Math.Round(Math.Max(100, _frameY1 - _frameY0) * scale), 48, 800);
        bool is16Bit = _bitDepthCode == 0x20;
        bool hasIr = (_colorMask & 0x10) != 0;
        int bps = is16Bit ? 2 : 1;
        int channels = hasIr ? 4 : 3;

        _lastWidthPx = w;
        _lastHeightLines = h;
        _lastBytesPerLine = 2 + w * bps;

        ushort[] tags16 = [0x5252, 0x4747, 0x4242, 0x4949]; // RR, GG, BB, II
        ushort[] tags8 = [0x3152, 0x3147, 0x3142, 0x3149];  // R1, G1, B1, I1

        using var ms = new MemoryStream(h * channels * _lastBytesPerLine);
        byte[] line = new byte[_lastBytesPerLine];

        // Vary sunset/landscape hue slightly per slide number so magazine navigation is immediately visible!
        double slideHueShift = (_currentSlide * 0.13) % 1.0;

        for (int physY = 0; physY < h; physY++)
        {
            for (int c = 0; c < channels; c++)
            {
                ushort tag = is16Bit ? tags16[c] : tags8[c];
                BinaryPrimitives.WriteUInt16LittleEndian(line.AsSpan(0, 2), tag);

                for (int x = 0; x < w; x++)
                {
                    ushort val16 = SampleSyntheticSlide(x, physY, w, h, c, slideHueShift);
                    if (is16Bit)
                    {
                        BinaryPrimitives.WriteUInt16LittleEndian(line.AsSpan(2 + x * 2, 2), val16);
                    }
                    else
                    {
                        line[2 + x] = (byte)(val16 >> 8);
                    }
                }
                ms.Write(line);
            }
        }

        _scanStreamBytes = ms.ToArray();
        _scanStreamPos = 0;
    }

    private static ushort SampleSyntheticSlide(int x, int y, int w, int h, int channel, double hueShift)
    {
        if (y < 0 || y >= h) return 0;

        // Dark 35mm slide mount border (4% margin)
        int bx = Math.Max(4, w / 28);
        int by = Math.Max(4, h / 24);
        if (x < bx || x >= w - bx || y < by || y >= h - by)
        {
            return channel == 3 ? (ushort)2000 : (ushort)3200;
        }

        double nx = (double)(x - bx) / (w - 2 * bx);
        double ny = (double)(y - by) / (h - 2 * by);

        // Simulated dust specks & hairline scratch (dark in IR channel AND visible in RGB!)
        bool isDust =
            (Math.Pow(nx - 0.31, 2) + Math.Pow(ny - 0.27, 2) < 0.00018) ||
            (Math.Pow(nx - 0.72, 2) + Math.Pow(ny - 0.44, 2) < 0.00025) ||
            (Math.Abs(ny - (0.62 + 0.08 * nx)) < 0.003 && nx > 0.18 && nx < 0.48);

        if (channel == 3) // Infrared channel: transparent film = bright, dust/scratch = dark!
        {
            return isDust ? (ushort)8500 : (ushort)61000;
        }

        // Mountain horizon + sunset sky synthetic slide
        double horizon = 0.56 + 0.09 * Math.Sin(nx * Math.PI * 3.1 + hueShift * 6.28)
                              + 0.04 * Math.Cos(nx * Math.PI * 7.4);
        double r, g, b;
        if (ny < horizon)
        {
            // Warm sunset sky gradient
            double t = ny / horizon;
            r = 0.25 + 0.72 * t;
            g = 0.22 + 0.45 * Math.Pow(t, 1.4) + 0.12 * Math.Sin(hueShift * 6.28);
            b = 0.65 - 0.35 * t;

            // Sun disc
            double sunX = 0.35 + 0.3 * hueShift;
            double sunY = 0.32;
            double dist = Math.Sqrt(Math.Pow((nx - sunX) * 1.45, 2) + Math.Pow(ny - sunY, 2));
            if (dist < 0.09)
            {
                r = 1.0; g = 0.94; b = 0.75;
            }
        }
        else
        {
            // Alpine ridge + foreground reflection
            double d = (ny - horizon) / (1.0 - horizon);
            r = 0.14 + 0.18 * (1.0 - d);
            g = 0.20 + 0.26 * (1.0 - d * 0.7);
            b = 0.28 + 0.22 * (1.0 - d * 0.5);
        }

        if (isDust)
        {
            r *= 0.25; g *= 0.25; b *= 0.25;
        }

        double v = channel switch { 0 => r, 1 => g, _ => b };
        return (ushort)Math.Clamp((int)(v * 65535.0), 0, 65535);
    }

    public void Dispose()
    {
        IsOpen = false;
    }
}
