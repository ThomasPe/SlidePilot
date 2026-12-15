using SlidePilot.Core.Imaging;
using SlidePilot.Engine;
using SlidePilot.Engine.Imaging;
using Xunit;

namespace SlidePilot.Tests;

public class ImagingTests
{
    private static ScannedSlideImage Flat(int w, int h, ushort value, bool ir = true)
    {
        var img = new ScannedSlideImage(w, h, 16, 2500, 1, ir);
        Array.Fill(img.RgbSamples, value);
        if (ir) Array.Fill(img.InfraredSamples!, (ushort)50000);
        return img;
    }

    /// <summary>Reads width and height from the SOF0 segment.</summary>
    public static (int Width, int Height) ReadJpegSize(string path)
    {
        byte[] f = File.ReadAllBytes(path);
        for (int i = 2; i + 9 < f.Length;)
        {
            if (f[i] != 0xFF) throw new InvalidDataException("Marker erwartet.");
            int len = (f[i + 2] << 8) | f[i + 3];
            if (f[i + 1] == 0xC0) return ((f[i + 7] << 8) | f[i + 8], (f[i + 5] << 8) | f[i + 6]);
            i += 2 + len;
        }
        throw new InvalidDataException("Kein SOF0 gefunden.");
    }

    [Fact]
    public void Jpeg_HasValidStructureAndDpi()
    {
        var px = new byte[37 * 21 * 3];
        new Random(1).NextBytes(px);
        using var ms = new MemoryStream();
        JpegEncoder.Encode(ms, new Rgb8Image(37, 21, px), 90, 2500);
        byte[] f = ms.ToArray();

        Assert.Equal(0xFF, f[0]);
        Assert.Equal(0xD8, f[1]);
        Assert.Equal(0xFF, f[^2]);
        Assert.Equal(0xD9, f[^1]);
        Assert.Equal((byte)'J', f[6]);
        Assert.Equal(1, f[13]); // density unit: dpi
        Assert.Equal(2500, (f[14] << 8) | f[15]);

        string path = Path.Combine(Path.GetTempPath(), $"slidepilot-{Guid.NewGuid():N}.jpg");
        try
        {
            File.WriteAllBytes(path, f);
            Assert.Equal((37, 21), ReadJpegSize(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Jpeg_Quality100_ExtremeContrast_EncodesValidBaselineJpeg()
    {
        // High-contrast 8x8 checkerboard stresses DCT AC amplitudes at quality=100 (quant=1).
        const int w = 32, h = 32;
        byte[] px = new byte[w * h * 3];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                byte v = ((x + y) & 1) == 0 ? (byte)255 : (byte)0;
                int o = (y * w + x) * 3;
                px[o] = v; px[o + 1] = (byte)(255 - v); px[o + 2] = v;
            }

        using var ms = new MemoryStream();
        JpegEncoder.Encode(ms, new Rgb8Image(w, h, px), 100, 5000);
        byte[] f = ms.ToArray();
        Assert.Equal(0xFF, f[0]);
        Assert.Equal(0xD8, f[1]);
        Assert.Equal(0xFF, f[^2]);
        Assert.Equal(0xD9, f[^1]);
    }

    [Fact]
    public void Jpeg_Yuv420_Writes420Header_AndIsSmallerThan444()
    {
        // Odd non-multiple-of-16 dimensions exercise edge clamping on all 4 Y blocks and Cb/Cr averages.
        const int w = 67, h = 45;
        byte[] px = new byte[w * h * 3];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int o = (y * w + x) * 3;
                px[o] = (byte)(x * 3);
                px[o + 1] = (byte)(y * 5);
                px[o + 2] = (byte)((x + y) * 2);
            }
        var img = new Rgb8Image(w, h, px);

        using var ms444 = new MemoryStream();
        using var ms420 = new MemoryStream();
        JpegEncoder.Encode(ms444, img, 99, 5000, JpegSubsampling.Yuv444);
        JpegEncoder.Encode(ms420, img, 99, 5000, JpegSubsampling.Yuv420);
        byte[] f444 = ms444.ToArray();
        byte[] f420 = ms420.ToArray();

        Assert.Equal(0xFF, f420[0]);
        Assert.Equal(0xD8, f420[1]);
        Assert.Equal(0xFF, f420[^2]);
        Assert.Equal(0xD9, f420[^1]);
        Assert.True(f420.Length < f444.Length, $"4:2:0 ({f420.Length} B) sollte kleiner als 4:4:4 ({f444.Length} B) sein.");

        // Locate SOF0 and verify Y=2x2 (0x22), Cb=1x1 (0x11), Cr=1x1 (0x11).
        int sof = -1;
        for (int i = 2; i + 18 < f420.Length;)
        {
            int len = (f420[i + 2] << 8) | f420[i + 3];
            if (f420[i + 1] == 0xC0) { sof = i; break; }
            i += 2 + len;
        }
        Assert.True(sof > 0);
        Assert.Equal(h, (f420[sof + 5] << 8) | f420[sof + 6]);
        Assert.Equal(w, (f420[sof + 7] << 8) | f420[sof + 8]);
        Assert.Equal(0x22, f420[sof + 11]); // Y: 2x2
        Assert.Equal(0x11, f420[sof + 14]); // Cb: 1x1
        Assert.Equal(0x11, f420[sof + 17]); // Cr: 1x1
    }

    [Fact]
    public void Jpeg_HuffmanTable_CoversEverySymbolTheEncoderEmits()
    {
        // DC categories 0..11, AC (run 0..15, size 1..10) plus EOB and ZRL.
        var (_, acSize) = JpegEncoder.BuildHuffman(
            [0, 2, 1, 3, 3, 2, 4, 3, 5, 5, 4, 4, 0, 0, 1, 0x7d], AcValsForTest());
        Assert.True(acSize[0x00] > 0);
        Assert.True(acSize[0xF0] > 0);
        for (int run = 0; run < 16; run++)
            for (int size = 1; size <= 10; size++)
                Assert.True(acSize[(run << 4) | size] > 0, $"AC-Symbol {run:X}{size:X} fehlt");
    }

    private static byte[] AcValsForTest()
    {
        var field = typeof(JpegEncoder).GetField("AcVals", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var vals = (byte[])field.GetValue(null)!;
        Assert.Equal(162, vals.Length);
        Assert.Equal(162, vals.Distinct().Count());
        return vals;
    }

    [Fact]
    public void Tiff_WrittenByCore_ReadsBackIdentically()
    {
        var img = new ScannedSlideImage(31, 17, 16, 2500, 4, hasInfrared: true);
        var rnd = new Random(7);
        for (int i = 0; i < img.RgbSamples.Length; i++) img.RgbSamples[i] = (ushort)rnd.Next(65536);
        for (int i = 0; i < img.InfraredSamples!.Length; i++) img.InfraredSamples[i] = (ushort)rnd.Next(65536);
        string rgb = Path.Combine(Path.GetTempPath(), $"slidepilot-{Guid.NewGuid():N}.tif");
        string ir = rgb.Replace(".tif", "_ir.tif");
        try
        {
            TiffWriter.SaveRgbTiff(rgb, img);
            TiffWriter.SaveInfraredTiff(ir, img);
            var back = TiffReader.ReadSlide(rgb, ir, 4);
            Assert.Equal(31, back.Width);
            Assert.Equal(17, back.Height);
            Assert.Equal((ushort)2500, back.Dpi);
            Assert.True(img.RgbSamples.SequenceEqual(back.RgbSamples));
            Assert.True(img.InfraredSamples.SequenceEqual(back.InfraredSamples!));
        }
        finally
        {
            File.Delete(rgb);
            File.Delete(ir);
        }
    }

    [Fact]
    public void DustRemoval_RepairsSpeckMarkedInInfrared_AndLeavesTheRestAlone()
    {
        const int w = 96, h = 64;
        var img = Flat(w, h, 30000);
        for (int y = 30; y < 33; y++)
        {
            for (int x = 40; x < 43; x++)
            {
                int i = y * w + x;
                img.InfraredSamples![i] = 8000;
                img.RgbSamples[i * 3] = img.RgbSamples[i * 3 + 1] = img.RgbSamples[i * 3 + 2] = 500;
            }
        }
        // A dark picture detail that is NOT dust: IR stays bright there.
        img.RgbSamples[(10 * w + 10) * 3] = 500;

        int repaired = DustRemoval.Apply(img.RgbSamples, img.InfraredSamples!, w, h, DustLevel.Normal, new DevelopOptions());

        Assert.True(repaired >= 9);
        Assert.Equal((ushort)30000, img.RgbSamples[(31 * w + 41) * 3]);
        Assert.Equal((ushort)500, img.RgbSamples[(10 * w + 10) * 3]);
    }

    [Fact]
    public void DustRemoval_GivesUpWhenInfraredIsUnusable()
    {
        const int w = 64, h = 64;
        var img = Flat(w, h, 30000);
        // Half the frame "dark" in IR, as with film that blocks infrared.
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x += 2)
                img.InfraredSamples![y * w + x] = 5000;
        Assert.Equal(-1, DustRemoval.Apply(img.RgbSamples, img.InfraredSamples!, w, h, DustLevel.Normal, new DevelopOptions()));
    }

    [Fact]
    public void Analyzer_DetectsEmptySlot_ButNotABrightPicture()
    {
        var o = new DevelopOptions();
        Assert.True(SlideAnalyzer.Analyze(Flat(200, 120, 62000), o).IsEmpty);

        var snow = Flat(200, 120, 60000);
        for (int i = 0; i < snow.RgbSamples.Length; i += 9) snow.RgbSamples[i] = 20000;
        Assert.False(SlideAnalyzer.Analyze(snow, o).IsEmpty);

        Assert.True(SlideAnalyzer.Analyze(Flat(200, 120, 800), o).IsDark);
    }

    [Fact]
    public void Develop_AutoExposureUsesFullRange_AndRotationSwapsSides()
    {
        var img = new ScannedSlideImage(80, 40, 16, 2500, 1, false);
        for (int i = 0; i < img.RgbSamples.Length; i++) img.RgbSamples[i] = (ushort)(1000 + i % 3000 * 5);
        var off = Developer.Develop(img, new ScanSettings { AutoExposure = false, Dust = DustLevel.Off }, 0, new DevelopOptions());
        var on = Developer.Develop(img, new ScanSettings { AutoExposure = true, Dust = DustLevel.Off }, 90, new DevelopOptions());

        Assert.True(off.Image.Pixels.Max() < 160);
        Assert.True(on.Image.Pixels.Max() >= 250);
        Assert.Equal(40, on.Image.Width);
        Assert.Equal(80, on.Image.Height);
    }

    [Fact]
    public void Downscale_And_Crop_KeepProportions()
    {
        var px = new byte[400 * 200 * 3];
        Array.Fill(px, (byte)120);
        for (int y = 0; y < 200; y++)
            for (int x = 0; x < 12; x++)
                px[(y * 400 + x) * 3] = px[(y * 400 + x) * 3 + 1] = px[(y * 400 + x) * 3 + 2] = 0;
        var img = new Rgb8Image(400, 200, px);

        var cropped = ImageOps.CropDarkBorders(img);
        Assert.Equal(388, cropped.Width);
        Assert.Equal(200, cropped.Height);

        var small = ImageOps.Downscale(img, 100);
        Assert.Equal(100, small.Width);
        Assert.Equal(50, small.Height);
    }

    [Fact]
    public void InfraredAutoCrop_FindsDarkPortraitSlideInsideSquareMount()
    {
        // Simulate a 300x300 square-mount scan containing a dark portrait slide at x=[60..239], y=[10..289].
        const int w = 300, h = 300;
        var img = new ScannedSlideImage(w, h, 16, 1000, 1, hasInfrared: true);
        Array.Fill(img.RgbSamples, (ushort)500);       // dark night photo + dark mount
        Array.Fill(img.InfraredSamples!, (ushort)400); // opaque plastic mount
        for (int y = 10; y < 290; y++)
        {
            for (int x = 60; x < 240; x++)
            {
                img.InfraredSamples![y * w + x] = 42000; // clear film in IR
                int o = (y * w + x) * 3;
                img.RgbSamples[o] = 1200;
                img.RgbSamples[o + 1] = 1500;
                img.RgbSamples[o + 2] = 1800;
            }
        }

        var dev = Developer.Develop(img, new ScanSettings { AutoCrop = true, Dust = DustLevel.Off }, 0, new DevelopOptions());
        Assert.InRange(dev.Image.Width, 170, 180);
        Assert.InRange(dev.Image.Height, 270, 280);
    }

    [Fact]
    public void Develop_It8CalibrationAndSrgb_NeutralizesShadowCast_AndPreservesHazyBlackFloor()
    {
        // 1. Dark slide with DigitDia 6000's measured shadow excess (R~928, G~688, B~768) + bright highlight
        var dark = new ScannedSlideImage(80, 80, 16, 2500, 1, hasInfrared: false);
        for (int i = 0; i < dark.RgbSamples.Length; i += 3)
        {
            dark.RgbSamples[i] = 928;
            dark.RgbSamples[i + 1] = 688;
            dark.RgbSamples[i + 2] = 768;
        }
        for (int y = 10; y < 20; y++)
            for (int x = 10; x < 20; x++)
            {
                int o = (y * 80 + x) * 3;
                dark.RgbSamples[o] = 31000;
                dark.RgbSamples[o + 1] = 30000;
                dark.RgbSamples[o + 2] = 29500;
            }

        var devDark = Developer.Develop(dark, new ScanSettings { AutoExposure = true, AutoContrast = false, AutoCrop = false, Dust = DustLevel.Off }, 0, new DevelopOptions());
        int bg = (40 * 80 + 40) * 3;
        byte r = devDark.Image.Pixels[bg], g = devDark.Image.Pixels[bg + 1], b = devDark.Image.Pixels[bg + 2];
        Assert.InRange(r, 5, 35);
        Assert.True(Math.Abs(r - g) <= 4 && Math.Abs(b - g) <= 4, $"Expected neutral shadow, got ({r},{g},{b})");

        // 2. Hazy high-key slide (darkest pixels at 8000): AutoExposure only removes physical Dmax floor, AutoContrast stretches fully.
        var hazy = new ScannedSlideImage(80, 80, 16, 2500, 1, hasInfrared: false);
        for (int i = 0; i < hazy.RgbSamples.Length; i += 3)
        {
            hazy.RgbSamples[i] = 8400;
            hazy.RgbSamples[i + 1] = 8000;
            hazy.RgbSamples[i + 2] = 8000;
        }
        for (int y = 10; y < 20; y++)
            for (int x = 10; x < 20; x++)
            {
                int o = (y * 80 + x) * 3;
                hazy.RgbSamples[o] = hazy.RgbSamples[o + 1] = hazy.RgbSamples[o + 2] = 32000;
            }

        var expOnly = Developer.Develop(hazy, new ScanSettings { AutoExposure = true, AutoContrast = false, AutoCrop = false, Dust = DustLevel.Off }, 0, new DevelopOptions());
        var withContrast = Developer.Develop(hazy, new ScanSettings { AutoExposure = true, AutoContrast = true, AutoCrop = false, Dust = DustLevel.Off }, 0, new DevelopOptions());
        Assert.True(expOnly.Image.Pixels[bg + 1] > 100, "AutoExposure should preserve natural haze above film Dmax.");
        Assert.True(withContrast.Image.Pixels[bg + 1] < 45, "AutoContrast should stretch hazy shadows down near black.");
    }
}
