using System;
using System.Collections.Generic;
using System.Text;

namespace Datino
{
    /// <summary>Dateieintrag aus einem FAT- oder exFAT-Ordner.</summary>
    public class DirEntry
    {
        public long Pos;                 // Lage des Eintrags auf dem Datentraeger
        public string Name;
        public bool IsDir, Deleted, Contiguous, ExFat;
        public uint Cluster;
        public long Size, ValidSize = -1;
        public DateTime Created, Modified;
        public Run[] KnownRuns;          // gesetzt, wenn die Datei im aktuellen Dateisystem existiert
        public bool Exists, Walked;      // Walked: vom heutigen Dateisystem aus erreichbar
        public bool LongName;
        public DirEntry Parent;          // vom aktuellen Dateisystem bekannt
        public bool InRoot;
        public FatDir Owner;             // FAT: Ordner, in dem der Eintrag gefunden wurde
    }

    /// <summary>Ein FAT-Unterordner, erkannt an seinen Eintraegen "." und "..". Self = 0: Stueck eines Ordners ohne diesen Anfang.</summary>
    public class FatDir
    {
        public long Pos;
        public uint Self, Parent;
        public bool Root;
        public List<DirEntry> Entries = new List<DirEntry>();
    }

    public static class Fat
    {
        static readonly char[] Oem = BuildOem();
        static char[] BuildOem()
        {
            byte[] b = new byte[256]; for (int i = 0; i < 256; i++) b[i] = (byte)i;
            char[] c;
            try { c = Encoding.GetEncoding(850).GetChars(b); }
            catch (ArgumentException) { c = Encoding.GetEncoding(1252).GetChars(b); }
            return c.Length == 256 ? c : Encoding.ASCII.GetChars(b);
        }

        public static DateTime DosTime(int d, int t)
        {
            int y = 1980 + (d >> 9), m = d >> 5 & 15, day = d & 31, h = t >> 11, mi = t >> 5 & 63, s = (t & 31) * 2;
            if (m < 1 || m > 12 || day < 1 || day > DateTime.DaysInMonth(y, m) || h > 23 || mi > 59 || s > 59) return DateTime.MinValue;
            return new DateTime(y, m, day, h, mi, s);
        }

        static bool NameOk(byte[] b, int o)
        {
            for (int i = 0; i < 11; i++)
            {
                byte c = b[o + i];
                if (i == 0 && (c == 0xE5 || c == 5)) continue;
                if (c < 0x20 || c == '"' || c == '*' || c == '/' || c == ':' || c == '<' || c == '>' || c == '?' || c == '\\' || c == '|' || c == '.' || c == 0x7F) return false;
                if (c >= 'a' && c <= 'z') return false;
            }
            return b[o] != 0x20;
        }

        /// <summary>Prueft auf den Anfang eines Unterordners (".", "..") und liefert dessen Clusternummern.</summary>
        public static bool IsDirStart(byte[] b, int o, out uint self, out uint parent)
        {
            self = parent = 0;
            if (b[o] != '.' || b[o + 1] != ' ' || b[o + 32] != '.' || b[o + 33] != '.' || b[o + 34] != ' ') return false;
            for (int i = 2; i < 11; i++) if (b[o + i] != ' ') return false;
            for (int i = 35; i < 43; i++) if (b[o + i] != ' ') return false;
            if ((b[o + 11] & 0xD8) != 0x10 || (b[o + 43] & 0xD8) != 0x10) return false;
            self = (uint)(B.U16(b, o + 26) | B.U16(b, o + 20) << 16);
            parent = (uint)(B.U16(b, o + 58) | B.U16(b, o + 52) << 16);
            return self >= 2 && self < 0x0FFFFFF7 && parent < 0x0FFFFFF7 && B.U32(b, o + 28) == 0;
        }

        /// <summary>Liest Ordnereintraege. Rueckgabe true, wenn das Ende des Ordners erreicht wurde.</summary>
        public static bool ParseDir(byte[] b, int from, int to, long posOfZero, bool stopAtDot, List<DirEntry> list) { int end; return ParseDir(b, from, to, posOfZero, stopAtDot, list, out end); }
        public static bool ParseDir(byte[] b, int from, int to, long posOfZero, bool stopAtDot, List<DirEntry> list, out int end)
        {
            string[] lfn = new string[21]; int lfnCount = 0; int lfnSum = -1; List<string> del = new List<string>();
            end = to;
            for (int o = from; o + 32 <= to; o += 32)
            {
                byte c = b[o]; end = o;
                if (c == 0) return true;
                byte attr = b[o + 11];
                if (attr == 0x0F && b[o + 26] == 0 && b[o + 27] == 0)
                {
                    StringBuilder sb = new StringBuilder(13);
                    for (int i = 0; i < 13; i++)
                    {
                        int q = o + (i < 5 ? 1 + 2 * i : i < 11 ? 14 + 2 * (i - 5) : 28 + 2 * (i - 11));
                        int ch = B.U16(b, q);
                        if (ch == 0 || ch == 0xFFFF) break;
                        sb.Append((char)ch);
                    }
                    if (c == 0xE5) { del.Add(sb.ToString()); lfnSum = b[o + 13]; }
                    else
                    {
                        int n = c & 0x1F;
                        if ((c & 0x40) != 0) { lfnCount = n; lfnSum = b[o + 13]; Array.Clear(lfn, 0, lfn.Length); }
                        if (n >= 1 && n <= 20) lfn[n] = sb.ToString();
                    }
                    continue;
                }
                if (stopAtDot && c == '.') return true;
                if (c == '.') { lfnCount = 0; del.Clear(); continue; }
                if ((attr & 0xC0) != 0 || !NameOk(b, o)) return true;      // kein Ordnerinhalt mehr
                bool deleted = c == 0xE5;
                string ln = null;
                if (deleted && del.Count > 0) { del.Reverse(); ln = string.Concat(del.ToArray()); }
                else if (!deleted && lfnCount > 0)
                {
                    int sum = 0;
                    for (int i = 0; i < 11; i++) sum = ((sum & 1) << 7) + (sum >> 1) + b[o + i] & 0xFF;
                    if (sum == lfnSum)
                    {
                        StringBuilder sb = new StringBuilder();
                        for (int i = 1; i <= lfnCount && i <= 20; i++) sb.Append(lfn[i]);
                        ln = sb.ToString();
                    }
                }
                lfnCount = 0; del.Clear();
                if ((attr & 8) != 0) continue;                              // Datentraegername
                DirEntry e = new DirEntry
                {
                    Pos = posOfZero + o, IsDir = (attr & 0x10) != 0, Deleted = deleted,
                    Cluster = (uint)(B.U16(b, o + 26) | B.U16(b, o + 20) << 16), Size = B.U32(b, o + 28),
                    Created = DosTime(B.U16(b, o + 16), B.U16(b, o + 14)), Modified = DosTime(B.U16(b, o + 24), B.U16(b, o + 22))
                };
                e.LongName = !string.IsNullOrEmpty(ln); e.Name = e.LongName ? ln : ShortName(b, o);
                if (e.Cluster >= 0x0FFFFFF7 || e.IsDir && e.Size != 0) return true;
                list.Add(e);
            }
            end = to; return false;
        }

        /// <summary>Besteht der Sektor nur aus Ordnereintraegen? So werden Fortsetzungen grosser Ordner erkannt, die kein "." am Anfang haben.</summary>
        public static bool LooksLikeDir(byte[] b, int o)
        {
            int good = 0, files = 0;
            for (int p = o; p < o + 512; p += 32)
            {
                byte c = b[p], attr = b[p + 11];
                if (c == 0) { for (int i = p; i < o + 512; i++) if (b[i] != 0) return false; break; }
                if (attr == 0x0F)
                {
                    int n = c & 0x1F;
                    if (b[p + 12] != 0 || b[p + 26] != 0 || b[p + 27] != 0 || c != 0xE5 && (n < 1 || n > 20 || (c & 0xA0) != 0)) return false;
                }
                else
                {
                    if ((attr & 0xC0) != 0 || (b[p + 12] & 0xE7) != 0 || !NameOk(b, p) || b[p + 21] > 0x0F) return false;
                    int d = B.U16(b, p + 24); if (DosTime(d, 0) == DateTime.MinValue && !(d == 0 && B.U16(b, p + 16) == 0)) return false;
                    if ((attr & 0x10) != 0 && B.U32(b, p + 28) != 0) return false;
                    files++;
                }
                good++;
            }
            return files >= 1 && good >= 2 || good == 16;
        }

        /// <summary>
        /// Passt der Clusteranfang head als Fortsetzung hinter das Clusterende tail? 1 = ein zerteilter Eintrag ergibt mit gueltiger
        /// Pruefsumme genau einen Namen (first), 0 = keiner der beiden ist zerteilt, -1 = passt nicht.
        /// </summary>
        public static int Joins(byte[] tail, byte[] head, out DirEntry first)
        {
            first = null; int k = 0, o = tail.Length - 32;
            for (; o >= 0 && tail[o + 11] == 0x0F && tail[o] != 0xE5; o -= 32) { k++; if ((tail[o] & 0x40) != 0) break; }
            bool cont = head[11] == 0x0F && head[0] != 0xE5 && (head[0] & 0x40) == 0;
            if (k == 0) return cont ? -1 : 0;
            int next = (tail[tail.Length - 32] & 0x1F) - 1;
            if (next > 0 ? !cont || head[0] != next : head[11] == 0x0F) return -1;
            byte[] x = new byte[k * 32 + head.Length]; Buffer.BlockCopy(tail, tail.Length - k * 32, x, 0, k * 32); Buffer.BlockCopy(head, 0, x, k * 32, head.Length);
            List<DirEntry> l = new List<DirEntry>(); ParseDir(x, 0, x.Length, -k * 32, true, l);
            if (l.Count == 0 || !l[0].LongName || l[0].Pos != next * 32) return -1;
            first = l[0]; return 1;
        }

        /// <summary>Wie Joins, fuer exFAT: der zerteilte Eintragssatz ist nur zusammen vollstaendig.</summary>
        public static int JoinsExFat(byte[] tail, byte[] head, out DirEntry first)
        {
            first = null; int o = tail.Length - 32; bool cont = (head[0] & 0x7F) >= 0x40 && (head[0] & 0x7F) <= 0x41;
            while (o >= 0 && (tail[o] & 0x7F) != 5) o -= 32;
            int have = tail.Length - o;
            if (o < 0 || 32 * (tail[o + 1] + 1) <= have) return cont ? -1 : 0;
            if (!cont && have > 32) return -1;
            byte[] x = new byte[have + head.Length]; Buffer.BlockCopy(tail, o, x, 0, have); Buffer.BlockCopy(head, 0, x, have, head.Length);
            first = ParseExFat(x, 0, x.Length, 0); return first == null ? -1 : 1;
        }

        static string ShortName(byte[] b, int o)
        {
            StringBuilder sb = new StringBuilder(12);
            for (int i = 0; i < 8; i++) sb.Append(i == 0 && b[o] == 0xE5 ? '_' : i == 0 && b[o] == 5 ? Oem[0xE5] : Oem[b[o + i]]);
            string n = sb.ToString().TrimEnd(' ');
            sb.Length = 0; for (int i = 8; i < 11; i++) sb.Append(Oem[b[o + i]]);
            string x = sb.ToString().TrimEnd(' ');
            if ((b[o + 12] & 8) != 0) n = n.ToLowerInvariant();
            if ((b[o + 12] & 16) != 0) x = x.ToLowerInvariant();
            return x == "" ? n : n + "." + x;
        }

        /// <summary>Liest einen exFAT-Eintragssatz (Datei + Stream + Name) und prueft dessen Pruefsumme.</summary>
        public static DirEntry ParseExFat(byte[] b, int o, int avail, long pos)
        {
            if (avail < 96 || (b[o] & 0x7F) != 5 || (b[o + 32] & 0x7F) != 0x40 || (b[o + 64] & 0x7F) != 0x41) return null;
            int sec = b[o + 1];
            if (sec < 2 || sec > 18 || avail < 32 * (sec + 1)) return null;
            bool del = (b[o] & 0x80) == 0;
            int nl = b[o + 35];
            if (nl == 0 || (nl + 14) / 15 > sec - 1) return null;
            int sum = 0;
            for (int i = 0; i < 32 * (sec + 1); i++)
            {
                if (i == 2 || i == 3) continue;
                int v = b[o + i];
                if (i % 32 == 0) v |= 0x80;                                 // bei geloeschten Eintraegen ist nur dieses Bit entfernt
                sum = ((sum & 1) << 15) + (sum >> 1) + v & 0xFFFF;
            }
            if (sum != B.U16(b, o + 2)) return null;
            StringBuilder sb = new StringBuilder(nl);
            for (int i = 0; i < nl; i++) sb.Append((char)B.U16(b, o + 64 + 32 * (i / 15) + 2 + 2 * (i % 15)));
            return new DirEntry
            {
                Pos = pos, ExFat = true, Deleted = del, Name = sb.ToString(),
                IsDir = (B.U16(b, o + 4) & 0x10) != 0,
                Created = DosTime(B.U16(b, o + 10), B.U16(b, o + 8)), Modified = DosTime(B.U16(b, o + 14), B.U16(b, o + 12)),
                Contiguous = (b[o + 33] & 2) != 0,
                ValidSize = B.I64(b, o + 40), Cluster = B.U32(b, o + 52), Size = B.I64(b, o + 56)
            };
        }
    }

    /// <summary>Lage der Zuordnungseinheiten: Position = Base + Einheit * ClusterSize.</summary>
    public class Geometry
    {
        public Origin Kind;
        public long Base;
        public int ClusterSize;
        public long VolStart, VolLength;
        public long MftPos = -1, FatPos = -1; public long FatLen; public uint RootCluster; public int FatBits;
        public long RootPos = -1; public int RootLen;
        public long ClusterCount;

        public long PosOf(long unit) { return Base + unit * ClusterSize; }

        /// <summary>Erkennt einen Bootsektor. backup: liegt am Ende (NTFS) bzw. in Sektor 6/12.</summary>
        public static Geometry FromBoot(byte[] b, int o, long pos)
        {
            if (o + 512 > b.Length || b[o + 510] != 0x55 || b[o + 511] != 0xAA) return null;
            if (B.Is(b, o + 3, "NTFS    "))
            {
                int bps = B.U16(b, o + 11), spc = b[o + 13];
                if (bps < 512 || bps > 4096 || (bps & bps - 1) != 0) return null;
                long cs = spc > 0x80 ? (long)bps << (256 - spc) : (long)bps * spc;
                if (cs < 512 || cs > 2 << 20 || (cs & cs - 1) != 0) return null;
                long total = B.I64(b, o + 40) * bps, mft = B.I64(b, o + 48) * cs;
                if (total <= 0 || mft <= 0 || mft > total) return null;
                return new Geometry { Kind = Origin.Ntfs, VolStart = pos, Base = pos, ClusterSize = (int)cs, VolLength = total, MftPos = pos + mft, ClusterCount = total / cs };
            }
            if (B.Is(b, o + 3, "EXFAT   "))
            {
                int bs = b[o + 108], cs = b[o + 109];
                if (bs < 9 || bs > 12 || cs > 25 - bs) return null;
                long bps = 1L << bs; int c = 1 << (bs + cs);
                long heap = B.U32(b, o + 88) * bps;
                return new Geometry
                {
                    Kind = Origin.ExFat, VolStart = pos, ClusterSize = c, VolLength = B.I64(b, o + 72) * bps,
                    Base = pos + heap - 2L * c, FatPos = pos + B.U32(b, o + 80) * bps, FatLen = B.U32(b, o + 84) * bps,
                    RootCluster = B.U32(b, o + 96), ClusterCount = B.U32(b, o + 92), FatBits = 32
                };
            }
            if (b[o] == 0xEB || b[o] == 0xE9)
            {
                int bps = B.U16(b, o + 11), spc = b[o + 13], res = B.U16(b, o + 14), nf = b[o + 16], re = B.U16(b, o + 17);
                if (bps < 512 || bps > 4096 || (bps & bps - 1) != 0 || spc == 0 || (spc & spc - 1) != 0 || res == 0 || nf < 1 || nf > 2 || b[o + 21] < 0xF0) return null;
                long tot = B.U16(b, o + 19); if (tot == 0) tot = B.U32(b, o + 32);
                long fs = B.U16(b, o + 22); bool f32 = fs == 0; if (f32) fs = B.U32(b, o + 36);
                if (fs == 0 || tot == 0) return null;
                long rootSec = (re * 32 + bps - 1) / bps, data = res + nf * fs + rootSec;
                if (data >= tot) return null;
                Geometry g = new Geometry
                {
                    Kind = Origin.Fat, VolStart = pos, VolLength = tot * bps, ClusterSize = bps * spc,
                    FatPos = pos + (long)res * bps, FatLen = fs * bps, ClusterCount = (tot - data) / spc
                };
                g.Base = pos + data * bps - 2L * g.ClusterSize;
                g.FatBits = f32 ? 32 : g.ClusterCount < 4085 ? 12 : 16;
                if (f32) g.RootCluster = B.U32(b, o + 44);
                else { g.RootPos = pos + (res + nf * fs) * bps; g.RootLen = re * 32; }
                return g;
            }
            return null;
        }

        public Geometry MovedTo(long start)
        {
            Geometry g = (Geometry)MemberwiseClone();
            long d = start - VolStart;
            g.VolStart += d; g.Base += d;
            if (g.MftPos >= 0) g.MftPos += d;
            if (g.FatPos >= 0) g.FatPos += d;
            if (g.RootPos >= 0) g.RootPos += d;
            return g;
        }
        public bool Same(Geometry g) { return g.Kind == Kind && g.Base == Base && g.ClusterSize == ClusterSize; }
    }
}
