using SlidePilot.Core.Imaging;

namespace SlidePilot.Engine.Imaging;

/// <summary>8-bit RGB image, interleaved, ready for JPEG output.</summary>
public sealed class Rgb8Image(int width, int height, byte[] pixels)
{
    public int Width { get; } = width;
    public int Height { get; } = height;
    public byte[] Pixels { get; } = pixels;
}

/// <summary>Tuning values of the development chain, calibrated against the Reflecta DigitDia 6000 + SilverFast IT8.7/1 (E140430).</summary>
public sealed class DevelopOptions
{
    /// <summary>When true, uses the IEC 61966-2-1 sRGB transfer curve (linear shadow toe + 2.4 power) instead of a pure power gamma.</summary>
    public bool UseSrgbCurve { get; set; } = true;
    /// <summary>Fallback power gamma when <see cref="UseSrgbCurve"/> is false.</summary>
    public double Gamma { get; set; } = 2.2;
    public double WhitePercentile { get; set; } = 0.995;
    public double BlackPercentile { get; set; } = 0.002;
    /// <summary>
    /// Neutral-gray sensor calibration measured on the DigitDia 6000 with IT8.7/1 (E140430, 24-step grayscale):
    /// compensates slight per-channel gain differences and far-red/IR shadow floor leakage on reversal film.
    /// Offsets are specified in 16-bit units (0..65535) and scaled automatically for 8-bit scans.
    /// </summary>
    public bool ApplySensorCalibration { get; set; } = true;
    public double[] SensorGain { get; set; } = [0.9558, 1.0, 1.0161];
    public double[] SensorOffset { get; set; } = [-220.0, 0.0, -90.0];
    /// <summary>
    /// Maximum dark floor (16-bit units) that AutoExposure will subtract to remove film Dmax / sensor offset
    /// without artificially crushing hazy/high-key slides. AutoContrast stretches the full image black point.
    /// </summary>
    public double AutoExposureMaxBlackFloor { get; set; } = 650.0;
    /// <summary>Fraction of the measured dark floor subtracted so deep shadows retain a gentle toe (~RGB 10-18) instead of hard clipping.</summary>
    public double ShadowFloorFactor { get; set; } = 0.92;
    /// <summary>An empty slot lets the light through unfiltered: bright and very even (measured on DD6000: shaded Mean ~0.765 / Dev ~0.0055, unshaded Mean ~0.792 / Dev ~0.036).</summary>
    public double EmptyMinMean { get; set; } = 0.65;
    public double EmptyMaxDeviation { get; set; } = 0.06;
    /// <summary>Normal dark indoor slides with square-mount borders measure ~0.025 linear mean; reserve flag for genuinely black slides.</summary>
    public double DarkMaxMean { get; set; } = 0.015;
    /// <summary>Above this share of "defect" pixels the IR channel is not usable (e.g. Kodachrome) and is ignored.</summary>
    public double DustMaxShare { get; set; } = 0.20;
}

public sealed record SlideAnalysis(bool IsEmpty, bool IsDark, double Mean, double Deviation);

public static class SlideAnalyzer
{
    /// <summary>Looks at the middle 80 % of the raw scan on a coarse grid.</summary>
    public static SlideAnalysis Analyze(ScannedSlideImage img, DevelopOptions o)
    {
        double max = img.BitsPerChannel == 16 ? 65535.0 : 255.0;
        int step = Math.Max(1, Math.Min(img.Width, img.Height) / 200);
        int x0 = img.Width / 10, x1 = img.Width - x0, y0 = img.Height / 10, y1 = img.Height - y0;
        double sum = 0, sumSq = 0;
        long n = 0;
        for (int y = y0; y < y1; y += step)
        {
            for (int x = x0; x < x1; x += step)
            {
                int i = (y * img.Width + x) * 3;
                double v = (img.RgbSamples[i] + img.RgbSamples[i + 1] + img.RgbSamples[i + 2]) / (3.0 * max);
                sum += v;
                sumSq += v * v;
                n++;
            }
        }
        if (n == 0) return new SlideAnalysis(false, false, 0, 0);
        double mean = sum / n;
        double dev = Math.Sqrt(Math.Max(0, sumSq / n - mean * mean));
        return new SlideAnalysis(mean >= o.EmptyMinMean && dev <= o.EmptyMaxDeviation, mean <= o.DarkMaxMean, mean, dev);
    }
}

/// <summary>
/// Dust and scratch removal from the infrared channel: film dyes let infrared pass, dust and scratches do not.
/// Pixels that are clearly darker in IR than their surroundings are filled in from their neighbours.
/// </summary>
public static class DustRemoval
{
    private const int Cell = 16;

    /// <summary>Repairs <paramref name="rgb"/> in place. Returns the number of repaired pixels, or -1 if the IR channel was unusable.</summary>
    public static int Apply(ushort[] rgb, ushort[] ir, int w, int h, DustLevel level, DevelopOptions o)
    {
        if (level == DustLevel.Off || w < Cell * 2 || h < Cell * 2) return 0;
        double threshold = level == DustLevel.Strong ? 0.88 : 0.80;
        int grow = level == DustLevel.Strong ? 2 : 1;

        float[] background = LocalBackground(ir, w, h, out float[] cellMedians, out int cw, out int ch);
        bool[] mask = new bool[w * h];
        int count = 0;
        for (int y = 0; y < h; y++)
        {
            int cy = Math.Min(y / Cell, ch - 1);
            for (int x = 0; x < w; x++)
            {
                int cellIdx = cy * cw + Math.Min(x / Cell, cw - 1);
                // Ignore opaque slide-mount cells (IR median very dark) so the mount border is never treated as dust.
                if (cellMedians[cellIdx] < 4000f) continue;
                float bg = background[cellIdx];
                if (ir[y * w + x] < bg * threshold)
                {
                    mask[y * w + x] = true;
                    count++;
                }
            }
        }
        if (count == 0) return 0;
        if (count > o.DustMaxShare * w * h) return -1;

        for (int i = 0; i < grow; i++) mask = Dilate(mask, w, h);
        return Inpaint(rgb, mask, w, h);
    }

    /// <summary>Median IR level per 16x16 cell, smoothed over the 3x3 neighbourhood.</summary>
    private static float[] LocalBackground(ushort[] ir, int w, int h, out float[] med, out int cw, out int ch)
    {
        cw = (w + Cell - 1) / Cell;
        ch = (h + Cell - 1) / Cell;
        med = new float[cw * ch];
        ushort[] buf = new ushort[Cell * Cell];
        for (int cy = 0; cy < ch; cy++)
        {
            for (int cx = 0; cx < cw; cx++)
            {
                int n = 0;
                int yEnd = Math.Min(h, (cy + 1) * Cell), xEnd = Math.Min(w, (cx + 1) * Cell);
                for (int y = cy * Cell; y < yEnd; y++)
                    for (int x = cx * Cell; x < xEnd; x++)
                        buf[n++] = ir[y * w + x];
                Array.Sort(buf, 0, n);
                med[cy * cw + cx] = buf[n / 2];
            }
        }
        float[] smooth = new float[cw * ch];
        for (int cy = 0; cy < ch; cy++)
        {
            for (int cx = 0; cx < cw; cx++)
            {
                float s = 0;
                int n = 0;
                for (int dy = -1; dy <= 1; dy++)
                {
                    int yy = cy + dy;
                    if (yy < 0 || yy >= ch) continue;
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int xx = cx + dx;
                        if (xx < 0 || xx >= cw) continue;
                        s += med[yy * cw + xx];
                        n++;
                    }
                }
                smooth[cy * cw + cx] = s / n;
            }
        }
        return smooth;
    }

    private static bool[] Dilate(bool[] mask, int w, int h)
    {
        bool[] result = new bool[mask.Length];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                if (!mask[y * w + x]) continue;
                for (int dy = -1; dy <= 1; dy++)
                {
                    int yy = y + dy;
                    if (yy < 0 || yy >= h) continue;
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int xx = x + dx;
                        if (xx >= 0 && xx < w) result[yy * w + xx] = true;
                    }
                }
            }
        }
        return result;
    }

    /// <summary>Fills masked pixels layer by layer from the outside in with the mean of already valid neighbours.</summary>
    private static int Inpaint(ushort[] rgb, bool[] mask, int w, int h)
    {
        var frontier = new List<int>();
        int total = 0;
        for (int i = 0; i < mask.Length; i++)
        {
            if (!mask[i]) continue;
            total++;
            if (HasValidNeighbour(mask, i % w, i / w, w, h)) frontier.Add(i);
        }

        var values = new List<(int Index, ushort R, ushort G, ushort B)>();
        while (frontier.Count > 0)
        {
            values.Clear();
            foreach (int i in frontier)
            {
                int x = i % w, y = i / w;
                long r = 0, g = 0, b = 0;
                int n = 0;
                for (int dy = -1; dy <= 1; dy++)
                {
                    int yy = y + dy;
                    if (yy < 0 || yy >= h) continue;
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int xx = x + dx;
                        if (xx < 0 || xx >= w || mask[yy * w + xx]) continue;
                        int j = (yy * w + xx) * 3;
                        r += rgb[j];
                        g += rgb[j + 1];
                        b += rgb[j + 2];
                        n++;
                    }
                }
                if (n > 0) values.Add((i, (ushort)(r / n), (ushort)(g / n), (ushort)(b / n)));
            }
            if (values.Count == 0) break;

            var next = new HashSet<int>();
            foreach (var v in values)
            {
                int j = v.Index * 3;
                rgb[j] = v.R;
                rgb[j + 1] = v.G;
                rgb[j + 2] = v.B;
                mask[v.Index] = false;
            }
            foreach (var v in values)
            {
                int x = v.Index % w, y = v.Index / w;
                for (int dy = -1; dy <= 1; dy++)
                {
                    int yy = y + dy;
                    if (yy < 0 || yy >= h) continue;
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int xx = x + dx;
                        if (xx >= 0 && xx < w && mask[yy * w + xx]) next.Add(yy * w + xx);
                    }
                }
            }
            frontier = [.. next];
        }
        return total;
    }

    private static bool HasValidNeighbour(bool[] mask, int x, int y, int w, int h)
    {
        for (int dy = -1; dy <= 1; dy++)
        {
            int yy = y + dy;
            if (yy < 0 || yy >= h) continue;
            for (int dx = -1; dx <= 1; dx++)
            {
                int xx = x + dx;
                if (xx >= 0 && xx < w && !mask[yy * w + xx]) return true;
            }
        }
        return false;
    }
}

public sealed record DevelopResult(Rgb8Image Image, int DustPixels);

/// <summary>Turns a raw scan into the delivery image: dust removal, tone, crop, rotation.</summary>
public static class Developer
{
    /// <summary>
    /// Note: dust removal repairs <see cref="ScannedSlideImage.RgbSamples"/> in place.
    /// Save the raw file before calling this if the untouched scan should be kept.
    /// </summary>
    public static DevelopResult Develop(ScannedSlideImage img, ScanSettings s, int rotation, DevelopOptions o)
    {
        int w = img.Width, h = img.Height;
        int dust = 0;
        if (s.Dust != DustLevel.Off && img.InfraredSamples is not null)
        {
            dust = DustRemoval.Apply(img.RgbSamples, img.InfraredSamples, w, h, s.Dust, o);
        }

        int max = img.BitsPerChannel == 16 ? 65535 : 255;
        double offsetScale = max / 65535.0;
        double[] gain = o.ApplySensorCalibration && o.SensorGain.Length >= 3 ? o.SensorGain : [1.0, 1.0, 1.0];
        double[] offset = o.ApplySensorCalibration && o.SensorOffset.Length >= 3
            ? [o.SensorOffset[0] * offsetScale, o.SensorOffset[1] * offsetScale, o.SensorOffset[2] * offsetScale]
            : [0.0, 0.0, 0.0];

        CropRect? irCrop = img.InfraredSamples is not null
            ? ImageOps.FindSlideWindowFromInfrared(img.InfraredSamples, w, h, img.BitsPerChannel)
            : null;
        var (black, white) = TonePoints(img, s, o, max, irCrop, gain, offset);

        byte[][] lut = new byte[3][];
        double invGamma = 1.0 / Math.Max(0.1, o.Gamma);
        for (int c = 0; c < 3; c++)
        {
            lut[c] = new byte[max + 1];
            double range = Math.Max(1, white[c] - black[c]);
            for (int v = 0; v <= max; v++)
            {
                double cal = Math.Clamp(v * gain[c] + offset[c], 0.0, max);
                double t = Math.Clamp((cal - black[c]) / range, 0.0, 1.0);
                double encoded = o.UseSrgbCurve
                    ? (t <= 0.0031308 ? 12.92 * t : 1.055 * Math.Pow(t, 1.0 / 2.4) - 0.055)
                    : Math.Pow(t, invGamma);
                lut[c][v] = (byte)Math.Round(Math.Clamp(encoded, 0.0, 1.0) * 255.0);
            }
        }

        byte[] px = new byte[w * h * 3];
        ushort[] src = img.RgbSamples;
        for (int i = 0; i < px.Length; i += 3)
        {
            px[i] = lut[0][Math.Min((int)src[i], max)];
            px[i + 1] = lut[1][Math.Min((int)src[i + 1], max)];
            px[i + 2] = lut[2][Math.Min((int)src[i + 2], max)];
        }

        var result = new Rgb8Image(w, h, px);
        if (s.AutoCrop)
        {
            result = irCrop is { } r
                ? ImageOps.Crop(result, r.X, r.Y, r.Width, r.Height)
                : ImageOps.CropDarkBorders(result);
        }
        result = ImageOps.Rotate(result, rotation);
        return new DevelopResult(result, dust);
    }

    private static (double[] Black, double[] White) TonePoints(
        ScannedSlideImage img,
        ScanSettings s,
        DevelopOptions o,
        int max,
        CropRect? window,
        double[] gain,
        double[] offset)
    {
        double[] black = [0, 0, 0];
        double[] white = [max, max, max];
        if (!s.AutoExposure && !s.AutoContrast && !s.AutoBalance) return (black, white);

        // Histogram of the inner film area (after sensor neutral calibration), so black slide-mount borders do not pin the black point.
        int shift = img.BitsPerChannel == 16 ? 4 : 0;
        int bins = (max >> shift) + 1;
        long[][] hist = [new long[bins], new long[bins], new long[bins]];
        int wx = window?.X ?? 0, wy = window?.Y ?? 0, ww = window?.Width ?? img.Width, wh = window?.Height ?? img.Height;
        int step = Math.Max(1, Math.Min(ww, wh) / 400);
        int mx = ww / 20, my = wh / 20;
        int x0 = wx + mx, x1 = wx + ww - mx, y0 = wy + my, y1 = wy + wh - my;
        long n = 0;
        for (int y = y0; y < y1; y += step)
        {
            for (int x = x0; x < x1; x += step)
            {
                int i = (y * img.Width + x) * 3;
                for (int c = 0; c < 3; c++)
                {
                    int cal = (int)Math.Clamp(img.RgbSamples[i + c] * gain[c] + offset[c], 0.0, max);
                    hist[c][Math.Min(bins - 1, cal >> shift)]++;
                }
                n++;
            }
        }
        if (n == 0) return (black, white);

        double[] lo = new double[3], hi = new double[3];
        for (int c = 0; c < 3; c++)
        {
            lo[c] = Percentile(hist[c], n, o.BlackPercentile) * (1 << shift);
            hi[c] = Percentile(hist[c], n, o.WhitePercentile) * (1 << shift);
        }

        if (s.AutoBalance)
        {
            double maxKeep = o.AutoExposureMaxBlackFloor * (max / 65535.0) * (1.0 - o.ShadowFloorFactor);
            for (int c = 0; c < 3; c++)
            {
                if (hi[c] - lo[c] < max * 0.02) continue;
                black[c] = Math.Max(0, lo[c] - Math.Min(lo[c] * (1.0 - o.ShadowFloorFactor), maxKeep));
                white[c] = hi[c];
            }
            return (black, white);
        }

        double jointWhite = Math.Max(hi[0], Math.Max(hi[1], hi[2]));
        double jointLo = Math.Min(lo[0], Math.Min(lo[1], lo[2]));
        double maxFloor = o.AutoExposureMaxBlackFloor * (max / 65535.0);
        double floorKeep = Math.Min(jointLo, maxFloor) * (1.0 - o.ShadowFloorFactor);
        double jointBlack = s.AutoContrast
            ? Math.Max(0, jointLo - floorKeep)
            : Math.Max(0, Math.Min(jointLo, maxFloor) - floorKeep);
        if (jointWhite - jointBlack >= max * 0.02)
        {
            for (int c = 0; c < 3; c++)
            {
                black[c] = jointBlack;
                white[c] = jointWhite;
            }
        }
        return (black, white);
    }

    private static double Percentile(long[] hist, long total, double p)
    {
        long target = (long)(total * p);
        long acc = 0;
        for (int i = 0; i < hist.Length; i++)
        {
            acc += hist[i];
            if (acc > target) return i;
        }
        return hist.Length - 1;
    }
}

public readonly record struct CropRect(int X, int Y, int Width, int Height);

public static class ImageOps
{
    /// <summary>Clockwise rotation by 0, 90, 180 or 270 degrees.</summary>
    public static Rgb8Image Rotate(Rgb8Image img, int degrees)
    {
        degrees = ((degrees % 360) + 360) % 360;
        if (degrees == 0) return img;
        int w = img.Width, h = img.Height;
        bool swap = degrees is 90 or 270;
        int nw = swap ? h : w, nh = swap ? w : h;
        byte[] dst = new byte[nw * nh * 3];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int nx, ny;
                switch (degrees)
                {
                    case 90: nx = h - 1 - y; ny = x; break;
                    case 180: nx = w - 1 - x; ny = h - 1 - y; break;
                    default: nx = y; ny = w - 1 - x; break;
                }
                int s = (y * w + x) * 3, d = (ny * nw + nx) * 3;
                dst[d] = img.Pixels[s];
                dst[d + 1] = img.Pixels[s + 1];
                dst[d + 2] = img.Pixels[s + 2];
            }
        }
        return new Rgb8Image(nw, nh, dst);
    }

    public static Rgb8Image Crop(Rgb8Image img, int x0, int y0, int w, int h)
    {
        byte[] dst = new byte[w * h * 3];
        for (int y = 0; y < h; y++)
        {
            Buffer.BlockCopy(img.Pixels, ((y0 + y) * img.Width + x0) * 3, dst, y * w * 3, w * 3);
        }
        return new Rgb8Image(w, h, dst);
    }

    /// <summary>
    /// Detects the transparent 35mm film window inside a square slide mount using the infrared channel:
    /// film passes IR cleanly (~40k), while the opaque plastic mount blocks it (~400), even on pitch-dark night slides.
    /// Returns null if IR is unusable or no clear window is found.
    /// </summary>
    public static CropRect? FindSlideWindowFromInfrared(ushort[] ir, int w, int h, int bitsPerChannel = 16)
    {
        if (w < 32 || h < 32 || ir.Length < w * h) return null;

        int maxVal = bitsPerChannel == 16 ? 65535 : 255;
        int step = Math.Max(1, Math.Min(w, h) / 200);
        int bins = 256;
        int shift = bitsPerChannel == 16 ? 8 : 0;
        long[] hist = new long[bins];
        long total = 0;
        for (int y = 0; y < h; y += step)
        {
            int row = y * w;
            for (int x = 0; x < w; x += step)
            {
                hist[Math.Min(bins - 1, ir[row + x] >> shift)]++;
                total++;
            }
        }
        if (total == 0) return null;

        // 95th percentile IR brightness represents clear film transmission.
        long target95 = (long)(total * 0.95), acc = 0;
        int peakBin = 0;
        for (int i = 0; i < bins; i++)
        {
            acc += hist[i];
            if (acc >= target95) { peakBin = i; break; }
        }
        double irPeak = peakBin << shift;
        if (irPeak < maxVal * 0.12) return null;

        ushort th = (ushort)Math.Clamp(irPeak * 0.25, 1, maxVal);

        // 1. Find vertical film span: rows where >= 35% of pixels pass IR (handles both 24mm portrait & 36mm landscape inside 37mm mount).
        int top = 0, bottom = h - 1;
        while (top < h && RowBrightFraction(ir, w, top, 0, w - 1, th) < 0.35) top++;
        while (bottom > top && RowBrightFraction(ir, w, bottom, 0, w - 1, th) < 0.35) bottom--;
        if (bottom - top + 1 < h * 0.30) return null;

        // 2. Find horizontal film span inside [top..bottom].
        int left = 0, right = w - 1;
        while (left < w && ColBrightFraction(ir, w, left, top, bottom, th) < 0.35) left++;
        while (right > left && ColBrightFraction(ir, w, right, top, bottom, th) < 0.35) right--;
        if (right - left + 1 < w * 0.30) return null;

        // 3. Trim slight mount-tilt / bevel slivers where edge strip is < 90% bright (capped at 3% per side).
        int maxTrimY = Math.Max(2, (bottom - top + 1) * 3 / 100);
        int maxTrimX = Math.Max(2, (right - left + 1) * 3 / 100);
        int trim = 0;
        while (trim < maxTrimY && top < bottom && RowBrightFraction(ir, w, top, left, right, th) < 0.90) { top++; trim++; }
        trim = 0;
        while (trim < maxTrimY && bottom > top && RowBrightFraction(ir, w, bottom, left, right, th) < 0.90) { bottom--; trim++; }
        trim = 0;
        while (trim < maxTrimX && left < right && ColBrightFraction(ir, w, left, top, bottom, th) < 0.90) { left++; trim++; }
        trim = 0;
        while (trim < maxTrimX && right > left && ColBrightFraction(ir, w, right, top, bottom, th) < 0.90) { right--; trim++; }

        // 4. Tiny 2-pixel safety inset to strip the 1-2px dark diffraction halo right at the plastic edge.
        int cw = right - left + 1, ch = bottom - top + 1;
        if (cw > 100 && ch > 100)
        {
            int inset = Math.Max(2, Math.Min(cw, ch) / 300);
            if (left > 0) left += inset;
            if (right < w - 1) right -= inset;
            if (top > 0) top += inset;
            if (bottom < h - 1) bottom -= inset;
        }

        cw = right - left + 1;
        ch = bottom - top + 1;
        if (cw < w * 0.30 || ch < h * 0.30) return null;
        return new CropRect(left, top, cw, ch);
    }

    private static double RowBrightFraction(ushort[] ir, int w, int y, int x0, int x1, ushort th)
    {
        int row = y * w, bright = 0, len = x1 - x0 + 1;
        for (int x = x0; x <= x1; x++)
            if (ir[row + x] > th) bright++;
        return (double)bright / Math.Max(1, len);
    }

    private static double ColBrightFraction(ushort[] ir, int w, int x, int y0, int y1, ushort th)
    {
        int bright = 0, len = y1 - y0 + 1;
        for (int y = y0; y <= y1; y++)
            if (ir[y * w + x] > th) bright++;
        return (double)bright / Math.Max(1, len);
    }

    /// <summary>RGB fallback when no infrared channel is available. Removes near-black edges up to 33% per side.</summary>
    public static Rgb8Image CropDarkBorders(Rgb8Image img, int threshold = 14)
    {
        int w = img.Width, h = img.Height;
        int maxX = w / 3, maxY = h / 3;
        int left = 0, right = 0, top = 0, bottom = 0;
        while (left < maxX && ColumnMean(img, left) < threshold) left++;
        while (right < maxX && ColumnMean(img, w - 1 - right) < threshold) right++;
        while (top < maxY && RowMean(img, top) < threshold) top++;
        while (bottom < maxY && RowMean(img, h - 1 - bottom) < threshold) bottom++;
        if (left + right + top + bottom == 0) return img;
        int cw = w - left - right, ch = h - top - bottom;
        if (cw < w / 3 || ch < h / 3) return img;
        return Crop(img, left, top, cw, ch);
    }

    private static double RowMean(Rgb8Image img, int y)
    {
        long s = 0;
        int o = y * img.Width * 3;
        for (int i = 0; i < img.Width * 3; i++) s += img.Pixels[o + i];
        return s / (img.Width * 3.0);
    }

    private static double ColumnMean(Rgb8Image img, int x)
    {
        long s = 0;
        for (int y = 0; y < img.Height; y++)
        {
            int o = (y * img.Width + x) * 3;
            s += img.Pixels[o] + img.Pixels[o + 1] + img.Pixels[o + 2];
        }
        return s / (img.Height * 3.0);
    }

    /// <summary>Area-averaging downscale so that the longer side is at most <paramref name="maxSide"/> pixels.</summary>
    public static Rgb8Image Downscale(Rgb8Image img, int maxSide)
    {
        int longer = Math.Max(img.Width, img.Height);
        if (longer <= maxSide) return img;
        int nw = Math.Max(1, (int)Math.Round(img.Width * (double)maxSide / longer));
        int nh = Math.Max(1, (int)Math.Round(img.Height * (double)maxSide / longer));
        byte[] dst = new byte[nw * nh * 3];
        for (int y = 0; y < nh; y++)
        {
            int sy0 = (int)((long)y * img.Height / nh), sy1 = Math.Max(sy0 + 1, (int)((long)(y + 1) * img.Height / nh));
            for (int x = 0; x < nw; x++)
            {
                int sx0 = (int)((long)x * img.Width / nw), sx1 = Math.Max(sx0 + 1, (int)((long)(x + 1) * img.Width / nw));
                long r = 0, g = 0, b = 0;
                for (int sy = sy0; sy < sy1; sy++)
                {
                    int o = (sy * img.Width + sx0) * 3;
                    for (int sx = sx0; sx < sx1; sx++, o += 3)
                    {
                        r += img.Pixels[o];
                        g += img.Pixels[o + 1];
                        b += img.Pixels[o + 2];
                    }
                }
                int n = (sy1 - sy0) * (sx1 - sx0);
                int d = (y * nw + x) * 3;
                dst[d] = (byte)(r / n);
                dst[d + 1] = (byte)(g / n);
                dst[d + 2] = (byte)(b / n);
            }
        }
        return new Rgb8Image(nw, nh, dst);
    }
}
