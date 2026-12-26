using System;
using System.Collections.Generic;
using System.Text;

namespace Datino
{
    /// <summary>Dateikennungen ("Magic Numbers") am Anfang einer Datei.</summary>
    public enum Sig : byte
    {
        None, Jpeg, Png, Gif, Bmp, Tiff, Raf, Riff, Bmff, Mkv, Mp3, Flac, Ogg, Pdf, Zip, Ole, Rar, SevenZip,
        Psd, Rtf, Asf, Ts, Ps, Pst, Aiff, Exe, Gz
    }

    public class CarvedFile
    {
        public long Pos, Size;
        public Sig Sig;
        public bool Good;
        public string Ext = "", Title = "", Info = "";
        public DateTime Date;
    }

    /// <summary>
    /// Findet Dateien allein an ihrem Inhalt und bestimmt ihre Laenge, indem der Aufbau des
    /// jeweiligen Formats durchlaufen wird. Setzt voraus, dass die Datei am Stueck liegt.
    /// </summary>
    public class Carver
    {
        readonly ChunkCache c;
        readonly byte[] h = new byte[4096];
        public Carver(ChunkCache cache) { c = cache; }

        // ---------------------------------------------------------------- Erkennung
        static readonly bool[] First = BuildFirst();
        static bool[] BuildFirst()
        {
            bool[] f = new bool[65536];
            foreach (string s in new[] { "\u00FF\u00D8", "\u0089P", "GI", "BM", "II", "MM", "FU", "RI", "\u001AE", "ID", "fL", "Og", "%P", "PK", "\u00D0\u00CF", "Ra", "7z", "8B", "{\\", "0&", "!B", "FO", "MZ", "\u001F\u008B" })
                f[s[0] | s[1] << 8] = true;
            for (int i = 0; i < 256; i++) f[0x47 | i << 8] = true;      // MPEG-TS
            f[0] = true;                                                // MP4-Boxen, MPEG-PS
            f[0xFF | 0xFB << 8] = f[0xFF | 0xFA << 8] = f[0xFF | 0xF3 << 8] = true;
            return f;
        }
        public static bool MayMatch(int w) { return First[w]; }

        /// <summary>Erkennt den Dateityp; avail = verfuegbare Bytes ab o (mindestens 512).</summary>
        public static Sig Detect(byte[] b, int o, int avail)
        {
            byte a = b[o];
            switch (a)
            {
                case 0xFF:
                    if (b[o + 1] == 0xD8 && b[o + 2] == 0xFF && b[o + 3] >= 0xC0 && b[o + 3] != 0xFF) return Sig.Jpeg;
                    if (b[o + 1] >= 0xF2 && Mp3Frame(b, o) > 0)
                    {
                        int p = 0, n = 0;
                        while (p + 4 <= avail && n < 6) { int l = Mp3Frame(b, o + p); if (l <= 0) return Sig.None; p += l; n++; }
                        return n >= 3 || avail <= 512 && n >= 1 ? Sig.Mp3 : Sig.None;
                    }
                    return Sig.None;
                case 0x89: return B.Is(b, o + 1, "PNG\r\n\u001A\n") ? Sig.Png : Sig.None;
                case (byte)'G':
                    if (B.Is(b, o, "GIF8") && (b[o + 4] == '7' || b[o + 4] == '9') && b[o + 5] == 'a') return Sig.Gif;
                    return IsTs(b, o, avail) ? Sig.Ts : Sig.None;
                case (byte)'B':
                    if (b[o + 1] != 'M' || B.U32(b, o + 6) != 0) return Sig.None;
                    uint dib = B.U32(b, o + 14), bo = B.U32(b, o + 10), bs = B.U32(b, o + 2);
                    return (dib == 12 || dib == 40 || dib == 52 || dib == 56 || dib == 108 || dib == 124) && bo >= 26 && bo < 4096 && bs > bo ? Sig.Bmp : Sig.None;
                case (byte)'I':
                    if (b[o + 1] == 'D' && b[o + 2] == '3' && b[o + 3] >= 2 && b[o + 3] <= 4 && b[o + 4] == 0 && (b[o + 6] | b[o + 7] | b[o + 8] | b[o + 9]) < 0x80) return Sig.Mp3;
                    if (b[o + 1] == 'I' && (b[o + 2] == 42 || b[o + 2] == 0x55 || b[o + 2] == 'R') && (b[o + 3] == 0 || b[o + 3] == 'O' || b[o + 3] == 'S') && B.U32(b, o + 4) >= 8 && B.U32(b, o + 4) < 1 << 30) return Sig.Tiff;
                    return Sig.None;
                case (byte)'M':
                    if (b[o + 1] == 'M' && b[o + 2] == 0 && b[o + 3] == 42 && B.U32B(b, o + 4) >= 8 && B.U32B(b, o + 4) < 1 << 30) return Sig.Tiff;
                    if (b[o + 1] == 'Z') { uint pe = B.U32(b, o + 60); return pe >= 64 && pe + 4 < 512 && B.Is(b, o + (int)pe, "PE\0\0") ? Sig.Exe : Sig.None; }
                    return Sig.None;
                case (byte)'F':
                    if (B.Is(b, o, "FUJIFILMCCD-RAW")) return Sig.Raf;
                    return B.Is(b, o, "FORM") && (B.Is(b, o + 8, "AIFF") || B.Is(b, o + 8, "AIFC")) ? Sig.Aiff : Sig.None;
                case (byte)'R':
                    if (B.Is(b, o, "RIFF") && (B.Is(b, o + 8, "AVI ") || B.Is(b, o + 8, "WAVE") || B.Is(b, o + 8, "WEBP"))) return Sig.Riff;
                    return B.Is(b, o, "Rar!\u001A\u0007") && (b[o + 6] == 0 || b[o + 6] == 1 && b[o + 7] == 0) ? Sig.Rar : Sig.None;
                case 0x1A: return b[o + 1] == 0x45 && b[o + 2] == 0xDF && b[o + 3] == 0xA3 ? Sig.Mkv : Sig.None;
                case (byte)'f': return B.Is(b, o, "fLaC") && (b[o + 4] & 0x7F) == 0 && b[o + 7] == 34 ? Sig.Flac : Sig.None;
                case (byte)'O': return B.Is(b, o, "OggS") && b[o + 4] == 0 && (b[o + 5] & 2) != 0 ? Sig.Ogg : Sig.None;
                case (byte)'%': return B.Is(b, o, "%PDF-") ? Sig.Pdf : Sig.None;
                case (byte)'P': return B.Is(b, o, "PK\u0003\u0004") && B.U16(b, o + 26) > 0 && B.U16(b, o + 26) < 1024 && b[o + 5] < 4 ? Sig.Zip : Sig.None;
                case 0xD0: return B.Is(b, o, "\u00D0\u00CF\u0011\u00E0\u00A1\u00B1\u001A\u00E1") ? Sig.Ole : Sig.None;
                case (byte)'7': return B.Is(b, o, "7z\u00BC\u00AF\u0027\u001C") ? Sig.SevenZip : Sig.None;
                case (byte)'8': return B.Is(b, o, "8BPS\0") && b[o + 5] == 1 && B.U32(b, o + 6) == 0 ? Sig.Psd : Sig.None;
                case (byte)'{': return B.Is(b, o, "{\\rtf") ? Sig.Rtf : Sig.None;
                case (byte)'0': return B.U32(b, o) == 0x75B22630 && B.U32(b, o + 4) == 0x11CF668E ? Sig.Asf : Sig.None;
                case (byte)'!': return B.Is(b, o, "!BDN") && B.Is(b, o + 8, "SM") ? Sig.Pst : Sig.None;
                case 0x1F: return b[o + 1] == 0x8B && b[o + 2] == 8 && b[o + 3] < 32 ? Sig.Gz : Sig.None;
                case 0:
                    if (B.U32(b, o + 4) == 0x70797466) { uint s = B.U32B(b, o); return s >= 8 && s <= 512 ? Sig.Bmff : Sig.None; }     // ftyp
                    if (b[o + 1] == 0 && b[o + 2] == 1 && b[o + 3] == 0xBA) return (b[o + 4] & 0xC0) == 0x40 || (b[o + 4] & 0xF0) == 0x20 ? Sig.Ps : Sig.None;
                    if (b[o + 4] == 'm' && (B.Is(b, o + 4, "moov") && B.Is(b, o + 12, "mvhd") || B.Is(b, o + 4, "mdat") && B.U32B(b, o) != 0)
                        || b[o + 4] == 'w' && B.Is(b, o + 4, "wide") && B.U32B(b, o) == 8 && B.Is(b, o + 12, "mdat")) return Sig.Bmff;
                    return IsM2ts(b, o, avail) ? Sig.Ts : Sig.None;
                default: return Sig.None;
            }
        }

        static bool IsTs(byte[] b, int o, int avail)
        {
            if (avail < 188 * 5 + 1) return b[o] == 0x47 && b[o + 188] == 0x47 && b[o + 376] == 0x47 && (b[o + 3] & 0x30) != 0 && (b[o + 191] & 0x30) != 0;
            for (int i = 0; i < 6 && i * 188 < avail; i++) if (b[o + i * 188] != 0x47 || (b[o + i * 188 + 3] & 0x30) == 0) return false;
            return true;
        }
        static bool IsM2ts(byte[] b, int o, int avail)
        {
            for (int i = 0; i < 6 && i * 192 + 8 < avail; i++) if (b[o + i * 192 + 4] != 0x47 || (b[o + i * 192 + 7] & 0x30) == 0) return false;
            return true;
        }

        static readonly int[] Br1 = { 0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320 };
        static readonly int[] Br2 = { 0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160 };
        static int Mp3Frame(byte[] b, int o)
        {
            if (o + 4 > b.Length || b[o] != 0xFF || (b[o + 1] & 0xE0) != 0xE0) return 0;
            int ver = b[o + 1] >> 3 & 3, layer = b[o + 1] >> 1 & 3, bi = b[o + 2] >> 4, si = b[o + 2] >> 2 & 3;
            if (ver == 1 || layer != 1 || bi == 0 || bi == 15 || si == 3 || (b[o + 3] & 3) == 2) return 0;   // nur Layer III
            int sr = si == 0 ? 44100 : si == 1 ? 48000 : 32000;
            if (ver == 2) sr /= 2; else if (ver == 0) sr /= 4;
            int br = (ver == 3 ? Br1 : Br2)[bi] * 1000;
            return (ver == 3 ? 144 : 72) * br / sr + (b[o + 2] >> 1 & 1);
        }

        // ---------------------------------------------------------------- Laenge bestimmen
        public CarvedFile Carve(long pos, Sig s)
        {
            CarvedFile f = new CarvedFile { Pos = pos, Sig = s };
            Array.Clear(h, 0, h.Length);
            if (c.Read(pos, h, 0, h.Length) < 64) return null;
            bool ok;
            switch (s)
            {
                case Sig.Jpeg: ok = Jpeg(f); break;
                case Sig.Png: ok = Png(f); break;
                case Sig.Gif: ok = Gif(f); break;
                case Sig.Bmp: ok = Bmp(f); break;
                case Sig.Tiff: ok = Tiff(f); break;
                case Sig.Raf: ok = Raf(f); break;
                case Sig.Riff: ok = Riff(f); break;
                case Sig.Aiff: f.Ext = "aif"; f.Size = B.U32B(h, 4) + 8L; ok = f.Good = f.Size > 100; break;
                case Sig.Bmff: ok = Bmff(f); break;
                case Sig.Mkv: ok = Mkv(f); break;
                case Sig.Mp3: ok = Mp3(f); break;
                case Sig.Flac: ok = Flac(f); break;
                case Sig.Ogg: ok = Ogg(f); break;
                case Sig.Pdf: ok = Pdf(f); break;
                case Sig.Zip: ok = Zip(f); break;
                case Sig.Ole: ok = Ole(f); break;
                case Sig.Rar: ok = Rar(f); break;
                case Sig.SevenZip:
                    f.Ext = "7z"; f.Size = 32 + B.I64(h, 12) + B.I64(h, 20);
                    ok = f.Good = B.I64(h, 12) > 0 && B.I64(h, 20) > 0 && B.I64(h, 20) < 1 << 28; break;
                case Sig.Psd: ok = Psd(f); break;
                case Sig.Rtf: ok = Rtf(f); break;
                case Sig.Asf: ok = Asf(f); break;
                case Sig.Ts: ok = Ts(f); break;
                case Sig.Ps: ok = Ps(f); break;
                case Sig.Pst:
                    f.Ext = "pst"; f.Size = B.U16(h, 10) >= 23 ? B.I64(h, 0xB8) : B.U32(h, 0xA8);
                    ok = f.Good = f.Size > 1024 && f.Size < 200L << 30; break;
                default: return null;
            }
            if (!ok || f.Size <= 0) return null;
            if (pos + f.Size > c.Length) { f.Size = c.Length - pos; f.Good = false; }
            return f;
        }

        // Sequenzieller Leser
        sealed class Rd
        {
            readonly ChunkCache c; readonly byte[] b = new byte[65536];
            long at; int n, i;
            public Rd(ChunkCache c, long pos) { this.c = c; at = pos; }
            public long Pos { get { return at + i; } }
            bool Fill() { at += n; i = 0; n = c.Read(at, b, 0, b.Length); return n > 0; }
            public int Next() { if (i >= n && !Fill()) return -1; return b[i++]; }
            public void Skip(long k) { if (i + k <= n) i += (int)k; else { at += i + k; n = i = 0; } }
            /// <summary>Springt hinter das naechste Vorkommen von v; false am Ende. Zaehlt lange Null-Bereiche.</summary>
            public bool Find(byte v, long limit, out bool zeros)
            {
                zeros = false; int z = 0;
                while (Pos < limit)
                {
                    if (i >= n && !Fill()) return false;
                    while (i < n)
                    {
                        byte x = b[i++];
                        if (x == v) return true;
                        if (x == 0) { if (++z > 4096) { zeros = true; return false; } } else z = 0;
                    }
                }
                return false;
            }
        }

        bool Jpeg(CarvedFile f)
        {
            f.Ext = "jpg";
            Rd r = new Rd(c, f.Pos + 2);
            long limit = f.Pos + (200L << 20);
            bool sof = false, sos = false;
            int m = -1;
            while (true)
            {
                if (m < 0)
                {
                    if (r.Next() != 0xFF) return Cut(f, r, sos);
                    do m = r.Next(); while (m == 0xFF);
                    if (m < 0) return Cut(f, r, sos);
                }
                if (m == 0xD9) { if (!sos) return false; f.Size = r.Pos - f.Pos; f.Good = sof; return true; }
                if (m == 0x01 || m >= 0xD0 && m <= 0xD7) { m = -1; continue; }
                if (m < 0xC0 || m == 0xD8) return Cut(f, r, sos);
                long sp = r.Pos;
                int l = r.Next() << 8 | r.Next();
                if (l < 2) return Cut(f, r, sos);
                if (m >= 0xC0 && m <= 0xCF && m != 0xC4 && m != 0xC8 && m != 0xCC)
                {
                    r.Next();
                    int hh = r.Next() << 8 | r.Next(), w = r.Next() << 8 | r.Next();
                    if (w <= 0) return Cut(f, r, sos);
                    if (!sof) f.Info = w + " × " + hh;
                    sof = true;
                    r.Skip(l - 7);
                }
                else if (m == 0xE1 && f.Date == DateTime.MinValue && l > 40)
                {
                    byte[] ex = c.ReadBytes(sp + 2, Math.Min(l, 65000));
                    if (B.Is(ex, 0, "Exif\0\0")) f.Date = ExifDate(ex, 6);
                    r.Skip(l - 2);
                }
                else r.Skip(l - 2);
                if (m != 0xDA) { m = -1; continue; }
                if (!sof) return false;
                sos = true;
                // Bilddaten bis zum naechsten echten Marker
                while (true)
                {
                    bool z;
                    if (!r.Find(0xFF, limit, out z)) return Cut(f, r, true);
                    int x;
                    do x = r.Next(); while (x == 0xFF);
                    if (x == 0 || x >= 0xD0 && x <= 0xD7) continue;
                    if (x < 0) return Cut(f, r, true);
                    m = x;
                    break;
                }
                if (m != 0xD9 && m != 0xDA && m != 0xC4 && m != 0xDB && m != 0xDD && m != 0xFE && !(m >= 0xE0 && m <= 0xEF) && m != 0xDC) return Cut(f, r, true);
            }
        }
        static bool Cut(CarvedFile f, Rd r, bool usable)
        {
            f.Good = false; f.Size = r.Pos - f.Pos;
            return usable && f.Size > 4096;
        }

        static DateTime ExifDate(byte[] b, int t)
        {
            try
            {
                bool be = b[t] == 'M';
                Func<int, int> u16 = delegate(int o) { return be ? B.U16B(b, o) : B.U16(b, o); };
                Func<int, long> u32 = delegate(int o) { return be ? B.U32B(b, o) : B.U32(b, o); };
                long ifd = u32(t + 4), sub = 0; string dt = null;
                for (int pass = 0; pass < 2 && ifd > 0; pass++)
                {
                    int p = t + (int)ifd, n = u16(p);
                    for (int i = 0; i < n && i < 200; i++)
                    {
                        int e = p + 2 + 12 * i, tag = u16(e);
                        if (tag == 0x8769) sub = u32(e + 8);
                        if ((tag == 0x9003 || tag == 0x0132) && (dt == null || tag == 0x9003)) dt = Encoding.ASCII.GetString(b, t + (int)u32(e + 8), 19);
                    }
                    ifd = sub; sub = 0;
                }
                return ParseDate(dt);
            }
            catch (IndexOutOfRangeException) { return DateTime.MinValue; }
            catch (ArgumentException) { return DateTime.MinValue; }
        }
        static DateTime ParseDate(string s)
        {
            DateTime d;
            return s != null && DateTime.TryParseExact(s, "yyyy:MM:dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out d) && d.Year > 1985 ? d : DateTime.MinValue;
        }

        bool Png(CarvedFile f)
        {
            f.Ext = "png";
            if (!B.Is(h, 12, "IHDR")) return false;
            f.Info = B.U32B(h, 16) + " × " + B.U32B(h, 20);
            long p = f.Pos + 8; byte[] t = new byte[8];
            while (true)
            {
                if (c.Read(p, t, 0, 8) < 8) return false;
                long l = B.U32B(t, 0);
                bool letters = true;
                for (int i = 4; i < 8; i++) if (!(t[i] >= 'A' && t[i] <= 'Z' || t[i] >= 'a' && t[i] <= 'z')) letters = false;
                if (!letters || l > 1 << 30) { f.Size = p - f.Pos; f.Good = false; return f.Size > 4096; }
                p += 12 + l;
                if (B.Is(t, 4, "IEND")) { f.Size = p - f.Pos; f.Good = true; return true; }
            }
        }

        bool Gif(CarvedFile f)
        {
            f.Ext = "gif"; f.Info = B.U16(h, 6) + " × " + B.U16(h, 8);
            Rd r = new Rd(c, f.Pos + 13);
            if ((h[10] & 0x80) != 0) r.Skip(3L << ((h[10] & 7) + 1));
            bool img = false;
            while (true)
            {
                int x = r.Next();
                if (x == 0x3B) { f.Size = r.Pos - f.Pos; f.Good = img; return img; }
                if (x == 0x21) r.Next();
                else if (x == 0x2C)
                {
                    img = true; r.Skip(8); int fl = r.Next();
                    if ((fl & 0x80) != 0) r.Skip(3L << ((fl & 7) + 1));
                    r.Next();
                }
                else return Cut(f, r, img);
                int n; while ((n = r.Next()) > 0) r.Skip(n);
                if (n < 0 || r.Pos - f.Pos > 500L << 20) return Cut(f, r, img);
            }
        }

        bool Bmp(CarvedFile f)
        {
            f.Ext = "bmp"; f.Size = B.U32(h, 2);
            if (B.U32(h, 14) < 40) return false;
            long w = (int)B.U32(h, 18), hh = Math.Abs((long)(int)B.U32(h, 22)); int bpp = B.U16(h, 28);
            if (w <= 0 || w > 60000 || hh <= 0 || hh > 60000 || B.U16(h, 26) != 1 || bpp > 32) return false;
            f.Info = w + " × " + hh;
            if (B.U32(h, 30) == 0 || B.U32(h, 30) == 3)
            {
                long need = B.U32(h, 10) + (w * bpp + 31) / 32 * 4 * hh;
                if (f.Size < need || f.Size > need + 65536) return false;
            }
            f.Good = true; return true;
        }

        bool Tiff(CarvedFile f)
        {
            bool be = h[0] == 'M';
            long max = 8; string make = ""; bool dng = false; bool sane = false;
            Queue<long> q = new Queue<long>(); HashSet<long> seen = new HashSet<long>();
            q.Enqueue(U32E(h, 4, be));
            DateTime date = DateTime.MinValue;
            while (q.Count > 0 && seen.Count < 64)
            {
                long ifd = q.Dequeue();
                if (ifd < 8 || !seen.Add(ifd)) continue;
                byte[] cnt = c.ReadBytes(f.Pos + ifd, 2);
                if (cnt.Length < 2) return false;
                int n = U16E(cnt, 0, be);
                if (n == 0 || n > 1000) { if (seen.Count == 1) return false; continue; }
                byte[] d = c.ReadBytes(f.Pos + ifd + 2, n * 12 + 4);
                if (d.Length < n * 12 + 4) return false;
                max = Math.Max(max, ifd + 2 + n * 12 + 4);
                long[] off = null, len = null; long jo = 0, jl = 0;
                for (int i = 0; i < n; i++)
                {
                    int e = i * 12, tag = U16E(d, e, be), type = U16E(d, e + 2, be); long count = U32E(d, e + 4, be), val = U32E(d, e + 8, be);
                    int ts = type == 3 || type == 8 ? 2 : type == 4 || type == 9 || type == 11 || type == 13 ? 4 : type == 5 || type == 10 || type == 12 ? 8 : 1;
                    if (type == 0 || type > 18) { if (seen.Count == 1 && i == 0) return false; continue; }
                    long bytes = count * ts;
                    if (bytes > 4 && bytes < 1L << 31 && val < 1L << 32) max = Math.Max(max, val + bytes);
                    if (tag == 0x10F && count < 64) make = Ascii(bytes > 4 ? c.ReadBytes(f.Pos + val, (int)count) : new byte[0]);
                    else if (tag == 0xC612) dng = true;
                    else if (tag == 0x100 && f.Info == "") f.Info = (type == 3 ? U16E(d, e + 8, be) : val).ToString();
                    else if (tag == 0x101 && f.Info != "" && f.Info.IndexOf('×') < 0) f.Info += " × " + (type == 3 ? U16E(d, e + 8, be) : val);
                    else if (tag == 0x132 && date == DateTime.MinValue || tag == 0x9003) { DateTime x = ParseDate(Ascii(c.ReadBytes(f.Pos + val, 19))); if (x != DateTime.MinValue) date = x; }
                    else if (tag == 0x8769 || tag == 0x8825) q.Enqueue(val);
                    else if (tag == 0x14A) foreach (long x in Values(f.Pos, d, e, type, count, be)) q.Enqueue(x);
                    else if (tag == 0x111 || tag == 0x144) off = Values(f.Pos, d, e, type, count, be);
                    else if (tag == 0x117 || tag == 0x145) len = Values(f.Pos, d, e, type, count, be);
                    else if (tag == 0x201) jo = val;
                    else if (tag == 0x202) jl = val;
                }
                if (off != null && len != null)
                {
                    sane = true;
                    for (int i = 0; i < off.Length; i++) max = Math.Max(max, off[i] + len[Math.Min(i, len.Length - 1)]);
                }
                if (jo > 0 && jl > 0) { sane = true; max = Math.Max(max, jo + jl); }
                q.Enqueue(U32E(d, n * 12, be));
            }
            make = make.ToUpperInvariant();
            f.Ext = h[2] == 0x55 ? "rw2" : h[2] == 'R' ? "orf" : B.Is(h, 8, "CR") ? "cr2" : dng ? "dng" : make.StartsWith("NIKON") ? "nef" : make.StartsWith("SONY") ? "arw" : make.StartsWith("PENTAX") ? "pef" : "tif";
            f.Date = date; f.Size = max; f.Good = sane;
            return sane && max < 4L << 30 || h[2] != 42 && max > 100000;
        }
        long[] Values(long pos, byte[] d, int e, int type, long count, bool be)
        {
            int ts = type == 3 ? 2 : 4;
            if (count <= 0 || count > 200000) return new long[] { 0 };
            byte[] v; int o = 0;
            if (count * ts <= 4) { v = d; o = e + 8; }
            else { v = c.ReadBytes(pos + U32E(d, e + 8, be), (int)(count * ts)); if (v.Length < count * ts) return new long[] { 0 }; }
            long[] r = new long[count];
            for (int i = 0; i < count; i++) r[i] = ts == 2 ? U16E(v, o + 2 * i, be) : U32E(v, o + 4 * i, be);
            return r;
        }
        static int U16E(byte[] b, int o, bool be) { return be ? B.U16B(b, o) : B.U16(b, o); }
        static long U32E(byte[] b, int o, bool be) { return be ? B.U32B(b, o) : B.U32(b, o); }
        static string Ascii(byte[] b) { int n = Array.IndexOf(b, (byte)0); return Encoding.ASCII.GetString(b, 0, n < 0 ? b.Length : n); }

        bool Raf(CarvedFile f)
        {
            f.Ext = "raf";
            f.Size = Math.Max((long)B.U32B(h, 84) + B.U32B(h, 88), Math.Max((long)B.U32B(h, 92) + B.U32B(h, 96), (long)B.U32B(h, 100) + B.U32B(h, 104)));
            f.Good = f.Size > 100000; return f.Good;
        }

        bool Riff(CarvedFile f)
        {
            f.Ext = h[8] == 'A' ? "avi" : h[9] == 'A' ? "wav" : "webp";
            long s = B.U32(h, 4) + 8L; s += s & 1;
            if (s < 44) return false;
            if (f.Ext == "avi")
            {
                if (!B.Is(h, 12, "LIST")) return false;
                byte[] t = new byte[12];
                while (c.Read(f.Pos + s, t, 0, 12) == 12 && B.Is(t, 0, "RIFF") && B.Is(t, 8, "AVIX")) s += B.U32(t, 4) + 8L;
                f.Info = B.U32(h, 64) + " × " + B.U32(h, 68);
            }
            else if (f.Ext == "webp" && !B.Is(h, 12, "VP8")) return false;
            f.Size = s; f.Good = true; return true;
        }

        static readonly HashSet<string> Boxes = new HashSet<string> { "ftyp", "moov", "mdat", "free", "skip", "wide", "uuid", "meta", "moof", "mfra", "pnot", "sidx", "styp", "udta", "PICT", "pdin", "ssix", "prft", "emsg", "junk", "idat", "thum", "sefd", "mpvd", "wfpt", "beam", "inst" };
        bool Bmff(CarvedFile f)
        {
            long p = f.Pos; byte[] t = new byte[16]; bool moov = false, mdat = false, meta = false; string brand = "", all = "";
            while (true)
            {
                int n = c.Read(p, t, 0, 16);
                if (n < 8) break;
                long s = B.U32B(t, 0); string type = Latin(t, 4, 4);
                if (!Boxes.Contains(type)) break;
                if (s == 1) { if (n < 16) break; s = (long)B.U64B(t, 8); if (s < 16) break; }
                else if (s < 8) break;
                if (p + s > c.Length || s < 0) { p = c.Length; moov = false; break; }
                if (type == "ftyp")
                {
                    if (p != f.Pos) break;                              // hier beginnt schon die naechste Datei
                    byte[] x = c.ReadBytes(p + 8, (int)Math.Min(s - 8, 256)); all = Latin(x, 0, x.Length); brand = all.Length >= 4 ? all.Substring(0, 4) : "";
                }
                else if (type == "mdat") mdat = true;
                else if (type == "meta") meta = true;
                else if (type == "moov")
                {
                    if (moov) break;
                    moov = true;
                    byte[] x = c.ReadBytes(p + 8, 32);
                    if (B.Is(x, 4, "mvhd"))
                    {
                        long sec = x[8] == 1 ? (long)B.U64B(x, 12) : B.U32B(x, 12);
                        if (sec > 2500000000L && sec < 5000000000L) f.Date = new DateTime(1904, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(sec).ToLocalTime();
                    }
                }
                p += s;
            }
            f.Size = p - f.Pos;
            bool heif = brand == "heic" || brand == "heix" || brand == "hevc" || brand == "mif1" || brand == "msf1";
            f.Ext = heif ? (all.Contains("avif") ? "avif" : "heic") : brand == "avif" ? "avif" : brand == "crx " ? "cr3" : brand == "qt  " || brand == "" ? "mov" :
                brand == "M4A " || brand == "M4B " ? "m4a" : brand == "M4V " ? "m4v" : brand.StartsWith("3g") ? "3gp" : "mp4";
            f.Good = mdat && moov || meta && (heif || brand == "avif") && f.Size > 1000;
            return f.Good || mdat && f.Size > 65536 || moov && f.Size > 4096;
        }
        static string Latin(byte[] b, int o, int n) { StringBuilder s = new StringBuilder(n); for (int i = 0; i < n; i++) s.Append((char)b[o + i]); return s.ToString(); }

        static long VInt(byte[] b, ref int p, bool id)
        {
            if (p >= b.Length || b[p] == 0) return -1;
            int l = 1; while ((b[p] & 0x80 >> (l - 1)) == 0) l++;
            if (p + l > b.Length) return -1;
            long v = id ? b[p] : b[p] & (0x7F >> (l - 1)); bool ones = (b[p] & (0x7F >> (l - 1))) == (0x7F >> (l - 1));
            for (int i = 1; i < l; i++) { v = v << 8 | b[p + i]; if (b[p + i] != 0xFF) ones = false; }
            p += l; return !id && ones ? -2 : v;
        }
        bool Mkv(CarvedFile f)
        {
            int p = 4; long hs = VInt(h, ref p, false);
            if (hs < 4 || hs > 1000) return false;
            f.Ext = B.IndexOf(h, p, p + (int)hs, "webm") >= 0 ? "webm" : "mkv";
            p += (int)hs;
            while (p < 3000 && VInt(h, ref p, true) == 0xEC) { long v = VInt(h, ref p, false); if (v < 0) return false; p += (int)Math.Min(v, 4000); }
            if (p < 4 || p > 3500 || !B.Is(h, p - 4, "\u0018\u0053\u0080\u0067")) return false;
            long s = VInt(h, ref p, false);
            if (s > 0) { f.Size = p + s; f.Good = true; return true; }
            if (s != -2) return false;
            // Laenge nicht eingetragen (z. B. abgebrochene Aufnahme): Elemente einzeln durchgehen
            long q = f.Pos + p; byte[] t = new byte[16];
            while (c.Read(q, t, 0, 16) == 16)
            {
                int o = 0; long id = VInt(t, ref o, true);
                if (id != 0x1F43B675 && id != 0x114D9B74 && id != 0x1549A966 && id != 0x1654AE6B && id != 0x1C53BB6B && id != 0x1254C367 && id != 0xEC && id != 0xBF && id != 0xE7 && id != 0xA3 && id != 0xA0 && id != 0xAB && id != 0xA7) break;
                long l = VInt(t, ref o, false);
                q += o + (l == -2 ? 0 : Math.Max(l, 0));
            }
            f.Size = q - f.Pos; f.Good = false;
            return f.Size > 65536;
        }

        bool Mp3(CarvedFile f)
        {
            f.Ext = "mp3";
            long p = f.Pos;
            if (h[0] == 'I')
            {
                int l = h[6] << 21 | h[7] << 14 | h[8] << 7 | h[9];
                Id3(f, c.ReadBytes(f.Pos, Math.Min(l + 10, 65536)));
                p += 10 + l;
            }
            byte[] b = new byte[65536]; int n = 0, i = 0, frames = 0, junk = 0; long at = p;
            n = c.Read(at, b, 0, b.Length);
            while (true)
            {
                if (i + 4 > n)
                {
                    at += i; i = 0; n = c.Read(at, b, 0, b.Length);
                    if (n < 4) break;
                }
                int l = Mp3Frame(b, i);
                if (l > 0) { frames++; if (frames > 3) junk = 0; i += l; if (i > n) { at += i; i = 0; n = c.Read(at, b, 0, b.Length); if (n < 4) break; } continue; }
                if (frames == 0 && junk < 8192) { junk++; i++; continue; }      // Fuellbytes nach ID3
                break;
            }
            long end = at + Math.Min(i, Math.Max(n, 0));
            byte[] tag = c.ReadBytes(end, 128);
            if (tag.Length == 128 && B.Is(tag, 0, "TAG")) end += 128;
            f.Size = end - f.Pos; f.Good = frames > 200;
            return frames >= 40;
        }
        static void Id3(CarvedFile f, byte[] b)
        {
            int p = 10, v = b[3]; string title = "", artist = "";
            while (p + 10 < b.Length && b[p] >= 'A')
            {
                string id; int l, hd;
                if (v == 2) { id = Latin(b, p, 3); l = b[p + 3] << 16 | b[p + 4] << 8 | b[p + 5]; hd = 6; }
                else { id = Latin(b, p, 4); l = v == 4 ? b[p + 4] << 21 | b[p + 5] << 14 | b[p + 6] << 7 | b[p + 7] : (int)B.U32B(b, p + 4); hd = 10; }
                if (l <= 0 || p + hd + l > b.Length) break;
                if (id == "TIT2" || id == "TT2") title = Id3Text(b, p + hd, l); else if (id == "TPE1" || id == "TP1") artist = Id3Text(b, p + hd, l);
                p += hd + l;
            }
            f.Title = artist != "" && title != "" ? artist + " - " + title : title;
        }
        static string Id3Text(byte[] b, int o, int l)
        {
            int e = b[o]; o++; l--;
            string s = e == 1 && l >= 2 ? (b[o] == 0xFE ? Encoding.BigEndianUnicode : Encoding.Unicode).GetString(b, o + 2, l - 2) :
                e == 2 ? Encoding.BigEndianUnicode.GetString(b, o, l) : e == 3 ? Encoding.UTF8.GetString(b, o, l) : Encoding.GetEncoding(1252).GetString(b, o, l);
            int z = s.IndexOf('\0'); return (z >= 0 ? s.Substring(0, z) : s).Trim();
        }

        static byte Crc8(byte[] b, int o, int n)
        {
            int r = 0;
            for (int i = 0; i < n; i++) { r ^= b[o + i]; for (int k = 0; k < 8; k++) r = (r & 0x80) != 0 ? r << 1 ^ 7 : r << 1; r &= 0xFF; }
            return (byte)r;
        }
        bool Flac(CarvedFile f)
        {
            f.Ext = "flac";
            int maxFrame = h[15] << 16 | h[16] << 8 | h[17]; if (maxFrame == 0) maxFrame = 65536;
            long p = f.Pos + 4; byte[] t = new byte[4]; bool lastBlock = false;
            for (int i = 0; i < 128 && !lastBlock; i++)
            {
                if (c.Read(p, t, 0, 4) < 4 || (t[0] & 0x7F) > 6) return false;
                lastBlock = (t[0] & 0x80) != 0; p += 4 + (t[1] << 16 | t[2] << 8 | t[3]);
            }
            byte[] b = new byte[1 << 18]; long lastFrame = -1, at = p; int frames = 0;
            while (true)
            {
                int n = c.Read(at, b, 0, b.Length); bool found = false;
                for (int i = 0; i + 16 < n; i++)
                {
                    if (b[i] != 0xFF || (b[i + 1] & 0xFC) != 0xF8 || (b[i + 2] & 0xF0) == 0 || (b[i + 3] & 1) != 0) continue;
                    int hl = 4, u = b[i + 4]; hl += u < 0x80 ? 1 : u < 0xE0 ? 2 : u < 0xF0 ? 3 : u < 0xF8 ? 4 : u < 0xFC ? 5 : u < 0xFE ? 6 : 7;
                    int bsz = b[i + 2] >> 4, srt = b[i + 2] & 15; if (bsz == 6) hl++; else if (bsz == 7) hl += 2;
                    if (srt == 12) hl++; else if (srt == 13 || srt == 14) hl += 2;
                    if (i + hl >= n || Crc8(b, i, hl) != b[i + hl]) continue;
                    if (lastFrame >= 0 && at + i - lastFrame > maxFrame + 4096) { found = false; break; }
                    lastFrame = at + i; frames++; found = true; i += hl;
                }
                if (!found || n < b.Length || at - f.Pos > 2L << 30) break;
                at = lastFrame + 1;
            }
            if (frames < 5) return false;
            byte[] tail = c.ReadBytes(lastFrame, maxFrame); int e = tail.Length;
            while (e > 0 && tail[e - 1] == 0) e--;
            f.Size = lastFrame + e - f.Pos; f.Good = true; return true;
        }

        bool Ogg(CarvedFile f)
        {
            f.Ext = B.IndexOf(h, 0, 200, "OpusHead") >= 0 ? "opus" : B.IndexOf(h, 0, 200, "theora") >= 0 ? "ogv" : "ogg";
            long p = f.Pos; byte[] t = new byte[27 + 255]; int pages = 0;
            while (true)
            {
                int n = c.Read(p, t, 0, t.Length);
                if (n < 28 || !B.Is(t, 0, "OggS") || t[4] != 0) break;
                int segs = t[26], l = 27 + segs; for (int i = 0; i < segs && 27 + i < n; i++) l += t[27 + i];
                p += l; pages++;
            }
            f.Size = p - f.Pos; f.Good = pages > 3; return pages > 1;
        }

        bool Pdf(CarvedFile f)
        {
            f.Ext = "pdf";
            int lin = B.IndexOf(h, 0, 1024, "/Linearized");
            if (lin >= 0)
            {
                int l = B.IndexOf(h, lin, Math.Min(lin + 400, h.Length), "/L ");
                long v = 0; if (l > 0) for (int i = l + 3; i < h.Length && h[i] >= '0' && h[i] <= '9' && v < 1L << 40; i++) v = v * 10 + h[i] - '0';
                if (v > 1000 && v < 4L << 30)
                {
                    byte[] e = c.ReadBytes(f.Pos + v - 32, 32);
                    if (B.IndexOf(e, 0, e.Length, "%%EOF") >= 0) { f.Size = v; f.Good = true; return true; }
                }
            }
            byte[] b = new byte[1 << 20]; long at = f.Pos, last = -1; int keep = 0;
            while (at - f.Pos < 1L << 30)
            {
                int n = c.Read(at, b, 0, b.Length);
                if (n <= 0) break;
                int from = 0;
                while (true)
                {
                    int e = B.IndexOf(b, from, n, "%%EOF");
                    if (e < 0) break;
                    int x = e + 5; if (x < n && b[x] == '\r') x++; if (x < n && b[x] == '\n') x++;
                    last = at + x;
                    // Danach nur noch Nullen bis zum Sektorende: hier ist die Datei zu Ende
                    long sec = (last + 511) / 512 * 512; int z = x; while (z < n && at + z < sec && b[z] == 0) z++;
                    if (at + z >= sec && z > x) { f.Size = last - f.Pos; f.Good = true; return true; }
                    from = x;
                }
                // Neue Datei oder lange Leere nach dem letzten Ende: abschliessen
                long tested = at;
                if (last >= 0 && at + n - last > 8 << 20) break;
                if (at > f.Pos && Empty(b, n) && (last >= 0 || ++keep > 4)) break;
                at += n - 8; if (n < b.Length) break;
            }
            if (last < 0) return false;
            f.Size = last - f.Pos; f.Good = true; return true;
        }
        static bool Empty(byte[] b, int n) { for (int i = 0; i < n; i += 61) if (b[i] != 0) return false; return true; }

        bool Zip(CarvedFile f)
        {
            long p = f.Pos; byte[] t = new byte[46]; List<string> names = new List<string>(); string mime = "";
            bool central = false; f.Ext = "zip";
            while (c.Read(p, t, 0, 46) >= 30)
            {
                if (B.Is(t, 0, "PK\u0003\u0004"))
                {
                    int fl = B.U16(t, 6), nl = B.U16(t, 26), xl = B.U16(t, 28); long cs = B.U32(t, 18);
                    string nm = names.Count < 400 || mime == "" && names.Count == 0 ? Encoding.UTF8.GetString(c.ReadBytes(p + 30, nl)) : null;
                    if (nm != null) names.Add(nm);
                    if (nm == "mimetype" && cs < 200) mime = Encoding.ASCII.GetString(c.ReadBytes(p + 30 + nl + xl, (int)cs));
                    if (cs == 0xFFFFFFFF && xl >= 20)
                    {
                        byte[] x = c.ReadBytes(p + 30 + nl, xl);
                        for (int o = 0; o + 4 <= x.Length; o += 4 + B.U16(x, o + 2)) if (B.U16(x, o) == 1 && B.U16(x, o + 2) >= 16 && o + 20 <= x.Length) cs = B.I64(x, o + 12);
                    }
                    p += 30 + nl + xl + cs;
                    if ((fl & 8) != 0)
                    {
                        // Groesse steht erst hinter den Daten: naechste Kennung suchen
                        if (cs == 0) { p = FindPk(p, f.Pos); if (p < 0) break; }
                        else { c.Read(p, t, 0, 4); p += B.Is(t, 0, "PK\u0007\u0008") ? 16 : 12; }
                    }
                }
                else if (B.Is(t, 0, "PK\u0007\u0008")) { c.Read(p + 16, t, 0, 4); p += t[0] == 'P' && t[1] == 'K' ? 16 : 24; }
                else if (B.Is(t, 0, "PK\u0001\u0002")) { central = true; p += 46 + B.U16(t, 28) + B.U16(t, 30) + B.U16(t, 32); }
                else if (B.Is(t, 0, "PK\u0006\u0006")) p += 12 + B.I64(t, 4);
                else if (B.Is(t, 0, "PK\u0006\u0007")) p += 20;
                else if (B.Is(t, 0, "PK\u0005\u0006")) 
                {
                    long cdSize = B.U32(t, 12), cdOff = B.U32(t, 16);
                    if (cdOff != 0xFFFFFFFF && cdOff + cdSize != p - f.Pos) { p = FindPk(p + 4, f.Pos); if (p < 0) break; continue; }   // Ende eines eingebetteten Archivs
                    p += 22 + B.U16(t, 20); f.Good = central || names.Count == 0; break;
                }
                else break;
                if (p - f.Pos > 64L << 30 || p > c.Length) return false;
            }
            f.Size = (p < 0 ? c.Length : p) - f.Pos;
            foreach (string n in names)
            {
                if (n == null) continue;
                if (n.StartsWith("word/")) f.Ext = "docx"; else if (n.StartsWith("xl/")) f.Ext = "xlsx"; else if (n.StartsWith("ppt/")) f.Ext = "pptx";
                else if (n.StartsWith("visio/")) f.Ext = "vsdx"; else if (n == "AndroidManifest.xml") f.Ext = "apk"; else if (n == "META-INF/MANIFEST.MF" && f.Ext == "zip") f.Ext = "jar"; else continue;
                if (f.Ext != "jar") break;
            }
            if (mime.Contains("epub")) f.Ext = "epub"; else if (mime.Contains("opendocument.text")) f.Ext = "odt";
            else if (mime.Contains("opendocument.spreadsheet")) f.Ext = "ods"; else if (mime.Contains("opendocument.presentation")) f.Ext = "odp"; else if (mime.Contains("opendocument.graphics")) f.Ext = "odg";
            return f.Good || p > 0 && f.Size > 1024;
        }
        long FindPk(long p, long start)
        {
            byte[] b = new byte[1 << 18];
            while (p - start < 4L << 30)
            {
                int n = c.Read(p, b, 0, b.Length);
                if (n < 8) return -1;
                for (int i = 0; ; i++)
                {
                    i = B.IndexOf(b, i, n, "PK");
                    if (i < 0 || i + 4 > n) break;
                    int k = b[i + 2] | b[i + 3] << 8;
                    if (k == 0x0807 || k == 0x0403 || k == 0x0201 || k == 0x0605 || k == 0x0606) return p + i;
                }
                if (Empty(b, n)) return -1;
                p += n - 4; if (n < b.Length) return -1;
            }
            return -1;
        }

        bool Ole(CarvedFile f)
        {
            int sh = B.U16(h, 30); if (sh != 9 && sh != 12) return false;
            int ss = 1 << sh; long nFat = B.U32(h, 44), dir = B.U32(h, 48), dif = B.U32(h, 68);
            if (nFat == 0 || nFat > 200000 || dir > 0xFFFFFFF0) return false;
            List<long> fat = new List<long>();
            for (int i = 0; i < 109 && fat.Count < nFat; i++) { uint v = B.U32(h, 76 + 4 * i); if (v < 0xFFFFFFFA) fat.Add(v); }
            for (int g = 0; fat.Count < nFat && dif < 0xFFFFFFFA && g < 5000; g++)
            {
                byte[] d = c.ReadBytes(f.Pos + (dif + 1) * ss, ss); if (d.Length < ss) return false;
                for (int i = 0; i < ss / 4 - 1 && fat.Count < nFat; i++) { uint v = B.U32(d, 4 * i); if (v < 0xFFFFFFFA) fat.Add(v); }
                dif = B.U32(d, ss - 4);
            }
            long max = 0; int per = ss / 4; bool marks = true;
            for (int i = 0; i < fat.Count; i++)
            {
                max = Math.Max(max, fat[i]);
                if ((long)i * per > max + 200000 && i < fat.Count - 2) continue;
                byte[] d = c.ReadBytes(f.Pos + (fat[i] + 1) * ss, ss); if (d.Length < ss) { marks = false; break; }
                for (int k = per - 1; k >= 0; k--) if (B.U32(d, 4 * k) != 0xFFFFFFFF) { max = Math.Max(max, (long)i * per + k); break; }
                if (fat[i] / per == i && B.U32(d, (int)(fat[i] % per) * 4) != 0xFFFFFFFD) marks = false;
            }
            f.Size = (max + 2) * ss; f.Good = marks; f.Ext = "doc";
            if (f.Size > 4L << 30) return false;
            byte[] e = c.ReadBytes(f.Pos + (dir + 1) * ss, Math.Max(ss, 2048));
            string names = "";
            for (int o = 0; o + 128 <= e.Length; o += 128) { int l = B.U16(e, o + 64); if (l >= 2 && l <= 64) names += Encoding.Unicode.GetString(e, o, l - 2) + "|"; }
            if (names.Contains("WordDocument")) f.Ext = "doc"; else if (names.Contains("Workbook") || names.Contains("Book|")) f.Ext = "xls";
            else if (names.Contains("PowerPoint")) f.Ext = "ppt"; else if (names.Contains("__")) f.Ext = "msg"; else if (names.Contains("VisioDocument")) f.Ext = "vsd";
            else if (names.Contains("Catalog") || names.Contains("CONTENTS")) f.Ext = "ole"; else f.Ext = "ole";
            return names != "";
        }

        bool Rar(CarvedFile f)
        {
            f.Ext = "rar"; long p; byte[] t = new byte[64]; int blocks = 0;
            if (h[6] == 0)
            {
                p = f.Pos + 7;
                while (c.Read(p, t, 0, 64) >= 7)
                {
                    int type = t[2], fl = B.U16(t, 3); long s = B.U16(t, 5);
                    if (type < 0x72 || type > 0x7B || s < 7) break;
                    if ((fl & 0x8000) != 0) { s += B.U32(t, 7); if ((fl & 0x100) != 0 && type == 0x74) s += (long)B.U32(t, 32) << 32; }
                    p += s; blocks++;
                    if (type == 0x7B) { f.Good = true; break; }
                }
            }
            else
            {
                p = f.Pos + 8;
                while (c.Read(p, t, 0, 64) >= 12)
                {
                    int o = 4; long hs = V7(t, ref o); int hsEnd = o; long type = V7(t, ref o), fl = V7(t, ref o);
                    if (hs < 2 || hs > 2 << 20 || type < 1 || type > 5) break;
                    if ((fl & 1) != 0) V7(t, ref o);
                    long data = (fl & 2) != 0 ? V7(t, ref o) : 0;
                    p += hsEnd + hs + data; blocks++;
                    if (type == 5) { f.Good = true; break; }
                }
            }
            f.Size = p - f.Pos; return blocks > 1;
        }
        static long V7(byte[] b, ref int o) { long v = 0; for (int s = 0; s < 63 && o < b.Length; s += 7) { byte x = b[o++]; v |= (long)(x & 0x7F) << s; if (x < 0x80) break; } return v; }

        bool Psd(CarvedFile f)
        {
            f.Ext = "psd"; int ch = B.U16B(h, 12); long hh = B.U32B(h, 14), w = B.U32B(h, 18); int depth = B.U16B(h, 22);
            if (ch < 1 || ch > 56 || hh < 1 || hh > 30000 || w < 1 || w > 30000) return false;
            f.Info = w + " × " + hh;
            long p = f.Pos + 26; byte[] t = new byte[4];
            for (int i = 0; i < 3; i++) { if (c.Read(p, t, 0, 4) < 4) return false; p += 4 + (long)B.U32B(t, 0); }
            if (c.Read(p, t, 0, 2) < 2) return false; p += 2;
            int comp = B.U16B(t, 0);
            if (comp == 0) p += ch * hh * ((w * depth + 7) / 8);
            else if (comp == 1)
            {
                byte[] rc = c.ReadBytes(p, (int)Math.Min(ch * hh * 2, 1 << 26)); long s = rc.Length; for (int i = 0; i + 1 < rc.Length; i += 2) s += B.U16B(rc, i);
                p += s;
            }
            else return false;
            f.Size = p - f.Pos; f.Good = true; return true;
        }

        bool Rtf(CarvedFile f)
        {
            f.Ext = "rtf"; Rd r = new Rd(c, f.Pos); int depth = 0;
            while (r.Pos - f.Pos < 200L << 20)
            {
                int x = r.Next();
                if (x <= 0) return false;
                if (x == '\\') { if (r.Next() < 0) return false; }
                else if (x == '{') depth++;
                else if (x == '}' && --depth == 0) { f.Size = r.Pos - f.Pos; f.Good = true; return true; }
            }
            return false;
        }

        bool Asf(CarvedFile f)
        {
            long hs = B.I64(h, 16); if (hs < 30 || hs > 16 << 20) return false;
            byte[] b = c.ReadBytes(f.Pos, (int)hs); int p = 30; f.Ext = "wma";
            while (p + 24 <= b.Length)
            {
                long s = B.I64(b, p + 16); if (s < 24 || s > b.Length - p) break;
                if (B.U32(b, p) == 0x8CABDCA1 && s >= 48) { f.Size = B.I64(b, p + 40); long ft = B.I64(b, p + 48); f.Date = Ntfs.Time(ft); }
                if (B.U32(b, p) == 0xB7DC0791 && s >= 40 && B.U32(b, p + 24) == 0xBC19EFC0) f.Ext = "wmv";
                p += (int)s;
            }
            f.Good = f.Size > hs; return f.Good;
        }

        bool Ts(CarvedFile f)
        {
            int ps = h[0] == 0x47 && h[188] == 0x47 && h[376] == 0x47 ? 188 : 192, so = ps == 192 ? 4 : 0;
            f.Ext = ps == 192 ? "mts" : "ts";
            long step = (1 << 20) / ps * ps, good = 0; byte[] b = new byte[ps * 8];
            while (Sync(f.Pos + good + step, b, ps, so)) { good += step; if (good > 64L << 30) break; }
            long lo = good / ps, hi = (good + step) / ps;                       // Ende genau eingrenzen
            while (lo + 1 < hi) { long m = (lo + hi) / 2; if (c.Read(f.Pos + m * ps, b, 0, ps) == ps && b[so] == 0x47) lo = m; else hi = m; }
            f.Size = (lo + 1) * ps; f.Good = f.Size > 1 << 20;
            return f.Size > 256 * 1024;
        }
        bool Sync(long p, byte[] b, int ps, int so)
        {
            if (c.Read(p, b, 0, b.Length) < b.Length) return false;
            for (int i = 0; i < 8; i++) if (b[i * ps + so] != 0x47) return false;
            return true;
        }

        bool Ps(CarvedFile f)
        {
            f.Ext = "mpg"; long p = f.Pos; byte[] t = new byte[16]; int packs = 0; bool dvd = true;
            while (p - f.Pos < 16L << 30 && c.Read(p, t, 0, 16) == 16 && t[0] == 0 && t[1] == 0 && t[2] == 1)
            {
                int id = t[3];
                if (id == 0xBA)
                {
                    if ((p - f.Pos) % 2048 != 0) dvd = false;
                    packs++;
                    if (dvd && packs == 64)
                    {
                        // DVD-Aufbau mit festen 2-KB-Bloecken: in grossen Schritten vorwaerts
                        f.Ext = "vob"; long s = 1 << 20;
                        while (s >= 2048) { byte[] q = new byte[4]; if (c.Read(p + s, q, 0, 4) == 4 && B.U32(q, 0) == 0xBA010000) { p += s; if (p - f.Pos > 16L << 30) break; } else s /= 2; }
                        f.Size = p + 2048 - f.Pos; f.Good = true; return true;
                    }
                    p += (t[4] & 0xC0) == 0x40 ? 14 + (t[13] & 7) : 12;
                }
                else if (id == 0xB9) { p += 4; f.Good = true; break; }
                else if (id >= 0xBB) p += 6 + B.U16B(t, 4);
                else break;
            }
            f.Size = p - f.Pos; f.Good |= packs > 200; return packs > 50;
        }
    }
}
