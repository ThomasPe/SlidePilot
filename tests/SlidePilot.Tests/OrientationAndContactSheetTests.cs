using SlidePilot.Engine;
using SlidePilot.Engine.Imaging;
using Xunit;

namespace SlidePilot.Tests;

public sealed class OrientationAndContactSheetTests
{
    [Fact]
    public void JpegDecoder_RoundTrip_Yuv444AndYuv420_NonMultipleOf16Dimensions()
    {
        const int w = 37, h = 29;
        var px = new byte[w * h * 3];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int o = (y * w + x) * 3;
                // Distinct colored quadrants so orientation/chroma bugs show immediately.
                bool right = x >= w / 2;
                bool bottom = y >= h / 2;
                px[o] = right ? (byte)220 : (byte)30;
                px[o + 1] = bottom ? (byte)210 : (byte)40;
                px[o + 2] = (!right && !bottom) ? (byte)230 : (byte)50;
            }
        }
        var src = new Rgb8Image(w, h, px);

        foreach (var sub in new[] { JpegSubsampling.Yuv444, JpegSubsampling.Yuv420 })
        {
            using var ms = new MemoryStream();
            JpegEncoder.Encode(ms, src, quality: 98, dpi: 2500, sub);
            var decoded = JpegDecoder.Decode(ms.ToArray());

            Assert.Equal(w, decoded.Image.Width);
            Assert.Equal(h, decoded.Image.Height);
            Assert.Equal(2500, decoded.Dpi);

            // Check interior pixels of all 4 quadrants.
            void Check(int x, int y, byte er, byte eg, byte eb)
            {
                int o = (y * w + x) * 3;
                Assert.InRange(Math.Abs(decoded.Image.Pixels[o] - er), 0, 20);
                Assert.InRange(Math.Abs(decoded.Image.Pixels[o + 1] - eg), 0, 20);
                Assert.InRange(Math.Abs(decoded.Image.Pixels[o + 2] - eb), 0, 20);
            }
            Check(6, 5, 30, 40, 230);
            Check(w - 6, 5, 220, 40, 50);
            Check(6, h - 5, 30, 210, 50);
            Check(w - 6, h - 5, 220, 210, 50);
        }
    }

    [Fact]
    public async Task RotateSlide_WithoutRaw_RotatesJpegAndPreviewCleanly()
    {
        using var env = new TestEnv();
        var order = env.Store.Create("NoRaw", new ScanSettings { KeepRaw = false, Dpi = 250 });
        var mag = env.Store.AddMagazine(order, "Tray 1", 2);

        env.Engine.StartMagazine(order.Id, mag.Number);
        await env.WaitIdleAsync();

        var rec = mag.Slide(1);
        Assert.Equal(SlideState.Scanned, rec.State);
        Assert.False(rec.HasRaw);

        string jpegPath = env.Store.JpegPath(order, mag, 1);
        var before = JpegDecoder.Load(jpegPath);

        int rot = await env.Engine.RotateSlideAsync(order.Id, mag.Number, 1, 90);
        Assert.Equal(90, rot);
        Assert.Equal(90, rec.Rotation);
        Assert.False(rec.AutoRotated);

        var after90 = JpegDecoder.Load(jpegPath);
        Assert.Equal(before.Image.Height, after90.Image.Width);
        Assert.Equal(before.Image.Width, after90.Image.Height);

        int rot2 = await env.Engine.RotateSlideAsync(order.Id, mag.Number, 1, 180);
        Assert.Equal(270, rot2);

        var after270 = JpegDecoder.Load(jpegPath);
        Assert.Equal(before.Image.Height, after270.Image.Width);
        Assert.Equal(before.Image.Width, after270.Image.Height);
    }

    [Fact]
    public async Task RotateBatch_AutoRotated_TracksAuditAndUndoRestoresOriginal()
    {
        using var env = new TestEnv();
        var (order, mag) = env.NewMagazine(capacity: 4, name: "Holiday 1982");

        env.Engine.StartMagazine(order.Id, mag.Number);
        await env.WaitIdleAsync();

        var batchRes = await env.Engine.RotateBatchAsync(order.Id, mag.Number,
            [new SlideRotationItem(1, 90), new SlideRotationItem(2, 180), new SlideRotationItem(3, 0)],
            autoRotated: true);

        Assert.Equal(2, batchRes.RotatedCount);
        Assert.Equal([1, 2], batchRes.Positions);
        Assert.Equal(2, mag.AutoRotatedCount);
        Assert.True(mag.Slide(1).AutoRotated);
        Assert.Equal(0, mag.Slide(1).AutoRotatedFrom);
        Assert.Equal(90, mag.Slide(1).Rotation);
        Assert.True(mag.Slide(2).AutoRotated);
        Assert.Equal(180, mag.Slide(2).Rotation);
        Assert.False(mag.Slide(3).AutoRotated);

        // Undo single slide #1
        var undo1 = await env.Engine.UndoAutoRotationAsync(order.Id, mag.Number, position: 1);
        Assert.Equal(1, undo1.RotatedCount);
        Assert.False(mag.Slide(1).AutoRotated);
        Assert.Null(mag.Slide(1).AutoRotatedFrom);
        Assert.Equal(0, mag.Slide(1).Rotation);
        Assert.True(mag.Slide(2).AutoRotated);
        Assert.Equal(1, mag.AutoRotatedCount);

        // Undo remaining magazine-wide
        var undoAll = await env.Engine.UndoAutoRotationAsync(order.Id, mag.Number);
        Assert.Equal(1, undoAll.RotatedCount);
        Assert.Equal([2], undoAll.Positions);
        Assert.False(mag.Slide(2).AutoRotated);
        Assert.Equal(0, mag.Slide(2).Rotation);
        Assert.Equal(0, mag.AutoRotatedCount);
    }

    [Fact]
    public async Task ManualRotation_ClearsAutoRotatedFlag()
    {
        using var env = new TestEnv();
        var (order, mag) = env.NewMagazine(capacity: 2, name: "ManualOverride");

        env.Engine.StartMagazine(order.Id, mag.Number);
        await env.WaitIdleAsync();

        await env.Engine.RotateSlideAsync(order.Id, mag.Number, 1, 90, autoRotated: true);
        Assert.True(mag.Slide(1).AutoRotated);

        await env.Engine.RotateSlideAsync(order.Id, mag.Number, 1, -90, autoRotated: false);
        Assert.False(mag.Slide(1).AutoRotated);
        Assert.Null(mag.Slide(1).AutoRotatedFrom);
        Assert.Equal(0, mag.Slide(1).Rotation);
    }

    [Fact]
    public async Task ContactSheetRenderer_RendersPagedLabeledJpeg()
    {
        using var env = new TestEnv();
        env.Sim.EmptyAt.Add(3);
        var (order, mag) = env.NewMagazine(capacity: 6, name: "ContactSheetTest");

        env.Engine.StartMagazine(order.Id, mag.Number);
        await env.WaitIdleAsync();

        await env.Engine.RotateSlideAsync(order.Id, mag.Number, 2, 90, autoRotated: true);

        var page1 = ContactSheetRenderer.Render(env.Store, order, mag, page: 1, perPage: 4, cellSize: 160);
        Assert.Equal(1, page1.Page);
        Assert.Equal(2, page1.TotalPages);
        Assert.Equal(1, page1.FirstPosition);
        Assert.Equal(4, page1.LastPosition);
        Assert.Equal([1, 2, 4], page1.ScannedPositions);

        var decoded1 = JpegDecoder.Decode(page1.JpegBytes);
        Assert.True(decoded1.Image.Width > 300);
        Assert.True(decoded1.Image.Height > 300);

        var page2 = ContactSheetRenderer.Render(env.Store, order, mag, page: 2, perPage: 4, cellSize: 160);
        Assert.Equal(2, page2.Page);
        Assert.Equal(5, page2.FirstPosition);
        Assert.Equal(6, page2.LastPosition);
        Assert.Equal([5, 6], page2.ScannedPositions);
    }
}
