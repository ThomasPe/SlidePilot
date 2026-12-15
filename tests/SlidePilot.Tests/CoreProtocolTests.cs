using System.Buffers.Binary;
using System.Runtime.InteropServices;
using SlidePilot.Core.Imaging;
using SlidePilot.Core.Models;
using SlidePilot.Core.Protocol;
using SlidePilot.Core.Transport;
using Xunit;

namespace SlidePilot.Core.Tests;

public class ProtocolAndImagingTests
{
    [Fact]
    public void UsbscanIoBlock_MatchesNativeX64OrX86Size()
    {
        int expected = Environment.Is64BitProcess ? 24 : 16;
        int actual = Marshal.SizeOf<SlidePilot.Core.Transport.UsbscanNative.IO_BLOCK>();
        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task MockDigitDia6000_ConnectInquirySlideNavAndRgbiScan_EndToEnd()
    {
        using var transport = new MockDigitDiaTransport(pieModelId: 0x003A, maxOpticalDpi: 5000);
        using var scanner = PieScannerDevice.InitializeFromTransport(transport, skipDelays: true);

        Assert.Equal("Reflecta DigitDia 6000", scanner.Profile.DisplayName);
        Assert.Equal("PIE", scanner.Inquiry.Signature);
        Assert.Equal(0x003A, scanner.Inquiry.PieModelId);
        Assert.Equal(5000, scanner.Inquiry.MaxOpticalDpi);
        Assert.True(scanner.IsUsb2HighSpeed);

        // Slide navigation (0xD1 + 0xDD)
        var s1 = await scanner.GetStatusAsync();
        Assert.Equal(1, s1.CurrentSlideIndex);
        Assert.True(s1.IsSlideFeederReady);

        var s2 = await scanner.NextSlideAsync();
        Assert.Equal(2, s2.CurrentSlideIndex);

        var s12 = await scanner.GoToSlideAsync(12);
        Assert.Equal(12, s12.CurrentSlideIndex);

        var sReset = await scanner.ReloadMagazineAsync();
        Assert.Equal(1, sReset.CurrentSlideIndex);

        // Full 16-bit RGB + IR scan exercising 0xFFF0 bulk chunking & CCD ring buffer alignment
        var req = new ScanRequest(
            Dpi: 500,
            BitDepth: ScanBitDepth.Bits16,
            ColorMode: ScanColorMode.RgbInfrared,
            Quality: ScanQuality.Normal,
            AreaInches: ScanRectInches.Full35mmSlide,
            FocusPosition: 140);

        var img = await scanner.ScanSlideAsync(req);

        Assert.True(img.Width >= 64);
        Assert.True(img.Height >= 48);
        Assert.Equal(16, img.BitsPerChannel);
        Assert.True(img.HasInfrared);
        Assert.True(transport.ObservedMaxBulkChunk <= GenesysScsiBridge.MaxBulkChunkBytes);
        Assert.Contains((byte)0x12, transport.ObservedOpcodes); // INQUIRY
        Assert.Contains((byte)0x15, transport.ObservedOpcodes); // MODE SELECT
        Assert.Contains((byte)0x1B, transport.ObservedOpcodes); // SCAN
        Assert.Contains((byte)0x0F, transport.ObservedOpcodes); // GET_PARAM
        Assert.Contains((byte)0x08, transport.ObservedOpcodes); // READ

        // Verify TIFF writing for both 48-bit RGB and 16-bit IR
        string rgbPath = Path.Combine(Path.GetTempPath(), $"slidepilot_test_{Guid.NewGuid():N}.tif");
        string irPath = Path.Combine(Path.GetTempPath(), $"slidepilot_test_{Guid.NewGuid():N}_ir.tif");
        try
        {
            TiffWriter.SaveRgbTiff(rgbPath, img);
            TiffWriter.SaveInfraredTiff(irPath, img);

            byte[] rgbBytes = File.ReadAllBytes(rgbPath);
            Assert.Equal((byte)'I', rgbBytes[0]);
            Assert.Equal((byte)'I', rgbBytes[1]);
            Assert.Equal(42, BinaryPrimitives.ReadUInt16LittleEndian(rgbBytes.AsSpan(2, 2)));
            Assert.True(rgbBytes.Length > img.Width * img.Height * 6);

            byte[] irBytes = File.ReadAllBytes(irPath);
            Assert.True(irBytes.Length > img.Width * img.Height * 2);
        }
        finally
        {
            if (File.Exists(rgbPath)) File.Delete(rgbPath);
            if (File.Exists(irPath)) File.Delete(irPath);
        }
    }

    [Fact]
    public void ModelRegistry_DigitDia5000_HasInvertedStepDirectionAnd3600Dpi()
    {
        using var transport = new MockDigitDiaTransport(pieModelId: 0x002F, maxOpticalDpi: 3600);
        using var scanner = PieScannerDevice.InitializeFromTransport(transport, skipDelays: true);

        Assert.Equal("Reflecta DigitDia 5000", scanner.Profile.DisplayName);
        Assert.True(scanner.Profile.InvertStepDirection);
        Assert.Contains((ushort)3600, scanner.Profile.SupportedDpis);
    }

    [Fact]
    public void FirmwareCalibrationInfo_BuildDcPayload_WritesInsertStateAndDoubleSample()
    {
        var cal = new FirmwareCalibrationInfo
        {
            IntegrationTime = [4100, 4100, 4100, 4100],
            Gain = [44, 25, 33, 36],
            AdcOffset = [47, 52, 51, 52],
            Light = 0x05
        };
        byte[] payload = cal.BuildDcPayload(multiExposure: false, insertState: 3, doubleSample: 1);
        Assert.Equal(29, payload.Length);
        Assert.Equal((byte)0x05, payload[0x0F]);
        Assert.Equal((byte)3, payload[0x10]);
        Assert.Equal((byte)1, payload[0x11]);
    }

    [Fact]
    public void ShadingCorrector_AppliesQ412FixedPointGainAndClamps()
    {
        // Gain = 8192 (2.0x in Q4.12)
        ushort[][] gains = [[8192, 4096], [4096, 4096], [4096, 4096]];
        var corrector = new ShadingCorrector(gains);

        ushort[] line = [40000, 12345];
        corrector.ApplyInPlace(0, line, 65535);

        Assert.Equal((ushort)65535, line[0]); // 40000 * 2 -> clamped to 65535
        Assert.Equal((ushort)12345, line[1]); // 12345 * 1.0 -> unchanged
    }

    [Fact]
    public void CcdLineRealigner_AlignsPhysicalOffsetsCorrectly()
    {
        // 4 pixels wide, 16-bit, RGBI, offset1=2, offset2=1 (R=0, G=+2, B=+3, IR=+3)
        var realigner = new CcdLineRealigner(widthPx: 4, bitsPerChannel: 16, hasInfrared: true, filterOffset1: 2, filterOffset2: 1);
        var emitted = new List<(int Y, ushort R, ushort G, ushort B, ushort IR)>();

        ushort[] tags = [0x5252, 0x4747, 0x4242, 0x4949];
        int[] offsets = [0, 2, 3, 3];
        byte[] raw = new byte[2 + 8];

        for (int physY = 0; physY < 6; physY++)
        {
            for (int c = 0; c < 4; c++)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(0, 2), tags[c]);
                ushort marker = (ushort)Math.Max(0, (physY - offsets[c]) * 100 + c + 1);
                for (int x = 0; x < 4; x++)
                    BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(2 + x * 2, 2), marker);

                realigner.PushRawTaggedLine(raw, (y, r, g, b, ir) => emitted.Add((y, r[0], g[0], b[0], ir[0])));
            }
        }

        Assert.Equal(3, emitted.Count);
        Assert.Equal((0, (ushort)1, (ushort)2, (ushort)3, (ushort)4), emitted[0]);
        Assert.Equal((1, (ushort)101, (ushort)102, (ushort)103, (ushort)104), emitted[1]);
        Assert.Equal((2, (ushort)201, (ushort)202, (ushort)203, (ushort)204), emitted[2]);
    }

    [Fact]
    public void CcdLineRealigner_DoesNotWrapWhenChannelStreamsFarAhead()
    {
        // Simulates DigitDia 6000 at 2500/5000 DPI: firmware-aligned (offset=0), but RR arrives 20 lines ahead of BB.
        var realigner = new CcdLineRealigner(widthPx: 2, bitsPerChannel: 16, hasInfrared: true, filterOffset1: 0, filterOffset2: 0);
        var emitted = new List<(int Y, ushort R, ushort G, ushort B, ushort IR)>();
        byte[] raw = new byte[2 + 4];

        void Push(ushort tag, ushort marker)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(0, 2), tag);
            BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(2, 2), marker);
            BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(4, 2), marker);
            realigner.PushRawTaggedLine(raw, (y, r, g, b, ir) => emitted.Add((y, r[0], g[0], b[0], ir[0])));
        }

        // Send 20 R lines and 10 G lines before any B/IR arrives
        for (int i = 0; i < 20; i++) Push(0x5252, (ushort)(1000 + i));
        for (int i = 0; i < 10; i++) Push(0x4747, (ushort)(2000 + i));
        Assert.Empty(emitted);
        Assert.Equal(20, realigner.MaxBufferedLead);

        for (int i = 0; i < 10; i++)
        {
            Push(0x4242, (ushort)(3000 + i));
            Push(0x4949, (ushort)(4000 + i));
        }

        Assert.Equal(10, emitted.Count);
        for (int i = 0; i < 10; i++)
        {
            Assert.Equal((i, (ushort)(1000 + i), (ushort)(2000 + i), (ushort)(3000 + i), (ushort)(4000 + i)), emitted[i]);
        }
    }

    [Fact]
    public async Task BatchScanMagazine_CalibrateOncePerBatch_ScansAllSlidesAndWritesRgbPlusIrTiffs()
    {
        using var transport = new MockDigitDiaTransport(pieModelId: 0x003A, maxOpticalDpi: 5000, magazineCapacity: 5);
        using var scanner = PieScannerDevice.InitializeFromTransport(transport, skipDelays: true);

        string outDir = Path.Combine(Path.GetTempPath(), $"slidepilot_batch_{Guid.NewGuid():N}");
        try
        {
            var slideReq = new ScanRequest(
                Dpi: 250,
                BitDepth: ScanBitDepth.Bits16,
                ColorMode: ScanColorMode.RgbInfrared,
                Quality: ScanQuality.Normal,
                AreaInches: ScanRectInches.Full35mmSlide,
                Calibration: CalibrationMode.CalibrateOncePerBatch);

            var batchReq = new BatchScanRequest(
                StartSlide: 1,
                EndSlide: 3,
                OutputDirectory: outDir,
                FilePrefix: "TestMag",
                SlideSettings: slideReq);

            var summary = await scanner.BatchScanMagazineAsync(batchReq);

            Assert.Equal(3, summary.SlidesSaved);
            Assert.Equal(0, summary.SlidesFailed);
            Assert.True(scanner.HasCachedShadingCalibration);
            Assert.Equal(6, summary.SavedFiles.Count); // 3 RGB + 3 IR TIFFs
            Assert.True(File.Exists(Path.Combine(outDir, "TestMag_001.tif")));
            Assert.True(File.Exists(Path.Combine(outDir, "TestMag_001_ir.tif")));
            Assert.True(File.Exists(Path.Combine(outDir, "TestMag_003.tif")));
            Assert.True(File.Exists(Path.Combine(outDir, "TestMag_003_ir.tif")));
        }
        finally
        {
            if (Directory.Exists(outDir)) Directory.Delete(outDir, recursive: true);
        }
    }

    [Fact]
    public void ScannedSlideImage_WriteRowRotated270_MapsAllFourCornersCorrectly()
    {
        // Source 4x3 (W=4, H=3) rotated 270° CW (90° CCW) -> output 3x4 (outW=3, outH=4).
        // Right edge (x=3) becomes Top (dstY=0); Top edge (y=0) becomes Left (dstX=0).
        const int srcW = 4, srcH = 3;
        var img = new ScannedSlideImage(width: srcH, height: srcW, bitsPerChannel: 16, dpi: 2500, slideIndex: 1, hasInfrared: true);

        ushort[] r = new ushort[srcW], g = new ushort[srcW], b = new ushort[srcW], ir = new ushort[srcW];
        for (int y = 0; y < srcH; y++)
        {
            for (int x = 0; x < srcW; x++)
            {
                ushort tag = (ushort)(y * 100 + x + 1);
                r[x] = tag; g[x] = (ushort)(tag + 1000); b[x] = (ushort)(tag + 2000); ir[x] = (ushort)(tag + 3000);
            }
            img.WriteRowRotated(y, srcW, srcH, 270, r, g, b, ir);
        }

        ushort PixelR(int dx, int dy) => img.RgbSamples[(dy * img.Width + dx) * 3];
        ushort PixelIr(int dx, int dy) => img.InfraredSamples![dy * img.Width + dx];

        // src (x=3, y=0) -> dst (0, 0), tag=4
        Assert.Equal((ushort)4, PixelR(0, 0));
        Assert.Equal((ushort)3004, PixelIr(0, 0));
        // src (x=3, y=2) -> dst (2, 0), tag=204
        Assert.Equal((ushort)204, PixelR(2, 0));
        // src (x=0, y=0) -> dst (0, 3), tag=1
        Assert.Equal((ushort)1, PixelR(0, 3));
        // src (x=0, y=2) -> dst (2, 3), tag=201
        Assert.Equal((ushort)201, PixelR(2, 3));
    }
}
