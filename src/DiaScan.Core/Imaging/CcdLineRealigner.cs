using System.Buffers.Binary;

namespace DiaScan.Core.Imaging;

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
    private readonly int _ringDepth;
    private readonly ushort[][][] _rings; // [channel][slot][x]
    private readonly int[] _receivedCounts;
    private readonly ShadingCorrector? _shading;

    public int EmittedRows { get; private set; }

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

        // Trilinear CCD channel offsets: R=0, G=offset1, B=offset1+offset2, IR=offset1+offset2 (aligned when all channels reach maxOffset)
        int maxOffset = filterOffset1 + filterOffset2;
        _channelOffsets = [0, filterOffset1, maxOffset, maxOffset];
        // Keep extra ring headroom so a channel arriving 1-2 lines early (e.g. RR GG II RR GG BB II) never overwrites an unemitted row.
        _ringDepth = Math.Max(8, maxOffset + 4);

        int channelCount = hasInfrared ? 4 : 3;
        _rings = new ushort[channelCount][][];
        _receivedCounts = new int[channelCount];
        for (int c = 0; c < channelCount; c++)
        {
            _rings[c] = new ushort[_ringDepth][];
            for (int s = 0; s < _ringDepth; s++)
            {
                _rings[c][s] = new ushort[widthPx];
            }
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
        if (chIdx >= _rings.Length)
        {
            return; // Ignore IR line if caller only requested RGB
        }

        int lineNum = _receivedCounts[chIdx];
        ushort[] slot = _rings[chIdx][lineNum % _ringDepth];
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
                // Promote 8-bit sample to 16-bit range (x * 257) or preserve 0..255 depending on caller;
                // store raw 8-bit value in low byte when 8-bit mode is active.
                slot[x] = pixels[x];
            }
        }

        _shading?.ApplyInPlace(chIdx, slot, _bytesPerSample == 2 ? (ushort)65535 : (ushort)255);
        _receivedCounts[chIdx] = lineNum + 1;

        // Check if every active channel has received enough lines to emit row `EmittedRows`
        while (CanEmitRow(EmittedRows))
        {
            int y = EmittedRows;
            ReadOnlySpan<ushort> r = _rings[0][(y + _channelOffsets[0]) % _ringDepth];
            ReadOnlySpan<ushort> g = _rings[1][(y + _channelOffsets[1]) % _ringDepth];
            ReadOnlySpan<ushort> b = _rings[2][(y + _channelOffsets[2]) % _ringDepth];
            ReadOnlySpan<ushort> ir = _hasInfrared
                ? _rings[3][(y + _channelOffsets[3]) % _ringDepth]
                : ReadOnlySpan<ushort>.Empty;

            onAlignedRow(y, r, g, b, ir);
            EmittedRows++;
        }
    }

    private bool CanEmitRow(int rowIndex)
    {
        for (int c = 0; c < _rings.Length; c++)
        {
            if (_receivedCounts[c] <= rowIndex + _channelOffsets[c])
            {
                return false;
            }
        }
        return true;
    }
}
