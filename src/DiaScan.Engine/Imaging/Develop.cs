using DiaScan.Core.Imaging;

namespace DiaScan.Engine.Imaging;

/// <summary>8-bit RGB image, interleaved, ready for JPEG output.</summary>
public sealed class Rgb8Image(int width, int height, byte[] pixels)
{
    public int Width { get; } = width;
    public int Height { get; } = height;
    public byte[] Pixels { get; } = pixels;
}

/// <summary>Tuning values of the development chain. All of them are guesses until checked against real scans.</summary>
public sealed class DevelopOptions
{
    /// <summary>The CCD delivers linear values, JPEG viewers expect gamma-encoded ones.</summary>
    public double Gamma { get; set; } = 2.2;
    public double WhitePercentile { get; set; } = 0.999;
    public double BlackPercentile { get; set; } = 0.001;
    /// <summary>An empty slot lets the light through unfiltered: bright and very even (measured on DD6000: Mean ~0.765, Dev ~0.0055).</summary>
    public double EmptyMinMean { get; set; } = 0.65;
    public double EmptyMaxDeviation { get; set; } = 0.02;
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
        var (black, white) = TonePoints(img, s, o, max);

        byte[][] lut = new byte[3][];
        double invGamma = 1.0 / Math.Max(0.1, o.Gamma);
        for (int c = 0; c < 3; c++)
        {
            lut[c] = new byte[max + 1];
            double range = Math.Max(1, white[c] - black[c]);
            for (int v = 0; v <= max; v++)
            {
                double t = Math.Clamp((v - black[c]) / range, 0.0, 1.0);
                lut[c][v] = (byte)Math.Round(Math.Pow(t, invGamma) * 255.0);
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
        if (s.AutoCrop) result = ImageOps.CropDarkBorders(result);
        result = ImageOps.Rotate(result, rotation);
        return new DevelopResult(result, dust);
    }

    private static (double[] Black, double[] White) TonePoints(ScannedSlideImage img, ScanSettings s, DevelopOptions o, int max)
    {
        double[] black = [0, 0, 0];
        double[] white = [max, max, max];
        if (!s.AutoExposure && !s.AutoContrast && !s.AutoBalance) return (black, white);

        // Histogram of the middle 90 %, so mount edges do not set the black point.
        int shift = img.BitsPerChannel == 16 ? 4 : 0;
        int bins = (max >> shift) + 1;
        long[][] hist = [new long[bins], new long[bins], new long[bins]];
        int step = Math.Max(1, Math.Min(img.Width, img.Height) / 400);
        int x0 = img.Width / 20, x1 = img.Width - x0, y0 = img.Height / 20, y1 = img.Height - y0;
        long n = 0;
        for (int y = y0; y < y1; y += step)
        {
            for (int x = x0; x < x1; x += step)
            {
                int i = (y * img.Width + x) * 3;
                hist[0][Math.Min(bins - 1, img.RgbSamples[i] >> shift)]++;
                hist[1][Math.Min(bins - 1, img.RgbSamples[i + 1] >> shift)]++;
                hist[2][Math.Min(bins - 1, img.RgbSamples[i + 2] >> shift)]++;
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
            for (int c = 0; c < 3; c++)
            {
                if (hi[c] - lo[c] < max * 0.02) continue;
                black[c] = lo[c];
                white[c] = hi[c];
            }
            return (black, white);
        }

        double jointWhite = Math.Max(hi[0], Math.Max(hi[1], hi[2]));
        double jointBlack = s.AutoContrast ? Math.Min(lo[0], Math.Min(lo[1], lo[2])) : 0;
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

    /// <summary>Removes near-black edges (the slide mount). Never cuts more than 10 % per side.</summary>
    public static Rgb8Image CropDarkBorders(Rgb8Image img, int threshold = 14)
    {
        int w = img.Width, h = img.Height;
        int maxX = w / 10, maxY = h / 10;
        int left = 0, right = 0, top = 0, bottom = 0;
        while (left < maxX && ColumnMean(img, left) < threshold) left++;
        while (right < maxX && ColumnMean(img, w - 1 - right) < threshold) right++;
        while (top < maxY && RowMean(img, top) < threshold) top++;
        while (bottom < maxY && RowMean(img, h - 1 - bottom) < threshold) bottom++;
        if (left + right + top + bottom == 0) return img;
        return Crop(img, left, top, w - left - right, h - top - bottom);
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
