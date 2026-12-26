using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace Datino
{
    /// <summary>
    /// Schreibt Dateien in grossen Stuecken am Windows-Zwischenspeicher vorbei, mehrere gleichzeitig. Viele externe Festplatten
    /// brechen sonst nach einigen Gigabyte auf einen Bruchteil ihres Tempos ein. Gelesen wird waehrenddessen schon die naechste Datei.
    /// </summary>
    internal sealed class FastWriter : IDisposable
    {
        const int Chunk = 8 << 20, Align = 4096, Small = 1 << 20, Buffers = 24, Threads = 4;
        const uint GENERIC_WRITE = 0x40000000, WRITE_ATTRIBUTES = 0x100, CREATE_NEW = 1, NO_BUFFERING = 0x20000000;

        [DllImport("kernel32.dll", SetLastError = true)] static extern unsafe bool WriteFile(SafeFileHandle h, byte* b, int n, out int done, IntPtr ov);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetFileInformationByHandle(SafeFileHandle h, int cls, ref long info, int size);
        [DllImport("kernel32.dll", SetLastError = true)] static extern unsafe bool SetFileTime(SafeFileHandle h, long* created, long* access, long* write);

        internal class Block { public byte[] Data; public int Off, Len; public GCHandle Pin; }

        /// <summary>Eine Datei, die gerade gelesen und geschrieben wird. Der Leser schreibt hinein und ruft am Ende Finish oder Abort auf.</summary>
        public sealed class Job : Stream
        {
            internal FastWriter W; internal string FullPath; internal Block Cur; internal volatile bool Aborted;
            internal readonly BlockingCollection<Block> Queue = new BlockingCollection<Block>();
            public FoundFile File; public string Path; public bool NonZero; public Exception Error; public long Written;

            public override void Write(byte[] b, int o, int n)
            {
                while (n > 0)
                {
                    if (Cur == null) { Cur = W.free.Take(); Cur.Len = 0; }
                    int k = Math.Min(n, Chunk - Cur.Len); Buffer.BlockCopy(b, o, Cur.Data, Cur.Off + Cur.Len, k); Cur.Len += k; o += k; n -= k;
                    if (Cur.Len == Chunk) { Queue.Add(Cur); Cur = null; }
                }
            }
            public void Finish() { if (Cur != null) { Queue.Add(Cur); Cur = null; } Queue.CompleteAdding(); }
            public void Abort() { Aborted = true; Finish(); }
            public override void Flush() { }
            public override bool CanRead { get { return false; } }
            public override bool CanSeek { get { return false; } }
            public override bool CanWrite { get { return true; } }
            public override long Length { get { throw new NotSupportedException(); } }
            public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
            public override int Read(byte[] b, int o, int n) { throw new NotSupportedException(); }
            public override long Seek(long o, SeekOrigin s) { throw new NotSupportedException(); }
            public override void SetLength(long n) { throw new NotSupportedException(); }
        }

        readonly BlockingCollection<Block> free = new BlockingCollection<Block>(); readonly List<Block> all = new List<Block>();
        readonly BlockingCollection<Job> jobs = new BlockingCollection<Job>(); readonly List<Thread> threads = new List<Thread>();
        readonly Action<int> wrote; readonly Action<Job> done;

        /// <param name="wrote">wird nach jedem geschriebenen Stueck gerufen</param>
        /// <param name="done">wird je Datei einmal gerufen, auch bei Fehlern; Aufrufe koennen gleichzeitig kommen</param>
        public FastWriter(Action<int> wrote, Action<Job> done)
        {
            this.wrote = wrote; this.done = done;
            for (int i = 0; i < Buffers; i++)
            {
                Block b = new Block { Data = new byte[Chunk + Align] }; b.Pin = GCHandle.Alloc(b.Data, GCHandleType.Pinned);
                b.Off = (int)((Align - b.Pin.AddrOfPinnedObject().ToInt64() % Align) % Align); all.Add(b); free.Add(b);
            }
            for (int i = 0; i < Threads; i++) { Thread t = new Thread(Loop) { IsBackground = true, Name = "Schreiben" }; threads.Add(t); t.Start(); }
        }

        public Job Start(FoundFile f, string path, string fullPath) { Job j = new Job { W = this, File = f, Path = path, FullPath = fullPath }; jobs.Add(j); return j; }

        /// <summary>Wartet, bis alles geschrieben ist.</summary>
        public void Dispose()
        {
            jobs.CompleteAdding(); foreach (Thread t in threads) t.Join();
            foreach (Block b in all) b.Pin.Free();
        }

        void Loop()
        {
            foreach (Job j in jobs.GetConsumingEnumerable())
            {
                bool made = false;
                try { Save(j, ref made); } catch (Exception ex) { j.Error = ex; }
                Block b; while (!j.Queue.IsCompleted) if (j.Queue.TryTake(out b, 200)) free.Add(b);        // nach einem Fehler: Rest verwerfen
                if (made && (j.Error != null || j.Aborted)) try { System.IO.File.Delete(j.FullPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                done(j);
            }
        }

        static Block Next(Job j) { Block b; return j.Queue.TryTake(out b, Timeout.Infinite) ? b : null; }

        static IOException Fail(int code) { return new IOException(new System.ComponentModel.Win32Exception(code).Message, unchecked((int)0x80070000) | code); }

        unsafe void Save(Job j, ref bool made)
        {
            Block b = Next(j); if (j.Aborted) { if (b != null) free.Add(b); return; }
            if (b == null || b.Len <= Small)      // kleine Dateien auf einmal, der Umweg um den Zwischenspeicher lohnt da nicht
            {
                try
                {
                    using (FileStream o = new FileStream(j.FullPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1))
                    { made = true; if (b != null) { o.Write(b.Data, b.Off, b.Len); j.Written += b.Len; wrote(b.Len); } o.Flush(); Times(o.SafeFileHandle, j.File); }
                }
                finally { if (b != null) free.Add(b); }
                return;
            }
            uint how = NO_BUFFERING; SafeFileHandle h = Open(j, how); made = true;
            try
            {
                for (; b != null; b = Next(j))
                {
                    try
                    {
                        int n = (b.Len + Align - 1) / Align * Align, k; Array.Clear(b.Data, b.Off + b.Len, n - b.Len);
                        fixed (byte* p = b.Data)
                            for (int o = 0; o < n; o += k)
                                if (!WriteFile(h, p + b.Off + o, n - o, out k, IntPtr.Zero))
                                {
                                    int code = Marshal.GetLastWin32Error(); if (code != 87 || how == 0 || j.Written + o > 0) throw Fail(code);
                                    h.Dispose(); System.IO.File.Delete(j.FullPath); how = 0; h = Open(j, how); k = 0;      // Ziel kann das nicht: normal schreiben
                                }
                                else if (k == 0) throw Fail(112);
                        j.Written += b.Len; wrote(b.Len);
                    }
                    finally { free.Add(b); }
                    if (j.Aborted) return;
                }
                long end = j.Written; if (end % Align != 0 && !SetFileInformationByHandle(h, 6, ref end, 8)) throw Fail(Marshal.GetLastWin32Error());
                Times(h, j.File);
            }
            finally { h.Dispose(); }
        }

        static SafeFileHandle Open(Job j, uint how)
        {
            SafeFileHandle h = Native.CreateFileW(j.FullPath, GENERIC_WRITE | WRITE_ATTRIBUTES, Native.FILE_SHARE_READ, IntPtr.Zero, CREATE_NEW, how, IntPtr.Zero);
            if (h.IsInvalid) throw Fail(Marshal.GetLastWin32Error());
            long size = j.File.Size;                                      // Platz am Stueck belegen; die Dateigroesse waechst erst mit dem Schreiben
            if (!SetFileInformationByHandle(h, 5, ref size, 8) && Marshal.GetLastWin32Error() == 112) { h.Dispose(); System.IO.File.Delete(j.FullPath); throw Fail(112); }
            return h;
        }

        static unsafe void Times(SafeFileHandle h, FoundFile f)
        {
            try
            {
                long c = f.Created.Year > 1980 ? f.Created.ToFileTime() : 0, m = f.Modified.Year > 1980 ? f.Modified.ToFileTime() : 0;
                if (c != 0 || m != 0) SetFileTime(h, c != 0 ? &c : null, null, m != 0 ? &m : null);
            }
            catch (ArgumentException) { }
        }
    }
}
