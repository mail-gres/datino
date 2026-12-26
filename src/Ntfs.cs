using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Datino
{
    public struct NRun { public long Lcn, Len; }

    public class NtfsPiece { public long StartVcn; public List<NRun> Runs = new List<NRun>(); }

    /// <summary>Ein MFT-Eintrag: beschreibt Name, Ordner, Datum, Groesse und Lage einer Datei.</summary>
    public class NtfsRecord
    {
        public long Pos;
        public uint RecNo;
        public ushort Seq;
        public int RecSize;
        public bool InUse, IsDir;
        public ulong BaseRef, Parent;
        public string Name;
        public DateTime Created, Modified;
        public long Size = -1, InitSize = -1;
        public byte[] Resident;
        public ushort DataFlags;
        public int CompUnitLog;
        public List<NtfsPiece> Pieces;
        public bool HasAttrList;

        public uint ParentNo { get { return (uint)(Parent & 0xFFFFFFFF); } }
        public ushort ParentSeq { get { return (ushort)(Parent >> 48); } }
        /// <summary>Gleicher Wert fuer alle Eintraege desselben MFT-Stuecks.</summary>
        public long FragmentKey { get { return Pos - (long)RecNo * RecSize; } }
    }

    /// <summary>Ordnername aus einem Verzeichnisindex; hilft, wenn der MFT-Eintrag des Ordners ueberschrieben ist.</summary>
    public class DirHint { public uint RecNo; public ushort Seq; public ulong Parent; public string Name; public long Pos; }

    public static class Ntfs
    {
        static readonly long MinTime = new DateTime(1975, 1, 1).ToFileTimeUtc(), MaxTime = new DateTime(2100, 1, 1).ToFileTimeUtc();

        public static DateTime Time(long ft)
        {
            return ft < MinTime || ft > MaxTime ? DateTime.MinValue : DateTime.FromFileTimeUtc(ft).ToLocalTime();
        }

        /// <summary>Prueft und entfernt die Sektor-Pruefwerte ("Fixups").</summary>
        public static bool Fixup(byte[] b, int size)
        {
            int uo = B.U16(b, 4), uc = B.U16(b, 6);
            if (uc < 2 || uo < 0x1E || uo + uc * 2 > size) return false;
            int stride = size / (uc - 1);
            if (stride != 512 && stride != 4096 && stride != 1024 && stride != 2048) return false;
            for (int i = 1; i < uc; i++)
            {
                int p = i * stride - 2;
                if (b[p] != b[uo] || b[p + 1] != b[uo + 1]) return false;
                b[p] = b[uo + i * 2]; b[p + 1] = b[uo + i * 2 + 1];
            }
            return true;
        }

        /// <summary>b muss den ganzen Eintrag enthalten und wird veraendert.</summary>
        public static NtfsRecord Parse(byte[] b, long pos)
        {
            if (b.Length < 512 || !B.Is(b, 0, "FILE")) return null;
            int size = (int)B.U32(b, 0x1C);
            if (size != 1024 && size != 4096 && size != 2048 || b.Length < size) return null;
            int used = (int)B.U32(b, 0x18);
            if (used < 0x30 || used > size) return null;
            int uo = B.U16(b, 4);
            if (!Fixup(b, size)) return null;
            int flags = B.U16(b, 0x16);
            NtfsRecord r = new NtfsRecord
            {
                Pos = pos, RecSize = size, Seq = (ushort)B.U16(b, 0x10),
                InUse = (flags & 1) != 0, IsDir = (flags & 2) != 0,
                BaseRef = B.U64(b, 0x20),
                RecNo = uo >= 0x30 ? B.U32(b, 0x2C) : uint.MaxValue
            };
            if (r.RecNo == uint.MaxValue) return null;      // NTFS vor Windows XP ohne Eintragsnummer
            int p = B.U16(b, 0x14), bestNs = -1;
            while (p + 16 <= used)
            {
                uint type = B.U32(b, p);
                if (type == 0xFFFFFFFF) break;
                int len = (int)B.U32(b, p + 4);
                if (len < 16 || len > used - p) break;
                bool nonres = b[p + 8] != 0;
                int nameLen = b[p + 9];
                int vo = p, vl = 0;
                if (!nonres)
                {
                    if (len < 24) break;
                    vl = (int)B.U32(b, p + 16); vo = p + B.U16(b, p + 20);
                    if (vl < 0 || vo + vl > p + len) { p += len; continue; }
                }
                if (type == 0x10 && !nonres && vl >= 16)
                {
                    r.Created = Time(B.I64(b, vo)); r.Modified = Time(B.I64(b, vo + 8));
                }
                else if (type == 0x20) r.HasAttrList = true;
                else if (type == 0x30 && !nonres && vl >= 66)
                {
                    int n = b[vo + 64], ns = b[vo + 65];
                    int rank = ns == 2 ? 0 : ns == 0 ? 1 : 2;
                    if (66 + n * 2 <= vl && n > 0 && rank > bestNs)
                    {
                        bestNs = rank;
                        r.Name = Encoding.Unicode.GetString(b, vo + 66, n * 2);
                        r.Parent = B.U64(b, vo);
                        if (r.Modified == DateTime.MinValue) r.Modified = Time(B.I64(b, vo + 16));
                    }
                }
                else if (type == 0x80 && nameLen == 0)
                {
                    r.DataFlags = (ushort)B.U16(b, p + 12);
                    if (!nonres)
                    {
                        r.Size = vl; r.Resident = new byte[vl];
                        Buffer.BlockCopy(b, vo, r.Resident, 0, vl);
                    }
                    else if (len >= 64)
                    {
                        NtfsPiece pc = new NtfsPiece { StartVcn = B.I64(b, p + 16) };
                        if (pc.StartVcn == 0)
                        {
                            r.Size = B.I64(b, p + 48); r.InitSize = B.I64(b, p + 56);
                            r.CompUnitLog = B.U16(b, p + 34);
                        }
                        ParseRuns(b, p + B.U16(b, p + 32), p + len, pc.Runs);
                        if (r.Pieces == null) r.Pieces = new List<NtfsPiece>();
                        r.Pieces.Add(pc);
                    }
                }
                p += len;
            }
            return r;
        }

        public static void ParseRuns(byte[] b, int p, int end, List<NRun> runs)
        {
            long lcn = 0;
            while (p < end && b[p] != 0)
            {
                int ll = b[p] & 15, ol = b[p] >> 4;
                p++;
                if (ll == 0 || ll > 8 || ol > 8 || p + ll + ol > end) return;
                long len = 0, off = 0;
                for (int i = 0; i < ll; i++) len |= (long)b[p + i] << (8 * i);
                p += ll;
                for (int i = 0; i < ol; i++) off |= (long)b[p + i] << (8 * i);
                if (ol > 0 && ol < 8 && (b[p + ol - 1] & 0x80) != 0) off |= -1L << (8 * ol);
                p += ol;
                if (len <= 0) return;
                if (ol == 0) { runs.Add(new NRun { Lcn = -1, Len = len }); continue; }
                lcn += off;
                if (lcn < 0) return;
                runs.Add(new NRun { Lcn = lcn, Len = len });
            }
        }

        /// <summary>Liest Ordnernamen aus einem Indexblock.</summary>
        public static void ParseIndex(byte[] b, long pos, List<DirHint> hints)
        {
            if (b.Length < 4096 || !B.Is(b, 0, "INDX")) return;
            int size = (int)B.U32(b, 0x20) + 0x18;
            if (size < 512 || size > b.Length) return;
            if (!Fixup(b, size)) return;
            int p = 0x18 + (int)B.U32(b, 0x18), end = 0x18 + (int)B.U32(b, 0x1C);
            if (end > size || p < 0x28) return;
            while (p + 16 <= end)
            {
                int len = B.U16(b, p + 8), key = B.U16(b, p + 10), fl = B.U16(b, p + 12);
                if ((fl & 2) != 0 || len < 16 || p + len > end) break;
                if (key >= 66 && 16 + key <= len)
                {
                    int k = p + 16, n = b[k + 64], ns = b[k + 65];
                    if (ns <= 3 && n > 0 && 66 + 2 * n <= key && ns != 2 && (B.U32(b, k + 56) & 0x10000000) != 0)
                    {
                        ulong rf = B.U64(b, p);
                        hints.Add(new DirHint
                        {
                            RecNo = (uint)rf, Seq = (ushort)(rf >> 48), Parent = B.U64(b, k), Pos = pos,
                            Name = Encoding.Unicode.GetString(b, k + 66, 2 * n)
                        });
                    }
                }
                p += len;
            }
        }

        /// <summary>NTFS-Kompression (LZNT1) fuer eine Einheit entpacken.</summary>
        public static bool Decompress(byte[] src, int srcLen, byte[] dst)
        {
            int s = 0, d = 0;
            Array.Clear(dst, 0, dst.Length);
            while (s + 2 <= srcLen && d < dst.Length)
            {
                int h = src[s] | src[s + 1] << 8; s += 2;
                if (h == 0) break;
                int clen = (h & 0xFFF) + 1, cend = s + clen, dstart = d;
                if (cend > srcLen || (h & 0x7000) != 0x3000) return false;
                if ((h & 0x8000) == 0)
                {
                    int n = Math.Min(clen, dst.Length - d);
                    Buffer.BlockCopy(src, s, dst, d, n); d += n; s = cend;
                    continue;
                }
                while (s < cend)
                {
                    int tag = src[s++];
                    for (int i = 0; i < 8 && s < cend; i++, tag >>= 1)
                    {
                        if ((tag & 1) == 0) { if (d >= dst.Length) return true; dst[d++] = src[s++]; continue; }
                        if (s + 2 > cend) return false;
                        int t = src[s] | src[s + 1] << 8; s += 2;
                        int po = d - dstart, sh = 12, mask = 0xFFF;
                        for (int q = po - 1; q >= 0x10; q >>= 1) { sh--; mask >>= 1; }
                        int back = (t >> sh) + 1, cnt = (t & mask) + 3;
                        if (back > po) return false;
                        while (cnt-- > 0 && d < dst.Length) { dst[d] = dst[d - back]; d++; }
                    }
                }
                d = Math.Min(dstart + 4096, dst.Length);
            }
            return true;
        }
    }
}
