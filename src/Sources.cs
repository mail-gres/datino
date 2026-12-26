using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace Datino
{
    public class DeviceLostException : IOException
    {
        public DeviceLostException(string m) : base(m) { }
    }

    /// <summary>Blockquelle, die nur lesen kann. Unlesbare Stellen werden mit Nullen gefuellt und gezaehlt.</summary>
    public abstract class BlockSource : IDisposable
    {
        public long Length;
        public int SectorSize = 512;
        public string Name = "";
        public string Path = "";
        public List<int> DiskNumbers = new List<int>();
        public long BadBytes;

        /// <summary>Liest ausgerichtete Bloecke; Rueckgabe false bei Lesefehler.</summary>
        protected abstract bool ReadRaw(long pos, byte[] buf, int off, int count, out bool lost);
        public abstract void Dispose();

        readonly object io = new object();
        int failStreak;

        public void ReadAligned(long pos, byte[] buf, int off, int count)
        {
            lock (io) ReadRetry(pos, buf, off, count);
        }

        void ReadRetry(long pos, byte[] buf, int off, int count)
        {
            bool lost;
            if (ReadRaw(pos, buf, off, count, out lost)) { failStreak = 0; return; }
            if (lost) throw new DeviceLostException("The connection to the drive was lost.");
            // Defekte Stelle eingrenzen: 4 MB -> 256 KB -> 16 KB -> 1 Block
            int step = count > 262144 ? 262144 : count > 16384 ? 16384 : SectorSize > 4096 ? SectorSize : 4096;
            if (count <= step)
            {
                Array.Clear(buf, off, count);
                BadBytes += count;
                failStreak++;
                return;
            }
            for (int i = 0; i < count; i += step)
            {
                int n = Math.Min(step, count - i);
                if (failStreak > 64 && step <= 16384)
                {
                    // Grosse Schadstelle: Rest dieses Abschnitts ueberspringen, damit die Suche nicht haengen bleibt
                    Array.Clear(buf, off + i, count - i);
                    BadBytes += count - i;
                    failStreak = 48;
                    return;
                }
                ReadRetry(pos + i, buf, off + i, n);
            }
        }

        /// <summary>Beliebige Position/Laenge. Rueckgabe: gelesene Bytes (kuerzer am Ende).</summary>
        public virtual int Read(long pos, byte[] buf, int off, int count)
        {
            if (pos < 0 || pos >= Length || count <= 0) return 0;
            if (pos + count > Length) count = (int)(Length - pos);
            int ss = SectorSize;
            if (pos % ss == 0 && count % ss == 0) { ReadAligned(pos, buf, off, count); return count; }
            long a = pos / ss * ss;
            long e = (pos + count + ss - 1) / ss * ss;
            byte[] t = new byte[e - a];
            int n = t.Length;
            if (a + n > Length) n = (int)((Length - a) / ss * ss);
            if (n > 0) ReadAligned(a, t, 0, n);
            Buffer.BlockCopy(t, (int)(pos - a), buf, off, count);
            return count;
        }

        public byte[] ReadBytes(long pos, int count)
        {
            byte[] b = new byte[count];
            int n = Read(pos, b, 0, count);
            if (n < count) Array.Resize(ref b, Math.Max(n, 0));
            return b;
        }
    }

    public class DeviceSource : BlockSource
    {
        SafeFileHandle h;

        public DeviceSource(string path, long length, int sectorSize, string name)
        {
            Path = path; Name = name;
            SectorSize = sectorSize < 512 ? 512 : sectorSize;
            h = Native.OpenDevice(path, false);
            if (h.IsInvalid)
            {
                int err = Marshal.GetLastWin32Error();
                if (err == 5) throw new UnauthorizedAccessException("The program needs administrator rights for direct access to drives.");
                throw new IOException("The drive can't be opened: " + new Win32Exception(err).Message);
            }
            Native.Ioctl(h, Native.FSCTL_ALLOW_EXTENDED_DASD_IO, null, 8);
            byte[] l = Native.Ioctl(h, Native.IOCTL_DISK_GET_LENGTH_INFO, null, 8);
            Length = l != null && l.Length == 8 ? BitConverter.ToInt64(l, 0) : length;
            Length = Length / SectorSize * SectorSize;
        }

        protected override unsafe bool ReadRaw(long pos, byte[] buf, int off, int count, out bool lost)
        {
            lost = false;
            int done = 0;
            fixed (byte* p = buf)
            {
                while (done < count)
                {
                    Native.NativeOverlapped2 ov = new Native.NativeOverlapped2();
                    ulong at = (ulong)(pos + done);
                    ov.Offset = (uint)at; ov.OffsetHigh = (uint)(at >> 32);
                    int n;
                    int want = Math.Min(count - done, 1 << 20);
                    if (!Native.ReadFile(h, p + off + done, want, out n, &ov))
                    {
                        int e = Marshal.GetLastWin32Error();
                        // Geraet entfernt / nicht bereit / existiert nicht mehr
                        lost = e == 1167 || e == 21 || e == 55 || e == 433 || e == 1617 || e == 2 || e == 6 || e == 1110;
                        return false;
                    }
                    if (n == 0) { Array.Clear(buf, off + done, count - done); return true; }
                    done += n;
                }
            }
            return true;
        }

        public override void Dispose() { if (h != null) h.Dispose(); }
    }

    public class ImageSource : BlockSource
    {
        FileStream f;
        public ImageSource(string path)
        {
            Path = path; Name = System.IO.Path.GetFileName(path);
            f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, FileOptions.None);
            Length = f.Length / 512 * 512;
        }
        protected override bool ReadRaw(long pos, byte[] buf, int off, int count, out bool lost)
        {
            lost = false;
            try
            {
                f.Position = pos;
                int done = 0;
                while (done < count)
                {
                    int n = f.Read(buf, off + done, count - done);
                    if (n <= 0) { Array.Clear(buf, off + done, count - done); break; }
                    done += n;
                }
                return true;
            }
            catch (IOException) { return false; }
        }
        public override void Dispose() { f.Dispose(); }
    }

    /// <summary>Ausschnitt eines Datentraegers (Partition ohne Laufwerksbuchstaben).</summary>
    public class SliceSource : BlockSource
    {
        readonly BlockSource inner; readonly long start;
        public SliceSource(BlockSource s, long start, long length, string name)
        {
            inner = s; this.start = start; Length = Math.Min(length, s.Length - start);
            SectorSize = s.SectorSize; Name = name; Path = s.Path + "@" + start;
        }
        protected override bool ReadRaw(long pos, byte[] buf, int off, int count, out bool lost)
        {
            lost = false;
            inner.ReadAligned(start + pos, buf, off, count);
            BadBytes = inner.BadBytes;
            return true;
        }
        public override void Dispose() { inner.Dispose(); }
    }

    /// <summary>
    /// Zwischenspeicher fuer den Suchlauf: grosse Bloecke mit Vorauslesen fuer den Hauptdurchgang,
    /// kleine Bloecke fuer weit entfernte Einzelzugriffe.
    /// </summary>
    public class ChunkCache
    {
        public const int ChunkSize = 4 << 20;
        const int MaxChunks = 28, SmallSize = 65536, MaxSmall = 256;

        readonly BlockSource src;
        readonly Dictionary<long, Task<byte[]>> chunks = new Dictionary<long, Task<byte[]>>();
        readonly LinkedList<long> order = new LinkedList<long>();
        readonly Dictionary<long, byte[]> small = new Dictionary<long, byte[]>();
        readonly Queue<long> smallOrder = new Queue<long>();
        Task last = Task.FromResult(0);
        long head;                       // aktueller Block des Hauptdurchgangs
        public readonly long ChunkCount;
        public BlockSource Source { get { return src; } }
        public long Length { get { return src.Length; } }

        public ChunkCache(BlockSource s) { src = s; ChunkCount = (s.Length + ChunkSize - 1) / ChunkSize; }

        Task<byte[]> Request(long i)
        {
            Task<byte[]> t;
            if (chunks.TryGetValue(i, out t))
            {
                if (!t.IsFaulted) return t;
                chunks.Remove(i); order.Remove(i);
            }
            // Zugriffe hintereinander ausfuehren: Festplatten sind bei parallelen Zugriffen langsamer
            t = last.ContinueWith(delegate(Task prev)
            {
                long pos = i * ChunkSize;
                int n = (int)Math.Min(ChunkSize, src.Length - pos);
                byte[] b = new byte[n];
                src.ReadAligned(pos, b, 0, n);
                return b;
            }, TaskScheduler.Default);
            last = t;
            chunks[i] = t;
            order.AddLast(i);
            while (order.Count > MaxChunks)
            {
                long old = order.First.Value; order.RemoveFirst(); chunks.Remove(old);
            }
            return t;
        }

        static byte[] Wait(Task<byte[]> t)
        {
            try { return t.Result; }
            catch (AggregateException ex) { throw ex.InnerException is DeviceLostException ? new DeviceLostException(ex.InnerException.Message) : ex.InnerException; }
        }

        /// <summary>Block fuer den Hauptdurchgang; liest die folgenden Bloecke im Hintergrund voraus.</summary>
        public byte[] GetChunk(long i, long next1, long next2)
        {
            head = i;
            Task<byte[]> t = Request(i);
            if (next1 >= 0) Request(next1);
            if (next2 >= 0) Request(next2);
            return Wait(t);
        }

        /// <summary>Nach dem Durchgang gilt kein Bereich mehr als "gleich an der Reihe".</summary>
        public void EndPass() { head = -1000; }

        public int Read(long pos, byte[] buf, int off, int count)
        {
            if (pos < 0 || pos >= src.Length) return 0;
            if (pos + count > src.Length) count = (int)(src.Length - pos);
            int done = 0;
            while (done < count)
            {
                long p = pos + done;
                long ci = p / ChunkSize;
                byte[] b; int bo;
                bool near = ci >= head - 1 && ci <= head + MaxChunks - 8;
                if (near || chunks.ContainsKey(ci)) { b = Wait(Request(ci)); bo = (int)(p - ci * ChunkSize); }
                else
                {
                    long si = p / SmallSize;
                    if (!small.TryGetValue(si, out b))
                    {
                        long sp = si * SmallSize;
                        b = new byte[(int)Math.Min(SmallSize, src.Length - sp)];
                        src.ReadAligned(sp, b, 0, b.Length);
                        small[si] = b; smallOrder.Enqueue(si);
                        if (smallOrder.Count > MaxSmall) small.Remove(smallOrder.Dequeue());
                    }
                    bo = (int)(p - si * SmallSize);
                }
                int n = Math.Min(count - done, b.Length - bo);
                if (n <= 0) break;
                Buffer.BlockCopy(b, bo, buf, off + done, n);
                done += n;
            }
            return done;
        }

        public byte[] ReadBytes(long pos, int count)
        {
            byte[] b = new byte[count];
            int n = Read(pos, b, 0, count);
            if (n < count) Array.Resize(ref b, n);
            return b;
        }
    }

    /// <summary>Kleine Lesehilfen fuer Little-/Big-Endian-Werte.</summary>
    internal static class B
    {
        public static int U16(byte[] b, int o) { return b[o] | b[o + 1] << 8; }
        public static uint U32(byte[] b, int o) { return (uint)(b[o] | b[o + 1] << 8 | b[o + 2] << 16 | b[o + 3] << 24); }
        public static ulong U64(byte[] b, int o) { return U32(b, o) | (ulong)U32(b, o + 4) << 32; }
        public static long I64(byte[] b, int o) { return (long)U64(b, o); }
        public static int U16B(byte[] b, int o) { return b[o] << 8 | b[o + 1]; }
        public static uint U32B(byte[] b, int o) { return (uint)(b[o] << 24 | b[o + 1] << 16 | b[o + 2] << 8 | b[o + 3]); }
        public static ulong U64B(byte[] b, int o) { return (ulong)U32B(b, o) << 32 | U32B(b, o + 4); }
        public static bool Is(byte[] b, int o, string s)
        {
            if (o < 0 || o + s.Length > b.Length) return false;
            for (int i = 0; i < s.Length; i++) if (b[o + i] != (byte)s[i]) return false;
            return true;
        }
        public static int IndexOf(byte[] b, int from, int to, string s)
        {
            byte f = (byte)s[0];
            int end = Math.Min(to, b.Length) - s.Length;
            for (int i = from; i <= end; i++)
            {
                i = Array.IndexOf(b, f, i, end - i + 1);
                if (i < 0) return -1;
                if (Is(b, i, s)) return i;
            }
            return -1;
        }
    }
}
