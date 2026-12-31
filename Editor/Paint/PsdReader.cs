using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using UnityEngine;

namespace AviTools
{
    /// <summary>
    /// Layered Photoshop files (.psd and .psb, RGB or grayscale, 8/16/32 bit), written from Adobe's published file
    /// format specification. Groups are flattened into their layers: a hidden group hides them, a group's opacity and
    /// mask carry over, and clipped layers are cut to the layer they clip to.
    /// </summary>
    static class PsdReader
    {
        sealed class Channel { public short id; public long length, offset; }

        sealed class Record
        {
            public int top, left, bottom, right;
            public readonly List<Channel> channels = new List<Channel>();
            public string blend = "norm";
            public byte opacity = 255;
            public bool clipped, hidden;
            public string name = "";
            public int section;   // 0 layer, 1 / 2 group (open / closed), 3 end of a group
            public bool hasMask, maskOff;
            public int mTop, mLeft, mBottom, mRight;
            public byte mDefault;
            public Record parent;
            public int Width => right - left;
            public int Height => bottom - top;
        }

        /// <summary>Calls <paramref name="emit"/> for each layer, bottom first. The pixel buffer is reused between calls.</summary>
        public static void Read(string path, Action<ImportedLayer> emit)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16))
            {
                var r = new BigEndian(fs);
                if (r.Ascii(4) != "8BPS") throw new InvalidDataException("not a Photoshop file");
                int version = r.U16();
                if (version != 1 && version != 2) throw new InvalidDataException("unknown Photoshop version " + version);
                bool psb = version == 2;
                r.Skip(6);
                int channels = r.U16();
                int height = (int)r.U32();
                int width = (int)r.U32();
                int depth = r.U16();
                int mode = r.U16();
                if (mode != 3 && mode != 1) throw new NotSupportedException("only RGB and grayscale files can be imported");
                if (depth != 8 && depth != 16 && depth != 32) throw new NotSupportedException(depth + "-bit files can't be imported");
                var f = new Format { width = width, height = height, depth = depth, gray = mode == 1, psb = psb };

                r.Skip(r.U32());   // color mode data
                r.Skip(r.U32());   // image resources
                long lmLen = psb ? (long)r.U64() : r.U32();
                long lmEnd = r.Pos + lmLen;

                var records = new List<Record>();
                if (lmLen > 0)
                {
                    long liLen = psb ? (long)r.U64() : r.U32();
                    long liEnd = r.Pos + liLen;
                    if (liLen > 0) ReadLayerInfo(r, f, records);
                    r.Seek(liEnd);
                    if (r.Pos + 4 <= lmEnd) r.Skip(r.U32());   // global layer mask

                    // 16 and 32-bit files keep their layers in a tagged block here instead.
                    while (records.Count == 0 && r.Pos + 12 <= lmEnd)
                    {
                        string sig = r.Ascii(4);
                        if (sig != "8BIM" && sig != "8B64") break;
                        string key = r.Ascii(4);
                        long len = psb && LongKey(key) ? (long)r.U64() : r.U32();
                        long start = r.Pos;
                        if (key == "Lr16" || key == "Lr32" || key == "Layr") ReadLayerInfo(r, f, records);
                        r.Seek(start + len);
                        Align(r, start, lmEnd);
                    }
                }

                if (records.Count == 0)
                {
                    r.Seek(lmEnd);
                    Merged(r, f, channels, emit);
                    return;
                }
                Layers(r, f, records, emit);
            }
        }

        struct Format { public int width, height, depth; public bool gray, psb; }

        static bool LongKey(string k) =>
            k == "LMsk" || k == "Lr16" || k == "Lr32" || k == "Layr" || k == "Mt16" || k == "Mt32" || k == "Mtrn" ||
            k == "Alph" || k == "FMsk" || k == "lnk2" || k == "FEid" || k == "FXid" || k == "PxSD";

        /// <summary>Tagged block lengths are sometimes padded past what they state: step to the next signature.</summary>
        static void Align(BigEndian r, long start, long end)
        {
            for (int pad = 0; pad < 4 && r.Pos + 4 <= end; pad++)
            {
                string sig = r.PeekAscii(4);
                if (sig == "8BIM" || sig == "8B64") return;
                r.Skip(1);
            }
        }

        static void ReadLayerInfo(BigEndian r, Format f, List<Record> records)
        {
            int count = Math.Abs(r.I16());
            for (int i = 0; i < count; i++) records.Add(ReadRecord(r, f.psb));
            long offset = r.Pos;
            foreach (var rec in records)
                foreach (var ch in rec.channels) { ch.offset = offset; offset += ch.length; }
        }

        static Record ReadRecord(BigEndian r, bool psb)
        {
            var rec = new Record { top = r.I32(), left = r.I32(), bottom = r.I32(), right = r.I32() };
            int n = r.U16();
            for (int i = 0; i < n; i++)
                rec.channels.Add(new Channel { id = r.I16(), length = psb ? (long)r.U64() : r.U32() });
            r.Skip(4);   // "8BIM"
            rec.blend = r.Ascii(4);
            rec.opacity = r.U8();
            rec.clipped = r.U8() != 0;
            rec.hidden = (r.U8() & 2) != 0;
            r.Skip(1);
            long extraEnd = r.U32();
            extraEnd += r.Pos;

            long maskLen = r.U32();
            long maskEnd = r.Pos + maskLen;
            if (maskLen >= 18)
            {
                rec.mTop = r.I32(); rec.mLeft = r.I32(); rec.mBottom = r.I32(); rec.mRight = r.I32();
                rec.mDefault = r.U8();
                rec.maskOff = (r.U8() & 2) != 0;
                rec.hasMask = true;
            }
            r.Seek(maskEnd);
            r.Skip(r.U32());   // blending ranges

            int nameLen = r.U8();
            rec.name = Encoding.GetEncoding(28591).GetString(r.Bytes(nameLen));
            r.Skip(((nameLen + 4) & ~3) - 1 - nameLen);

            while (r.Pos + 12 <= extraEnd)
            {
                string sig = r.Ascii(4);
                if (sig != "8BIM" && sig != "8B64") break;
                string key = r.Ascii(4);
                long len = psb && LongKey(key) ? (long)r.U64() : r.U32();
                long start = r.Pos;
                if (key == "luni" && len >= 4)
                {
                    int chars = (int)Math.Min(r.U32(), (len - 4) / 2);
                    rec.name = Encoding.BigEndianUnicode.GetString(r.Bytes(chars * 2)).TrimEnd('\0');
                }
                else if ((key == "lsct" || key == "lsdk") && len >= 4)
                    rec.section = (int)r.U32();
                r.Seek(start + len);
                Align(r, start, extraEnd);
            }
            r.Seek(extraEnd);
            return rec;
        }

        // ------------------------------------------------------------------ layers

        static void Layers(BigEndian r, Format f, List<Record> records, Action<ImportedLayer> emit)
        {
            // Records run bottom to top: a group's end marker, its contents, then the group itself.
            var open = new Stack<List<Record>>();
            var root = new List<Record>();
            foreach (var rec in records)
            {
                var into = open.Count > 0 ? open.Peek() : root;
                if (rec.section == 3) open.Push(new List<Record>());
                else if (rec.section == 1 || rec.section == 2)
                {
                    if (open.Count > 0) foreach (var child in open.Pop()) child.parent = rec;
                    (open.Count > 0 ? open.Peek() : root).Add(rec);
                }
                else into.Add(rec);
            }

            int w = f.width, h = f.height;
            var pixels = new Color32[w * h];
            var groupMasks = new Dictionary<Record, byte[]>();
            byte[] baseAlpha = null, alpha = new byte[w * h];
            Record baseRec = null;
            bool baseVisible = true;

            foreach (var rec in records)
            {
                if (rec.section != 0) continue;

                bool visible = !rec.hidden;
                float opacity = rec.opacity / 255f;
                for (var g = rec.parent; g != null; g = g.parent)
                {
                    visible &= !g.hidden;
                    opacity *= g.opacity / 255f;
                }

                Array.Clear(pixels, 0, pixels.Length);
                Array.Clear(alpha, 0, alpha.Length);
                int lw = rec.Width, lh = rec.Height;
                byte[] cr = null, cg = null, cb = null, ca = null, cm = null;
                foreach (var ch in rec.channels)
                {
                    switch (ch.id)
                    {
                        case 0: cr = Decode(r, ch, lw, lh, f, true); break;
                        case 1: if (!f.gray) cg = Decode(r, ch, lw, lh, f, true); break;
                        case 2: if (!f.gray) cb = Decode(r, ch, lw, lh, f, true); break;
                        case -1: ca = Decode(r, ch, lw, lh, f, false); break;
                        case -2:
                            if (rec.hasMask && !rec.maskOff) cm = Decode(r, ch, rec.mRight - rec.mLeft, rec.mBottom - rec.mTop, f, false);
                            break;
                    }
                }
                if (f.gray) cg = cb = cr;

                for (int y = Math.Max(0, rec.top); y < Math.Min(h, rec.bottom); y++)
                {
                    int src = (y - rec.top) * lw;
                    int dst = (h - 1 - y) * w;
                    for (int x = Math.Max(0, rec.left); x < Math.Min(w, rec.right); x++)
                    {
                        int s = src + x - rec.left;
                        byte a = ca != null ? ca[s] : (byte)255;
                        if (cm != null) a = Mul(a, MaskAt(cm, rec, x, y));
                        pixels[dst + x] = new Color32(cr != null ? cr[s] : (byte)0, cg != null ? cg[s] : (byte)0, cb != null ? cb[s] : (byte)0, a);
                        alpha[dst + x] = a;
                    }
                }

                // Group masks.
                for (var g = rec.parent; g != null; g = g.parent)
                {
                    if (!g.hasMask || g.maskOff) continue;
                    if (!groupMasks.TryGetValue(g, out var gm))
                    {
                        Channel mc = g.channels.Find(c => c.id == -2);
                        gm = mc != null ? Decode(r, mc, g.mRight - g.mLeft, g.mBottom - g.mTop, f, false) : null;
                        groupMasks[g] = gm;
                    }
                    if (gm == null) continue;
                    for (int y = 0; y < h; y++)
                    {
                        int dst = (h - 1 - y) * w;
                        for (int x = 0; x < w; x++)
                        {
                            int i = dst + x;
                            if (alpha[i] == 0) continue;
                            byte a = Mul(alpha[i], MaskAt(gm, g, x, y));
                            alpha[i] = a;
                            pixels[i].a = a;
                        }
                    }
                }

                // Clipping: cut to the alpha of the layer below that it clips to.
                if (rec.clipped && baseAlpha != null && baseRec != null && baseRec.parent == rec.parent)
                {
                    visible &= baseVisible;
                    for (int i = 0; i < alpha.Length; i++)
                    {
                        if (alpha[i] == 0) continue;
                        byte a = Mul(alpha[i], baseAlpha[i]);
                        alpha[i] = a;
                        pixels[i].a = a;
                    }
                }
                else
                {
                    baseRec = rec;
                    baseVisible = visible;
                    if (baseAlpha == null) baseAlpha = new byte[w * h];
                    Buffer.BlockCopy(alpha, 0, baseAlpha, 0, alpha.Length);
                }

                emit(new ImportedLayer
                {
                    name = string.IsNullOrWhiteSpace(rec.name) ? "Layer" : rec.name,
                    visible = visible,
                    opacity = opacity,
                    blend = Blend(rec.blend),
                    width = w,
                    height = h,
                    pixels = pixels,
                });
            }
        }

        static byte MaskAt(byte[] mask, Record rec, int x, int y)
        {
            if (x < rec.mLeft || x >= rec.mRight || y < rec.mTop || y >= rec.mBottom) return rec.mDefault;
            return mask[(y - rec.mTop) * (rec.mRight - rec.mLeft) + x - rec.mLeft];
        }

        static byte Mul(byte a, byte b) => (byte)((a * b + 127) / 255);

        static LayerBlend Blend(string key)
        {
            switch (key)
            {
                case "mul ": return LayerBlend.Multiply;
                case "scrn": return LayerBlend.Screen;
                case "over": return LayerBlend.Overlay;
                case "lddg": return LayerBlend.Add;
                case "sLit": return LayerBlend.SoftLight;
                case "hLit": return LayerBlend.HardLight;
                case "dark": return LayerBlend.Darken;
                case "lite": return LayerBlend.Lighten;
                case "div ": return LayerBlend.ColorDodge;
                case "idiv": return LayerBlend.ColorBurn;
                case "fsub": return LayerBlend.Subtract;
                case "diff": return LayerBlend.Difference;
                case "hue ": return LayerBlend.Hue;
                case "sat ": return LayerBlend.Saturation;
                case "colr": return LayerBlend.Color;
                case "lum ": return LayerBlend.Luminosity;
                default: return LayerBlend.Normal;
            }
        }

        // ------------------------------------------------------------------ flat files

        static void Merged(BigEndian r, Format f, int channels, Action<ImportedLayer> emit)
        {
            int w = f.width, h = f.height, bpc = f.depth / 8;
            int compression = r.U16();
            int used = Math.Min(channels, f.gray ? 2 : 4);
            var planes = new byte[used][];
            if (compression == 1)
            {
                var counts = new long[channels * h];
                for (int i = 0; i < counts.Length; i++) counts[i] = f.psb ? r.U32() : r.U16();
                var raw = new byte[w * bpc * h];
                for (int c = 0; c < channels; c++)
                {
                    if (c >= used) break;
                    for (int y = 0; y < h; y++) PackBits(r.Bytes((int)counts[c * h + y]), raw, y * w * bpc, w * bpc);
                    planes[c] = To8(raw, w, h, f.depth, IsColor(c, f));
                }
            }
            else if (compression == 0)
            {
                for (int c = 0; c < used; c++) planes[c] = To8(r.Bytes(w * bpc * h), w, h, f.depth, IsColor(c, f));
            }
            else throw new NotSupportedException("unknown compression " + compression);

            var pixels = new Color32[w * h];
            byte[] pr = planes[0], pg = f.gray ? pr : planes.Length > 1 ? planes[1] : null, pb = f.gray ? pr : planes.Length > 2 ? planes[2] : null;
            byte[] pa = f.gray ? (planes.Length > 1 ? planes[1] : null) : planes.Length > 3 ? planes[3] : null;
            for (int y = 0; y < h; y++)
            {
                int dst = (h - 1 - y) * w;
                for (int x = 0; x < w; x++)
                {
                    int s = y * w + x;
                    pixels[dst + x] = new Color32(pr[s], pg != null ? pg[s] : (byte)0, pb != null ? pb[s] : (byte)0, pa != null ? pa[s] : (byte)255);
                }
            }
            emit(new ImportedLayer { name = "Background", width = w, height = h, pixels = pixels });
        }

        static bool IsColor(int channel, Format f) => f.gray ? channel == 0 : channel < 3;

        // ------------------------------------------------------------------ channel data

        static byte[] Decode(BigEndian r, Channel ch, int w, int h, Format f, bool color)
        {
            if (w <= 0 || h <= 0 || ch.length < 2) return new byte[Math.Max(0, w) * Math.Max(0, h)];
            r.Seek(ch.offset);
            int compression = r.U16();
            int bpc = f.depth / 8;
            int rowBytes = w * bpc;
            var raw = new byte[rowBytes * h];
            switch (compression)
            {
                case 0:
                    r.Read(raw, raw.Length);
                    break;
                case 1:
                {
                    var counts = new int[h];
                    for (int y = 0; y < h; y++) counts[y] = f.psb ? (int)r.U32() : r.U16();
                    for (int y = 0; y < h; y++) PackBits(r.Bytes(counts[y]), raw, y * rowBytes, rowBytes);
                    break;
                }
                case 2:
                case 3:
                {
                    var data = r.Bytes((int)(ch.length - 2));
                    using (var z = new DeflateStream(new MemoryStream(data, 2, data.Length - 2), CompressionMode.Decompress))
                    {
                        int got = 0;
                        while (got < raw.Length)
                        {
                            int n = z.Read(raw, got, raw.Length - got);
                            if (n <= 0) break;
                            got += n;
                        }
                    }
                    if (compression == 3) Unpredict(raw, w, h, f.depth);
                    break;
                }
                default:
                    throw new NotSupportedException("unknown compression " + compression);
            }
            return To8(raw, w, h, f.depth, color);
        }

        static void PackBits(byte[] src, byte[] dst, int at, int count)
        {
            int i = 0, o = at, end = at + count;
            while (i < src.Length && o < end)
            {
                int n = (sbyte)src[i++];
                if (n >= 0)
                {
                    int len = Math.Min(n + 1, Math.Min(src.Length - i, end - o));
                    Buffer.BlockCopy(src, i, dst, o, len);
                    i += n + 1;
                    o += len;
                }
                else if (n != -128)
                {
                    if (i >= src.Length) break;
                    byte v = src[i++];
                    for (int k = Math.Min(1 - n, end - o); k > 0; k--) dst[o++] = v;
                }
            }
        }

        /// <summary>Undoes the per-row delta filter of "zip with prediction".</summary>
        static void Unpredict(byte[] raw, int w, int h, int depth)
        {
            if (depth == 8)
            {
                for (int y = 0; y < h; y++)
                    for (int x = 1, i = y * w + 1; x < w; x++, i++) raw[i] += raw[i - 1];
            }
            else if (depth == 16)
            {
                for (int y = 0; y < h; y++)
                {
                    int row = y * w * 2;
                    int prev = (raw[row] << 8) | raw[row + 1];
                    for (int x = 1; x < w; x++)
                    {
                        int i = row + x * 2;
                        int v = (((raw[i] << 8) | raw[i + 1]) + prev) & 0xFFFF;
                        raw[i] = (byte)(v >> 8);
                        raw[i + 1] = (byte)v;
                        prev = v;
                    }
                }
            }
            else
            {
                // 32-bit: deltas over the row's bytes, which are stored as four planes (high byte first).
                int rowBytes = w * 4;
                var tmp = new byte[rowBytes];
                for (int y = 0; y < h; y++)
                {
                    int row = y * rowBytes;
                    for (int i = 1; i < rowBytes; i++) raw[row + i] += raw[row + i - 1];
                    for (int x = 0; x < w; x++)
                        for (int b = 0; b < 4; b++) tmp[x * 4 + b] = raw[row + b * w + x];
                    Buffer.BlockCopy(tmp, 0, raw, row, rowBytes);
                }
            }
        }

        /// <summary>Samples to 8 bits. 32-bit files are linear, so their color is encoded to sRGB like the rest.</summary>
        static byte[] To8(byte[] raw, int w, int h, int depth, bool color)
        {
            if (depth == 8) return raw;
            var o = new byte[w * h];
            if (depth == 16)
            {
                for (int i = 0; i < o.Length; i++) o[i] = (byte)((((raw[i * 2] << 8) | raw[i * 2 + 1]) * 255 + 32767) / 65535);
                return o;
            }
            var four = new byte[4];
            for (int i = 0; i < o.Length; i++)
            {
                four[0] = raw[i * 4 + 3]; four[1] = raw[i * 4 + 2]; four[2] = raw[i * 4 + 1]; four[3] = raw[i * 4];
                float v = Mathf.Clamp01(BitConverter.ToSingle(four, 0));
                if (color) v = Mathf.LinearToGammaSpace(v);
                o[i] = (byte)Mathf.RoundToInt(v * 255f);
            }
            return o;
        }
    }

    /// <summary>Big-endian reads over a seekable stream.</summary>
    sealed class BigEndian
    {
        readonly Stream m_S;
        readonly byte[] m_B = new byte[8];

        public BigEndian(Stream s) { m_S = s; }

        public long Pos => m_S.Position;
        public void Seek(long p) => m_S.Position = p;
        public void Skip(long n) => m_S.Position += n;

        public void Read(byte[] dst, int count)
        {
            int got = 0;
            while (got < count)
            {
                int n = m_S.Read(dst, got, count - got);
                if (n <= 0) throw new EndOfStreamException();
                got += n;
            }
        }

        public byte[] Bytes(int n)
        {
            var b = new byte[n];
            Read(b, n);
            return b;
        }

        byte[] Fill(int n) { Read(m_B, n); return m_B; }

        public byte U8() => Fill(1)[0];
        public ushort U16() { var b = Fill(2); return (ushort)((b[0] << 8) | b[1]); }
        public short I16() => (short)U16();
        public uint U32() { var b = Fill(4); return ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3]; }
        public int I32() => (int)U32();
        public ulong U64() => ((ulong)U32() << 32) | U32();
        public string Ascii(int n) => Encoding.ASCII.GetString(Fill(n), 0, n);

        public string PeekAscii(int n)
        {
            long p = Pos;
            string s = Ascii(n);
            Seek(p);
            return s;
        }
    }
}
