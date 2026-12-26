using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace Datino
{
    /// <summary>Beschreibt, was durchsucht wird, damit eine gespeicherte Suche das Laufwerk wiederfindet.</summary>
    public class SourceRef
    {
        public string Title = "", Model = "", Image = "";
        public long DiskSize, Offset, Length;       // Length = 0: ganze Festplatte
        public string Letter = "";

        /// <summary>Oeffnet die Quelle; null, wenn das Laufwerk gerade nicht angeschlossen ist.</summary>
        public BlockSource Open(List<DiskInfo> disks)
        {
            if (Image != "") return File.Exists(Image) ? new ImageSource(Image) : null;
            foreach (DiskInfo d in disks)
            {
                if (d.Model != Model || d.Size != DiskSize) continue;
                BlockSource s;
                if (Length == 0) s = new DeviceSource(d.Path, d.Size, d.SectorSize, Title);
                else
                {
                    PartitionInfo p = d.Partitions.Find(delegate(PartitionInfo x) { return x.Offset == Offset && x.Length == Length; });
                    if (p == null) continue;
                    // Ueber den Laufwerksbuchstaben lesen: funktioniert auch bei entsperrtem BitLocker
                    s = p.Letter != "" ? (BlockSource)new DeviceSource(@"\\.\" + p.Letter, p.Length, d.SectorSize, Title)
                        : new SliceSource(new DeviceSource(d.Path, d.Size, d.SectorSize, Title), p.Offset, p.Length, Title);
                }
                s.DiskNumbers.Add(d.Number);
                return s;
            }
            return null;
        }
    }

    public class SessionInfo { public string File; public SourceRef Ref; public DateTime Started; public ScanMode Mode; public double Percent; public int Named, CarvedCount; }

    /// <summary>Speichert den Stand einer Suche, damit sie nach einer Unterbrechung weitergehen kann.</summary>
    public static class Session
    {
        const string Magic = "DATENRETTER-1";
        public static string Folder { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Datino"); } }

        public static void Save(Scanner s, string file)
        {
            if (s.Ref == null) return;
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            string tmp = file + ".tmp";
            using (FileStream fs = File.Create(tmp))
            {
                BinaryWriter h = new BinaryWriter(fs, Encoding.UTF8);
                h.Write(Magic); WriteRef(h, s.Ref); h.Write(s.Started.Ticks); h.Write((int)s.Mode);
                h.Write(s.TotalChunks == 0 ? 0.0 : Math.Min(1, (double)s.DoneChunks / s.TotalChunks)); h.Write(s.NamedCount); h.Write(s.Carved.Count);
                h.Flush();
                using (DeflateStream z = new DeflateStream(fs, CompressionLevel.Fastest, true))
                using (BinaryWriter w = new BinaryWriter(new BufferedStream(z, 1 << 16), Encoding.Unicode)) Body(s, w);
            }
            if (File.Exists(file)) File.Replace(tmp, file, null); else File.Move(tmp, file);
        }

        static void WriteRef(BinaryWriter w, SourceRef r) { w.Write(r.Title); w.Write(r.Model); w.Write(r.Image); w.Write(r.Letter); w.Write(r.DiskSize); w.Write(r.Offset); w.Write(r.Length); }
        static SourceRef ReadRef(BinaryReader r) { return new SourceRef { Title = r.ReadString(), Model = r.ReadString(), Image = r.ReadString(), Letter = r.ReadString(), DiskSize = r.ReadInt64(), Offset = r.ReadInt64(), Length = r.ReadInt64() }; }

        static void Body(Scanner s, BinaryWriter w)
        {
            w.Write(s.Seconds); w.Write(s.ZeroChunks); w.Write(s.Done.Length); byte[] d = new byte[s.Done.Length / 8 + 1]; s.Done.CopyTo(d, 0); w.Write(d);
            foreach (int x in s.Found) w.Write(x);
            w.Write(s.Volumes.Count); foreach (Geometry g in s.Volumes) WriteGeo(w, g);
            w.Write(s.Records.Count); foreach (NtfsRecord r in s.Records) WriteRec(w, r);
            w.Write(s.Extensions.Count); foreach (NtfsRecord r in s.Extensions) WriteRec(w, r);
            w.Write(s.Hints.Count); foreach (DirHint h in s.Hints) { w.Write(h.RecNo); w.Write(h.Seq); w.Write(h.Parent); w.Write(h.Pos); w.Write(h.Name); }
            w.Write(s.FatDirs.Count); foreach (FatDir f in s.FatDirs) { w.Write(f.Pos); w.Write(f.Self); w.Write(f.Parent); w.Write(f.Entries.Count); foreach (DirEntry e in f.Entries) WriteEntry(w, e); }
            List<DirEntry> ex = new List<DirEntry>(); foreach (DirEntry e in s.Entries.Values) if (e.ExFat && !e.Walked) ex.Add(e);
            w.Write(ex.Count); foreach (DirEntry e in ex) WriteEntry(w, e);
            w.Write(s.Hits.Count); foreach (KeyValuePair<long, Sig> h in s.Hits) { w.Write(h.Key); w.Write((byte)h.Value); }
            w.Write(s.Carved.Count); foreach (CarvedFile c in s.Carved) { w.Write(c.Pos); w.Write(c.Size); w.Write((byte)c.Sig); w.Write(c.Good); w.Write(c.Ext); w.Write(c.Title); w.Write(c.Info); w.Write(c.Date.Ticks); }
            w.Write(s.Zero.Count); foreach (Run z in s.Zero) { w.Write(z.Pos); w.Write(z.Len); }
        }

        static void WriteGeo(BinaryWriter w, Geometry g)
        {
            w.Write((byte)g.Kind); w.Write(g.Base); w.Write(g.ClusterSize); w.Write(g.VolStart); w.Write(g.VolLength); w.Write(g.MftPos); w.Write(g.FatPos); w.Write(g.FatLen);
            w.Write(g.RootCluster); w.Write(g.FatBits); w.Write(g.RootPos); w.Write(g.RootLen); w.Write(g.ClusterCount);
        }
        static void WriteRec(BinaryWriter w, NtfsRecord r)
        {
            w.Write(r.Pos); w.Write(r.RecNo); w.Write(r.Seq); w.Write(r.RecSize); w.Write((byte)((r.InUse ? 1 : 0) | (r.IsDir ? 2 : 0) | (r.HasAttrList ? 4 : 0) | (r.Name != null ? 8 : 0) | (r.Resident != null ? 16 : 0) | (r.Pieces != null ? 32 : 0)));
            w.Write(r.BaseRef); w.Write(r.Parent); if (r.Name != null) w.Write(r.Name); w.Write(r.Created.Ticks); w.Write(r.Modified.Ticks); w.Write(r.Size); w.Write(r.InitSize);
            if (r.Resident != null) { w.Write(r.Resident.Length); w.Write(r.Resident); }
            w.Write(r.DataFlags); w.Write(r.CompUnitLog);
            if (r.Pieces != null) { w.Write(r.Pieces.Count); foreach (NtfsPiece p in r.Pieces) { w.Write(p.StartVcn); w.Write(p.Runs.Count); foreach (NRun n in p.Runs) { w.Write(n.Lcn); w.Write(n.Len); } } }
        }
        static void WriteEntry(BinaryWriter w, DirEntry e)
        {
            w.Write(e.Pos); w.Write(e.Name); w.Write((byte)((e.IsDir ? 1 : 0) | (e.Deleted ? 2 : 0) | (e.Contiguous ? 4 : 0) | (e.ExFat ? 8 : 0))); w.Write(e.Cluster); w.Write(e.Size); w.Write(e.ValidSize); w.Write(e.Created.Ticks); w.Write(e.Modified.Ticks);
        }

        public static SessionInfo Peek(string file)
        {
            try
            {
                using (FileStream fs = File.OpenRead(file)) using (BinaryReader r = new BinaryReader(fs, Encoding.UTF8))
                {
                    if (r.ReadString() != Magic) return null;
                    return new SessionInfo { File = file, Ref = ReadRef(r), Started = new DateTime(r.ReadInt64()), Mode = (ScanMode)r.ReadInt32(), Percent = r.ReadDouble(), Named = r.ReadInt32(), CarvedCount = r.ReadInt32() };
                }
            }
            catch (IOException) { return null; }
            catch (ArgumentException) { return null; }
        }

        public static List<SessionInfo> List()
        {
            List<SessionInfo> l = new List<SessionInfo>();
            if (Directory.Exists(Folder)) foreach (string f in Directory.GetFiles(Folder, "*.suche")) { SessionInfo i = Peek(f); if (i != null) l.Add(i); }
            l.Sort(delegate(SessionInfo a, SessionInfo b) { return b.Started.CompareTo(a.Started); });
            return l;
        }

        public static Scanner Load(string file, BlockSource src)
        {
            using (FileStream fs = File.OpenRead(file))
            {
                BinaryReader h = new BinaryReader(fs, Encoding.UTF8); h.ReadString();
                SourceRef rf = ReadRef(h); DateTime st = new DateTime(h.ReadInt64()); ScanMode mode = (ScanMode)h.ReadInt32(); h.ReadDouble(); int named = h.ReadInt32(); h.ReadInt32();
                Scanner s = new Scanner(src, mode) { Ref = rf, Started = st, NamedCount = named, SessionFile = file };
                using (DeflateStream z = new DeflateStream(fs, CompressionMode.Decompress))
                using (BinaryReader r = new BinaryReader(new BufferedStream(z, 1 << 16), Encoding.Unicode))
                {
                    s.Seconds = r.ReadDouble(); s.ZeroChunks = r.ReadInt64(); int n = r.ReadInt32(); byte[] d = r.ReadBytes(n / 8 + 1);
                    if (n != s.Done.Length) throw new InvalidDataException("The saved scan doesn't match this drive.");
                    s.Done = new BitArray(d) { Length = n };
                    for (int i = 0; i < 6; i++) s.Found[i] = r.ReadInt32();
                    n = r.ReadInt32(); for (int i = 0; i < n; i++) s.Volumes.Add(new Geometry { Kind = (Origin)r.ReadByte(), Base = r.ReadInt64(), ClusterSize = r.ReadInt32(), VolStart = r.ReadInt64(), VolLength = r.ReadInt64(), MftPos = r.ReadInt64(), FatPos = r.ReadInt64(), FatLen = r.ReadInt64(), RootCluster = r.ReadUInt32(), FatBits = r.ReadInt32(), RootPos = r.ReadInt64(), RootLen = r.ReadInt32(), ClusterCount = r.ReadInt64() });
                    n = r.ReadInt32(); for (int i = 0; i < n; i++) s.Records.Add(ReadRec(r));
                    n = r.ReadInt32(); for (int i = 0; i < n; i++) s.Extensions.Add(ReadRec(r));
                    n = r.ReadInt32(); for (int i = 0; i < n; i++) s.Hints.Add(new DirHint { RecNo = r.ReadUInt32(), Seq = r.ReadUInt16(), Parent = r.ReadUInt64(), Pos = r.ReadInt64(), Name = r.ReadString() });
                    n = r.ReadInt32();
                    for (int i = 0; i < n; i++)
                    {
                        FatDir f = new FatDir { Pos = r.ReadInt64(), Self = r.ReadUInt32(), Parent = r.ReadUInt32() }; int m = r.ReadInt32();
                        for (int k = 0; k < m; k++) { DirEntry e = ReadEntry(r); e.Owner = f; f.Entries.Add(e); s.Entries[e.Pos] = e; }
                        s.FatDirs.Add(f);
                    }
                    n = r.ReadInt32(); for (int i = 0; i < n; i++) { DirEntry e = ReadEntry(r); s.Entries[e.Pos] = e; }
                    n = r.ReadInt32(); for (int i = 0; i < n; i++) { long p = r.ReadInt64(); s.Hits[p] = (Sig)r.ReadByte(); }
                    n = r.ReadInt32(); for (int i = 0; i < n; i++) s.Carved.Add(new CarvedFile { Pos = r.ReadInt64(), Size = r.ReadInt64(), Sig = (Sig)r.ReadByte(), Good = r.ReadBoolean(), Ext = r.ReadString(), Title = r.ReadString(), Info = r.ReadString(), Date = new DateTime(r.ReadInt64()) });
                    try { n = r.ReadInt32(); for (int i = 0; i < n; i++) s.Zero.Add(new Run(r.ReadInt64(), r.ReadInt64())); } catch (EndOfStreamException) { }      // fehlt in aelteren Dateien
                }
                s.TotalChunks = s.Cache.ChunkCount; foreach (bool b in s.Done) if (b) s.DoneChunks++;
                if (mode == ScanMode.Quick) s.TotalChunks = s.DoneChunks;
                foreach (NtfsRecord r in s.Records) s.Mark(r.Pos);
                foreach (long p in s.Hits.Keys) s.Mark(p);
                // Das heutige Dateisystem frisch einlesen: es kann sich seitdem geaendert haben
                s.ReadCurrent();
                s.State = s.DoneChunks >= s.TotalChunks ? ScanState.Done : ScanState.Ready;
                return s;
            }
        }

        static NtfsRecord ReadRec(BinaryReader r)
        {
            NtfsRecord x = new NtfsRecord { Pos = r.ReadInt64(), RecNo = r.ReadUInt32(), Seq = r.ReadUInt16(), RecSize = r.ReadInt32() }; int fl = r.ReadByte();
            x.InUse = (fl & 1) != 0; x.IsDir = (fl & 2) != 0; x.HasAttrList = (fl & 4) != 0; x.BaseRef = r.ReadUInt64(); x.Parent = r.ReadUInt64(); if ((fl & 8) != 0) x.Name = r.ReadString();
            x.Created = new DateTime(r.ReadInt64()); x.Modified = new DateTime(r.ReadInt64()); x.Size = r.ReadInt64(); x.InitSize = r.ReadInt64();
            if ((fl & 16) != 0) x.Resident = r.ReadBytes(r.ReadInt32());
            x.DataFlags = r.ReadUInt16(); x.CompUnitLog = r.ReadInt32();
            if ((fl & 32) != 0)
            {
                int n = r.ReadInt32(); x.Pieces = new List<NtfsPiece>(n);
                for (int i = 0; i < n; i++) { NtfsPiece p = new NtfsPiece { StartVcn = r.ReadInt64() }; int m = r.ReadInt32(); for (int k = 0; k < m; k++) p.Runs.Add(new NRun { Lcn = r.ReadInt64(), Len = r.ReadInt64() }); x.Pieces.Add(p); }
            }
            return x;
        }
        static DirEntry ReadEntry(BinaryReader r)
        {
            DirEntry e = new DirEntry { Pos = r.ReadInt64(), Name = r.ReadString() }; int fl = r.ReadByte();
            e.IsDir = (fl & 1) != 0; e.Deleted = (fl & 2) != 0; e.Contiguous = (fl & 4) != 0; e.ExFat = (fl & 8) != 0;
            e.Cluster = r.ReadUInt32(); e.Size = r.ReadInt64(); e.ValidSize = r.ReadInt64(); e.Created = new DateTime(r.ReadInt64()); e.Modified = new DateTime(r.ReadInt64());
            return e;
        }
    }
}
