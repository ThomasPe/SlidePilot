namespace SlidePilot.Engine.Imaging;

public sealed record ContactSheetResult(
    byte[] JpegBytes,
    int Page,
    int TotalPages,
    int FirstPosition,
    int LastPosition,
    IReadOnlyList<int> ScannedPositions);

/// <summary>
/// Renders a labeled grid (contact sheet) of magazine slide thumbnails into a single JPEG.
/// Designed for rapid AI/MCP visual inspection (checking 25 slides in one image) and human review.
/// </summary>
public static class ContactSheetRenderer
{
    public const int DefaultPerPage = 25;

    public static ContactSheetResult Render(
        OrderStore store, Order order, Magazine mag,
        int page = 1, int perPage = DefaultPerPage, int cellSize = 220)
    {
        perPage = Math.Clamp(perPage, 1, 36);
        cellSize = Math.Clamp(cellSize, 120, 320);

        int totalSlots = Math.Max(1, mag.EffectiveCount);
        int totalPages = (totalSlots + perPage - 1) / perPage;
        page = Math.Clamp(page, 1, totalPages);

        int firstPos = (page - 1) * perPage + 1;
        int lastPos = Math.Min(totalSlots, firstPos + perPage - 1);
        int count = lastPos - firstPos + 1;

        int cols = Math.Min(count, (int)Math.Ceiling(Math.Sqrt(perPage)));
        int rows = (count + cols - 1) / cols;

        const int pad = 10;
        const int headerH = 22;
        int cellW = cellSize;
        int cellH = cellSize + headerH;
        int imgW = cols * cellW + (cols + 1) * pad;
        int imgH = rows * cellH + (rows + 1) * pad;

        var canvas = new byte[imgW * imgH * 3];
        FillRect(canvas, imgW, imgH, 0, 0, imgW, imgH, 18, 22, 28); // #12161C background

        var scannedPositions = new List<int>(count);

        for (int idx = 0; idx < count; idx++)
        {
            int pos = firstPos + idx;
            var rec = mag.Slide(pos);
            int cx = pad + (idx % cols) * (cellW + pad);
            int cy = pad + (idx / cols) * (cellH + pad);

            // Cell background & border
            (byte br, byte bg, byte bb) = rec.State switch
            {
                SlideState.Failed => ((byte)220, (byte)68, (byte)55),
                SlideState.Scanned when rec.AutoRotated => ((byte)56, (byte)189, (byte)248),
                SlideState.Scanned when rec.Flags.Count > 0 => ((byte)234, (byte)179, (byte)8),
                _ => ((byte)51, (byte)65, (byte)85)
            };
            FillRect(canvas, imgW, imgH, cx, cy, cellW, cellH, br, bg, bb);
            FillRect(canvas, imgW, imgH, cx + 1, cy + 1, cellW - 2, cellH - 2, 13, 16, 20);
            FillRect(canvas, imgW, imgH, cx + 1, cy + 1, cellW - 2, headerH, 24, 30, 38);

            // Header label: "#001" (+ " AUTO" if auto-rotated, " !" if flagged)
            string label = $"#{pos:D3}";
            if (rec.AutoRotated) label += " AUTO";
            else if (rec.Flags.Count > 0) label += " !";
            DrawText(canvas, imgW, imgH, cx + 7, cy + 5, label, 2, 235, 240, 245);

            int imgAreaX = cx + 4;
            int imgAreaY = cy + headerH + 4;
            int imgAreaSide = cellSize - 8;

            if (rec.State == SlideState.Scanned)
            {
                scannedPositions.Add(pos);
                string thumbPath = store.ThumbPath(order, mag, pos);
                string previewPath = store.PreviewPath(order, mag, pos);
                string? srcPath = File.Exists(thumbPath) ? thumbPath : File.Exists(previewPath) ? previewPath : null;
                if (srcPath is not null)
                {
                    try
                    {
                        var decoded = JpegDecoder.Load(srcPath).Image;
                        var fit = ImageOps.Downscale(decoded, imgAreaSide);
                        int ox = imgAreaX + (imgAreaSide - fit.Width) / 2;
                        int oy = imgAreaY + (imgAreaSide - fit.Height) / 2;
                        Blit(canvas, imgW, imgH, fit, ox, oy);
                    }
                    catch (Exception)
                    {
                        DrawCentered(canvas, imgW, imgH, imgAreaX, imgAreaY, imgAreaSide, imgAreaSide, "ERR", 2, 220, 68, 55);
                    }
                }
            }
            else
            {
                string tag = rec.State switch
                {
                    SlideState.Empty => "EMPTY",
                    SlideState.Failed => "ERROR",
                    _ => "---"
                };
                (byte tr, byte tg, byte tb) = rec.State == SlideState.Failed
                    ? ((byte)248, (byte)113, (byte)113)
                    : ((byte)120, (byte)135, (byte)155);
                DrawCentered(canvas, imgW, imgH, imgAreaX, imgAreaY, imgAreaSide, imgAreaSide, tag, 2, tr, tg, tb);
            }
        }

        using var ms = new MemoryStream();
        JpegEncoder.Encode(ms, new Rgb8Image(imgW, imgH, canvas), quality: 85, dpi: 96, JpegSubsampling.Yuv420);
        return new ContactSheetResult(ms.ToArray(), page, totalPages, firstPos, lastPos, scannedPositions);
    }

    private static void FillRect(byte[] buf, int bw, int bh, int x, int y, int w, int h, byte r, byte g, byte b)
    {
        int x0 = Math.Max(0, x), y0 = Math.Max(0, y);
        int x1 = Math.Min(bw, x + w), y1 = Math.Min(bh, y + h);
        for (int yy = y0; yy < y1; yy++)
        {
            int o = (yy * bw + x0) * 3;
            for (int xx = x0; xx < x1; xx++, o += 3)
            {
                buf[o] = r; buf[o + 1] = g; buf[o + 2] = b;
            }
        }
    }

    private static void Blit(byte[] dst, int dw, int dh, Rgb8Image src, int ox, int oy)
    {
        for (int y = 0; y < src.Height; y++)
        {
            int dy = oy + y;
            if (dy < 0 || dy >= dh) continue;
            int sx0 = Math.Max(0, -ox);
            int sx1 = Math.Min(src.Width, dw - ox);
            if (sx1 <= sx0) continue;
            Buffer.BlockCopy(src.Pixels, (y * src.Width + sx0) * 3, dst, (dy * dw + ox + sx0) * 3, (sx1 - sx0) * 3);
        }
    }

    private static void DrawCentered(byte[] buf, int bw, int bh, int rx, int ry, int rw, int rh, string text, int scale, byte r, byte g, byte b)
    {
        int tw = text.Length * 6 * scale - scale;
        int th = 7 * scale;
        DrawText(buf, bw, bh, rx + (rw - tw) / 2, ry + (rh - th) / 2, text, scale, r, g, b);
    }

    private static void DrawText(byte[] buf, int bw, int bh, int x, int y, string text, int scale, byte r, byte g, byte b)
    {
        int cx = x;
        foreach (char ch in text)
        {
            var glyph = GetGlyph(ch);
            for (int row = 0; row < 7; row++)
            {
                byte bits = glyph[row];
                for (int col = 0; col < 5; col++)
                {
                    if ((bits & (1 << (4 - col))) != 0)
                        FillRect(buf, bw, bh, cx + col * scale, y + row * scale, scale, scale, r, g, b);
                }
            }
            cx += 6 * scale;
        }
    }

    // Compact 5x7 pixel font for slot headers and status labels (0-9, #, A-Z, !, -).
    private static ReadOnlySpan<byte> GetGlyph(char ch) => char.ToUpperInvariant(ch) switch
    {
        '0' => [0x0E, 0x11, 0x13, 0x15, 0x19, 0x11, 0x0E],
        '1' => [0x04, 0x0C, 0x04, 0x04, 0x04, 0x04, 0x0E],
        '2' => [0x0E, 0x11, 0x01, 0x02, 0x04, 0x08, 0x1F],
        '3' => [0x1E, 0x01, 0x01, 0x0E, 0x01, 0x01, 0x1E],
        '4' => [0x02, 0x06, 0x0A, 0x12, 0x1F, 0x02, 0x02],
        '5' => [0x1F, 0x10, 0x1E, 0x01, 0x01, 0x11, 0x0E],
        '6' => [0x06, 0x08, 0x10, 0x1E, 0x11, 0x11, 0x0E],
        '7' => [0x1F, 0x01, 0x02, 0x04, 0x08, 0x08, 0x08],
        '8' => [0x0E, 0x11, 0x11, 0x0E, 0x11, 0x11, 0x0E],
        '9' => [0x0E, 0x11, 0x11, 0x0F, 0x01, 0x02, 0x0C],
        '#' => [0x0A, 0x0A, 0x1F, 0x0A, 0x1F, 0x0A, 0x0A],
        '!' => [0x04, 0x04, 0x04, 0x04, 0x04, 0x00, 0x04],
        '-' => [0x00, 0x00, 0x00, 0x1F, 0x00, 0x00, 0x00],
        'A' => [0x0E, 0x11, 0x11, 0x1F, 0x11, 0x11, 0x11],
        'E' => [0x1F, 0x10, 0x10, 0x1E, 0x10, 0x10, 0x1F],
        'M' => [0x11, 0x1B, 0x15, 0x15, 0x11, 0x11, 0x11],
        'O' => [0x0E, 0x11, 0x11, 0x11, 0x11, 0x11, 0x0E],
        'P' => [0x1E, 0x11, 0x11, 0x1E, 0x10, 0x10, 0x10],
        'R' => [0x1E, 0x11, 0x11, 0x1E, 0x14, 0x12, 0x11],
        'T' => [0x1F, 0x04, 0x04, 0x04, 0x04, 0x04, 0x04],
        'U' => [0x11, 0x11, 0x11, 0x11, 0x11, 0x11, 0x0E],
        'Y' => [0x11, 0x11, 0x0A, 0x04, 0x04, 0x04, 0x04],
        _ => [0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00]
    };
}
