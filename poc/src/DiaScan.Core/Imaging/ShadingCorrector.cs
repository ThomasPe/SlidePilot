namespace DiaScan.Core.Imaging;

/// <summary>
/// Implements the fixed-point Q4.12 host-side per-pixel white/dark shading correction
/// observed in DD6000.dll (0x100130E0..0x1001318A):
///   out[x] = min((in[x] * gainQ4_12[x]) >> 12, maxVal)
/// where 4096 (0x1000) represents unity gain (1.0x).
/// </summary>
public sealed class ShadingCorrector
{
    public const int UnityGainQ412 = 4096;

    private readonly ushort[][] _gainTables; // [channel 0..3][x]
    private readonly ushort[][]? _darkOffsets;

    public int Width { get; }

    public ShadingCorrector(ushort[][] gainTables, ushort[][]? darkOffsets = null)
    {
        if (gainTables.Length < 3)
        {
            throw new ArgumentException("At least 3 channel gain tables (R, G, B) are required.", nameof(gainTables));
        }

        Width = gainTables[0].Length;
        _gainTables = gainTables;
        _darkOffsets = darkOffsets;
    }

    /// <summary>Creates a unity (no-op) Q4.12 shading table.</summary>
    public static ShadingCorrector CreateUnity(int width, int channels = 4)
    {
        var tables = new ushort[channels][];
        for (int c = 0; c < channels; c++)
        {
            tables[c] = new ushort[width];
            Array.Fill(tables[c], (ushort)UnityGainQ412);
        }
        return new ShadingCorrector(tables);
    }

    /// <summary>
    /// Computes per-pixel Q4.12 gain tables from dark and white reference calibration lines.
    /// </summary>
    public static ShadingCorrector FromCalibrationLines(
        ushort[][] whiteLines,
        ushort[][]? darkLines = null,
        ushort targetWhite = 65535)
    {
        int chCount = whiteLines.Length;
        int width = whiteLines[0].Length;
        var gains = new ushort[chCount][];

        for (int c = 0; c < chCount; c++)
        {
            gains[c] = new ushort[width];
            for (int x = 0; x < width; x++)
            {
                int dark = darkLines is not null && c < darkLines.Length ? darkLines[c][x] : 0;
                int span = Math.Max(1, whiteLines[c][x] - dark);
                long gain = ((long)targetWhite * UnityGainQ412) / span;
                gains[c][x] = (ushort)Math.Clamp(gain, 1, ushort.MaxValue);
            }
        }

        return new ShadingCorrector(gains, darkLines);
    }

    public void ApplyInPlace(int channel, Span<ushort> line, ushort maxVal)
    {
        if (channel < 0 || channel >= _gainTables.Length) return;

        ushort[] gain = _gainTables[channel];
        ushort[]? dark = _darkOffsets is not null && channel < _darkOffsets.Length ? _darkOffsets[channel] : null;
        int count = Math.Min(line.Length, gain.Length);

        for (int x = 0; x < count; x++)
        {
            int px = line[x];
            if (dark is not null)
            {
                px = Math.Max(0, px - dark[x]);
            }

            if (px == 0 || gain[x] == 0)
            {
                line[x] = 0;
                continue;
            }

            uint corrected = ((uint)px * gain[x]) >> 12;
            line[x] = corrected > maxVal ? maxVal : (ushort)corrected;
        }
    }
}
