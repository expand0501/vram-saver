using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace VramSaver
{
    /// <summary>Files: paths longer than 260 characters work through the \\?\ prefix.</summary>
    static class PathEx
    {
        public static string Long(string p)
        {
            return p.Length > 2 && p[1] == ':' && !p.StartsWith(@"\\?\") ? @"\\?\" + Path.GetFullPath(p) : p;
        }

        /// <summary>Clears the read-only mark of a file that is ours to replace or delete.</summary>
        public static void Free(string p)
        {
            try { var a = File.GetAttributes(p); if ((a & FileAttributes.ReadOnly) != 0) File.SetAttributes(p, a & ~FileAttributes.ReadOnly); } catch { }
        }

        /// <summary>Written through to the disk, so a power cut can't leave a file full of zeros behind a finished swap.</summary>
        public static void Put(string p, byte[] b) { Free(p); using (var f = new FileStream(p, FileMode.Create, FileAccess.Write, FileShare.None)) { f.Write(b, 0, b.Length); f.Flush(true); } }

        /// <summary>Moves a finished file into its place in one step.</summary>
        public static void Swap(string from, string to) { if (File.Exists(to)) { Free(to); File.Replace(from, to, null); } else File.Move(from, to); }
    }

    /// <summary>What the header of a DDS file says, and which changes it allows.</summary>
    public class DdsInfo
    {
        public int W, H, Mips = 1, Start, Block, Bits;   // Block: bytes per 4x4 block, 0 = uncompressed
        public string Format = "", Reason;           // Reason: why the texture can't be changed at all (null = it can)
        public bool Raw8;                            // plain 8-bit RGB/RGBA: may be compressed
        public bool NoGpuDecode;                     // sRGB, 1- and 2-channel formats: only ready-made levels may be used

        public int Side { get { return Math.Max(W, H); } }

        public long Level(int n)
        {
            long w = Math.Max(1, W >> n), h = Math.Max(1, H >> n);
            return Block > 0 ? (w + 3) / 4 * ((h + 3) / 4) * Block : (w * Bits + 7) / 8 * h;
        }

        /// <summary>Bytes on the graphics card when the n largest levels are gone (24-bit takes 32 there), as BC7 if asked.</summary>
        public long Vram(int n, int block)
        {
            long s = 0;
            for (int i = n; i < Math.Max(Mips, n + 1); i++)
            {
                long w = Math.Max(1, W >> i), h = Math.Max(1, H >> i);
                s += block > 0 ? (w + 3) / 4 * ((h + 3) / 4) * block : Bits == 24 ? w * h * 4 : Level(i);
            }
            return s;
        }

        static uint U32(byte[] b, int o) { return (uint)(b[o] | b[o + 1] << 8 | b[o + 2] << 16 | b[o + 3] << 24); }

        public static DdsInfo Read(string path)
        {
            using (var f = new FileStream(PathEx.Long(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1024)) return Parse(f);
        }

        /// <summary>Never throws for a broken file: Reason says what is wrong.</summary>
        public static DdsInfo Parse(Stream f)
        {
            var b = new byte[148];
            int n = 0, r;
            while (n < 148 && (r = f.Read(b, n, 148 - n)) > 0) n += r;
            var i = new DdsInfo();
            if (n < 128 || U32(b, 0) != 0x20534444) { i.Reason = "not-dds"; return i; }
            i.H = (int)U32(b, 12); i.W = (int)U32(b, 16); i.Mips = Math.Max(1, (int)U32(b, 28)); i.Start = 128;
            if (i.W < 1 || i.H < 1 || i.W > 32768 || i.H > 32768 || i.Mips > 16) { i.Reason = "not-dds"; i.W = i.H = 0; i.Mips = 1; return i; }
            uint flags = U32(b, 80), four = U32(b, 84), bits = U32(b, 88), red = U32(b, 92);
            if ((flags & 4) != 0)
            {
                string cc = Encoding.ASCII.GetString(b, 84, 4);
                switch (cc)
                {
                    case "DXT1": i.Block = 8; i.Format = "BC1"; break;
                    case "DXT2": case "DXT3": i.Block = 16; i.Format = "BC2"; break;
                    case "DXT4": case "DXT5": i.Block = 16; i.Format = "BC3"; break;
                    case "ATI1": case "BC4U": case "BC4S": i.Block = 8; i.Format = "BC4"; i.NoGpuDecode = true; break;
                    case "ATI2": case "BC5U": case "BC5S": i.Block = 16; i.Format = "BC5"; i.NoGpuDecode = true; break;
                    case "DX10":
                        if (n < 148) { i.Reason = "not-dds"; return i; }
                        i.Start = 148;
                        if (U32(b, 132) != 3) i.Reason = "cube";
                        else if (U32(b, 140) != 1) i.Reason = "cube";
                        Dxgi(i, (int)U32(b, 128));
                        break;
                    default:
                        if (four == 113) { i.Bits = 64; i.Format = "RGBA16F"; } else if (four == 116) { i.Bits = 128; i.Format = "RGBA32F"; }
                        i.NoGpuDecode = true;
                        break;
                }
            }
            else
            {
                i.Bits = bits <= 128 ? (int)bits : 0;
                i.Raw8 = (flags & 0x40) != 0 && (bits == 32 || bits == 24) && (red == 0xff0000 || red == 0xff);
                i.Format = i.Raw8 ? (bits == 32 ? "RGBA8" : "RGB8") : bits + "-bit";
                i.NoGpuDecode = !i.Raw8;
            }
            if (i.Reason == null && (U32(b, 112) & 0x200200) != 0) i.Reason = "cube";
            if (i.Reason == null && i.Block == 0 && (i.Bits < 8 || i.Bits > 128 || i.Bits % 8 != 0)) i.Reason = "format";
            if (i.Block == 0 && i.Bits == 0) i.Bits = 32;   // only for size estimates of files that are never changed
            return i;
        }

        static void Dxgi(DdsInfo i, int f)
        {
            i.NoGpuDecode = true;
            if (f >= 70 && f <= 72) { i.Block = 8; i.Format = "BC1"; i.NoGpuDecode = f == 72; }
            else if (f >= 73 && f <= 75) { i.Block = 16; i.Format = "BC2"; i.NoGpuDecode = f == 75; }
            else if (f >= 76 && f <= 78) { i.Block = 16; i.Format = "BC3"; i.NoGpuDecode = f == 78; }
            else if (f >= 79 && f <= 81) { i.Block = 8; i.Format = "BC4"; }
            else if (f >= 82 && f <= 84) { i.Block = 16; i.Format = "BC5"; }
            else if (f >= 94 && f <= 96) { i.Block = 16; i.Format = "BC6H"; }
            else if (f >= 97 && f <= 99) { i.Block = 16; i.Format = "BC7"; i.NoGpuDecode = f == 99; }
            else if (f == 28 || f == 87 || f == 88) { i.Bits = 32; i.Format = "RGBA8"; i.Raw8 = true; i.NoGpuDecode = false; }
            else if (f == 29 || f == 91 || f == 93 || f == 24) { i.Bits = 32; i.Format = "RGBA8"; }
            else if (f == 10) { i.Bits = 64; i.Format = "RGBA16F"; }
            else if (f == 61) { i.Bits = 8; i.Format = "R8"; }
            else { i.Format = "DXGI " + f; if (i.Reason == null) i.Reason = "format"; }
        }
    }

    /// <summary>Changes that need no encoder. Nothing here ever writes to a source file.</summary>
    static class DdsEdit
    {
        const int Buf = 1 << 20;

        static void Put(byte[] b, int o, uint v) { b[o] = (byte)v; b[o + 1] = (byte)(v >> 8); b[o + 2] = (byte)(v >> 16); b[o + 3] = (byte)(v >> 24); }

        static void Fill(Stream s, byte[] b, int n)
        {
            for (int o = 0; o < n; ) { int r = s.Read(b, o, n - o); if (r <= 0) throw new EndOfStreamException(L.T("the file is shorter than its header says", "файл короче, чем указано в заголовке")); o += r; }
        }

        static byte[] Header(Stream s, DdsInfo i, int drop, int mips)
        {
            var h = new byte[i.Start];
            s.Position = 0;
            Fill(s, h, h.Length);
            int w = Math.Max(1, i.W >> drop), ht = Math.Max(1, i.H >> drop);
            Put(h, 12, (uint)ht); Put(h, 16, (uint)w); Put(h, 28, (uint)mips);
            Put(h, 20, (uint)(i.Block > 0 ? i.Level(drop) : (w * (long)i.Bits + 7) / 8));
            return h;
        }

        /// <summary>Writes the file without its n largest levels; the remaining ones are copied byte for byte, then compared.</summary>
        public static void Drop(string src, DdsInfo i, int n, string dst)
        {
            long skip = 0, rest = 0;
            for (int k = 0; k < i.Mips; k++) if (k < n) skip += i.Level(k); else rest += i.Level(k);
            byte[] a = new byte[Buf], b = new byte[Buf];
            using (var s = new FileStream(PathEx.Long(src), FileMode.Open, FileAccess.Read, FileShare.Read, Buf))
            {
                if (s.Length < i.Start + skip + rest) throw new EndOfStreamException(L.T("the file is shorter than its header says", "файл короче, чем указано в заголовке"));
                var head = Header(s, i, n, i.Mips - n);
                using (var d = new FileStream(PathEx.Long(dst), FileMode.Create, FileAccess.ReadWrite, FileShare.None, Buf))
                {
                    d.Write(head, 0, head.Length);
                    s.Position = i.Start + skip;
                    for (long left = rest; left > 0; ) { int c = (int)Math.Min(left, Buf); Fill(s, a, c); d.Write(a, 0, c); left -= c; }
                    d.Flush();
                    if (d.Length != i.Start + rest) throw new IOException(L.T("wrong size after writing", "неверный размер после записи"));
                    d.Position = i.Start; s.Position = i.Start + skip;
                    for (long left = rest; left > 0; )
                    {
                        int c = (int)Math.Min(left, Buf);
                        Fill(s, a, c); Fill(d, b, c);
                        for (int k = 0; k < c; k++) if (a[k] != b[k]) throw new IOException(L.T("the copy differs from the original", "копия отличается от оригинала"));
                        left -= c;
                    }
                }
            }
        }

        /// <summary>Uncompressed 24/32-bit file with one level: each step averages 2x2 pixels, every channel on its own.</summary>
        public static void Average(string src, DdsInfo i, int n, string dst)
        {
            int px = i.Bits / 8, w = i.W, h = i.H;
            byte[] d, head;
            using (var s = new FileStream(PathEx.Long(src), FileMode.Open, FileAccess.Read, FileShare.Read, Buf))
            {
                head = Header(s, i, n, 1);
                d = new byte[checked((int)((long)w * h * px))];
                Fill(s, d, d.Length);
            }
            for (int step = 0; step < n; step++)
            {
                int nw = w / 2, nh = h / 2, row = w * px, o = 0;
                for (int y = 0; y < nh; y++)
                    for (int x = 0, p = y * 2 * row; x < nw; x++, p += 2 * px)
                        for (int c = 0; c < px; c++) d[o++] = (byte)((d[p + c] + d[p + c + px] + d[p + c + row] + d[p + c + row + px] + 2) >> 2);
                w = nw; h = nh;
            }
            using (var f = new FileStream(PathEx.Long(dst), FileMode.Create, FileAccess.Write, FileShare.None, Buf)) { f.Write(head, 0, head.Length); f.Write(d, 0, w * h * px); }
        }

        /// <summary>
        /// Compares two decoded RGBA files of the same size. mean: average difference of the worst channel (0-255);
        /// spot: the same for the worst 64x64 area. Every channel counts: X-Ray keeps gloss, normal and height in them.
        /// </summary>
        public static void Compare(string a, string b, out double mean, out double spot)
        {
            const int T = 64;
            DdsInfo ia = DdsInfo.Read(a), ib = DdsInfo.Read(b);
            if (ia.W != ib.W || ia.H != ib.H || ia.Bits != 32 || ib.Bits != 32) throw new IOException(L.T("wrong size after compression", "неверный размер после сжатия"));
            int row = ia.W * 4, cols = (ia.W + T - 1) / T;
            byte[] ra = new byte[row], rb = new byte[row];
            var tot = new long[4]; var tile = new long[cols * 4];
            spot = 0;
            using (var fa = new FileStream(a, FileMode.Open, FileAccess.Read, FileShare.Read, Buf))
            using (var fb = new FileStream(b, FileMode.Open, FileAccess.Read, FileShare.Read, Buf))
            {
                fa.Position = ia.Start; fb.Position = ib.Start;
                for (int y = 0; y < ia.H; y++)
                {
                    Fill(fa, ra, row); Fill(fb, rb, row);
                    for (int x = 0; x < row; x++) { int d = ra[x] - rb[x]; tile[(x >> 2) / T * 4 + (x & 3)] += d < 0 ? -d : d; }
                    if ((y + 1) % T != 0 && y + 1 != ia.H) continue;
                    int hh = y % T + 1;
                    for (int k = 0; k < tile.Length; k++)
                    {
                        int ww = Math.Min(T, ia.W - k / 4 * T);
                        if (hh * ww >= 256) spot = Math.Max(spot, tile[k] / (double)(hh * ww));
                        tot[k & 3] += tile[k]; tile[k] = 0;
                    }
                }
            }
            mean = Math.Max(Math.Max(tot[0], tot[1]), Math.Max(tot[2], tot[3])) / ((double)ia.W * ia.H);
        }
    }
}
