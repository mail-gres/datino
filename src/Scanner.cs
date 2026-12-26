using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

namespace Datino
{
    public enum ScanMode { Quick, Deep }
    public enum ScanState { Ready, Running, Paused, Done, Lost, Failed }

    /// <summary>
    /// Durchsucht ein Laufwerk Block fuer Block nach alten Verzeichniseintraegen (NTFS, FAT, exFAT)
    /// und nach Dateiinhalten. Die gesammelten Rohdaten wertet ResultBuilder aus.
    /// </summary>
    public class Scanner : IDisposable
    {
        public BlockSource Source;
        public ChunkCache Cache;
        Carver carver;

        // Rohdaten des Suchlaufs
        public List<NtfsRecord> Records = new List<NtfsRecord>();
        public List<NtfsRecord> Extensions = new List<NtfsRecord>();
        public List<DirHint> Hints = new List<DirHint>();
        public List<FatDir> FatDirs = new List<FatDir>();
        public Dictionary<long, DirEntry> Entries = new Dictionary<long, DirEntry>();
        public Dictionary<long, Sig> Hits = new Dictionary<long, Sig>();
        public List<CarvedFile> Carved = new List<CarvedFile>();
        public List<Geometry> Volumes = new List<Geometry>();
        public BitArray Done;

        // aktuelles Dateisystem
        public Geometry Current;
        public List<Run> CurrentMft = new List<Run>();
        public long CurrentMftValid;
        public int CurrentRecSize = 1024;
        public byte[] AllocMap; public long AllocBase; public int AllocCluster;

        public ScanMode Mode = ScanMode.Deep;
        public ScanState State = ScanState.Ready;
        public string Message = "", Phase = "";
        public long DoneChunks, TotalChunks, Position;
        public double Seconds, Speed;             // Bytes je Sekunde
        public readonly int[] Found = new int[6]; // je Kategorie, nur Zwischenstand
        public int NamedCount;
        public long ZeroChunks;                   // Bloecke ohne jeden Inhalt
        public List<Run> Zero = new List<Run>();  // leere Bereiche (nur Nullen), unsortiert
        public string SessionFile;
        public SourceRef Ref;
        public DateTime Started = DateTime.Now;
        public readonly int[] Density = new int[DensityCells];   // Funde je Abschnitt, fuer die Karte
        public const int DensityCells = 800;

        readonly ManualResetEvent go = new ManualResetEvent(true), parked = new ManualResetEvent(false);
        volatile bool stop;
        Thread thread;
        readonly Dictionary<long, Sig> startsKnown = new Dictionary<long, Sig>();   // Dateianfaenge laut Dateilisten
        readonly Dictionary<Sig, long[]> covered = new Dictionary<Sig, long[]>();

        public Scanner(BlockSource src, ScanMode mode)
        {
            Source = src; Mode = mode;
            Cache = new ChunkCache(src); carver = new Carver(Cache);
            Done = new BitArray((int)Cache.ChunkCount);
        }

        public bool IsScanned(long pos) { long i = pos / ChunkCache.ChunkSize; return i >= 0 && i < Done.Length && Done[(int)i]; }
        public bool Complete { get { return DoneChunks >= Cache.ChunkCount; } }

        // ---------------------------------------------------------------- Steuerung
        public void Start()
        {
            stop = false; go.Set(); State = ScanState.Running; Message = "";
            thread = new Thread(Run) { IsBackground = true, Name = "Suche", Priority = ThreadPriority.BelowNormal };
            thread.Start();
        }
        public void Pause() { if (State == ScanState.Running) { go.Reset(); State = ScanState.Paused; } }
        public void Resume() { if (State == ScanState.Paused) { State = ScanState.Running; go.Set(); } }
        public void Stop()
        {
            stop = true; go.Set();
            if (thread != null && thread != Thread.CurrentThread) thread.Join();
            if (State == ScanState.Running || State == ScanState.Paused) State = ScanState.Ready;
        }
        /// <summary>Wartet, bis der Suchlauf wirklich ruht und die Rohdaten gelesen werden duerfen.</summary>
        public void WaitParked()
        {
            while (thread != null && thread.IsAlive && !parked.WaitOne(50)) { }
        }
        /// <summary>Nach einem Verbindungsabbruch mit dem neu geoeffneten Laufwerk weitermachen.</summary>
        public void Replace(BlockSource s)
        {
            Stop(); if (s.Length / ChunkCache.ChunkSize != Source.Length / ChunkCache.ChunkSize) throw new InvalidDataException("This is not the same drive.");
            Source.Dispose(); s.BadBytes = Source.BadBytes; Source = s; Cache = new ChunkCache(s); carver = new Carver(Cache); State = ScanState.Ready;
        }
        public void Mark(long pos) { long i = pos * DensityCells / Math.Max(1, Source.Length); if (i >= 0 && i < DensityCells) Density[i]++; }
        public void Dispose() { Stop(); if (Source != null) Source.Dispose(); }

        void Run()
        {
            try
            {
                Native.SetThreadExecutionState(Native.ES_CONTINUOUS | Native.ES_SYSTEM_REQUIRED);
                RunCore();
                if (!stop) State = ScanState.Done;
            }
            catch (DeviceLostException ex) { State = ScanState.Lost; Message = ex.Message; }
            catch (Exception ex) { State = ScanState.Failed; Message = ex.Message; Program.Log(ex); }
            finally
            {
                Native.SetThreadExecutionState(Native.ES_CONTINUOUS);
                if (SessionFile != null) try { Session.Save(this, SessionFile); } catch (Exception ex) { Program.Log(ex); }
            }
        }

        void RunCore()
        {
            Phase = "Checking the file system";
            if (!currentRead) ReadCurrent();
            List<long> prio = PriorityChunks();
            TotalChunks = Mode == ScanMode.Quick ? 0 : Cache.ChunkCount;
            DoneChunks = 0; for (int i = 0; i < Done.Length; i++) if (Done[i]) DoneChunks++;
            Stopwatch sw = Stopwatch.StartNew(), save = Stopwatch.StartNew();
            double secBase = Seconds; long mark = 0; double markT = 0; long bytes = 0;

            // Phase 1: Bereiche, in denen Windows seine Dateilisten anlegt
            Phase = "Searching for old file lists";
            HashSet<long> seen = new HashSet<long>();
            Queue<long> q = new Queue<long>();
            foreach (long c in prio) if (seen.Add(c)) q.Enqueue(c);
            if (Mode == ScanMode.Quick) TotalChunks = q.Count;
            int quickExtra = 0;
            while (q.Count > 0 && !stop)
            {
                long c = q.Dequeue();
                if (c < 0 || c >= Cache.ChunkCount) continue;
                bool meta = true;
                if (!Done[(int)c])
                {
                    int before = Records.Count + FatDirs.Count;
                    if (!Step(c, q.Count > 0 ? q.Peek() : c + 1, -1)) break;
                    meta = Records.Count + FatDirs.Count > before;
                    bytes += ChunkCache.ChunkSize;
                }
                else meta = false;
                // Dem Fund folgen, solange weitere Eintraege kommen
                if (meta && quickExtra < 4000)
                    for (int k = 1; k <= 8; k++) if (c + k < Cache.ChunkCount && seen.Add(c + k)) { q.Enqueue(c + k); quickExtra++; if (Mode == ScanMode.Quick) TotalChunks++; }
                Seconds = secBase + sw.Elapsed.TotalSeconds;
            }

            // Phase 2: das ganze Laufwerk
            if (Mode == ScanMode.Deep)
            {
                Phase = "Scanning the whole drive";
                TotalChunks = Cache.ChunkCount;
                for (long c = 0; c < Cache.ChunkCount && !stop; c++)
                {
                    if (Done[(int)c]) continue;
                    long n1 = Next(c + 1), n2 = n1 < 0 ? -1 : Next(n1 + 1);
                    if (!Step(c, n1, n2)) break;
                    bytes += ChunkCache.ChunkSize;
                    double t = sw.Elapsed.TotalSeconds;
                    Seconds = secBase + t;
                    if (t - markT > 5) { double v = (bytes - mark) / (t - markT); Speed = Speed == 0 ? v : Speed * 0.7 + v * 0.3; mark = bytes; markT = t; }
                    if (save.Elapsed.TotalMinutes > 10 && SessionFile != null)
                    {
                        try { Session.Save(this, SessionFile); } catch (IOException ex) { Program.Log(ex); }
                        save.Restart();
                    }
                }
            }
            Cache.EndPass();
        }

        long Next(long c) { while (c < Cache.ChunkCount && Done[(int)c]) c++; return c < Cache.ChunkCount ? c : -1; }

        bool Step(long c, long n1, long n2)
        {
            if (!go.WaitOne(0)) { parked.Set(); go.WaitOne(); parked.Reset(); }
            if (stop) return false;
            if (n1 >= Cache.ChunkCount) n1 = -1;
            byte[] b = Cache.GetChunk(c, n1, n2);
            Position = c * ChunkCache.ChunkSize;
            Process(b, Position);
            Done[(int)c] = true; DoneChunks++;
            return true;
        }

        // ---------------------------------------------------------------- Vorhandenes Dateisystem
        bool currentRead;
        public void ReadCurrent()
        {
            currentRead = true;
            byte[] b = Source.ReadBytes(0, 65536);
            if (b.Length < 512) return;
            Current = Geometry.FromBoot(b, 0, 0);
            if (Current == null) return;
            AddVolume(Current);
            try
            {
                if (Current.Kind == Origin.Ntfs) ReadCurrentNtfs(); else ReadCurrentFat();
            }
            catch (DeviceLostException) { throw; }
            catch (Exception ex) { Program.Log(ex); }                  // beschaedigtes Dateisystem: Suche laeuft trotzdem
        }

        public void AddVolume(Geometry g)
        {
            foreach (Geometry x in Volumes) if (x.Same(g)) return;
            if (g.VolStart >= 0 && Volumes.Count < 500) Volumes.Add(g);
        }

        void ReadCurrentNtfs()
        {
            byte[] r = Source.ReadBytes(Current.MftPos, 4096);
            NtfsRecord m = Ntfs.Parse(r, Current.MftPos);
            if (m == null || m.RecNo != 0 || m.Pieces == null) return;
            CurrentRecSize = m.RecSize; CurrentMftValid = m.InitSize;
            foreach (NtfsPiece p in m.Pieces) foreach (NRun x in p.Runs) if (x.Lcn >= 0) CurrentMft.Add(new Run(Current.PosOf(x.Lcn), x.Len * Current.ClusterSize));
            // Eintrag 6 = $Bitmap: welche Bereiche das heutige Dateisystem belegt
            NtfsRecord bm = Ntfs.Parse(Source.ReadBytes(Current.MftPos + 6 * m.RecSize, 4096), 0);
            if (bm != null && bm.Pieces != null && bm.Size > 0 && bm.Size < 1 << 30)
            {
                byte[] map = new byte[bm.Size]; long o = 0;
                foreach (NtfsPiece p in bm.Pieces) foreach (NRun x in p.Runs)
                    {
                        long n = Math.Min(x.Len * Current.ClusterSize, map.Length - o);
                        for (long k = 0; k < n && x.Lcn >= 0; k += 1 << 20) Source.Read(Current.PosOf(x.Lcn) + k, map, (int)(o + k), (int)Math.Min(1 << 20, n - k));
                        o += Math.Max(n, 0);
                    }
                AllocMap = map; AllocBase = Current.Base; AllocCluster = Current.ClusterSize;
            }
        }

        /// <summary>true, wenn der MFT-Eintrag zum heutigen Dateisystem gehoert.</summary>
        public bool InCurrentMft(NtfsRecord r)
        {
            long vcn = 0;
            foreach (Run x in CurrentMft)
            {
                if (r.Pos >= x.Pos && r.Pos < x.Pos + x.Len)
                {
                    long off = vcn + r.Pos - x.Pos;
                    return off / CurrentRecSize == r.RecNo && (CurrentMftValid <= 0 || off < CurrentMftValid);
                }
                vcn += x.Len;
            }
            return false;
        }

        uint[] fat;
        void ReadCurrentFat()
        {
            Geometry g = Current;
            if (g.ClusterCount > 300000000 || g.FatLen > 1200L << 20) return;
            int n = (int)Math.Min(g.ClusterCount + 2, g.FatLen * 8 / g.FatBits);
            byte[] raw = new byte[g.FatLen];
            for (long k = 0; k < raw.Length; k += 1 << 20) Source.Read(g.FatPos + k, raw, (int)k, (int)Math.Min(1 << 20, raw.Length - k));
            fat = new uint[n];
            for (int i = 0; i < n; i++)
            {
                if (g.FatBits == 32) fat[i] = g.Kind == Origin.ExFat ? B.U32(raw, i * 4) : B.U32(raw, i * 4) & 0x0FFFFFFF;
                else if (g.FatBits == 16) { uint v = (uint)B.U16(raw, i * 2); fat[i] = v >= 0xFFF7 ? v | 0x0FFF0000 : v; }
                else { int o = i * 3 / 2; if (o + 1 >= raw.Length) break; uint v = (uint)((i & 1) == 0 ? B.U16(raw, o) & 0xFFF : B.U16(raw, o) >> 4); fat[i] = v >= 0xFF7 ? v | 0x0FFFF000 : v; }
            }
            raw = null;
            AllocBase = g.Base; AllocCluster = g.ClusterSize;
            byte[] map = new byte[n / 8 + 1];
            if (g.Kind == Origin.Fat) for (int i = 2; i < n; i++) if (fat[i] != 0) map[i >> 3] |= (byte)(1 << (i & 7));
            byte[] root = g.RootPos >= 0 ? Source.ReadBytes(g.RootPos, g.RootLen) : ReadRuns(Chain(g.RootCluster, long.MaxValue), 64 << 20);
            if (g.Kind == Origin.ExFat)
                for (int o = 0; o + 32 <= root.Length && root[o] != 0; o += 32)
                    if (root[o] == 0x81)
                    {
                        // Belegungsliste; Bit 0 steht fuer Cluster 2
                        long len = B.I64(root, o + 24); byte[] bm = ReadRuns(Chain(B.U32(root, o + 20), len), (int)Math.Min(len, 1 << 29));
                        for (int i = 2; i < n && (i - 2) / 8 < bm.Length; i++) if ((bm[(i - 2) >> 3] >> (i - 2 & 7) & 1) != 0) map[i >> 3] |= (byte)(1 << (i & 7));
                        break;
                    }
            AllocMap = map;
            HashSet<uint> visited = new HashSet<uint>();
            Run[] rootRuns = g.RootPos >= 0 ? new[] { new Run(g.RootPos, g.RootLen) } : Chain(g.RootCluster, long.MaxValue);
            Walk(root, rootRuns, null, visited, 0);
            fat = null;
        }

        Run[] Chain(uint c, long size)
        {
            List<Run> r = new List<Run>(); long got = 0; int guard = 0;
            while (c >= 2 && c < fat.Length && got < size && guard++ < fat.Length)
            {
                long p = Current.PosOf(c);
                if (r.Count > 0 && r[r.Count - 1].Pos + r[r.Count - 1].Len == p) r[r.Count - 1] = new Run(r[r.Count - 1].Pos, r[r.Count - 1].Len + Current.ClusterSize);
                else r.Add(new Run(p, Current.ClusterSize));
                got += Current.ClusterSize;
                uint nx = fat[c];
                if (nx == 0 && got < size && size != long.MaxValue && Current.Kind == Origin.ExFat) { c++; continue; }   // exFAT: zusammenhaengend ohne Kette
                c = nx;
            }
            return r.ToArray();
        }
        byte[] ReadRuns(Run[] runs, int max)
        {
            long n = 0; foreach (Run r in runs) n += r.Len;
            byte[] b = new byte[Math.Min(n, max)]; int o = 0;
            foreach (Run r in runs) { int k = (int)Math.Min(r.Len, b.Length - o); if (k <= 0) break; Source.Read(r.Pos, b, o, k); o += k; }
            return b;
        }
        static long PosIn(Run[] runs, long off) { foreach (Run r in runs) { if (off < r.Len) return r.Pos + off; off -= r.Len; } return -1; }

        void Walk(byte[] dir, Run[] runs, DirEntry parent, HashSet<uint> visited, int depth)
        {
            if (depth > 60 || stop) return;
            List<DirEntry> list = new List<DirEntry>();
            if (Current.Kind == Origin.Fat)
            {
                Fat.ParseDir(dir, 0, dir.Length, 0, false, list);
                foreach (DirEntry e in list) e.Pos = PosIn(runs, e.Pos);
            }
            else
                for (int o = 0; o + 96 <= dir.Length; o += 32)
                {
                    DirEntry e = Fat.ParseExFat(dir, o, dir.Length - o, PosIn(runs, o));
                    if (e != null) { list.Add(e); o += 32 * dir[o + 1]; }
                }
            foreach (DirEntry e in list)
            {
                e.Parent = parent; e.InRoot = parent == null; e.Walked = true;
                if (!e.Deleted)
                {
                    e.Exists = true;
                    long len = e.IsDir && Current.Kind == Origin.Fat ? long.MaxValue : e.Size;
                    if (e.Cluster >= 2) e.KnownRuns = e.Contiguous ? new[] { new Run(Current.PosOf(e.Cluster), Round(len)) } : Chain(e.Cluster, len);
                }
                Entries[e.Pos] = e;
                if (e.IsDir && !e.Deleted && e.KnownRuns != null && visited.Add(e.Cluster)) Walk(ReadRuns(e.KnownRuns, 32 << 20), e.KnownRuns, e, visited, depth + 1);
            }
        }
        long Round(long n) { return (n + Current.ClusterSize - 1) / Current.ClusterSize * Current.ClusterSize; }

        /// <summary>Belegt das heutige Dateisystem diesen Bereich? Liefert den belegten Anteil 0..1.</summary>
        public double AllocatedShare(Run[] runs)
        {
            if (AllocMap == null) return 0;
            long hit = 0, all = 0;
            foreach (Run r in runs)
            {
                if (r.Pos < 0) continue;
                long a = (r.Pos - AllocBase) / AllocCluster, e = (r.Pos + r.Len - 1 - AllocBase) / AllocCluster;
                long step = Math.Max(1, (e - a) / 5000);
                for (long k = a; k <= e; k += step) { all++; if (k >= 0 && k >> 3 < AllocMap.Length && (AllocMap[k >> 3] >> (int)(k & 7) & 1) != 0) hit++; }
            }
            return all == 0 ? 0 : (double)hit / all;
        }

        List<long> PriorityChunks()
        {
            List<long> r = new List<long>(); long cs = ChunkCache.ChunkSize;
            r.Add(0);
            foreach (Run x in CurrentMft) for (long p = x.Pos / cs; p <= (x.Pos + x.Len - 1) / cs; p++) r.Add(p);
            List<long> starts = new List<long> { 0 };
            foreach (Geometry g in Volumes) if (g.VolStart > 0) starts.Add(g.VolStart);
            if (Current == null)
            {
                // Ganze Festplatte: uebliche Partitionsanfaenge und Partitionstabelle
                starts.Add(1 << 20); starts.Add(32256); starts.Add(32768);
                byte[] m = Source.ReadBytes(0, 34 * 512);
                if (m.Length >= 512 && m[510] == 0x55 && m[511] == 0xAA)
                    for (int i = 0; i < 4; i++) { long s = B.U32(m, 446 + 16 * i + 8) * (long)Source.SectorSize; if (m[446 + 16 * i + 4] != 0 && s > 0) starts.Add(s); }
                int go = Source.SectorSize;
                if (m.Length > go + 512 && B.Is(m, go, "EFI PART"))
                    for (int i = 0; i < 64 && go * 2 + 128 * i + 128 <= m.Length; i++) { long s = B.I64(m, go * 2 + 128 * i + 32) * go; if (s > 0) starts.Add(s); }
            }
            foreach (long s in starts)
            {
                if (s >= Source.Length) continue;
                byte[] b = Source.ReadBytes(s, 512 * 13);
                Geometry g = b.Length >= 512 ? Geometry.FromBoot(b, 0, s) : null;
                if (g != null) AddVolume(g);
                // Windows legt die Dateiliste seit Vista 3 GB hinter dem Anfang ab, sonst nahe dem Anfang oder in der Mitte
                r.Add(s / cs);
                foreach (long off in new[] { 3L << 30, 16384, g != null ? g.VolLength / 2 : Source.Length / 2 })
                    for (int k = 0; k < 4; k++) r.Add((s + off) / cs + k);
                if (g != null && g.MftPos > 0) r.Add(g.MftPos / cs);
            }
            r.RemoveAll(delegate(long x) { return x < 0 || x >= Cache.ChunkCount; });
            return r;
        }

        // ---------------------------------------------------------------- Ein Block
        unsafe void Process(byte[] b, long basePos)
        {
            int n = b.Length / 512 * 512; bool empty = true;
            fixed (byte* p = b)
                for (int o = 0; o < n; o += 512)
                {
                    uint w = *(uint*)(p + o);
                    if (w == 0 && *(uint*)(p + o + 4) == 0) continue;
                    empty = false;
                    if (w == 0x454C4946) { FileRecord(b, o, basePos + o); continue; }            // "FILE"
                    if (w == 0x58444E49) { Index(b, o, basePos + o); continue; }                 // "INDX"
                    if ((w & 0xFFFF) == 0x202E) { DotDir(b, o, basePos + o); continue; }         // ". "
                    if ((p[o + 11] & 0xC0) == 0 && Fat.LooksLikeDir(b, o)) { DirPart(basePos + o); continue; }
                    byte b0 = (byte)w;
                    if (p[o + 510] == 0x55 && p[o + 511] == 0xAA && (b0 == 0xEB || b0 == 0xE9)) Boot(b, o, basePos + o);
                    // exFAT-Ordner: Dateieintrag (85/05) direkt gefolgt vom Stream-Eintrag (C0/40)
                    for (int k = 0; k < 480; k += 32)
                        if ((p[o + k] & 0x7F) == 5 && (p[o + k + 32] & 0x7F) == 0x40) ExFat(b, o + k, basePos + o + k);
                    if ((p[o + 480] & 0x7F) == 5 && o + 512 < n && (p[o + 512] & 0x7F) == 0x40) ExFat(b, o + 480, basePos + o + 480);
                    if (!Carver.MayMatch((int)(w & 0xFFFF))) continue;
                    Sig s = Carver.Detect(b, o, b.Length - o);
                    if (s != Sig.None) Hit(basePos + o, s);
                }
            if (empty) ZeroChunks++;
            fixed (byte* p = b)
                for (int o = 0; o + 4096 <= b.Length; o += 4096) if (IsZero(p + o)) AddZero(basePos + o, 4096);
        }

        static unsafe bool IsZero(byte* p) { for (int i = 0; i < 4096; i += 32) if ((*(ulong*)(p + i) | *(ulong*)(p + i + 8) | *(ulong*)(p + i + 16) | *(ulong*)(p + i + 24)) != 0) return false; return true; }
        void AddZero(long pos, int len)
        {
            int k = Zero.Count - 1;
            if (k >= 0 && Zero[k].Pos + Zero[k].Len == pos) Zero[k] = new Run(Zero[k].Pos, Zero[k].Len + len);
            else if (k < 0 || Zero.Count < 4000000) Zero.Add(new Run(pos, len));
        }

        void FileRecord(byte[] b, int o, long pos)
        {
            uint size = o + 32 <= b.Length ? B.U32(b, o + 28) : 0;
            if (size != 1024 && size != 4096 && size != 2048) return;
            byte[] r = new byte[size];
            if (o + size <= b.Length) Buffer.BlockCopy(b, o, r, 0, (int)size);
            else if (Cache.Read(pos, r, 0, (int)size) < size) return;
            NtfsRecord rec = Ntfs.Parse(r, pos);
            if (rec == null) return;
            if (rec.BaseRef != 0) { if (rec.Pieces != null) Extensions.Add(rec); return; }
            if (rec.Name == null) return;
            Records.Add(rec); Mark(pos);
            if (rec.IsDir || rec.RecNo < 24) return;
            NamedCount++; Found[(int)Types.CategoryOf(Types.ExtOf(rec.Name))]++;
            if (Current != null && Current.Kind == Origin.Ntfs && rec.Pieces != null && rec.Pieces[0].StartVcn == 0 && rec.Pieces[0].Runs.Count > 0 && rec.Pieces[0].Runs[0].Lcn > 0)
                startsKnown[Current.PosOf(rec.Pieces[0].Runs[0].Lcn)] = Types.SigOf(Types.ExtOf(rec.Name));
        }

        void Index(byte[] b, int o, long pos)
        {
            byte[] r = new byte[4096];
            if (o + 4096 <= b.Length) Buffer.BlockCopy(b, o, r, 0, 4096); else Cache.Read(pos, r, 0, 4096);
            Ntfs.ParseIndex(r, pos, Hints);
        }

        void DotDir(byte[] b, int o, long pos)
        {
            uint self, parent;
            if (!Fat.IsDirStart(b, o, out self, out parent)) return;
            FatDir d = new FatDir { Pos = pos, Self = self, Parent = parent };
            byte[] r = Cache.ReadBytes(pos, 65536);
            int from = 64, stopAt; partFrom = pos;
            for (int round = 0; round < 64; round++)
            {
                bool end = Fat.ParseDir(r, from, r.Length, pos + 65536L * round, true, d.Entries, out stopAt); partTo = pos + 65536L * round + stopAt;
                if (end || r.Length < 65536) break;
                r = Cache.ReadBytes(pos + 65536L * (round + 1), 65536); from = 0;
            }
            FatDirs.Add(d);
            foreach (DirEntry e in d.Entries)
            {
                e.Owner = d;
                if (Entries.ContainsKey(e.Pos)) { Entries[e.Pos].Owner = d; continue; }
                Entries[e.Pos] = e; Count(e);
            }
        }

        long partFrom, partTo;       // zuletzt gelesener Ordnerbereich
        /// <summary>Ordnerinhalt ohne "." am Anfang: Fortsetzung eines grossen Ordners oder altes Hauptverzeichnis.</summary>
        void DirPart(long pos)
        {
            if (pos >= partFrom && pos < partTo) return;
            byte[] r = Cache.ReadBytes(pos, 65536); int end; List<DirEntry> l = new List<DirEntry>();
            Fat.ParseDir(r, 0, r.Length, pos, true, l, out end); partFrom = pos; partTo = pos + Math.Max(512, end);
            l.RemoveAll(delegate(DirEntry e) { return Entries.ContainsKey(e.Pos); });
            if (l.Count == 0) return;
            FatDir d = new FatDir { Pos = pos, Entries = l }; FatDirs.Add(d);
            foreach (DirEntry e in l) { e.Owner = d; Entries[e.Pos] = e; Count(e); }
        }

        void ExFat(byte[] b, int o, long pos)
        {
            if (Entries.ContainsKey(pos)) return;
            int need = 32 * (b[o + 1] + 1);
            if (need > 640) return;
            DirEntry e = o + need <= b.Length ? Fat.ParseExFat(b, o, b.Length - o, pos) : Fat.ParseExFat(Cache.ReadBytes(pos, need), 0, need, pos);
            if (e == null) return;
            Entries[pos] = e; Count(e);
        }

        void Count(DirEntry e)
        {
            if (e.IsDir) return;
            NamedCount++; Found[(int)Types.CategoryOf(Types.ExtOf(e.Name))]++;
            if (Current != null && Current.Kind != Origin.Ntfs && Current.Kind == (e.ExFat ? Origin.ExFat : Origin.Fat) && e.Cluster >= 2 && !(e.Deleted && !e.ExFat)) startsKnown[Current.PosOf(e.Cluster)] = Types.SigOf(Types.ExtOf(e.Name));
        }

        void Boot(byte[] b, int o, long pos)
        {
            Geometry g = Geometry.FromBoot(b, o, pos);
            if (g == null) return;
            if (g.Kind == Origin.Ntfs)
            {
                AddVolume(g);
                // Sicherungskopie im letzten Sektor des Laufwerks
                if (pos - g.VolLength >= 0) AddVolume(g.MovedTo(pos - g.VolLength));
            }
            else
            {
                int ss = 512; long back = (g.Kind == Origin.ExFat ? 12 : 6) * ss;
                AddVolume(g);
                if (pos >= back) AddVolume(g.MovedTo(pos - back));
            }
        }

        void Hit(long pos, Sig s)
        {
            long[] cov;
            bool stream = s == Sig.Ts || s == Sig.Ps || s == Sig.Mp3;
            if (stream && covered.TryGetValue(s, out cov) && pos > cov[0] && pos < cov[1]) return;
            if (!stream) Hits[pos] = s;
            Mark(pos);
            Sig known;
            if (s == Sig.Exe || s == Sig.Gz || startsKnown.TryGetValue(pos, out known) && known == s) return;
            CarvedFile f = carver.Carve(pos, s);
            if (stream) { covered[s] = new[] { pos, pos + (f == null ? 65536 : f.Size) }; if (f != null) Hits[pos] = s; }
            if (f == null) return;
            Carved.Add(f);
            Found[(int)Types.CategoryOf(f.Ext)]++;
        }
    }
}
