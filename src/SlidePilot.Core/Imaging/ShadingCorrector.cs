namespace SlidePilot.Core.Imaging;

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

    /// <summary>
    /// Computes flat-field Q4.12 gain tables normalized to each channel's mean white level
    /// (gain[x] = mean[c] / white[c][x] * 4096), removing vertical CCD/lamp banding without shifting exposure.
    /// </summary>
    public static ShadingCorrector FromWhiteMean(ushort[][] whiteLines)
    {
        int chCount = whiteLines.Length;
        int width = whiteLines[0].Length;
        var gains = new ushort[chCount][];

        for (int c = 0; c < chCount; c++)
        {
            long sum = 0;
            int valid = 0;
            for (int x = 0; x < width; x++)
            {
                if (whiteLines[c][x] > 0) { sum += whiteLines[c][x]; valid++; }
            }
            double mean = valid > 0 ? (double)sum / valid : 65535.0;

            gains[c] = new ushort[width];
            for (int x = 0; x < width; x++)
            {
                int wv = whiteLines[c][x];
                if (wv <= 0) { gains[c][x] = (ushort)UnityGainQ412; continue; }
                long gain = (long)Math.Round((mean / wv) * UnityGainQ412);
                gains[c][x] = (ushort)Math.Clamp(gain, 1, ushort.MaxValue);
            }
        }

        return new ShadingCorrector(gains);
    }

    /// <summary>
    /// Maps a full-optical-width shading table onto a lower-DPI scan width using the 0x18 CCD mask
    /// (every byte == 0x00 marks an active optical photodiode).
    /// </summary>
    public ShadingCorrector SubsampleByCcdMask(ReadOnlySpan<byte> ccdMask, int targetWidth)
    {
        if (targetWidth <= 0) return this;
        if (targetWidth == Width) return this;

        int[] map = new int[targetWidth];
        int j = 0;
        for (int i = 0; i < ccdMask.Length && j < targetWidth; i++)
        {
            if (ccdMask[i] == 0) map[j++] = Math.Min(i, Width - 1);
        }
        // Fallback linear mapping if mask didn't yield enough active pixels
        if (j < targetWidth)
        {
            for (int x = 0; x < targetWidth; x++)
            {
                map[x] = (int)((long)x * (Width - 1) / Math.Max(1, targetWidth - 1));
            }
        }

        int chCount = _gainTables.Length;
        var subGains = new ushort[chCount][];
        ushort[][]? subDark = _darkOffsets is null ? null : new ushort[chCount][];
        for (int c = 0; c < chCount; c++)
        {
            subGains[c] = new ushort[targetWidth];
            if (subDark is not null) subDark[c] = new ushort[targetWidth];
            for (int x = 0; x < targetWidth; x++)
            {
                int src = map[x];
                subGains[c][x] = _gainTables[c][src];
                if (subDark is not null && _darkOffsets is not null && c < _darkOffsets.Length)
                {
                    subDark[c][x] = _darkOffsets[c][src];
                }
            }
        }
        return new ShadingCorrector(subGains, subDark);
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
