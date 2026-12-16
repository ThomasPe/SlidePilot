namespace SlidePilot.Engine.Imaging;

public sealed record DecodedJpeg(Rgb8Image Image, int Dpi);

/// <summary>
/// Dependency-free baseline sequential DCT JPEG decoder (SOF0, 8-bit, 1 or 3 components,
/// 4:4:4 / 4:2:2 / 4:4:0 / 4:2:0). Used for lossless-workflow contact sheets and fallback
/// rotation when 16-bit raw TIFF files are not kept.
/// </summary>
public static class JpegDecoder
{
    private static readonly byte[] ZigZag =
    [
        0, 1, 8, 16, 9, 2, 3, 10, 17, 24, 32, 25, 18, 11, 4, 5, 12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13, 6, 7, 14, 21, 28,
        35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51, 58, 59, 52, 45, 38, 31, 39, 46, 53, 60, 61, 54, 47, 55, 62, 63
    ];

    private static readonly float[] Cos = BuildCosTable();

    public static DecodedJpeg Load(string path) => Decode(File.ReadAllBytes(path));

    public static DecodedJpeg Decode(ReadOnlySpan<byte> data)
    {
        if (data.Length < 4 || data[0] != 0xFF || data[1] != 0xD8)
            throw new InvalidDataException("Not a valid JPEG stream (missing SOI).");

        int pos = 2;
        int width = 0, height = 0, dpi = 96, restartInterval = 0;
        var qTables = new int[4][];
        var dcTables = new HuffTable?[4];
        var acTables = new HuffTable?[4];
        Component[] components = [];

        while (pos < data.Length)
        {
            while (pos < data.Length && data[pos] != 0xFF) pos++;
            while (pos < data.Length && data[pos] == 0xFF) pos++;
            if (pos >= data.Length) break;

            byte marker = data[pos++];
            if (marker == 0xD9) break; // EOI
            if (marker is 0x00 or 0x01 || (marker >= 0xD0 && marker <= 0xD7)) continue;

            if (pos + 2 > data.Length) throw new InvalidDataException("Truncated JPEG marker.");
            int segLen = (data[pos] << 8) | data[pos + 1];
            pos += 2;
            int segEnd = pos + segLen - 2;
            if (segLen < 2 || segEnd > data.Length) throw new InvalidDataException("Invalid JPEG segment length.");

            switch (marker)
            {
                case 0xE0: // APP0 (JFIF)
                    if (segLen >= 16 && data[pos] == 'J' && data[pos + 1] == 'F' && data[pos + 2] == 'I' && data[pos + 3] == 'F' && data[pos + 4] == 0)
                    {
                        byte units = data[pos + 7];
                        int xDens = (data[pos + 8] << 8) | data[pos + 9];
                        if (units == 1 && xDens > 0) dpi = xDens;
                        else if (units == 2 && xDens > 0) dpi = (int)Math.Round(xDens * 2.54);
                    }
                    break;

                case 0xDB: // DQT
                {
                    int p = pos;
                    while (p < segEnd)
                    {
                        byte pqTq = data[p++];
                        int precision = pqTq >> 4;
                        int id = pqTq & 0x0F;
                        if (id > 3) throw new InvalidDataException($"Invalid DQT id {id}.");
                        var qt = new int[64];
                        if (precision == 0)
                        {
                            if (p + 64 > segEnd) throw new InvalidDataException("Truncated DQT.");
                            for (int i = 0; i < 64; i++) qt[ZigZag[i]] = data[p++];
                        }
                        else
                        {
                            if (p + 128 > segEnd) throw new InvalidDataException("Truncated 16-bit DQT.");
                            for (int i = 0; i < 64; i++) { qt[ZigZag[i]] = (data[p] << 8) | data[p + 1]; p += 2; }
                        }
                        qTables[id] = qt;
                    }
                    break;
                }

                case 0xC0: // SOF0 (Baseline DCT)
                {
                    int p = pos;
                    int bits = data[p++];
                    if (bits != 8) throw new NotSupportedException($"Only 8-bit baseline JPEG is supported (got {bits}-bit).");
                    height = (data[p] << 8) | data[p + 1]; p += 2;
                    width = (data[p] << 8) | data[p + 1]; p += 2;
                    int numComp = data[p++];
                    if (numComp is not (1 or 3)) throw new NotSupportedException($"Unsupported JPEG component count: {numComp}.");
                    components = new Component[numComp];
                    for (int c = 0; c < numComp; c++)
                    {
                        byte cid = data[p++];
                        byte hv = data[p++];
                        byte qid = data[p++];
                        int h = hv >> 4, v = hv & 0x0F;
                        if (h is < 1 or > 2 || v is < 1 or > 2) throw new NotSupportedException($"Unsupported sampling factor {h}x{v}.");
                        components[c] = new Component { Id = cid, H = h, V = v, QTableId = qid };
                    }
                    break;
                }

                case 0xC2:
                    throw new NotSupportedException("Progressive JPEG (SOF2) is not supported by the built-in decoder.");

                case 0xC4: // DHT
                {
                    int p = pos;
                    while (p < segEnd)
                    {
                        byte tcTh = data[p++];
                        int cls = tcTh >> 4;
                        int id = tcTh & 0x0F;
                        if (id > 3) throw new InvalidDataException($"Invalid DHT id {id}.");
                        var counts = new byte[16];
                        int total = 0;
                        for (int i = 0; i < 16; i++) { counts[i] = data[p++]; total += counts[i]; }
                        if (p + total > segEnd) throw new InvalidDataException("Truncated DHT.");
                        var syms = data.Slice(p, total).ToArray();
                        p += total;
                        var tbl = new HuffTable(counts, syms);
                        if (cls == 0) dcTables[id] = tbl; else acTables[id] = tbl;
                    }
                    break;
                }

                case 0xDD: // DRI
                    restartInterval = (data[pos] << 8) | data[pos + 1];
                    break;

                case 0xDA: // SOS
                {
                    if (width <= 0 || height <= 0 || components.Length == 0)
                        throw new InvalidDataException("SOS encountered before SOF0.");
                    int p = pos;
                    int ns = data[p++];
                    if (ns != components.Length)
                        throw new NotSupportedException("Non-interleaved JPEG scans are not supported.");
                    for (int i = 0; i < ns; i++)
                    {
                        byte cs = data[p++];
                        byte tdTa = data[p++];
                        var comp = components.FirstOrDefault(x => x.Id == cs)
                            ?? throw new InvalidDataException($"Unknown SOS component id {cs}.");
                        comp.DcTableId = tdTa >> 4;
                        comp.AcTableId = tdTa & 0x0F;
                    }
                    pos = segEnd;
                    var img = DecodeScan(data, pos, width, height, components, qTables, dcTables, acTables, restartInterval);
                    return new DecodedJpeg(img, dpi);
                }
            }

            pos = segEnd;
        }

        throw new InvalidDataException("JPEG ended without image scan data.");
    }

    private static Rgb8Image DecodeScan(
        ReadOnlySpan<byte> data, int scanStart, int width, int height,
        Component[] components, int[][] qTables, HuffTable?[] dcTables, HuffTable?[] acTables, int restartInterval)
    {
        int maxH = 1, maxV = 1;
        foreach (var c in components) { if (c.H > maxH) maxH = c.H; if (c.V > maxV) maxV = c.V; }

        int mcuW = maxH * 8;
        int mcuH = maxV * 8;
        int mcusX = (width + mcuW - 1) / mcuW;
        int mcusY = (height + mcuH - 1) / mcuH;

        var br = new BitReader(data, scanStart);
        var pixels = new byte[width * height * 3];
        var block = new int[64];
        var tmp = new float[64];

        // Buffers for one MCU per component: up to 2x2 blocks of 8x8 = 16x16 samples
        var mcuBufs = new byte[components.Length][];
        for (int c = 0; c < components.Length; c++)
            mcuBufs[c] = new byte[components[c].H * 8 * components[c].V * 8];

        int mcuCount = 0;
        for (int my = 0; my < mcusY; my++)
        {
            for (int mx = 0; mx < mcusX; mx++)
            {
                if (restartInterval > 0 && mcuCount > 0 && (mcuCount % restartInterval) == 0)
                {
                    br.AlignAndSkipRestart();
                    foreach (var c in components) c.DcPred = 0;
                }

                for (int ci = 0; ci < components.Length; ci++)
                {
                    var comp = components[ci];
                    var qt = qTables[comp.QTableId] ?? throw new InvalidDataException($"Missing quantization table {comp.QTableId}.");
                    var dcT = dcTables[comp.DcTableId] ?? throw new InvalidDataException($"Missing DC Huffman table {comp.DcTableId}.");
                    var acT = acTables[comp.AcTableId] ?? throw new InvalidDataException($"Missing AC Huffman table {comp.AcTableId}.");
                    byte[] buf = mcuBufs[ci];
                    int stride = comp.H * 8;

                    for (int bv = 0; bv < comp.V; bv++)
                    {
                        for (int bh = 0; bh < comp.H; bh++)
                        {
                            DecodeBlock(ref br, dcT, acT, qt, ref comp.DcPred, block);
                            InverseDct(block, tmp, buf, bh * 8, bv * 8, stride);
                        }
                    }
                }

                int baseX = mx * mcuW;
                int baseY = my * mcuH;
                int limX = Math.Min(mcuW, width - baseX);
                int limY = Math.Min(mcuH, height - baseY);

                if (components.Length == 1)
                {
                    byte[] yBuf = mcuBufs[0];
                    int yStride = components[0].H * 8;
                    for (int dy = 0; dy < limY; dy++)
                    {
                        int dst = ((baseY + dy) * width + baseX) * 3;
                        int yRow = dy * yStride;
                        for (int dx = 0; dx < limX; dx++, dst += 3)
                        {
                            byte v = yBuf[yRow + dx];
                            pixels[dst] = v;
                            pixels[dst + 1] = v;
                            pixels[dst + 2] = v;
                        }
                    }
                }
                else
                {
                    var c0 = components[0]; var c1 = components[1]; var c2 = components[2];
                    byte[] b0 = mcuBufs[0], b1 = mcuBufs[1], b2 = mcuBufs[2];
                    int s0 = c0.H * 8, s1 = c1.H * 8, s2 = c2.H * 8;
                    int xShift0 = maxH == c0.H ? 0 : 1, yShift0 = maxV == c0.V ? 0 : 1;
                    int xShift1 = maxH == c1.H ? 0 : 1, yShift1 = maxV == c1.V ? 0 : 1;
                    int xShift2 = maxH == c2.H ? 0 : 1, yShift2 = maxV == c2.V ? 0 : 1;

                    for (int dy = 0; dy < limY; dy++)
                    {
                        int dst = ((baseY + dy) * width + baseX) * 3;
                        int r0 = (dy >> yShift0) * s0;
                        int r1 = (dy >> yShift1) * s1;
                        int r2 = (dy >> yShift2) * s2;
                        for (int dx = 0; dx < limX; dx++, dst += 3)
                        {
                            float y = b0[r0 + (dx >> xShift0)];
                            float cb = b1[r1 + (dx >> xShift1)] - 128f;
                            float cr = b2[r2 + (dx >> xShift2)] - 128f;
                            pixels[dst] = ClampByte(y + 1.402f * cr);
                            pixels[dst + 1] = ClampByte(y - 0.344136f * cb - 0.714136f * cr);
                            pixels[dst + 2] = ClampByte(y + 1.772f * cb);
                        }
                    }
                }

                mcuCount++;
            }
        }

        return new Rgb8Image(width, height, pixels);
    }

    private static void DecodeBlock(ref BitReader br, HuffTable dcT, HuffTable acT, int[] qt, ref int dcPred, int[] block)
    {
        Array.Clear(block, 0, 64);

        int dcCat = dcT.Decode(ref br);
        int dcDiff = dcCat == 0 ? 0 : Extend(br.ReadBits(dcCat), dcCat);
        dcPred += dcDiff;
        block[0] = dcPred * qt[0];

        int k = 1;
        while (k < 64)
        {
            int sym = acT.Decode(ref br);
            if (sym == 0) break; // EOB
            int run = sym >> 4;
            int cat = sym & 0x0F;
            if (cat == 0)
            {
                if (run == 15) { k += 16; continue; } // ZRL
                break;
            }
            k += run;
            if (k >= 64) break;
            int val = Extend(br.ReadBits(cat), cat);
            int idx = ZigZag[k];
            block[idx] = val * qt[idx];
            k++;
        }
    }

    private static int Extend(int bits, int cat) =>
        bits < (1 << (cat - 1)) ? bits - ((1 << cat) - 1) : bits;

    private static void InverseDct(int[] coef, float[] tmp, byte[] dst, int ox, int oy, int stride)
    {
        // Row-wise 1D IDCT
        for (int y = 0; y < 8; y++)
        {
            int row = y * 8;
            for (int x = 0; x < 8; x++)
            {
                float sum = 0f;
                for (int u = 0; u < 8; u++)
                {
                    int c = coef[row + u];
                    if (c == 0) continue;
                    float alpha = u == 0 ? 0.70710678f : 1f;
                    sum += alpha * c * Cos[x * 8 + u];
                }
                tmp[row + x] = sum * 0.5f;
            }
        }

        // Column-wise 1D IDCT
        for (int x = 0; x < 8; x++)
        {
            for (int y = 0; y < 8; y++)
            {
                float sum = 0f;
                for (int v = 0; v < 8; v++)
                {
                    float alpha = v == 0 ? 0.70710678f : 1f;
                    sum += alpha * tmp[v * 8 + x] * Cos[y * 8 + v];
                }
                dst[(oy + y) * stride + (ox + x)] = ClampByte(sum * 0.5f + 128f);
            }
        }
    }

    private static byte ClampByte(float v)
    {
        int i = (int)MathF.Round(v);
        return i <= 0 ? (byte)0 : i >= 255 ? (byte)255 : (byte)i;
    }

    private static float[] BuildCosTable()
    {
        var t = new float[64];
        for (int x = 0; x < 8; x++)
            for (int u = 0; u < 8; u++)
                t[x * 8 + u] = MathF.Cos((2 * x + 1) * u * MathF.PI / 16f);
        return t;
    }

    private sealed class Component
    {
        public byte Id;
        public int H;
        public int V;
        public int QTableId;
        public int DcTableId;
        public int AcTableId;
        public int DcPred;
    }

    private sealed class HuffTable
    {
        private readonly int[] _minCode = new int[17];
        private readonly int[] _maxCode = new int[17];
        private readonly int[] _valPtr = new int[17];
        private readonly byte[] _symbols;

        public HuffTable(byte[] counts, byte[] symbols)
        {
            _symbols = symbols;
            int code = 0;
            int k = 0;
            for (int len = 1; len <= 16; len++)
            {
                int cnt = counts[len - 1];
                if (cnt == 0)
                {
                    _maxCode[len] = -1;
                }
                else
                {
                    _valPtr[len] = k;
                    _minCode[len] = code;
                    code += cnt;
                    _maxCode[len] = code - 1;
                    k += cnt;
                }
                code <<= 1;
            }
        }

        public int Decode(ref BitReader br)
        {
            int code = 0;
            for (int len = 1; len <= 16; len++)
            {
                code = (code << 1) | br.ReadBit();
                if (code <= _maxCode[len])
                {
                    return _symbols[_valPtr[len] + (code - _minCode[len])];
                }
            }
            throw new InvalidDataException("Invalid Huffman code in JPEG scan.");
        }
    }

    private ref struct BitReader(ReadOnlySpan<byte> data, int pos)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _pos = pos;
        private int _buf = 0;
        private int _bits = 0;

        public int ReadBit()
        {
            if (_bits == 0) FillByte();
            _bits--;
            return (_buf >> _bits) & 1;
        }

        public int ReadBits(int count)
        {
            int val = 0;
            while (count > 0)
            {
                if (_bits == 0) FillByte();
                int take = Math.Min(count, _bits);
                _bits -= take;
                val = (val << take) | ((_buf >> _bits) & ((1 << take) - 1));
                count -= take;
            }
            return val;
        }

        public void AlignAndSkipRestart()
        {
            _bits = 0;
            _buf = 0;
            while (_pos < _data.Length && _data[_pos] != 0xFF) _pos++;
            while (_pos < _data.Length && _data[_pos] == 0xFF) _pos++;
            if (_pos < _data.Length && _data[_pos] >= 0xD0 && _data[_pos] <= 0xD7) _pos++;
        }

        private void FillByte()
        {
            if (_pos >= _data.Length)
            {
                _buf = 0;
                _bits = 8;
                return;
            }
            byte b = _data[_pos++];
            if (b == 0xFF)
            {
                while (_pos < _data.Length && _data[_pos] == 0xFF) _pos++;
                if (_pos < _data.Length && _data[_pos] == 0x00)
                {
                    _pos++; // stuffed 0xFF byte
                }
                else
                {
                    // Marker encountered (e.g. EOI) - back up and feed zero padding
                    if (_pos > 0) _pos--;
                    _buf = 0;
                    _bits = 8;
                    return;
                }
            }
            _buf = b;
            _bits = 8;
        }
    }
}
