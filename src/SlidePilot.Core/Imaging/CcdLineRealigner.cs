using System.Buffers.Binary;

namespace SlidePilot.Core.Imaging;

public enum LineChannel
{
    Red = 0,
    Green = 1,
    Blue = 2,
    Infrared = 3
}

/// <summary>
/// Demultiplexes self-tagged PIE scan lines ("RR"/"GG"/"BB"/"II" or "R1"/"G1"/"B1"/"I1" / "R2".."I2")
/// and realigns physical trilinear CCD channel offsets using per-channel circular ring buffers.
/// Observed in DD6000.dll 0x100190E0 and 0x10019870..0x1001997A.
/// </summary>
public sealed class CcdLineRealigner
{
    private readonly int _widthPx;
    private readonly int _bytesPerSample;
    private readonly bool _hasInfrared;
    private readonly int[] _channelOffsets;
    private readonly Queue<ushort[]>[] _queues;
    private readonly Stack<ushort[]> _bufferPool = new();
    private readonly int[] _receivedCounts;
    private readonly ShadingCorrector? _shading;

    public int EmittedRows { get; private set; }
    public int MaxBufferedLead { get; private set; }

    /// <param name="widthPx">Pixels per scan line.</param>
    /// <param name="bitsPerChannel">8 or 16.</param>
    /// <param name="hasInfrared">True when MODE SELECT bit 4 (0x90) is enabled.</param>
    /// <param name="filterOffset1">GET_PARAM[6] physical CCD spacing 1.</param>
    /// <param name="filterOffset2">GET_PARAM[7] physical CCD spacing 2.</param>
    /// <param name="shading">Optional Q4.12 host shading corrector.</param>
    public CcdLineRealigner(
        int widthPx,
        int bitsPerChannel,
        bool hasInfrared,
        int filterOffset1,
        int filterOffset2,
        ShadingCorrector? shading = null)
    {
        _widthPx = widthPx;
        _bytesPerSample = bitsPerChannel == 16 ? 2 : 1;
        _hasInfrared = hasInfrared;
        _shading = shading;

        // Trilinear CCD channel offsets: R=0, G=offset1, B=offset1+offset2, IR=offset1+offset2.
        // Using unbounded per-channel queues (with pooled line buffers) prevents silent ring wrap-around
        // when the DigitDia 6000 streams RR lines >8 rows ahead of BB at 2500/5000 DPI.
        int maxOffset = filterOffset1 + filterOffset2;
        _channelOffsets = [0, filterOffset1, maxOffset, maxOffset];

        int channelCount = hasInfrared ? 4 : 3;
        _queues = new Queue<ushort[]>[channelCount];
        _receivedCounts = new int[channelCount];
        for (int c = 0; c < channelCount; c++)
        {
            _queues[c] = new Queue<ushort[]>(32);
        }
    }

    public static bool TryParseLineTag(ushort tagLe, out LineChannel channel, out int pass)
    {
        switch (tagLe)
        {
            case 0x5252: channel = LineChannel.Red; pass = 0; return true;      // "RR"
            case 0x4747: channel = LineChannel.Green; pass = 0; return true;    // "GG"
            case 0x4242: channel = LineChannel.Blue; pass = 0; return true;     // "BB"
            case 0x4949: channel = LineChannel.Infrared; pass = 0; return true; // "II"
            case 0x3152: channel = LineChannel.Red; pass = 1; return true;      // "R1"
            case 0x3252: channel = LineChannel.Red; pass = 2; return true;      // "R2"
            case 0x3147: channel = LineChannel.Green; pass = 1; return true;    // "G1"
            case 0x3247: channel = LineChannel.Green; pass = 2; return true;    // "G2"
            case 0x3142: channel = LineChannel.Blue; pass = 1; return true;     // "B1"
            case 0x3242: channel = LineChannel.Blue; pass = 2; return true;     // "B2"
            case 0x3149: channel = LineChannel.Infrared; pass = 1; return true; // "I1"
            case 0x3249: channel = LineChannel.Infrared; pass = 2; return true; // "I2"
            default:
                channel = default;
                pass = 0;
                return false;
        }
    }

    /// <summary>
    /// Feeds a raw tagged line (2-byte ASCII tag + width * bytesPerSample) into the appropriate channel ring.
    /// Invokes <paramref name="onAlignedRow"/> whenever a complete aligned (R, G, B[, IR]) row is ready.
    /// </summary>
    public void PushRawTaggedLine(
        ReadOnlySpan<byte> rawLine,
        Action<int, ReadOnlySpan<ushort>, ReadOnlySpan<ushort>, ReadOnlySpan<ushort>, ReadOnlySpan<ushort>> onAlignedRow)
    {
        if (rawLine.Length < 2 + _widthPx * _bytesPerSample)
        {
            throw new ArgumentException("Raw line shorter than 2-byte header + pixel data.", nameof(rawLine));
        }

        ushort tag = BinaryPrimitives.ReadUInt16LittleEndian(rawLine[0..2]);
        if (!TryParseLineTag(tag, out var channel, out _))
        {
            throw new InvalidDataException($"Unknown PIE scan line tag 0x{tag:X4} ('{(char)(tag & 0xFF)}{(char)(tag >> 8)}').");
        }

        int chIdx = (int)channel;
        if (chIdx >= _queues.Length)
        {
            return; // Ignore IR line if caller only requested RGB
        }

        int lineNum = _receivedCounts[chIdx]++;
        if (lineNum < _channelOffsets[chIdx])
        {
            return; // Drop leading lines before this channel's alignment offset
        }

        ushort[] slot = _bufferPool.Count > 0 ? _bufferPool.Pop() : new ushort[_widthPx];
        ReadOnlySpan<byte> pixels = rawLine.Slice(2, _widthPx * _bytesPerSample);

        if (_bytesPerSample == 2)
        {
            for (int x = 0; x < _widthPx; x++)
            {
                slot[x] = BinaryPrimitives.ReadUInt16LittleEndian(pixels.Slice(x * 2, 2));
            }
        }
        else
        {
            for (int x = 0; x < _widthPx; x++)
            {
                slot[x] = pixels[x];
            }
        }

        _shading?.ApplyInPlace(chIdx, slot, _bytesPerSample == 2 ? (ushort)65535 : (ushort)255);
        _queues[chIdx].Enqueue(slot);
        if (_queues[chIdx].Count > MaxBufferedLead)
        {
            MaxBufferedLead = _queues[chIdx].Count;
        }

        // Emit rows whenever every active channel has at least one aligned line queued.
        while (CanEmitRow())
        {
            int y = EmittedRows;
            ushort[] r = _queues[0].Dequeue();
            ushort[] g = _queues[1].Dequeue();
            ushort[] b = _queues[2].Dequeue();
            ushort[]? ir = _hasInfrared ? _queues[3].Dequeue() : null;

            onAlignedRow(y, r, g, b, ir is not null ? ir : ReadOnlySpan<ushort>.Empty);
            EmittedRows++;

            _bufferPool.Push(r);
            _bufferPool.Push(g);
            _bufferPool.Push(b);
            if (ir is not null) _bufferPool.Push(ir);
        }
    }

    private bool CanEmitRow()
    {
        for (int c = 0; c < _queues.Length; c++)
        {
            if (_queues[c].Count == 0)
            {
                return false;
            }
        }
        return true;
    }
}
