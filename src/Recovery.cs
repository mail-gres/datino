using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Datino
{
    /// <summary>Liest Dateiinhalte vom Laufwerk und schreibt sie in einen Zielordner auf einem anderen Laufwerk.</summary>
    public class Recovery
    {
        // ---------------------------------------------------------------- Inhalt lesen
        /// <summary>Schreibt den Dateiinhalt nach dst. nonZero=false, wenn nur Nullen gelesen wurden.</summary>
        public static long CopyContent(BlockSource src, FoundFile f, Stream dst, long max, Func<bool> cancel, Action<long> progress, out bool nonZero)
        {
            nonZero = false;
            long total = Math.Min(f.Size, max), done = 0;
            if (f.Resident != null)
            {
                int n = (int)Math.Min(total, f.Resident.Length); dst.Write(f.Resident, 0, n);
                foreach (byte x in f.Resident) if (x != 0) { nonZero = true; break; }
                return n;
            }
            long init = f.InitSize >= 0 && f.InitSize < f.Size && f.CompUnit == 0 ? f.InitSize : f.Size;
            byte[] buf = new byte[1 << 20];
            if (f.CompUnit > 0)
            {
                byte[] raw = new byte[f.CompUnit], plain = new byte[f.CompUnit];
                for (long u = 0; done < total; u++)
                {
                    if (cancel != null && cancel()) return done;
                    int real = ReadUnit(src, f.Runs, u * f.CompUnit, raw); byte[] o = raw;
                    if (real == 0) Array.Clear(raw, 0, raw.Length);
                    else if (real < f.CompUnit) { if (!Ntfs.Decompress(raw, real, plain)) Array.Clear(plain, 0, plain.Length); o = plain; }
                    int n = (int)Math.Min(f.CompUnit, total - done);
                    if (!nonZero) nonZero = HasData(o, n);
                    dst.Write(o, 0, n); done += n; if (progress != null) progress(n);
                }
                return done;
            }
            foreach (Run r in f.Runs)
            {
                for (long k = 0; k < r.Len && done < total; )
                {
                    if (cancel != null && cancel()) return done;
                    int n = (int)Math.Min(Math.Min(buf.Length, r.Len - k), total - done);
                    int got = r.Pos < 0 || done >= init ? 0 : Math.Max(0, src.Read(r.Pos + k, buf, 0, n));
                    if (got < n) Array.Clear(buf, got, n - got);
                    if (done + n > init && done < init) Array.Clear(buf, (int)(init - done), (int)(done + n - init));
                    if (!nonZero) nonZero = HasData(buf, n);
                    dst.Write(buf, 0, n); k += n; done += n; if (progress != null) progress(n);
                }
                if (done >= total) break;
            }
            // fehlende Angaben am Ende: mit Nullen auffuellen, damit die Groesse stimmt
            Array.Clear(buf, 0, buf.Length);
            while (done < total && total - done < 1L << 34)
            {
                if (cancel != null && cancel()) return done;
                int n = (int)Math.Min(buf.Length, total - done); dst.Write(buf, 0, n); done += n; if (progress != null) progress(n);
            }
            return done;
        }

        static bool HasData(byte[] b, int n) { for (int i = 0; i < n; i++) if (b[i] != 0) return true; return false; }

        /// <summary>Liest eine Kompressionseinheit; Rueckgabe: tatsaechlich gespeicherte Bytes.</summary>
        static int ReadUnit(BlockSource src, Run[] runs, long off, byte[] buf)
        {
            int real = 0, want = buf.Length; long at = 0; int o = 0;
            foreach (Run r in runs)
            {
                if (at + r.Len <= off) { at += r.Len; continue; }
                long skip = Math.Max(0, off + o - at); int n = (int)Math.Min(r.Len - skip, want - o);
                if (n > 0)
                {
                    if (r.Pos >= 0) { src.Read(r.Pos + skip, buf, o, n); real = o + n; }
                    else Array.Clear(buf, o, n);
                    o += n;
                }
                at += r.Len; if (o >= want) break;
            }
            return real;
        }

        public static byte[] Load(BlockSource src, FoundFile f, int max)
        {
            using (MemoryStream m = new MemoryStream((int)Math.Min(f.Size, max))) { bool nz; CopyContent(src, f, m, max, null, null, out nz); return m.ToArray(); }
        }

        // ---------------------------------------------------------------- Zielpruefung
        /// <summary>Null, wenn das Ziel in Ordnung ist, sonst eine verstaendliche Begruendung.</summary>
        public static string CheckTarget(BlockSource src, string dir, long bytes, long largest)
        {
            string root;
            try { root = Path.GetPathRoot(Path.GetFullPath(dir)); }
            catch (Exception) { return "This folder isn't valid."; }
            string probe = dir; while (!Directory.Exists(probe)) { probe = Path.GetDirectoryName(probe); if (string.IsNullOrEmpty(probe)) return "This drive can't be reached."; }
            if (src.DiskNumbers.Count > 0)
                foreach (int d in Native.DisksOfPath(probe))
                    if (src.DiskNumbers.Contains(d))
                        return "This folder is on the drive you want to recover. Saving there would overwrite the files you are looking for. Please choose another drive.";
            try
            {
                if (!root.StartsWith(@"\\"))
                {
                    DriveInfo di = new DriveInfo(root);
                    if (di.AvailableFreeSpace < bytes + (50L << 20)) return "Only " + Fmt.Size(di.AvailableFreeSpace) + " free on " + root.Substring(0, 2) + ", but " + Fmt.Size(bytes) + " are needed.";
                    if (largest >= 4L << 30 && di.DriveFormat.StartsWith("FAT")) return "The destination drive is formatted with " + di.DriveFormat + " and can't store files over 4 GB. Please choose a drive with NTFS or exFAT.";
                }
            }
            catch (IOException) { return "This drive isn't ready."; }
            return null;
        }

        // ---------------------------------------------------------------- Namen
        static readonly HashSet<string> Reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9" };
        public static string Clean(string n)
        {
            StringBuilder sb = new StringBuilder(n.Length);
            foreach (char c in n) sb.Append(c < 32 || "<>:\"/\\|?*".IndexOf(c) >= 0 ? '_' : c);
            string r = sb.ToString().TrimEnd(' ', '.');
            if (r.Trim() == "" || r.Trim('.') == "") r = "_";
            int dot = r.IndexOf('.'); if (Reserved.Contains(dot < 0 ? r : r.Substring(0, dot))) r = "_" + r;
            if (r.Length > 200) { string x = Path.GetExtension(r); if (x.Length > 12) x = ""; r = r.Substring(0, 200 - x.Length) + x; }
            return r;
        }
        static string Long(string p) { return p.StartsWith(@"\\?\") ? p : p.StartsWith(@"\\") ? @"\\?\UNC\" + p.Substring(2) : @"\\?\" + p; }

        // ---------------------------------------------------------------- Ablauf
        public long TotalBytes, DoneBytes; public int TotalFiles, DoneFiles, Ok, Empty; public double Seconds;
        public List<string> Problems = new List<string>(); public string CurrentName = "", Fatal; public bool Running, Cancelled;
        public string Target;
        volatile bool cancel;
        public void Cancel() { cancel = true; }

        /// <summary>Was mit gleichem Namen und gleicher Groesse schon im Ziel liegt, gilt als gerettet, auch wenn kein Datum zum Vergleichen da ist.</summary>
        public bool Resume;
        public int Skipped;

        public void Run(BlockSource src, List<FoundFile> files, string target, bool keepFolders)
        {
            target = Path.GetFullPath(target); Running = true; Target = target; Stopwatch sw = Stopwatch.StartNew(); object gate = new object();
            TotalFiles = files.Count; foreach (FoundFile f in files) TotalBytes += f.Size;
            // In der Reihenfolge auf der Platte lesen: weniger Kopfbewegungen, deutlich schneller
            List<FoundFile> order = new List<FoundFile>(files);
            order.Sort(delegate(FoundFile a, FoundFile b) { return a.StartPos.CompareTo(b.StartPos); });
            Native.SetThreadExecutionState(Native.ES_CONTINUOUS | Native.ES_SYSTEM_REQUIRED);
            Dictionary<string, string> dirs = new Dictionary<string, string>(); HashSet<string> taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Action<FoundFile, Exception, long> failed = delegate(FoundFile f, Exception ex, long written)
            {
                int hr = Marshal.GetHRForException(ex) & 0xFFFF;
                lock (gate)
                {
                    if (hr == 112 || hr == 39) { if (Fatal == null) Fatal = "The destination drive is full."; }
                    else if (!Directory.Exists(Path.GetPathRoot(target))) { if (Fatal == null) Fatal = "The destination drive can no longer be reached."; }
                    else if (ex is IOException || ex is UnauthorizedAccessException) { Problems.Add(f.Dir + "\\" + f.Name + ": " + ex.Message); DoneBytes += f.Size - written; DoneFiles++; }
                    else { if (Fatal == null) Fatal = ex.Message; Program.Log(ex); }
                }
            };
            try
            {
                Directory.CreateDirectory(Long(target));
                using (FastWriter w = new FastWriter(delegate(int n) { lock (gate) { DoneBytes += n; Seconds = sw.Elapsed.TotalSeconds; } }, delegate(FastWriter.Job j)
                {
                    if (j.Error != null) { failed(j.File, j.Error, j.Written); return; }
                    if (j.Aborted) return;
                    lock (gate)
                    {
                        j.File.RecoveredTo = j.Path; DoneFiles++; Seconds = sw.Elapsed.TotalSeconds;
                        if (j.NonZero) Ok++;
                        else { Empty++; Problems.Add("Contains only zeros (content is gone): " + j.Path); }
                    }
                }))
                    foreach (FoundFile f in order)
                    {
                        if (cancel) { Cancelled = true; break; }
                        if (Fatal != null) break;
                        CurrentName = f.Name; FastWriter.Job job = null;
                        try
                        {
                            string rel = keepFolders ? f.Dir : f.Category.ToString(), dir;
                            if (!dirs.TryGetValue(rel, out dir))
                            {
                                dir = target;
                                foreach (string part in rel.Split('\\')) if (part != "") dir = dir.TrimEnd('\\') + "\\" + Clean(part);
                                Directory.CreateDirectory(Long(dir)); dirs[rel] = dir;
                            }
                            string path = dir.TrimEnd('\\') + "\\" + Clean(f.Name);
                            if (!taken.Contains(path) && Same(path, f))
                            {
                                taken.Add(path); lock (gate) { f.RecoveredTo = path; Ok++; Skipped++; DoneFiles++; DoneBytes += f.Size; }
                                continue;
                            }
                            path = Unique(dir, Clean(f.Name), taken); taken.Add(path);
                            job = w.Start(f, path, Long(path)); bool nz;
                            CopyContent(src, f, job, long.MaxValue, delegate { return cancel || Fatal != null; }, null, out nz);
                            job.NonZero = nz;
                            if (cancel || Fatal != null) { job.Abort(); Cancelled = cancel; break; }
                            job.Finish();
                        }
                        catch (DeviceLostException) { if (job != null) job.Abort(); throw; }
                        catch (Exception ex)
                        {
                            if (job != null) job.Abort();
                            if (!(ex is IOException || ex is UnauthorizedAccessException)) throw;
                            failed(f, ex, 0);
                        }
                    }
            }
            catch (DeviceLostException ex) { Fatal = ex.Message; }
            catch (Exception ex) { if (Fatal == null) Fatal = ex.Message; Program.Log(ex); }
            finally { Native.SetThreadExecutionState(Native.ES_CONTINUOUS); }
            Seconds = sw.Elapsed.TotalSeconds;
            if (Problems.Count > 0)
                try { File.WriteAllLines(Long(Unique(target, "Datino - Notes.txt", taken)), Problems, Encoding.UTF8); } catch (Exception ex) { Program.Log(ex); }
            Running = false;
        }

        /// <summary>Liegt genau diese Datei schon dort, etwa weil das Speichern unterbrochen wurde?</summary>
        bool Same(string path, FoundFile f)
        {
            FileInfo i = new FileInfo(Long(path)); if (!i.Exists || i.Length != f.Size) return false;
            return f.Modified.Year > 1980 ? Math.Abs((i.LastWriteTime - f.Modified).TotalSeconds) < 3 : Resume;
        }

        static string Unique(string dir, string name, HashSet<string> taken)
        {
            string x = Path.GetExtension(name), stem = name.Substring(0, name.Length - x.Length);
            for (int i = 1; ; i++)
            {
                string p = dir.TrimEnd('\\') + "\\" + (i == 1 ? name : stem + " (" + i + ")" + x);
                if (!taken.Contains(p) && !File.Exists(Long(p)) && !Directory.Exists(Long(p))) return p;
            }
        }
    }
}
