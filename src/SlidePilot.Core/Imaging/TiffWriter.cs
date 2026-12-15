using System.Buffers.Binary;

namespace SlidePilot.Core.Imaging;

/// <summary>
/// Dependency-free, lossless uncompressed Baseline TIFF 6.0 writer supporting
/// true 48-bit RGB (16-bit/channel), 24-bit RGB (8-bit/channel), and 16-bit/8-bit Grayscale (IR channel).
/// </summary>
public static class TiffWriter
{
    public static void SaveRgbTiff(string path, ScannedSlideImage image)
    {
        using var fs = File.Create(path);
        WriteTiff(fs, image.Width, image.Height, channels: 3, image.BitsPerChannel, image.Dpi, image.RgbSamples);
    }

    public static void SaveInfraredTiff(string path, ScannedSlideImage image)
    {
        if (image.InfraredSamples is null)
        {
            throw new InvalidOperationException("Scanned image does not contain an Infrared channel.");
        }
        using var fs = File.Create(path);
        WriteTiff(fs, image.Width, image.Height, channels: 1, image.BitsPerChannel, image.Dpi, image.InfraredSamples);
    }

    private static void WriteTiff(
        Stream stream,
        int width,
        int height,
        int channels,
        int bitsPerChannel,
        ushort dpi,
        ReadOnlySpan<ushort> samples)
    {
        int bytesPerSample = bitsPerChannel == 16 ? 2 : 1;
        uint pixelDataBytes = (uint)(width * height * channels * bytesPerSample);

        // Layout:
        //   0..7:   TIFF header ("II", 42, ifdOffset=8)
        //   8..N:   IFD (count + entries * 12 + nextIfd=0)
        //   N..M:   Extra tag values (BitsPerSample[3], XResolution rational, YResolution rational)
        //   M..EOF: Raw uncompressed strip pixel bytes
        int entryCount = 12;
        uint ifdOffset = 8;
        uint extraOffset = ifdOffset + 2 + (uint)(entryCount * 12) + 4;

        uint bitsPerSampleOffset = extraOffset; // 6 bytes if 3 channels
        uint xResOffset = channels == 3 ? extraOffset + 6 : extraOffset;
        uint yResOffset = xResOffset + 8;
        uint stripOffset = yResOffset + 8;

        using var bw = new BinaryWriter(stream, System.Text.Encoding.ASCII, leaveOpen: true);

        // Header
        bw.Write((byte)'I');
        bw.Write((byte)'I');
        bw.Write((ushort)42);
        bw.Write(ifdOffset);

        // IFD entries (must be sorted by tag ID ascending per TIFF 6.0 spec)
        bw.Write((ushort)entryCount);
        WriteIfdEntry(bw, 256, 4, 1, (uint)width);                                     // ImageWidth
        WriteIfdEntry(bw, 257, 4, 1, (uint)height);                                    // ImageLength
        if (channels == 3)
            WriteIfdEntry(bw, 258, 3, 3, bitsPerSampleOffset);                         // BitsPerSample (3x SHORT)
        else
            WriteIfdEntry(bw, 258, 3, 1, (uint)bitsPerChannel);                        // BitsPerSample (1x SHORT)
        WriteIfdEntry(bw, 259, 3, 1, 1);                                               // Compression = None
        WriteIfdEntry(bw, 262, 3, 1, channels == 3 ? 2u : 1u);                         // Photometric: 2=RGB, 1=MinIsBlack
        WriteIfdEntry(bw, 273, 4, 1, stripOffset);                                     // StripOffsets
        WriteIfdEntry(bw, 277, 3, 1, (uint)channels);                                  // SamplesPerPixel
        WriteIfdEntry(bw, 278, 4, 1, (uint)height);                                    // RowsPerStrip
        WriteIfdEntry(bw, 279, 4, 1, pixelDataBytes);                                  // StripByteCounts
        WriteIfdEntry(bw, 282, 5, 1, xResOffset);                                      // XResolution
        WriteIfdEntry(bw, 283, 5, 1, yResOffset);                                      // YResolution
        WriteIfdEntry(bw, 296, 3, 1, 2);                                               // ResolutionUnit = Inch
        bw.Write(0u); // Next IFD = 0

        // Extra values
        if (channels == 3)
        {
            bw.Write((ushort)bitsPerChannel);
            bw.Write((ushort)bitsPerChannel);
            bw.Write((ushort)bitsPerChannel);
        }
        bw.Write((uint)dpi); bw.Write(1u); // XResolution = dpi/1
        bw.Write((uint)dpi); bw.Write(1u); // YResolution = dpi/1

        // Pixel data
        if (bytesPerSample == 2)
        {
            byte[] rowBuf = new byte[width * channels * 2];
            for (int y = 0; y < height; y++)
            {
                int srcOff = y * width * channels;
                for (int i = 0; i < width * channels; i++)
                {
                    BinaryPrimitives.WriteUInt16LittleEndian(rowBuf.AsSpan(i * 2, 2), samples[srcOff + i]);
                }
                bw.Write(rowBuf);
            }
        }
        else
        {
            byte[] rowBuf = new byte[width * channels];
            for (int y = 0; y < height; y++)
            {
                int srcOff = y * width * channels;
                for (int i = 0; i < width * channels; i++)
                {
                    rowBuf[i] = (byte)Math.Min((int)samples[srcOff + i], 255);
                }
                bw.Write(rowBuf);
            }
        }
    }

    private static void WriteIfdEntry(BinaryWriter bw, ushort tag, ushort type, uint count, uint valueOrOffset)
    {
        bw.Write(tag);
        bw.Write(type);
        bw.Write(count);
        bw.Write(valueOrOffset);
    }
}
