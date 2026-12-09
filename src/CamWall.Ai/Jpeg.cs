// CamWall AI - a small baseline JPEG encoder (no image library in the project): search thumbnails (Crops.cs) and face
// thumbnails (FaceSearch.cs). BGR24 in, JFIF out; 4:4:4 (no colour subsampling: crops are small), the standard
// Huffman tables from the JPEG specification (ITU T.81, Annex K) and its quantisation tables scaled by quality as
// libjpeg does. Written for CamWall; follows the structure every minimal encoder shares (jo_jpeg, TooJpeg).
using System;
using System.IO;

namespace CamWall.Ai
{
    public static class Jpeg
    {
        static readonly byte[] ZigZag = {
            0, 1, 5, 6, 14, 15, 27, 28, 2, 4, 7, 13, 16, 26, 29, 42, 3, 8, 12, 17, 25, 30, 41, 43, 9, 11, 18, 24, 31, 40, 44, 53,
            10, 19, 23, 32, 39, 45, 52, 54, 20, 22, 33, 38, 46, 51, 55, 60, 21, 34, 37, 47, 50, 56, 59, 61, 35, 36, 48, 49, 57, 58, 62, 63 };
        static readonly byte[] StdLum = {
            16, 11, 10, 16, 24, 40, 51, 61, 12, 12, 14, 19, 26, 58, 60, 55, 14, 13, 16, 24, 40, 57, 69, 56, 14, 17, 22, 29, 51, 87, 80, 62,
            18, 22, 37, 56, 68, 109, 103, 77, 24, 35, 55, 64, 81, 104, 113, 92, 49, 64, 78, 87, 103, 121, 120, 101, 72, 92, 95, 98, 112, 100, 103, 99 };
        static readonly byte[] StdChr = {
            17, 18, 24, 47, 99, 99, 99, 99, 18, 21, 26, 66, 99, 99, 99, 99, 24, 26, 56, 99, 99, 99, 99, 99, 47, 66, 99, 99, 99, 99, 99, 99,
            99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99 };
        // Huffman specifications: counts per code length 1..16, then the symbols
        static readonly byte[] DcLumBits = { 0, 1, 5, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0, 0, 0 };
        static readonly byte[] DcLumVal = { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11 };
        static readonly byte[] DcChrBits = { 0, 3, 1, 1, 1, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0 };
        static readonly byte[] DcChrVal = { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11 };
        static readonly byte[] AcLumBits = { 0, 2, 1, 3, 3, 2, 4, 3, 5, 5, 4, 4, 0, 0, 1, 0x7d };
        static readonly byte[] AcLumVal = {
            0x01, 0x02, 0x03, 0x00, 0x04, 0x11, 0x05, 0x12, 0x21, 0x31, 0x41, 0x06, 0x13, 0x51, 0x61, 0x07, 0x22, 0x71, 0x14, 0x32, 0x81, 0x91, 0xa1, 0x08,
            0x23, 0x42, 0xb1, 0xc1, 0x15, 0x52, 0xd1, 0xf0, 0x24, 0x33, 0x62, 0x72, 0x82, 0x09, 0x0a, 0x16, 0x17, 0x18, 0x19, 0x1a, 0x25, 0x26, 0x27, 0x28,
            0x29, 0x2a, 0x34, 0x35, 0x36, 0x37, 0x38, 0x39, 0x3a, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48, 0x49, 0x4a, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58, 0x59,
            0x5a, 0x63, 0x64, 0x65, 0x66, 0x67, 0x68, 0x69, 0x6a, 0x73, 0x74, 0x75, 0x76, 0x77, 0x78, 0x79, 0x7a, 0x83, 0x84, 0x85, 0x86, 0x87, 0x88, 0x89,
            0x8a, 0x92, 0x93, 0x94, 0x95, 0x96, 0x97, 0x98, 0x99, 0x9a, 0xa2, 0xa3, 0xa4, 0xa5, 0xa6, 0xa7, 0xa8, 0xa9, 0xaa, 0xb2, 0xb3, 0xb4, 0xb5, 0xb6,
            0xb7, 0xb8, 0xb9, 0xba, 0xc2, 0xc3, 0xc4, 0xc5, 0xc6, 0xc7, 0xc8, 0xc9, 0xca, 0xd2, 0xd3, 0xd4, 0xd5, 0xd6, 0xd7, 0xd8, 0xd9, 0xda, 0xe1, 0xe2,
            0xe3, 0xe4, 0xe5, 0xe6, 0xe7, 0xe8, 0xe9, 0xea, 0xf1, 0xf2, 0xf3, 0xf4, 0xf5, 0xf6, 0xf7, 0xf8, 0xf9, 0xfa };
        static readonly byte[] AcChrBits = { 0, 2, 1, 2, 4, 4, 3, 4, 7, 5, 4, 4, 0, 1, 2, 0x77 };
        static readonly byte[] AcChrVal = {
            0x00, 0x01, 0x02, 0x03, 0x11, 0x04, 0x05, 0x21, 0x31, 0x06, 0x12, 0x41, 0x51, 0x07, 0x61, 0x71, 0x13, 0x22, 0x32, 0x81, 0x08, 0x14, 0x42, 0x91,
            0xa1, 0xb1, 0xc1, 0x09, 0x23, 0x33, 0x52, 0xf0, 0x15, 0x62, 0x72, 0xd1, 0x0a, 0x16, 0x24, 0x34, 0xe1, 0x25, 0xf1, 0x17, 0x18, 0x19, 0x1a, 0x26,
            0x27, 0x28, 0x29, 0x2a, 0x35, 0x36, 0x37, 0x38, 0x39, 0x3a, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48, 0x49, 0x4a, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58,
            0x59, 0x5a, 0x63, 0x64, 0x65, 0x66, 0x67, 0x68, 0x69, 0x6a, 0x73, 0x74, 0x75, 0x76, 0x77, 0x78, 0x79, 0x7a, 0x82, 0x83, 0x84, 0x85, 0x86, 0x87,
            0x88, 0x89, 0x8a, 0x92, 0x93, 0x94, 0x95, 0x96, 0x97, 0x98, 0x99, 0x9a, 0xa2, 0xa3, 0xa4, 0xa5, 0xa6, 0xa7, 0xa8, 0xa9, 0xaa, 0xb2, 0xb3, 0xb4,
            0xb5, 0xb6, 0xb7, 0xb8, 0xb9, 0xba, 0xc2, 0xc3, 0xc4, 0xc5, 0xc6, 0xc7, 0xc8, 0xc9, 0xca, 0xd2, 0xd3, 0xd4, 0xd5, 0xd6, 0xd7, 0xd8, 0xd9, 0xda,
            0xe2, 0xe3, 0xe4, 0xe5, 0xe6, 0xe7, 0xe8, 0xe9, 0xea, 0xf2, 0xf3, 0xf4, 0xf5, 0xf6, 0xf7, 0xf8, 0xf9, 0xfa };

        class Huff { public ushort[] Code = new ushort[256]; public byte[] Len = new byte[256]; }
        static readonly Huff DcLum = Build(DcLumBits, DcLumVal), DcChr = Build(DcChrBits, DcChrVal), AcLum = Build(AcLumBits, AcLumVal), AcChr = Build(AcChrBits, AcChrVal);

        static Huff Build(byte[] bits, byte[] val)
        {
            var h = new Huff();
            int code = 0, k = 0;
            for (int len = 1; len <= 16; len++)
            {
                for (int i = 0; i < bits[len - 1]; i++) { h.Code[val[k]] = (ushort)code; h.Len[val[k]] = (byte)len; k++; code++; }
                code <<= 1;
            }
            return h;
        }

        class BitWriter
        {
            public readonly MemoryStream S = new MemoryStream();
            int acc, n;
            public void Put(int code, int len)
            {
                acc = (acc << len) | (code & ((1 << len) - 1)); n += len;
                while (n >= 8)
                {
                    int b = (acc >> (n - 8)) & 0xff;
                    S.WriteByte((byte)b);
                    if (b == 0xff) S.WriteByte(0);   // byte stuffing
                    n -= 8;
                }
                acc &= (1 << n) - 1;
            }
            public void FlushOnes() { int pad = (8 - n % 8) % 8; if (pad > 0) Put((1 << pad) - 1, pad); }
        }

        // BGR24 picture (w x h) to a JFIF file. quality 1..100 (libjpeg's scale; 80 is a good thumbnail).
        public static byte[] Encode(byte[] bgr, int w, int h, int quality = 80)
        {
            if (w <= 0 || h <= 0 || bgr == null || bgr.Length < w * h * 3) throw new ArgumentException("bad picture");
            quality = Math.Max(1, Math.Min(100, quality));
            int scale = quality < 50 ? 5000 / quality : 200 - quality * 2;
            var ql = new int[64]; var qc = new int[64];
            for (int i = 0; i < 64; i++)
            {
                ql[i] = Math.Max(1, Math.Min(255, (StdLum[i] * scale + 50) / 100));
                qc[i] = Math.Max(1, Math.Min(255, (StdChr[i] * scale + 50) / 100));
            }
            var o = new MemoryStream();
            o.Write(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0, 16, (byte)'J', (byte)'F', (byte)'I', (byte)'F', 0, 1, 1, 0, 0, 1, 0, 1, 0, 0 }, 0, 20);
            // quantisation tables (zig-zag order)
            o.Write(new byte[] { 0xFF, 0xDB, 0, 132, 0 }, 0, 5);
            var zq = new byte[64];
            for (int i = 0; i < 64; i++) zq[ZigZag[i]] = (byte)ql[i];
            o.Write(zq, 0, 64);
            o.WriteByte(1);
            for (int i = 0; i < 64; i++) zq[ZigZag[i]] = (byte)qc[i];
            o.Write(zq, 0, 64);
            // frame: baseline, 3 components, no subsampling
            o.Write(new byte[] { 0xFF, 0xC0, 0, 17, 8, (byte)(h >> 8), (byte)h, (byte)(w >> 8), (byte)w, 3, 1, 0x11, 0, 2, 0x11, 1, 3, 0x11, 1 }, 0, 19);
            // Huffman tables
            WriteHuff(o, 0x00, DcLumBits, DcLumVal); WriteHuff(o, 0x10, AcLumBits, AcLumVal);
            WriteHuff(o, 0x01, DcChrBits, DcChrVal); WriteHuff(o, 0x11, AcChrBits, AcChrVal);
            // scan
            o.Write(new byte[] { 0xFF, 0xDA, 0, 12, 3, 1, 0x00, 2, 0x11, 3, 0x11, 0, 63, 0 }, 0, 14);

            // quantisation divisors with the AAN DCT's scale factors folded in
            // (ql and qc are in natural order, like the blocks)
            var fl = new float[64]; var fc = new float[64];
            double[] aan = { 1.0, 1.387039845, 1.306562965, 1.175875602, 1.0, 0.785694958, 0.541196100, 0.275899379 };
            for (int y = 0; y < 8; y++)
                for (int x = 0; x < 8; x++)
                {
                    int i = y * 8 + x;
                    fl[i] = (float)(1.0 / (ql[i] * aan[y] * aan[x] * 8.0));
                    fc[i] = (float)(1.0 / (qc[i] * aan[y] * aan[x] * 8.0));
                }

            var bw = new BitWriter();
            var Y = new float[64]; var U = new float[64]; var V = new float[64];
            int dcY = 0, dcU = 0, dcV = 0;
            for (int by = 0; by < h; by += 8)
                for (int bx = 0; bx < w; bx += 8)
                {
                    for (int y = 0; y < 8; y++)
                    {
                        int sy = Math.Min(h - 1, by + y);
                        for (int x = 0; x < 8; x++)
                        {
                            int sx = Math.Min(w - 1, bx + x), p = (sy * w + sx) * 3;
                            float b = bgr[p], g = bgr[p + 1], r = bgr[p + 2];
                            int k = y * 8 + x;
                            Y[k] = 0.299f * r + 0.587f * g + 0.114f * b - 128f;
                            U[k] = -0.168736f * r - 0.331264f * g + 0.5f * b;
                            V[k] = 0.5f * r - 0.418688f * g - 0.081312f * b;
                        }
                    }
                    dcY = Block(bw, Y, fl, dcY, DcLum, AcLum);
                    dcU = Block(bw, U, fc, dcU, DcChr, AcChr);
                    dcV = Block(bw, V, fc, dcV, DcChr, AcChr);
                }
            bw.FlushOnes();
            bw.S.WriteTo(o);
            o.WriteByte(0xFF); o.WriteByte(0xD9);
            return o.ToArray();
        }

        static void WriteHuff(MemoryStream o, byte cls, byte[] bits, byte[] val)
        {
            int len = 2 + 1 + 16 + val.Length;
            o.WriteByte(0xFF); o.WriteByte(0xC4); o.WriteByte((byte)(len >> 8)); o.WriteByte((byte)len);
            o.WriteByte(cls); o.Write(bits, 0, 16); o.Write(val, 0, val.Length);
        }

        static int Block(BitWriter bw, float[] d, float[] fdiv, int prevDc, Huff dc, Huff ac)
        {
            Fdct(d);
            var q = new int[64];
            for (int i = 0; i < 64; i++)
            {
                float v = d[i] * fdiv[i];
                q[ZigZag[i]] = (int)(v < 0 ? v - 0.5f : v + 0.5f);
            }
            // DC
            int diff = q[0] - prevDc;
            Emit(bw, dc, 0, diff, true);
            // AC with run lengths
            int run = 0;
            for (int i = 1; i < 64; i++)
            {
                if (q[i] == 0) { run++; continue; }
                while (run > 15) { bw.Put(ac.Code[0xF0], ac.Len[0xF0]); run -= 16; }
                Emit(bw, ac, run, q[i], false);
                run = 0;
            }
            if (run > 0) bw.Put(ac.Code[0x00], ac.Len[0x00]);
            return q[0];
        }

        static void Emit(BitWriter bw, Huff t, int run, int v, bool isDc)
        {
            int a = v < 0 ? -v : v, size = 0;
            while (a > 0) { size++; a >>= 1; }
            int sym = isDc ? size : (run << 4) | size;
            bw.Put(t.Code[sym], t.Len[sym]);
            if (size > 0) bw.Put(v < 0 ? v - 1 : v, size);
        }

        // AAN forward DCT on an 8x8 block (rows then columns), in place; the output still needs the AAN scale factors,
        // which the divisors carry.
        static void Fdct(float[] d)
        {
            for (int pass = 0; pass < 2; pass++)
                for (int i = 0; i < 8; i++)
                {
                    int o = pass == 0 ? i * 8 : i, s = pass == 0 ? 1 : 8;
                    float d0 = d[o], d1 = d[o + s], d2 = d[o + 2 * s], d3 = d[o + 3 * s], d4 = d[o + 4 * s], d5 = d[o + 5 * s], d6 = d[o + 6 * s], d7 = d[o + 7 * s];
                    float t0 = d0 + d7, t7 = d0 - d7, t1 = d1 + d6, t6 = d1 - d6, t2 = d2 + d5, t5 = d2 - d5, t3 = d3 + d4, t4 = d3 - d4;
                    float t10 = t0 + t3, t13 = t0 - t3, t11 = t1 + t2, t12 = t1 - t2;
                    d[o] = t10 + t11; d[o + 4 * s] = t10 - t11;
                    float z1 = (t12 + t13) * 0.707106781f;
                    d[o + 2 * s] = t13 + z1; d[o + 6 * s] = t13 - z1;
                    t10 = t4 + t5; t11 = t5 + t6; t12 = t6 + t7;
                    float z5 = (t10 - t12) * 0.382683433f, z2 = 0.541196100f * t10 + z5, z4 = 1.306562965f * t12 + z5, z3 = t11 * 0.707106781f;
                    float z11 = t7 + z3, z13 = t7 - z3;
                    d[o + 5 * s] = z13 + z2; d[o + 3 * s] = z13 - z2; d[o + s] = z11 + z4; d[o + 7 * s] = z11 - z4;
                }
        }
    }
}
