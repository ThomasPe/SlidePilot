namespace SlidePilot.Engine.Imaging;

/// <summary>
/// Dependency-free baseline JPEG writer (JFIF, 8 bit, YCbCr 4:4:4 or 4:2:0, standard Huffman tables).
/// Kept deliberately plain: correctness and no package dependency matter more here than the last few percent of file size.
/// </summary>
public static class JpegEncoder
{
    private static readonly byte[] ZigZag =
    [
        0, 1, 8, 16, 9, 2, 3, 10, 17, 24, 32, 25, 18, 11, 4, 5, 12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13, 6, 7, 14, 21, 28,
        35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51, 58, 59, 52, 45, 38, 31, 39, 46, 53, 60, 61, 54, 47, 55, 62, 63
    ];

    private static readonly byte[] LumaQuant =
    [
        16, 11, 10, 16, 24, 40, 51, 61, 12, 12, 14, 19, 26, 58, 60, 55, 14, 13, 16, 24, 40, 57, 69, 56, 14, 17, 22, 29, 51, 87, 80, 62,
        18, 22, 37, 56, 68, 109, 103, 77, 24, 35, 55, 64, 81, 104, 113, 92, 49, 64, 78, 87, 103, 121, 120, 101, 72, 92, 95, 98, 112, 100, 103, 99
    ];

    private static readonly byte[] ChromaQuant =
    [
        17, 18, 24, 47, 99, 99, 99, 99, 18, 21, 26, 66, 99, 99, 99, 99, 24, 26, 56, 99, 99, 99, 99, 99, 47, 66, 99, 99, 99, 99, 99, 99,
        99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99
    ];

    // Standard luminance Huffman tables (ITU T.81 Annex K.3). Used for all three components: valid, and one table less to get wrong.
    private static readonly byte[] DcBits = [0, 1, 5, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0, 0, 0];
    private static readonly byte[] DcVals = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11];
    private static readonly byte[] AcBits = [0, 2, 1, 3, 3, 2, 4, 3, 5, 5, 4, 4, 0, 0, 1, 0x7d];
    private static readonly byte[] AcVals =
    [
        0x01, 0x02, 0x03, 0x00, 0x04, 0x11, 0x05, 0x12, 0x21, 0x31, 0x41, 0x06, 0x13, 0x51, 0x61, 0x07,
        0x22, 0x71, 0x14, 0x32, 0x81, 0x91, 0xa1, 0x08, 0x23, 0x42, 0xb1, 0xc1, 0x15, 0x52, 0xd1, 0xf0,
        0x24, 0x33, 0x62, 0x72, 0x82, 0x09, 0x0a, 0x16, 0x17, 0x18, 0x19, 0x1a, 0x25, 0x26, 0x27, 0x28,
        0x29, 0x2a, 0x34, 0x35, 0x36, 0x37, 0x38, 0x39, 0x3a, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48, 0x49,
        0x4a, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58, 0x59, 0x5a, 0x63, 0x64, 0x65, 0x66, 0x67, 0x68, 0x69,
        0x6a, 0x73, 0x74, 0x75, 0x76, 0x77, 0x78, 0x79, 0x7a, 0x83, 0x84, 0x85, 0x86, 0x87, 0x88, 0x89,
        0x8a, 0x92, 0x93, 0x94, 0x95, 0x96, 0x97, 0x98, 0x99, 0x9a, 0xa2, 0xa3, 0xa4, 0xa5, 0xa6, 0xa7,
        0xa8, 0xa9, 0xaa, 0xb2, 0xb3, 0xb4, 0xb5, 0xb6, 0xb7, 0xb8, 0xb9, 0xba, 0xc2, 0xc3, 0xc4, 0xc5,
        0xc6, 0xc7, 0xc8, 0xc9, 0xca, 0xd2, 0xd3, 0xd4, 0xd5, 0xd6, 0xd7, 0xd8, 0xd9, 0xda, 0xe1, 0xe2,
        0xe3, 0xe4, 0xe5, 0xe6, 0xe7, 0xe8, 0xe9, 0xea, 0xf1, 0xf2, 0xf3, 0xf4, 0xf5, 0xf6, 0xf7, 0xf8,
        0xf9, 0xfa
    ];

    private static readonly float[] Cos = BuildCosTable();
    private static readonly (ushort[] Code, byte[] Size) DcTable = BuildHuffman(DcBits, DcVals);
    private static readonly (ushort[] Code, byte[] Size) AcTable = BuildHuffman(AcBits, AcVals);

    public static void Save(string path, Rgb8Image img, int quality, int dpi, JpegSubsampling subsampling = JpegSubsampling.Yuv444)
    {
        string tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
        {
            Encode(fs, img, quality, dpi, subsampling);
        }
        File.Move(tmp, path, overwrite: true);
    }

    public static void Encode(Stream output, Rgb8Image img, int quality, int dpi, JpegSubsampling subsampling = JpegSubsampling.Yuv444)
    {
        if (img.Width is < 1 or > 65535 || img.Height is < 1 or > 65535) throw new ArgumentException("Bildgröße außerhalb des JPEG-Bereichs.");
        quality = Math.Clamp(quality, 1, 100);
        byte[] qY = ScaleQuant(LumaQuant, quality);
        byte[] qC = ScaleQuant(ChromaQuant, quality);

        var w = new BitWriter(output);
        w.Marker(0xD8);
        WriteApp0(w, dpi);
        WriteDqt(w, 0, qY);
        WriteDqt(w, 1, qC);
        WriteSof0(w, img.Width, img.Height, subsampling);
        WriteDht(w, 0x00, DcBits, DcVals);
        WriteDht(w, 0x10, AcBits, AcVals);
        WriteSos(w);
        if (subsampling == JpegSubsampling.Yuv420)
            EncodeScan420(w, img, qY, qC);
        else
            EncodeScan444(w, img, qY, qC);
        w.FlushBits();
        w.Marker(0xD9);
        w.FlushBytes();
    }

    private static byte[] ScaleQuant(byte[] basis, int quality)
    {
        int scale = quality < 50 ? 5000 / quality : 200 - quality * 2;
        byte[] q = new byte[64];
        for (int i = 0; i < 64; i++) q[i] = (byte)Math.Clamp((basis[i] * scale + 50) / 100, 1, 255);
        return q;
    }

    private static void WriteApp0(BitWriter w, int dpi)
    {
        ushort density = (ushort)Math.Clamp(dpi, 1, 65535);
        w.Marker(0xE0);
        w.Word(16);
        w.Bytes([(byte)'J', (byte)'F', (byte)'I', (byte)'F', 0, 1, 1, 1]); // JFIF 1.01, density unit: dots per inch
        w.Word(density);
        w.Word(density);
        w.Bytes([0, 0]);
    }

    private static void WriteDqt(BitWriter w, byte id, byte[] q)
    {
        w.Marker(0xDB);
        w.Word(67);
        w.Byte(id);
        for (int i = 0; i < 64; i++) w.Byte(q[ZigZag[i]]);
    }

    private static void WriteSof0(BitWriter w, int width, int height, JpegSubsampling subsampling)
    {
        w.Marker(0xC0);
        w.Word(17);
        w.Byte(8);
        w.Word((ushort)height);
        w.Word((ushort)width);
        w.Byte(3);
        byte yFactor = subsampling == JpegSubsampling.Yuv420 ? (byte)0x22 : (byte)0x11;
        w.Bytes([1, yFactor, 0, 2, 0x11, 1, 3, 0x11, 1]);
    }

    private static void WriteDht(BitWriter w, byte classAndId, byte[] bits, byte[] vals)
    {
        w.Marker(0xC4);
        w.Word((ushort)(2 + 1 + 16 + vals.Length));
        w.Byte(classAndId);
        w.Bytes(bits);
        w.Bytes(vals);
    }

    private static void WriteSos(BitWriter w)
    {
        w.Marker(0xDA);
        w.Word(12);
        w.Byte(3);
        w.Bytes([1, 0x00, 2, 0x00, 3, 0x00]);
        w.Bytes([0, 63, 0]);
    }

    private static void EncodeScan444(BitWriter w, Rgb8Image img, byte[] qY, byte[] qC)
    {
        int width = img.Width, height = img.Height;
        byte[] px = img.Pixels;
        Span<float> y = stackalloc float[64];
        Span<float> cb = stackalloc float[64];
        Span<float> cr = stackalloc float[64];
        Span<float> tmp = stackalloc float[64];
        Span<int> coef = stackalloc int[64];
        int dcY = 0, dcCb = 0, dcCr = 0;

        for (int by = 0; by < height; by += 8)
        {
            for (int bx = 0; bx < width; bx += 8)
            {
                for (int j = 0; j < 8; j++)
                {
                    int sy = Math.Min(by + j, height - 1);
                    for (int i = 0; i < 8; i++)
                    {
                        int sx = Math.Min(bx + i, width - 1);
                        int o = (sy * width + sx) * 3;
                        float r = px[o], g = px[o + 1], b = px[o + 2];
                        int k = j * 8 + i;
                        y[k] = 0.299f * r + 0.587f * g + 0.114f * b - 128f;
                        cb[k] = -0.168736f * r - 0.331264f * g + 0.5f * b;
                        cr[k] = 0.5f * r - 0.418688f * g - 0.081312f * b;
                    }
                }
                dcY = EncodeBlock(w, y, tmp, coef, qY, dcY);
                dcCb = EncodeBlock(w, cb, tmp, coef, qC, dcCb);
                dcCr = EncodeBlock(w, cr, tmp, coef, qC, dcCr);
            }
        }
    }

    private static void EncodeScan420(BitWriter w, Rgb8Image img, byte[] qY, byte[] qC)
    {
        int width = img.Width, height = img.Height;
        byte[] px = img.Pixels;
        Span<float> yBlock = stackalloc float[64];
        Span<float> cb = stackalloc float[64];
        Span<float> cr = stackalloc float[64];
        Span<float> tmp = stackalloc float[64];
        Span<int> coef = stackalloc int[64];
        int dcY = 0, dcCb = 0, dcCr = 0;

        for (int by = 0; by < height; by += 16)
        {
            for (int bx = 0; bx < width; bx += 16)
            {
                // 4 luminance 8x8 blocks in ITU-T T.81 MCU order: TL, TR, BL, BR.
                for (int subY = 0; subY < 16; subY += 8)
                {
                    for (int subX = 0; subX < 16; subX += 8)
                    {
                        for (int j = 0; j < 8; j++)
                        {
                            int sy = Math.Min(by + subY + j, height - 1);
                            for (int i = 0; i < 8; i++)
                            {
                                int sx = Math.Min(bx + subX + i, width - 1);
                                int o = (sy * width + sx) * 3;
                                yBlock[j * 8 + i] = 0.299f * px[o] + 0.587f * px[o + 1] + 0.114f * px[o + 2] - 128f;
                            }
                        }
                        dcY = EncodeBlock(w, yBlock, tmp, coef, qY, dcY);
                    }
                }

                // 1 Cb and 1 Cr 8x8 block: 2x2 box average per chroma sample.
                for (int j = 0; j < 8; j++)
                {
                    int sy0 = Math.Min(by + j * 2, height - 1);
                    int sy1 = Math.Min(by + j * 2 + 1, height - 1);
                    for (int i = 0; i < 8; i++)
                    {
                        int sx0 = Math.Min(bx + i * 2, width - 1);
                        int sx1 = Math.Min(bx + i * 2 + 1, width - 1);
                        int o00 = (sy0 * width + sx0) * 3;
                        int o10 = (sy0 * width + sx1) * 3;
                        int o01 = (sy1 * width + sx0) * 3;
                        int o11 = (sy1 * width + sx1) * 3;
                        float r = 0.25f * (px[o00] + px[o10] + px[o01] + px[o11]);
                        float g = 0.25f * (px[o00 + 1] + px[o10 + 1] + px[o01 + 1] + px[o11 + 1]);
                        float b = 0.25f * (px[o00 + 2] + px[o10 + 2] + px[o01 + 2] + px[o11 + 2]);
                        int k = j * 8 + i;
                        cb[k] = -0.168736f * r - 0.331264f * g + 0.5f * b;
                        cr[k] = 0.5f * r - 0.418688f * g - 0.081312f * b;
                    }
                }
                dcCb = EncodeBlock(w, cb, tmp, coef, qC, dcCb);
                dcCr = EncodeBlock(w, cr, tmp, coef, qC, dcCr);
            }
        }
    }

    private static int EncodeBlock(BitWriter w, Span<float> block, Span<float> tmp, Span<int> coef, byte[] quant, int prevDc)
    {
        // Separable orthonormal 8x8 DCT-II: rows, then columns.
        for (int row = 0; row < 8; row++)
        {
            for (int u = 0; u < 8; u++)
            {
                float s = 0;
                for (int x = 0; x < 8; x++) s += block[row * 8 + x] * Cos[u * 8 + x];
                tmp[row * 8 + u] = s;
            }
        }
        for (int u = 0; u < 8; u++)
        {
            for (int v = 0; v < 8; v++)
            {
                float s = 0;
                for (int yy = 0; yy < 8; yy++) s += tmp[yy * 8 + u] * Cos[v * 8 + yy];
                int natural = v * 8 + u;
                coef[natural] = (int)MathF.Round(s / quant[natural]);
            }
        }

        int dc = coef[0];
        int diff = Math.Clamp(dc - prevDc, -2047, 2047);
        int cat = BitLength(Math.Abs(diff));
        w.Bits(DcTable.Code[cat], DcTable.Size[cat]);
        if (cat > 0) w.Bits((uint)(diff < 0 ? diff + (1 << cat) - 1 : diff), cat);

        int run = 0;
        for (int k = 1; k < 64; k++)
        {
            int v = Math.Clamp(coef[ZigZag[k]], -1023, 1023);
            if (v == 0)
            {
                run++;
                continue;
            }
            while (run > 15)
            {
                w.Bits(AcTable.Code[0xF0], AcTable.Size[0xF0]);
                run -= 16;
            }
            int size = BitLength(Math.Abs(v));
            int symbol = (run << 4) | size;
            w.Bits(AcTable.Code[symbol], AcTable.Size[symbol]);
            w.Bits((uint)(v < 0 ? v + (1 << size) - 1 : v), size);
            run = 0;
        }
        if (run > 0) w.Bits(AcTable.Code[0x00], AcTable.Size[0x00]);
        return dc;
    }

    private static int BitLength(int v)
    {
        int n = 0;
        while (v != 0)
        {
            n++;
            v >>= 1;
        }
        return n;
    }

    private static float[] BuildCosTable()
    {
        float[] t = new float[64];
        for (int u = 0; u < 8; u++)
        {
            double a = u == 0 ? Math.Sqrt(1.0 / 8.0) : Math.Sqrt(2.0 / 8.0);
            for (int x = 0; x < 8; x++) t[u * 8 + x] = (float)(a * Math.Cos((2 * x + 1) * u * Math.PI / 16.0));
        }
        return t;
    }

    internal static (ushort[] Code, byte[] Size) BuildHuffman(byte[] bits, byte[] vals)
    {
        ushort[] code = new ushort[256];
        byte[] size = new byte[256];
        int c = 0, k = 0;
        for (int len = 1; len <= 16; len++)
        {
            for (int i = 0; i < bits[len - 1]; i++)
            {
                code[vals[k]] = (ushort)c;
                size[vals[k]] = (byte)len;
                c++;
                k++;
            }
            c <<= 1;
        }
        return (code, size);
    }

    /// <summary>Byte and bit output with the 0xFF 0x00 stuffing JPEG requires inside entropy data.</summary>
    private sealed class BitWriter(Stream output)
    {
        private readonly byte[] _buf = new byte[1 << 16];
        private int _len;
        private uint _acc;
        private int _accBits;

        public void Byte(byte b)
        {
            if (_len == _buf.Length) FlushBytes();
            _buf[_len++] = b;
        }

        public void Bytes(ReadOnlySpan<byte> data)
        {
            foreach (byte b in data) Byte(b);
        }

        public void Word(ushort v)
        {
            Byte((byte)(v >> 8));
            Byte((byte)v);
        }

        public void Marker(byte m)
        {
            Byte(0xFF);
            Byte(m);
        }

        public void Bits(uint value, int count)
        {
            _acc = (_acc << count) | (value & ((1u << count) - 1));
            _accBits += count;
            while (_accBits >= 8)
            {
                byte b = (byte)(_acc >> (_accBits - 8));
                Byte(b);
                if (b == 0xFF) Byte(0);
                _accBits -= 8;
            }
        }

        /// <summary>Pads the last partial byte with 1 bits.</summary>
        public void FlushBits()
        {
            if (_accBits > 0) Bits((1u << (8 - _accBits)) - 1, 8 - _accBits);
            _acc = 0;
            _accBits = 0;
        }

        public void FlushBytes()
        {
            output.Write(_buf, 0, _len);
            _len = 0;
        }
    }
}
