using System.Buffers.Binary;
using SlidePilot.Core.Imaging;

namespace SlidePilot.Engine.Imaging;

/// <summary>
/// Reads back the uncompressed little-endian TIFFs written by <see cref="TiffWriter"/> (single strip, 8 or 16 bit).
/// Not a general TIFF reader.
/// </summary>
public static class TiffReader
{
    public sealed record TiffData(int Width, int Height, int Channels, int Bits, int Dpi, ushort[] Samples);

    public static TiffData Read(string path)
    {
        byte[] file = File.ReadAllBytes(path);
        if (file.Length < 8 || file[0] != (byte)'I' || file[1] != (byte)'I' || BinaryPrimitives.ReadUInt16LittleEndian(file.AsSpan(2)) != 42)
        {
            throw new InvalidDataException($"{path} ist kein TIFF dieses Programms.");
        }

        int ifd = (int)BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(4));
        int entries = BinaryPrimitives.ReadUInt16LittleEndian(file.AsSpan(ifd));
        int width = 0, height = 0, channels = 1, bits = 16, dpi = 0, compression = 1;
        long strip = 0;
        for (int i = 0; i < entries; i++)
        {
            var e = file.AsSpan(ifd + 2 + i * 12, 12);
            ushort tag = BinaryPrimitives.ReadUInt16LittleEndian(e);
            uint count = BinaryPrimitives.ReadUInt32LittleEndian(e[4..]);
            uint value = BinaryPrimitives.ReadUInt32LittleEndian(e[8..]);
            switch (tag)
            {
                case 256: width = (int)value; break;
                case 257: height = (int)value; break;
                case 258: bits = count > 2 ? BinaryPrimitives.ReadUInt16LittleEndian(file.AsSpan((int)value)) : (ushort)value; break;
                case 259: compression = (ushort)value; break;
                case 273: strip = value; break;
                case 277: channels = (ushort)value; break;
                case 282: dpi = (int)BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan((int)value)); break;
            }
        }
        if (compression != 1 || width <= 0 || height <= 0 || strip <= 0 || bits is not (8 or 16))
        {
            throw new InvalidDataException($"{path}: nicht unterstütztes TIFF-Format.");
        }

        int count2 = checked(width * height * channels);
        int bytesPerSample = bits / 8;
        if (strip + (long)count2 * bytesPerSample > file.Length) throw new InvalidDataException($"{path}: Datei ist abgeschnitten.");

        ushort[] samples = new ushort[count2];
        var data = file.AsSpan((int)strip);
        if (bytesPerSample == 2)
        {
            for (int i = 0; i < count2; i++) samples[i] = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(i * 2, 2));
        }
        else
        {
            for (int i = 0; i < count2; i++) samples[i] = data[i];
        }
        return new TiffData(width, height, channels, bits, dpi, samples);
    }

    /// <summary>Loads a raw scan (RGB plus optional IR file) back into the in-memory form the developer works on.</summary>
    public static ScannedSlideImage ReadSlide(string rgbPath, string? infraredPath, int slideIndex)
    {
        var rgb = Read(rgbPath);
        if (rgb.Channels != 3) throw new InvalidDataException($"{rgbPath}: RGB-Datei erwartet.");
        TiffData? ir = infraredPath is not null && File.Exists(infraredPath) ? Read(infraredPath) : null;
        if (ir is not null && (ir.Channels != 1 || ir.Width != rgb.Width || ir.Height != rgb.Height)) ir = null;

        var image = new ScannedSlideImage(rgb.Width, rgb.Height, rgb.Bits, (ushort)Math.Clamp(rgb.Dpi, 0, ushort.MaxValue), slideIndex, ir is not null);
        Array.Copy(rgb.Samples, image.RgbSamples, rgb.Samples.Length);
        if (ir is not null) Array.Copy(ir.Samples, image.InfraredSamples!, ir.Samples.Length);
        return image;
    }
}
