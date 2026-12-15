namespace SlidePilot.Core.Imaging;

/// <summary>
/// Holds a fully aligned scanned slide image in 16-bit per channel RGB + optional 16-bit Infrared (IR) channel.
/// </summary>
public sealed class ScannedSlideImage
{
    public int Width { get; }
    public int Height { get; }
    public int BitsPerChannel { get; }
    public ushort Dpi { get; }
    public int SlideIndex { get; }

    /// <summary>Interleaved RGB samples: length = Width * Height * 3 (values 0..65535 in 16-bit, 0..255 in 8-bit).</summary>
    public ushort[] RgbSamples { get; }

    /// <summary>Optional single-channel Infrared dust/scratch map: length = Width * Height.</summary>
    public ushort[]? InfraredSamples { get; }

    public bool HasInfrared => InfraredSamples is not null;

    public ScannedSlideImage(int width, int height, int bitsPerChannel, ushort dpi, int slideIndex, bool hasInfrared)
    {
        Width = width;
        Height = height;
        BitsPerChannel = bitsPerChannel;
        Dpi = dpi;
        SlideIndex = slideIndex;
        RgbSamples = new ushort[width * height * 3];
        InfraredSamples = hasInfrared ? new ushort[width * height] : null;
    }

    public void WriteRow(int y, ReadOnlySpan<ushort> r, ReadOnlySpan<ushort> g, ReadOnlySpan<ushort> b, ReadOnlySpan<ushort> ir)
    {
        if (y < 0 || y >= Height) return;

        int rgbBase = y * Width * 3;
        for (int x = 0; x < Width; x++)
        {
            int idx = rgbBase + x * 3;
            RgbSamples[idx] = r[x];
            RgbSamples[idx + 1] = g[x];
            RgbSamples[idx + 2] = b[x];
        }

        if (InfraredSamples is not null && !ir.IsEmpty)
        {
            ir[..Width].CopyTo(InfraredSamples.AsSpan(y * Width, Width));
        }
    }

    /// <summary>
    /// Writes one scanline directly into its rotated output coordinates with zero extra memory allocation.
    /// When <paramref name="clockwiseDegrees"/> is 90 or 270, the image must be constructed with Width=srcHeight, Height=srcWidth.
    /// </summary>
    public void WriteRowRotated(
        int srcY,
        int srcWidth,
        int srcHeight,
        int clockwiseDegrees,
        ReadOnlySpan<ushort> r,
        ReadOnlySpan<ushort> g,
        ReadOnlySpan<ushort> b,
        ReadOnlySpan<ushort> ir)
    {
        int rot = ((clockwiseDegrees % 360) + 360) % 360;
        if (rot == 0)
        {
            WriteRow(srcY, r, g, b, ir);
            return;
        }
        if (srcY < 0 || srcY >= srcHeight) return;

        bool writeIr = InfraredSamples is not null && !ir.IsEmpty;
        switch (rot)
        {
            case 270: // 90° counter-clockwise: (x, y) -> (y, srcWidth - 1 - x)
            {
                int dstX = srcY;
                if (dstX < 0 || dstX >= Width) return;
                for (int x = 0; x < srcWidth; x++)
                {
                    int dstY = srcWidth - 1 - x;
                    int p = dstY * Width + dstX;
                    int idx = p * 3;
                    RgbSamples[idx] = r[x];
                    RgbSamples[idx + 1] = g[x];
                    RgbSamples[idx + 2] = b[x];
                    if (writeIr) InfraredSamples![p] = ir[x];
                }
                break;
            }
            case 90: // 90° clockwise: (x, y) -> (srcHeight - 1 - y, x)
            {
                int dstX = srcHeight - 1 - srcY;
                if (dstX < 0 || dstX >= Width) return;
                for (int x = 0; x < srcWidth; x++)
                {
                    int p = x * Width + dstX;
                    int idx = p * 3;
                    RgbSamples[idx] = r[x];
                    RgbSamples[idx + 1] = g[x];
                    RgbSamples[idx + 2] = b[x];
                    if (writeIr) InfraredSamples![p] = ir[x];
                }
                break;
            }
            case 180: // 180°: (x, y) -> (srcWidth - 1 - x, srcHeight - 1 - y)
            {
                int dstY = srcHeight - 1 - srcY;
                if (dstY < 0 || dstY >= Height) return;
                int rowBase = dstY * Width;
                for (int x = 0; x < srcWidth; x++)
                {
                    int p = rowBase + (srcWidth - 1 - x);
                    int idx = p * 3;
                    RgbSamples[idx] = r[x];
                    RgbSamples[idx + 1] = g[x];
                    RgbSamples[idx + 2] = b[x];
                    if (writeIr) InfraredSamples![p] = ir[x];
                }
                break;
            }
            default:
                WriteRow(srcY, r, g, b, ir);
                break;
        }
    }

    /// <summary>
    /// Converts the image (or its IR channel) to 8-bit BGRA32 bytes for direct rendering in WinUI 3 WriteableBitmap.
    /// </summary>
    public byte[] ToBgra8Preview(bool showInfrared = false)
    {
        byte[] bgra = new byte[Width * Height * 4];
        int shift = BitsPerChannel == 16 ? 8 : 0;

        if (showInfrared && InfraredSamples is not null)
        {
            for (int i = 0; i < Width * Height; i++)
            {
                byte v = (byte)(InfraredSamples[i] >> shift);
                int dst = i * 4;
                bgra[dst] = v;
                bgra[dst + 1] = v;
                bgra[dst + 2] = v;
                bgra[dst + 3] = 255;
            }
            return bgra;
        }

        for (int i = 0; i < Width * Height; i++)
        {
            int src = i * 3;
            int dst = i * 4;
            bgra[dst] = (byte)(RgbSamples[src + 2] >> shift);     // B
            bgra[dst + 1] = (byte)(RgbSamples[src + 1] >> shift); // G
            bgra[dst + 2] = (byte)(RgbSamples[src] >> shift);     // R
            bgra[dst + 3] = 255;                                  // A
        }
        return bgra;
    }
}
