using System;
using System.Collections.Generic;
using System.Text;

namespace Datino
{
    /// <summary>
    /// Macht aus den Rohdaten eine Dateiliste: bestimmt die frühere Aufteilung des Laufwerks,
    /// baut Ordnerpfade zusammen, bewertet den Zustand und entfernt doppelte Funde.
    /// </summary>
    public class ResultBuilder
    {
        readonly Scanner s;
        readonly Action<string> report;
        readonly List<FoundFile> files = new List<FoundFile>();
        readonly Dictionary<long, Sig> probes = new Dictionary<long, Sig>();
        int readBudget = 6000;
        static readonly int[] ClusterSizes = { 4096, 32768, 65536, 131072, 16384, 8192, 262144, 2048, 1024, 512, 524288, 1048576 };

        public ResultBuilder(Scanner scanner, Action<string> progress) { s = scanner; report = progress ?? delegate { }; }

        public List<FoundFile> Build()
        {
            report("Putting folders and file names together …");
            BuildNtfs();
            BuildFat();
            BuildExFat();
            report("Reading the Recycle Bin …");
            RecycleBin();
            report("Checking the condition of the files …");
            CheckOverlaps();
            BuildCarved();
            CheckZeros();
            foreach (FoundFile f in files) { f.Ext = Types.ExtOf(f.Name); f.Category = Types.CategoryOf(f.Ext); }
            files.Sort(delegate(FoundFile a, FoundFile b)
            {
                int c = string.Compare(a.Dir, b.Dir, StringComparison.CurrentCultureIgnoreCase);
                return c != 0 ? c : string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase);
            });
            return files;
        }

        // ---------------------------------------------------------------- Kennung an einer Stelle
        /// <summary>Welche Dateikennung steht dort? known=false, wenn die Stelle nicht geprueft werden konnte.</summary>
        Sig Probe(long pos, bool mayRead, out bool known)
        {
            known = true; Sig r;
            if (pos < 0 || pos + 512 > s.Source.Length) return Sig.None;
            if (s.IsScanned(pos)) return s.Hits.TryGetValue(pos, out r) ? r : Sig.None;
            if (probes.TryGetValue(pos, out r)) return r;
            if (!mayRead || readBudget <= 0) { known = false; return Sig.None; }
            readBudget--;
            byte[] b = s.Source.ReadBytes(pos, 4096);
            r = b.Length >= 512 ? Carver.Detect(b, 0, b.Length) : Sig.None;
            probes[pos] = r;
            return r;
        }

        struct Sample { public long Unit; public Sig Sig; }

        double Score(Geometry g, List<Sample> l, bool mayRead, out int matches)
        {
            int tested = 0; matches = 0;
            foreach (Sample x in l)
            {
                bool known; Sig f = Probe(g.PosOf(x.Unit), mayRead, out known);
                if (!known) continue;
                tested++; if (f == x.Sig) matches++;
            }
            return tested == 0 ? 0 : (double)matches / tested;
        }

        List<long>[] bySig;
        /// <summary>Unbekannte Aufteilung: die Lage waehlen, die die meisten Dateinamen mit passenden Inhalten verbindet.</summary>
        Geometry Vote(List<Sample> l, Origin kind)
        {
            if (l.Count < 4 || s.Hits.Count < 4) return null;
            if (bySig == null)
            {
                bySig = new List<long>[64];
                for (int i = 0; i < 64; i++) bySig[i] = new List<long>();
                foreach (KeyValuePair<long, Sig> h in s.Hits) bySig[(int)h.Value].Add(h.Key);
            }
            Geometry best = null; int bestVotes = 2;
            int take = Math.Min(l.Count, 80);
            foreach (int cs in ClusterSizes)
            {
                Dictionary<long, int> v = new Dictionary<long, int>();
                for (int i = 0; i < take; i++)
                {
                    Sample x = l[(int)((long)i * l.Count / take)]; List<long> p = bySig[(int)x.Sig];
                    int step = Math.Max(1, p.Count / 20000);
                    for (int k = 0; k < p.Count; k += step)
                    {
                        long bs = p[k] - x.Unit * cs; if (bs < -4L * cs) continue;
                        int n; v.TryGetValue(bs, out n); v[bs] = ++n;
                        if (n > bestVotes) { bestVotes = n; best = new Geometry { Kind = kind, Base = bs, VolStart = Math.Max(0, bs), ClusterSize = cs, VolLength = s.Source.Length }; }
                    }
                }
            }
            return best;
        }

        // ---------------------------------------------------------------- NTFS
        class Fragment { public long Key; public List<NtfsRecord> Recs = new List<NtfsRecord>(); public Geometry Geo; public bool Confirmed; }

        Dictionary<uint, List<NtfsRecord>> lostDirs, curDirs;
        Dictionary<uint, List<DirHint>> hintMap;
        readonly Dictionary<object, string> paths = new Dictionary<object, string>();
        readonly HashSet<NtfsRecord> current = new HashSet<NtfsRecord>();

        void BuildNtfs()
        {
            if (s.Records.Count == 0) return;
            lostDirs = new Dictionary<uint, List<NtfsRecord>>(); curDirs = new Dictionary<uint, List<NtfsRecord>>(); hintMap = new Dictionary<uint, List<DirHint>>();
            Dictionary<long, Fragment> frags = new Dictionary<long, Fragment>();
            foreach (NtfsRecord r in s.Records)
            {
                bool cur = s.InCurrentMft(r); if (cur) current.Add(r);
                if (r.IsDir) Add(cur ? curDirs : lostDirs, r.RecNo, r);
                if (cur) continue;
                Fragment f; if (!frags.TryGetValue(r.FragmentKey, out f)) frags[r.FragmentKey] = f = new Fragment { Key = r.FragmentKey };
                f.Recs.Add(r);
            }
            foreach (DirHint h in s.Hints) Add(hintMap, h.RecNo, h);
            Dictionary<ulong, List<NtfsRecord>> ext = new Dictionary<ulong, List<NtfsRecord>>();
            foreach (NtfsRecord r in s.Extensions) Add(ext, r.BaseRef, r);

            List<Geometry> cand = new List<Geometry>();
            foreach (Geometry g in s.Volumes) if (g.Kind == Origin.Ntfs) cand.Add(g);
            Geometry def = cand.Count > 0 ? cand[0] : new Geometry { Kind = Origin.Ntfs, ClusterSize = 4096, VolLength = s.Source.Length };
            List<Fragment> list = new List<Fragment>(frags.Values);
            list.Sort(delegate(Fragment a, Fragment b) { return b.Recs.Count.CompareTo(a.Recs.Count); });
            foreach (Fragment f in list) Locate(f, cand);
            foreach (Fragment f in list)
            {
                if (f.Geo != null) continue;
                // zu wenig pruefbare Dateien: Aufteilung des naechstgelegenen bestaetigten Stuecks uebernehmen
                long bd = long.MaxValue;
                foreach (Fragment o in list) if (o.Confirmed && Math.Abs(o.Key - f.Key) < bd) { bd = Math.Abs(o.Key - f.Key); f.Geo = o.Geo; }
                if (f.Geo == null) foreach (Geometry g in cand) if (f.Recs[0].Pos >= g.VolStart && f.Recs[0].Pos < g.VolStart + g.VolLength) { f.Geo = g; break; }
                if (f.Geo == null) f.Geo = def;
            }
            HashSet<string> dup = new HashSet<string>();
            foreach (NtfsRecord r in s.Records) if (!r.IsDir) AddNtfs(r, current.Contains(r) ? null : frags[r.FragmentKey], ext, dup);
        }

        static void Add<K, V>(Dictionary<K, List<V>> d, K k, V v) { List<V> l; if (!d.TryGetValue(k, out l)) d[k] = l = new List<V>(1); l.Add(v); }

        void Locate(Fragment f, List<Geometry> cand)
        {
            List<Sample> all = new List<Sample>();
            foreach (NtfsRecord r in f.Recs)
            {
                if (r.IsDir || r.Name == null || r.Pieces == null || (r.DataFlags & 0xC0FF) != 0 || r.Pieces[0].StartVcn != 0 || r.Pieces[0].Runs.Count == 0 || r.Pieces[0].Runs[0].Lcn <= 0) continue;
                Sig sg = Types.SigOf(Types.ExtOf(r.Name)); if (sg == Sig.None) continue;
                all.Add(new Sample { Unit = r.Pieces[0].Runs[0].Lcn, Sig = sg });
            }
            if (all.Count == 0) return;
            List<Sample> l = new List<Sample>(); int take = Math.Min(60, all.Count);
            for (int i = 0; i < take; i++) l.Add(all[(int)((long)i * all.Count / take)]);
            Geometry best = null; double bs = 0; int bm = 0;
            for (int i = 0; i < cand.Count; i++)
            {
                int m; double v = Score(cand[i], l, i < 6, out m);
                if (v > bs) { bs = v; bm = m; best = cand[i]; }
            }
            if (bs < 0.25)
            {
                Geometry g = Vote(all, Origin.Ntfs); int m = 0; double v = g == null ? 0 : Score(g, l, false, out m);
                if (v > bs) { bs = v; bm = m; best = g; cand.Add(g); }
            }
            if (best != null && (bs >= 0.25 || bm >= 3)) { f.Geo = best; f.Confirmed = true; }
        }

        void AddNtfs(NtfsRecord r, Fragment frag, Dictionary<ulong, List<NtfsRecord>> ext, HashSet<string> dup)
        {
            bool cur = frag == null;
            if (r.RecNo < 24 || r.Name == null) return;
            List<NtfsPiece> pieces = new List<NtfsPiece>(); if (r.Pieces != null) pieces.AddRange(r.Pieces);
            long size = r.Size, init = r.InitSize; int comp = r.CompUnitLog, flags = r.DataFlags;
            if (r.HasAttrList)
            {
                List<NtfsRecord> x;
                if (ext.TryGetValue(r.RecNo | (ulong)r.Seq << 48, out x))
                    foreach (NtfsRecord e in x)
                    {
                        if (cur != s.InCurrentMft(e)) continue;
                        foreach (NtfsPiece p in e.Pieces)
                        {
                            if (pieces.Exists(delegate(NtfsPiece q) { return q.StartVcn == p.StartVcn; })) continue;
                            pieces.Add(p);
                            if (p.StartVcn == 0) { size = e.Size; init = e.InitSize; comp = e.CompUnitLog; flags = e.DataFlags; }
                        }
                    }
            }
            if (size <= 0) return;
            FoundFile f = new FoundFile { Name = r.Name, Size = size, InitSize = init, Created = r.Created, Modified = r.Modified, Origin = Origin.Ntfs, Exists = cur && r.InUse, Encrypted = (flags & 0x4000) != 0 };
            Geometry g = cur ? s.Current : frag.Geo;
            bool whole = true;
            if (r.Resident != null && pieces.Count == 0) f.Resident = r.Resident;
            else
            {
                pieces.Sort(delegate(NtfsPiece a, NtfsPiece b) { return a.StartVcn.CompareTo(b.StartVcn); });
                List<Run> runs = new List<Run>(); long vcn = 0;
                foreach (NtfsPiece p in pieces)
                {
                    if (p.StartVcn > vcn) { whole = false; runs.Add(new Run(-1, (p.StartVcn - vcn) * g.ClusterSize)); vcn = p.StartVcn; }
                    foreach (NRun n in p.Runs) { runs.Add(new Run(n.Lcn < 0 ? -1 : g.PosOf(n.Lcn), n.Len * g.ClusterSize)); vcn += n.Len; }
                }
                if (vcn * g.ClusterSize < size) whole = false;
                if (runs.Count == 0) return;
                f.Runs = runs.ToArray();
                if ((flags & 0xFF) != 0 && comp > 0 && comp < 9) f.CompUnit = g.ClusterSize << comp;
            }
            if (!dup.Add(f.StartPos + "|" + size + "|" + (f.Resident != null ? r.RecNo + "|" + r.Seq + "|" : "") + r.Name)) return;
            f.Dir = ParentPath(r.ParentNo, r.ParentSeq, r.FragmentKey, r.Pos, cur, 0);
            if (f.Dir.StartsWith("$Extend")) return;
            Rate(f, cur || frag.Confirmed, whole, !r.InUse);
            files.Add(f);
        }

        string ParentPath(uint no, ushort seq, long key, long pos, bool cur, int depth)
        {
            if (no == 5) return "";
            if (no == 11) return "$Extend";
            if (depth > 60) return "Unnamed folders";
            NtfsRecord best = null; long bd = long.MaxValue; List<NtfsRecord> l;
            if ((cur ? curDirs : lostDirs).TryGetValue(no, out l))
                foreach (NtfsRecord d in l)
                {
                    if (d.Seq != seq && !(!d.InUse && d.Seq == (ushort)(seq + 1))) continue;
                    long dist = d.FragmentKey == key ? -1 : Math.Abs(d.Pos - pos);
                    if (dist < bd) { bd = dist; best = d; }
                }
            string p;
            if (best != null)
            {
                if (paths.TryGetValue(best, out p)) return p;
                paths[best] = "Unnamed folders";              // Schutz vor Kreisen
                p = Join(ParentPath(best.ParentNo, best.ParentSeq, best.FragmentKey, best.Pos, cur, depth + 1), best.Name);
                paths[best] = p; return p;
            }
            List<DirHint> hl; DirHint hb = null;
            if (!cur && hintMap.TryGetValue(no, out hl))
                foreach (DirHint h in hl) if (h.Seq == seq && Math.Abs(h.Pos - pos) < bd) { bd = Math.Abs(h.Pos - pos); hb = h; }
            if (hb != null)
            {
                if (paths.TryGetValue(hb, out p)) return p;
                paths[hb] = "Unnamed folders";
                p = Join(ParentPath((uint)hb.Parent, (ushort)(hb.Parent >> 48), key, pos, cur, depth + 1), hb.Name);
                paths[hb] = p; return p;
            }
            return "Unnamed folders\\Folder " + no;
        }
        static string Join(string a, string b) { return a == "" ? b : a + "\\" + b; }

        // ---------------------------------------------------------------- Zustand
        void Rate(FoundFile f, bool confirmed, bool whole, bool wasDeleted)
        {
            if (f.Exists) { f.Quality = Quality.Gut; f.QualityText = "This file still exists on the drive."; return; }
            if (f.Encrypted) { f.Quality = Quality.Schlecht; f.QualityText = "Encrypted by Windows (EFS). The content can't be read without the old key."; return; }
            if (f.Resident != null) { f.Quality = Quality.Gut; f.QualityText = "The content is completely preserved."; return; }
            Sig want = f.CompUnit > 0 ? Sig.None : Types.SigOf(Types.ExtOf(f.Name)); bool head = false;
            if (want != Sig.None && f.StartPos >= 0)
            {
                bool known; Sig got = Probe(f.StartPos, true, out known);
                if (known && got == want) head = true;
                else if (known && got == Sig.None) { f.Quality = Quality.Schlecht; f.QualityText = "The beginning of the file has been overwritten or erased."; return; }
                else if (known) { f.Quality = Quality.Unsicher; f.QualityText = "The content found doesn't match the file extension. Another file may be stored there now."; return; }
            }
            double share = s.AllocatedShare(f.Runs);
            if (share > 0.95) { f.Quality = Quality.Schlecht; f.QualityText = "The storage space has been reused."; return; }
            if (share > 0) { f.Quality = Quality.Unsicher; f.QualityText = "About " + Math.Max(1, (int)(share * 100)) + "% of the file has already been overwritten."; return; }
            if (!whole) { f.Quality = Quality.Unsicher; f.QualityText = "The location of part of the file is unknown."; return; }
            if (head) { f.Quality = Quality.Gut; f.QualityText = "Beginning of the file checked, storage area is free."; }
            else if (confirmed && want == Sig.None) { f.Quality = Quality.Gut; f.QualityText = "Storage area is free. The content of this file type can't be checked automatically."; }
            else { f.Quality = Quality.Unsicher; f.QualityText = "The content could not be checked."; }
            if (wasDeleted) f.QualityText += " The file had already been deleted earlier.";
        }

        /// <summary>
        /// Beginnt mitten in einer alten Datei eine andere, wurde eine von beiden teilweise ueberschrieben. Welche, laesst sich nur bei
        /// Dateitypen mit pruefbarem Anfang sagen; ist die innere Datei nicht pruefbar, gelten deshalb beide als unsicher.
        /// </summary>
        void CheckOverlaps()
        {
            List<FoundFile> by = new List<FoundFile>(), unsure = new List<FoundFile>();
            foreach (FoundFile f in files) if (f.Quality == Quality.Gut && f.StartPos >= 0) by.Add(f);
            by.Sort(delegate(FoundFile a, FoundFile b) { return a.StartPos.CompareTo(b.StartPos); });
            long[] at = new long[by.Count]; for (int i = 0; i < at.Length; i++) at[i] = by[i].StartPos;
            foreach (FoundFile f in files)
            {
                if (f.Quality != Quality.Gut || f.Runs == null) continue;
                long left = f.Size; bool hit = false;
                for (int i = 0; i < f.Runs.Length && left > 0; i++)
                {
                    Run r = f.Runs[i]; long len = Math.Min(r.Len, left); left -= len;
                    if (r.Pos < 0) continue;
                    int k = Array.BinarySearch(at, r.Pos); if (k < 0) k = ~k; else while (k > 0 && at[k - 1] == r.Pos) k--;
                    for (; k < at.Length && at[k] < r.Pos + len; k++)
                    {
                        if (at[k] == f.StartPos) continue;
                        hit = true; FoundFile g = by[k];
                        if (!g.Exists && (g.CompUnit > 0 || Types.SigOf(Types.ExtOf(g.Name)) == Sig.None)) unsure.Add(g);
                    }
                }
                if (hit && !f.Exists) unsure.Add(f);
            }
            foreach (FoundFile f in unsure) { f.Quality = Quality.Unsicher; f.QualityText = "Part of it probably belongs to another file now."; }
        }

        /// <summary>SSDs und virtuelle Platten leeren beim Formatieren ganze Bereiche (TRIM). Solche Luecken mitten in Dateien erkennen.</summary>
        void CheckZeros()
        {
            List<Run> z = new List<Run>(s.Zero); if (z.Count == 0) return;
            z.Sort(delegate(Run a, Run b) { return a.Pos.CompareTo(b.Pos); });
            long[] at = new long[z.Count]; for (int i = 0; i < at.Length; i++) at[i] = z[i].Pos;
            foreach (FoundFile f in files)
            {
                if (f.Exists || f.Encrypted || f.Runs == null || f.Quality == Quality.Schlecht) continue;
                long size = f.InitSize >= 0 && f.InitSize < f.Size && f.CompUnit == 0 ? f.InitSize : f.Size, left = size, zero = 0, read = 0;
                foreach (Run r in f.Runs)
                {
                    if (left <= 0) break;
                    long len = Math.Min(r.Len, left); left -= len; if (r.Pos < 0) continue;
                    read += len; int k = Array.BinarySearch(at, r.Pos); if (k < 0) k = Math.Max(0, ~k - 1);
                    for (; k < at.Length && at[k] < r.Pos + len; k++) zero += Math.Max(0, Math.Min(r.Pos + len, at[k] + z[k].Len) - Math.Max(r.Pos, at[k]));
                }
                if (read == 0 || zero == 0) continue;
                double share = (double)zero / read; string pct = Math.Max(1, (int)(share * 100)) + "%";
                if (zero == read) { f.Quality = Quality.Schlecht; f.QualityText = "Only zeros are left here; the content has been erased."; continue; }
                Sig sg = Types.SigOf(Types.ExtOf(f.Name));
                bool dense = sg != Sig.None && sg != Sig.Riff && sg != Sig.Bmp && sg != Sig.Tiff && sg != Sig.Psd && sg != Sig.Pst && sg != Sig.Ole && sg != Sig.Aiff && sg != Sig.Exe;
                if (dense && share > 0.9) { f.Quality = Quality.Schlecht; f.QualityText = "About " + pct + " of the file has been erased (only zeros are left)."; }
                else if (dense && share > 0.02 && zero >= 8192) { f.Quality = Quality.Unsicher; f.QualityText = "About " + pct + " of the file is empty; the content there was probably erased."; }
                else if (!dense && share > 0.3 && f.Quality == Quality.Gut) { f.Quality = Quality.Unsicher; f.QualityText = "About " + pct + " of the file is empty. That can be normal for this file type, or it can mean that content was erased."; }
            }
        }

        // ---------------------------------------------------------------- Ordner, die in Stuecken gespeichert sind
        /// <summary>Ein Cluster voller Ordnereintraege. Grosse Ordner bestehen aus mehreren, deren Reihenfolge nach dem Formatieren unbekannt ist.</summary>
        class Unit
        {
            public long Pos, C; public object Dir; public Unit Next, Prev; public int Max = int.MaxValue; public bool Open;
            public List<DirEntry> E = new List<DirEntry>(); public byte[] Tail, Head; public long First, Last, After;
            public Unit Top { get { Unit u = this; while (u.Prev != null) u = u.Prev; return u; } }
            public int Count { get { int n = 1; for (Unit u = Top; u.Next != null; u = u.Next) n++; return n; } }
        }
        class Pair { public int State; public long Score; public Unit A, B; public DirEntry Fix; }

        static Unit At(Dictionary<long, Unit> d, Geometry g, long pos)
        {
            long c = pos - g.Base; c = c < 0 ? -1 : c / g.ClusterSize; Unit u;
            if (!d.TryGetValue(c, out u)) d[c] = u = new Unit { C = c, Pos = g.PosOf(c) };
            return u;
        }

        /// <summary>
        /// Haengt Ordnerstuecke aneinander: sicher, wenn ein an der Grenze zerteilter Eintrag zusammenpasst. Sonst entscheidet der Abstand,
        /// denn Windows legt das naechste Stueck direkt hinter die zuletzt gespeicherte Datei des Ordners.
        /// </summary>
        List<DirEntry> Link(ICollection<Unit> units, int cs, bool exfat)
        {
            List<DirEntry> extra = new List<DirEntry>(); List<Unit> open = new List<Unit>(), parts = new List<Unit>(); int n = Math.Min(cs, 704);
            foreach (Unit u in units)
            {
                u.E.Sort(delegate(DirEntry a, DirEntry b) { return a.Pos.CompareTo(b.Pos); });
                u.First = u.Last = u.C; u.After = u.C + 1; bool any = false;
                foreach (DirEntry e in u.E)
                {
                    if (e.Cluster < 2 || e.Deleted) continue;
                    if (!any) { any = true; u.First = e.Cluster; }
                    u.Last = e.Cluster; u.After = e.Cluster + Math.Max(1, Up(e.Size, cs) / cs);
                }
                if (u.Max > 1 && u.E[u.E.Count - 1].Pos >= u.Pos + cs - 2 * n) { u.Tail = s.Source.ReadBytes(u.Pos + cs - n, n); u.Open = u.Tail.Length == n && u.Tail[n - 32] != 0; if (u.Open) open.Add(u); }
                if (u.Dir == null) { u.Head = s.Source.ReadBytes(u.Pos, n); if (u.Head.Length == n) parts.Add(u); }
            }
            if (open.Count == 0 || parts.Count == 0) return extra;
            open.Sort(delegate(Unit a, Unit b) { return a.Last.CompareTo(b.Last); });
            long[] at = new long[open.Count]; for (int i = 0; i < at.Length; i++) at[i] = open[i].Last;
            List<Pair> pairs = new List<Pair>(); HashSet<int> near = new HashSet<int>();
            foreach (Unit p in parts)
            {
                near.Clear();
                foreach (long x in new[] { p.First, p.C }) { int k = Array.BinarySearch(at, x); if (k < 0) k = ~k; for (int i = Math.Max(0, k - 150); i < Math.Min(at.Length, k + 150); i++) near.Add(i); }
                foreach (int i in near)
                {
                    Unit o = open[i]; if (o == p) continue;
                    DirEntry fix; int st = exfat ? Fat.JoinsExFat(o.Tail, p.Head, out fix) : Fat.Joins(o.Tail, p.Head, out fix); if (st < 0) continue;
                    pairs.Add(new Pair { State = st, A = o, B = p, Fix = fix, Score = Math.Min(Math.Abs(p.C - o.After), Math.Min(Math.Abs(p.First - o.Last), Math.Abs(p.C - o.C - 1))) });
                }
            }
            pairs.Sort(delegate(Pair a, Pair b) { int c = b.State.CompareTo(a.State); return c != 0 ? c : a.Score != b.Score ? a.Score.CompareTo(b.Score) : a.B.C.CompareTo(b.B.C); });
            foreach (Pair p in pairs)
            {
                if (p.A.Next != null || p.B.Prev != null || p.A.Top == p.B || p.A.Count + p.B.Count > p.A.Top.Max) continue;
                p.A.Next = p.B; p.B.Prev = p.A;
                if (p.Fix == null) continue;
                if (exfat) { p.Fix.Pos = p.B.Pos; p.B.E.Add(p.Fix); extra.Add(p.Fix); }
                else foreach (DirEntry e in p.B.E) if (e.Pos == p.B.Pos + p.Fix.Pos) e.Name = p.Fix.Name;
            }
            return extra;
        }

        // ---------------------------------------------------------------- FAT
        void BuildFat()
        {
            List<FatDir> dirs = s.FatDirs.FindAll(delegate(FatDir d) { return d.Self != 0; });
            bool any = s.FatDirs.Count > 0; if (!any) foreach (DirEntry e in s.Entries.Values) if (!e.ExFat) { any = true; break; }
            if (!any) return;
            Dictionary<FatDir, Geometry> geo = new Dictionary<FatDir, Geometry>();
            List<Geometry> cand = new List<Geometry>();
            foreach (Geometry g in s.Volumes) if (g.Kind == Origin.Fat) cand.Add(g);
            foreach (Geometry g in cand) foreach (FatDir d in dirs) if (!geo.ContainsKey(d) && g.PosOf(d.Self) == d.Pos) geo[d] = g;
            for (int round = 0; round < 20 && geo.Count < dirs.Count; round++)
            {
                // Jeder Unterordner nennt seine eigene Clusternummer; daraus ergibt sich die alte Aufteilung
                Geometry best = null; int bv = 1;
                foreach (int cs in ClusterSizes)
                {
                    Dictionary<long, int> v = new Dictionary<long, int>();
                    foreach (FatDir d in dirs)
                    {
                        if (geo.ContainsKey(d)) continue;
                        long bs = d.Pos - (long)d.Self * cs; if (bs < -2L * cs) continue;
                        int n; v.TryGetValue(bs, out n); v[bs] = ++n;
                        if (n > bv) { bv = n; best = new Geometry { Kind = Origin.Fat, Base = bs, ClusterSize = cs, VolLength = s.Source.Length }; }
                    }
                }
                if (best == null) break;
                cand.Add(best);
                foreach (FatDir d in dirs) if (!geo.ContainsKey(d) && best.PosOf(d.Self) == d.Pos) geo[d] = best;
            }
            // Jeder Eintrag gehoert zu dem Ordner, in dessen Cluster er liegt
            List<DirEntry> loose = new List<DirEntry>(); foreach (DirEntry e in s.Entries.Values) if (!e.ExFat && !e.Walked) loose.Add(e);
            Geometry def = s.Current != null && s.Current.Kind == Origin.Fat ? s.Current : cand.Count > 0 ? cand[0] : null;
            if (def == null)
            {
                List<Sample> l = new List<Sample>();
                foreach (DirEntry e in loose) { Sig sg = Types.SigOf(Types.ExtOf(e.Name)); if (!e.IsDir && !e.Deleted && sg != Sig.None && e.Cluster >= 2) l.Add(new Sample { Unit = e.Cluster, Sig = sg }); }
                def = Vote(l, Origin.Fat); if (def != null) cand.Add(def);
            }
            List<FatDir> sure = new List<FatDir>(geo.Keys); sure.Sort(delegate(FatDir a, FatDir b) { return a.Pos.CompareTo(b.Pos); });
            long[] surePos = new long[sure.Count]; Dictionary<long, FatDir> heads = new Dictionary<long, FatDir>();
            for (int i = 0; i < surePos.Length; i++) { surePos[i] = sure[i].Pos; heads[sure[i].Pos] = sure[i]; }
            Dictionary<Geometry, Dictionary<long, Unit>> areas = new Dictionary<Geometry, Dictionary<long, Unit>>();
            foreach (DirEntry e in loose)
            {
                Geometry g; if (e.Owner == null || !geo.TryGetValue(e.Owner, out g))
                {
                    g = def;
                    if (sure.Count > 0) { int k = Array.BinarySearch(surePos, e.Pos); if (k < 0) k = ~k; if (k == surePos.Length || k > 0 && e.Pos - surePos[k - 1] < surePos[k] - e.Pos) k--; g = geo[sure[k]]; }
                    if (g == null) continue;
                }
                Dictionary<long, Unit> us; if (!areas.TryGetValue(g, out us)) areas[g] = us = new Dictionary<long, Unit>();
                At(us, g, e.Pos).E.Add(e);
            }
            Dictionary<DirEntry, FatDir> own = new Dictionary<DirEntry, FatDir>(); Dictionary<string, DirEntry> names = new Dictionary<string, DirEntry>();
            foreach (KeyValuePair<Geometry, Dictionary<long, Unit>> a in areas)
            {
                Geometry g = a.Key; FatDir h;
                foreach (Unit u in a.Value.Values)
                    if (heads.TryGetValue(u.Pos, out h)) u.Dir = h;
                    else if (u.C < 2 || g.FatBits != 12 && g.FatBits != 16 && u.C == Math.Max(2, g.RootCluster)) { u.Dir = new FatDir { Pos = u.Pos, Root = true }; if (u.C < 2) u.Max = 1; }
                Link(a.Value.Values, g.ClusterSize, false);
                foreach (Unit u in a.Value.Values)
                {
                    if (u.Prev != null) continue;
                    FatDir d = (FatDir)u.Dir ?? new FatDir { Pos = u.Pos, Self = (uint)u.C }; geo[d] = g;
                    for (Unit v = u; v != null; v = v.Next) foreach (DirEntry e in v.E) { own[e] = d; if (e.IsDir) names[g.Base + "|" + g.ClusterSize + "|" + e.Cluster] = e; }
                }
            }
            foreach (DirEntry e in s.Entries.Values)
                if (!e.ExFat && e.IsDir && e.Walked && s.Current != null) names[s.Current.Base + "|" + s.Current.ClusterSize + "|" + e.Cluster] = e;

            foreach (DirEntry e in s.Entries.Values)
            {
                if (e.ExFat || e.IsDir || e.Size == 0 || e.Cluster < 2 && !e.Exists) continue;
                Geometry g = null; FatDir ow = null; if (!e.Walked && !own.TryGetValue(e, out ow)) ow = e.Owner;
                if (ow != null && !geo.TryGetValue(ow, out g)) g = null;
                if (g == null) g = def;
                if (g == null) continue;
                FoundFile f = new FoundFile { Name = e.Name, Size = e.Size, Created = e.Created, Modified = e.Modified, Origin = Origin.Fat, Exists = e.Exists };
                uint cl = e.Cluster; bool guessed = false;
                uint home = ow != null && ow.Self != 0 ? ow.Self : e.Parent != null ? e.Parent.Cluster : g.RootCluster;
                if (e.Deleted && cl < 65536) cl = HighHalf(e, g, home, out guessed);
                f.Runs = e.KnownRuns != null && e.KnownRuns.Length > 0 ? e.KnownRuns : new[] { new Run(g.PosOf(cl), Up(e.Size, g.ClusterSize)) };
                f.Dir = ow == null ? KnownPath(e.Parent) : FatPath(ow, g, names, 0);
                Rate(f, true, true, e.Deleted);
                if (guessed && f.Quality == Quality.Gut) { f.Quality = Quality.Unsicher; f.QualityText = "Windows removed part of the location information when the file was deleted; the position is an estimate."; }
                if (f.Quality == Quality.Gut && !f.Exists && f.Size > g.ClusterSize) f.QualityText += " This assumes the file was stored in one piece.";
                files.Add(f);
            }
        }

        Dictionary<long, long> carvedSize;
        /// <summary>
        /// Windows loescht bei FAT32 die obere Haelfte der Startnummer. Moegliche Werte werden der Entfernung
        /// zum Ordner nach geprueft: erst Kennung und Groesse, dann nur die Kennung.
        /// </summary>
        uint HighHalf(DirEntry e, Geometry g, uint home, out bool guessed)
        {
            guessed = false; uint low = e.Cluster & 0xFFFF; long top = g.ClusterCount > 0 ? g.ClusterCount : (s.Source.Length - g.Base) / g.ClusterSize;
            if (top <= 65536) return low;
            if (carvedSize == null) { carvedSize = new Dictionary<long, long>(); foreach (CarvedFile c in s.Carved) carvedSize[c.Pos] = c.Size; }
            Sig want = Types.SigOf(Types.ExtOf(e.Name)); long mid = home >> 16, max = top >> 16; uint first = 0; bool have = false;
            if (want != Sig.None)
                for (int d = 0; d <= 2 * max + 1; d++)
                {
                    long hi = mid + (d % 2 == 0 ? d / 2 : -(d + 1) / 2); if (hi < 0 || hi > max) continue;
                    uint t = (uint)hi << 16 | low; bool known; if (t < 2 || Probe(g.PosOf(t), d < 8, out known) != want) continue;
                    long cs; if (carvedSize.TryGetValue(g.PosOf(t), out cs) && cs <= e.Size && cs > e.Size - 8192) return t;
                    if (!have) { have = true; first = t; }
                }
            if (have) return first;
            guessed = true; return (uint)mid << 16 | low;
        }
        static long Up(long n, int c) { return (n + c - 1) / c * c; }
        static string KnownPath(DirEntry d) { string p = ""; int g = 0; while (d != null && g++ < 60) { p = Join(d.Name, p).TrimEnd('\\'); d = d.Parent; } return p; }

        Dictionary<string, FatDir> fatByCluster;
        string FatPath(FatDir d, Geometry g, Dictionary<string, DirEntry> names, int depth)
        {
            string p, key = g.Base + "|" + g.ClusterSize + "|" + d.Self;
            if (d.Root) return "";
            if (paths.TryGetValue(d, out p)) return p;
            paths[d] = "Unnamed folders";
            if (fatByCluster == null)
            {
                fatByCluster = new Dictionary<string, FatDir>();
                foreach (FatDir x in s.FatDirs) if (x.Self != 0) fatByCluster[x.Pos.ToString()] = x;
            }
            DirEntry e; string name = names.TryGetValue(key, out e) ? e.Name : "Folder " + d.Self;
            FatDir up; string parent = "";
            if (d.Parent >= 2 && depth < 60) parent = fatByCluster.TryGetValue(g.PosOf(d.Parent).ToString(), out up) && up.Self == d.Parent ? FatPath(up, g, names, depth + 1) : "Unnamed folders";
            return paths[d] = Join(parent, name);
        }

        // ---------------------------------------------------------------- exFAT
        void BuildExFat()
        {
            List<DirEntry> lost = new List<DirEntry>(), all = new List<DirEntry>();
            foreach (DirEntry e in s.Entries.Values) if (e.ExFat) { all.Add(e); if (!e.Walked) { e.Parent = null; lost.Add(e); } }
            if (all.Count == 0) return;
            List<Geometry> cand = new List<Geometry>();
            foreach (Geometry g in s.Volumes) if (g.Kind == Origin.ExFat) cand.Add(g);
            Dictionary<Geometry, List<DirEntry>> groups = new Dictionary<Geometry, List<DirEntry>>(); List<DirEntry> rest = new List<DirEntry>();
            foreach (DirEntry e in lost)
            {
                Geometry o = cand.Find(delegate(Geometry g) { return e.Pos >= g.VolStart && e.Pos < g.VolStart + g.VolLength; });
                if (o == null) rest.Add(e); else Add2(groups, o, e);
            }
            if (rest.Count > 0) Add2(groups, new Geometry { Kind = Origin.ExFat, ClusterSize = 0 }, rest.ToArray());
            foreach (KeyValuePair<Geometry, List<DirEntry>> gr in groups)
            {
                List<Sample> l = new List<Sample>();
                foreach (DirEntry e in gr.Value) { Sig sg = Types.SigOf(Types.ExtOf(e.Name)); if (!e.IsDir && sg != Sig.None && e.Cluster >= 2) l.Add(new Sample { Unit = e.Cluster, Sig = sg }); }
                List<Sample> few = l.Count <= 80 ? l : l.GetRange(0, 80); if (l.Count > 80) for (int i = 0; i < 80; i++) few[i] = l[(int)((long)i * l.Count / 80)];
                Geometry best = null; double bs = 0; int m;
                foreach (Geometry g in cand) { double v = Score(g, few, true, out m); if (v > bs) { bs = v; best = g; } }
                if (bs < 0.25) { Geometry g = Vote(l, Origin.ExFat); if (g != null) { double v = Score(g, few, false, out m); if (v > bs) { bs = v; best = g; } } }
                bool ok = best != null; if (!ok) best = gr.Key.ClusterSize > 0 ? gr.Key : null;
                if (best == null) continue;
                // Ordner anhand ihrer Lage: Eintrag liegt im Speicherbereich seines Ordners
                Dictionary<long, Unit> us = new Dictionary<long, Unit>(); int cs = best.ClusterSize; Unit u;
                foreach (DirEntry e in gr.Value) At(us, best, e.Pos).E.Add(e);
                foreach (bool deleted in new[] { true, false })
                    foreach (DirEntry e in gr.Value)
                    {
                        if (!e.IsDir || e.Deleted != deleted || e.Cluster < 2) continue;
                        int n = (int)Math.Min(100000, Math.Max(1, Up(e.Size, cs) / cs));
                        for (int i = 0; i < (e.Contiguous ? n : 1); i++) if (us.TryGetValue(e.Cluster + i, out u)) { u.Dir = e; u.Max = e.Contiguous ? 1 : n; }
                    }
                if (s.Current != null && s.Current.Same(best))
                    foreach (DirEntry e in all) if (e.IsDir && e.Exists && e.KnownRuns != null) foreach (Run r in e.KnownRuns) for (long p = r.Pos; p < r.Pos + r.Len; p += cs) if (us.TryGetValue((p - best.Base) / cs, out u)) { u.Dir = e; u.Max = 1; }
                gr.Value.AddRange(Link(us.Values, cs, true));
                foreach (Unit t in us.Values)
                {
                    if (t.Prev != null || t.Dir == null) continue;
                    for (Unit v = t; v != null; v = v.Next)
                        foreach (DirEntry e in v.E)
                        {
                            DirEntry up = (DirEntry)t.Dir; int n = 0; while (up != null && up != e && n++ < 60) up = up.Parent;
                            if (up == null) e.Parent = (DirEntry)t.Dir;         // sonst waere der Ordner in sich selbst enthalten
                        }
                }
                foreach (DirEntry e in gr.Value) if (!e.IsDir) AddExFat(e, best, ok);
            }
            foreach (DirEntry e in all) if (!e.IsDir && e.Walked) AddExFat(e, s.Current, true);
        }
        static void Add2(Dictionary<Geometry, List<DirEntry>> d, Geometry g, params DirEntry[] e) { List<DirEntry> l; if (!d.TryGetValue(g, out l)) d[g] = l = new List<DirEntry>(); l.AddRange(e); }

        void AddExFat(DirEntry e, Geometry g, bool confirmed)
        {
            if (e.Size <= 0 || e.Cluster < 2 || g == null || e.Size > s.Source.Length) return;
            FoundFile f = new FoundFile { Name = e.Name, Size = e.Size, InitSize = e.ValidSize, Created = e.Created, Modified = e.Modified, Origin = Origin.ExFat, Exists = e.Exists };
            f.Runs = e.KnownRuns ?? new[] { new Run(g.PosOf(e.Cluster), Up(e.Size, g.ClusterSize)) };
            string p = KnownPath(e.Parent); DirEntry top = e; int n = 0; while (top.Parent != null && n++ < 60) top = top.Parent;
            f.Dir = p == "" && !e.InRoot && !e.Exists ? "Unnamed folders" : p;
            Rate(f, confirmed, true, e.Deleted);
            if (f.Quality == Quality.Gut && !f.Exists && !e.Contiguous && f.Size > g.ClusterSize) { f.Quality = Quality.Unsicher; f.QualityText = "The file was spread over several places; only the first part is certain."; }
            files.Add(f);
        }

        // ---------------------------------------------------------------- Papierkorb
        void RecycleBin()
        {
            Dictionary<string, string> orig = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (FoundFile f in files)
            {
                if (f.Name.Length < 8 || !f.Name.StartsWith("$I") || f.Dir.IndexOf("$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase) < 0) continue;
                byte[] b = f.Resident;
                if (b == null) { if (f.Quality == Quality.Schlecht || f.StartPos < 0 || readBudget-- <= 0) continue; b = s.Source.ReadBytes(f.StartPos, (int)Math.Min(f.Size, 4096)); }
                if (b.Length < 30) continue;
                long v = B.I64(b, 0); string p = v == 1 && b.Length >= 544 ? Encoding.Unicode.GetString(b, 24, 520) : v == 2 ? Encoding.Unicode.GetString(b, 28, Math.Min(b.Length - 28, (int)Math.Min(B.U32(b, 24), 2000) * 2)) : "";
                int z = p.IndexOf('\0'); if (z >= 0) p = p.Substring(0, z);
                if (p.Length > 3 && p[1] == ':') orig[f.Dir + "\\$R" + f.Name.Substring(2)] = p.Substring(3);
            }
            if (orig.Count == 0) return;
            files.RemoveAll(delegate(FoundFile f) { return f.Name.StartsWith("$I") && f.Name.Length >= 8 && orig.ContainsKey(f.Dir + "\\$R" + f.Name.Substring(2)); });
            foreach (FoundFile f in files)
            {
                int i = f.Dir.IndexOf("$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase); if (i < 0) continue;
                string full = f.Dir + "\\" + f.Name, to; int r = full.IndexOf("\\$R", i + 12, StringComparison.Ordinal); if (r < 0) continue;
                int e = full.IndexOf('\\', r + 1); string head = e < 0 ? full : full.Substring(0, e);
                if (!orig.TryGetValue(head, out to)) continue;
                string res = "Recycle Bin\\" + to + (e < 0 ? "" : full.Substring(e)); int k = res.LastIndexOf('\\');
                f.Dir = res.Substring(0, k); f.Name = res.Substring(k + 1);
            }
        }

        // ---------------------------------------------------------------- Funde ohne Namen
        void BuildCarved()
        {
            HashSet<long> taken = new HashSet<long>(); List<Run> spans = new List<Run>();
            foreach (FoundFile f in files)
            {
                if (f.Runs == null || f.Quality == Quality.Schlecht) continue;
                taken.Add(f.StartPos);
                if (f.Quality != Quality.Gut) continue;
                long left = f.Size;
                foreach (Run r in f.Runs) { if (left <= 0) break; if (r.Pos >= 0) spans.Add(new Run(r.Pos, Math.Min(r.Len, left))); left -= r.Len; }
            }
            spans.Sort(delegate(Run a, Run b) { return a.Pos.CompareTo(b.Pos); });
            long[] maxEnd = new long[spans.Count]; long me = 0;
            for (int i = 0; i < spans.Count; i++) { me = Math.Max(me, spans[i].Pos + spans[i].Len); maxEnd[i] = me; }

            List<CarvedFile> cl = new List<CarvedFile>(s.Carved);
            cl.Sort(delegate(CarvedFile a, CarvedFile b) { int c = a.Pos.CompareTo(b.Pos); return c != 0 ? c : b.Size.CompareTo(a.Size); });
            Dictionary<Sig, long> streamEnd = new Dictionary<Sig, long>(); long lastPos = -1;
            Dictionary<string, int> used = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase); int num = 0;
            foreach (CarvedFile c in cl)
            {
                if (c.Pos == lastPos || taken.Contains(c.Pos)) continue;
                int lo = 0, hi = spans.Count; while (lo < hi) { int mid = (lo + hi) / 2; if (spans[mid].Pos <= c.Pos) lo = mid + 1; else hi = mid; }
                if (lo > 0 && maxEnd[lo - 1] > c.Pos) continue;                 // steckt in einer schon gefundenen Datei
                if (c.Sig == Sig.Ts || c.Sig == Sig.Ps || c.Sig == Sig.Mp3)
                {
                    long e; if (streamEnd.TryGetValue(c.Sig, out e) && c.Pos < e) continue;
                    streamEnd[c.Sig] = c.Pos + c.Size;
                }
                lastPos = c.Pos;
                Category cat = Types.CategoryOf(c.Ext); num++;
                string kind = cat == Category.Pictures ? "Picture" : cat == Category.Videos ? "Video" : cat == Category.Music ? "Audio" : cat == Category.Documents ? "Document" : cat == Category.Archives ? "Archive" : "File";
                string stem = c.Title != "" ? Recovery.Clean(c.Title) : c.Date.Year > 1985 ? kind + " " + c.Date.ToString("yyyy-MM-dd HH-mm-ss") : kind + " " + num.ToString("000000");
                int k; string id = c.Ext + "|" + stem; if (used.TryGetValue(id, out k)) { used[id] = ++k; stem += " (" + k + ")"; } else used[id] = 1;
                files.Add(new FoundFile
                {
                    Name = stem + "." + c.Ext, Dir = "No original name\\" + cat + "\\" + c.Ext, Size = c.Size, Modified = c.Date, Created = c.Date, Info = c.Info,
                    Origin = Origin.Spur, Runs = new[] { new Run(c.Pos, c.Size) }, Quality = c.Good ? Quality.Gut : Quality.Unsicher,
                    QualityText = c.Good ? "Recognized by its content, structure is complete. Name and folder are no longer known." : "Recognized by its content, but the end is missing or damaged."
                });
            }
            // Ordner mit zehntausenden Dateien sind im Explorer kaum zu benutzen
            Dictionary<string, List<FoundFile>> by = new Dictionary<string, List<FoundFile>>();
            foreach (FoundFile f in files) if (f.Origin == Origin.Spur) Add(by, f.Dir, f);
            foreach (List<FoundFile> l in by.Values) if (l.Count > 2000) for (int i = 0; i < l.Count; i++) l[i].Dir += "\\Part " + (i / 1000 + 1).ToString("000");
        }
    }
}
