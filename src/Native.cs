using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Datino
{
    /// <summary>Windows-Aufrufe. Laufwerke werden ausschliesslich mit Leserecht geoeffnet.</summary>
    internal static class Native
    {
        public const uint GENERIC_READ = 0x80000000;
        public const uint FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2, FILE_SHARE_DELETE = 4;
        public const uint OPEN_EXISTING = 3;

        public const uint IOCTL_STORAGE_QUERY_PROPERTY = 0x002D1400;
        public const uint IOCTL_DISK_GET_DRIVE_GEOMETRY_EX = 0x000700A0;
        public const uint IOCTL_DISK_GET_DRIVE_LAYOUT_EX = 0x00070050;
        public const uint IOCTL_DISK_GET_LENGTH_INFO = 0x0007405C;
        public const uint IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS = 0x00560000;
        public const uint FSCTL_ALLOW_EXTENDED_DASD_IO = 0x00090083;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr sec, uint disp, uint flags, IntPtr templ);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool DeviceIoControl(SafeFileHandle h, uint code, byte[] inBuf, int inLen, byte[] outBuf, int outLen, out int ret, IntPtr ov);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern unsafe bool ReadFile(SafeFileHandle h, byte* buf, int count, out int read, NativeOverlapped2* ov);

        [StructLayout(LayoutKind.Sequential)]
        public struct NativeOverlapped2
        {
            public IntPtr Internal, InternalHigh;
            public uint Offset, OffsetHigh;
            public IntPtr Event;
        }

        [DllImport("kernel32.dll")]
        public static extern uint SetThreadExecutionState(uint flags);
        public const uint ES_CONTINUOUS = 0x80000000, ES_SYSTEM_REQUIRED = 1;

        [DllImport("kernel32.dll")]
        public static extern uint SetErrorMode(uint mode);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetVolumePathNameW(string file, StringBuilder path, int len);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetVolumeNameForVolumeMountPointW(string mount, StringBuilder name, int len);

        public static bool IsAdmin()
        {
            using (WindowsIdentity id = WindowsIdentity.GetCurrent())
                return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }

        /// <summary>Oeffnet ein Geraet. query=true braucht keine Adminrechte und erlaubt nur Abfragen.</summary>
        public static SafeFileHandle OpenDevice(string path, bool query)
        {
            return CreateFileW(path, query ? 0 : GENERIC_READ,
                FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
        }

        public static byte[] Ioctl(SafeFileHandle h, uint code, byte[] input, int outSize)
        {
            byte[] o = new byte[outSize];
            int ret;
            if (!DeviceIoControl(h, code, input, input == null ? 0 : input.Length, o, outSize, out ret, IntPtr.Zero)) return null;
            if (ret < outSize) Array.Resize(ref o, ret);
            return o;
        }

        /// <summary>Nummern der physischen Datentraeger, auf denen ein Pfad liegt (leer = Netzlaufwerk/unbekannt).</summary>
        public static List<int> DisksOfPath(string path)
        {
            List<int> r = new List<int>();
            StringBuilder mount = new StringBuilder(1024), vol = new StringBuilder(1024);
            if (!GetVolumePathNameW(path, mount, mount.Capacity)) return r;
            if (!GetVolumeNameForVolumeMountPointW(mount.ToString(), vol, vol.Capacity)) return r;
            using (SafeFileHandle h = OpenDevice(vol.ToString().TrimEnd('\\'), true))
                foreach (Extent e in GetExtents(h)) if (!r.Contains(e.Disk)) r.Add(e.Disk);
            return r;
        }

        public struct Extent { public int Disk; public long Offset, Length; }

        public static List<Extent> GetExtents(SafeFileHandle h)
        {
            List<Extent> r = new List<Extent>();
            if (h.IsInvalid) return r;
            byte[] b = Ioctl(h, IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS, null, 8 + 24 * 32);
            if (b == null || b.Length < 32) return r;
            int n = BitConverter.ToInt32(b, 0);
            for (int i = 0; i < n && 8 + 24 * i + 24 <= b.Length; i++)
                r.Add(new Extent
                {
                    Disk = BitConverter.ToInt32(b, 8 + 24 * i),
                    Offset = BitConverter.ToInt64(b, 16 + 24 * i),
                    Length = BitConverter.ToInt64(b, 24 + 24 * i)
                });
            return r;
        }
    }

    public class PartitionInfo
    {
        public int Number;
        public long Offset, Length;
        public string Letter = "";      // "E:" oder leer
        public string Label = "", FileSystem = "";
        public long Free = -1;
        public bool Hidden;             // kleine Systempartitionen
    }

    public class DiskInfo
    {
        public int Number;
        public string Model = "", Bus = "";
        public long Size;
        public int SectorSize = 512;
        public bool Removable, IsSystem;
        public bool Trim;               // loescht freigegebene Bereiche selbst (SSD, manche USB-Sticks)
        public List<PartitionInfo> Partitions = new List<PartitionInfo>();
        public string Path { get { return @"\\.\PhysicalDrive" + Number; } }

        public static List<DiskInfo> List()
        {
            List<DiskInfo> r = new List<DiskInfo>();
            for (int i = 0; i < 48; i++)
            {
                using (SafeFileHandle h = Native.OpenDevice(@"\\.\PhysicalDrive" + i, true))
                {
                    if (h.IsInvalid) continue;
                    DiskInfo d = new DiskInfo { Number = i };
                    byte[] g = Native.Ioctl(h, Native.IOCTL_DISK_GET_DRIVE_GEOMETRY_EX, null, 256);
                    if (g == null || g.Length < 32) continue;     // leerer Kartenleser
                    d.SectorSize = BitConverter.ToInt32(g, 20);
                    d.Size = BitConverter.ToInt64(g, 24);
                    if (d.Size <= 0) continue;
                    byte[] p = Native.Ioctl(h, Native.IOCTL_STORAGE_QUERY_PROPERTY, new byte[12], 1024);
                    if (p != null && p.Length >= 32)
                    {
                        d.Removable = p[10] != 0;
                        d.Model = (Ansi(p, BitConverter.ToInt32(p, 12)) + " " + Ansi(p, BitConverter.ToInt32(p, 16))).Trim();
                        d.Bus = BusName(BitConverter.ToInt32(p, 28));
                    }
                    byte[] q = new byte[12]; q[0] = 8;            // StorageDeviceTrimProperty
                    byte[] tr = Native.Ioctl(h, Native.IOCTL_STORAGE_QUERY_PROPERTY, q, 12); d.Trim = tr != null && tr.Length >= 9 && tr[8] != 0;
                    if (d.Model == "") d.Model = "Disk " + i;
                    ReadLayout(h, d);
                    r.Add(d);
                }
            }
            AttachLetters(r);
            return r;
        }

        static string Ansi(byte[] b, int off)
        {
            if (off <= 0 || off >= b.Length) return "";
            int e = off; while (e < b.Length && b[e] != 0) e++;
            return Encoding.ASCII.GetString(b, off, e - off).Trim();
        }

        static string BusName(int t)
        {
            switch (t)
            {
                case 1: case 6: case 10: return "SCSI";
                case 3: case 11: return "SATA";
                case 7: return "USB";
                case 8: return "RAID";
                case 12: case 13: return "Memory card";
                case 14: case 15: return "Virtual";
                case 17: return "NVMe";
                default: return "";
            }
        }

        static void ReadLayout(SafeFileHandle h, DiskInfo d)
        {
            byte[] b = Native.Ioctl(h, Native.IOCTL_DISK_GET_DRIVE_LAYOUT_EX, null, 48 + 144 * 128);
            if (b == null || b.Length < 48) return;
            int n = BitConverter.ToInt32(b, 4);
            for (int i = 0; i < n && 48 + 144 * (i + 1) <= b.Length; i++)
            {
                int o = 48 + 144 * i;
                int style = BitConverter.ToInt32(b, o);
                PartitionInfo p = new PartitionInfo
                {
                    Offset = BitConverter.ToInt64(b, o + 8),
                    Length = BitConverter.ToInt64(b, o + 16),
                    Number = BitConverter.ToInt32(b, o + 24)
                };
                if (p.Length <= 0 || p.Number == 0) continue;
                if (style == 0)
                {
                    byte type = b[o + 32];
                    if (type == 0 || type == 5 || type == 15) continue;
                }
                p.Hidden = p.Length < 64L << 20;
                d.Partitions.Add(p);
            }
            d.Partitions.Sort(delegate(PartitionInfo x, PartitionInfo y) { return x.Offset.CompareTo(y.Offset); });
        }

        static void AttachLetters(List<DiskInfo> disks)
        {
            string sys = System.IO.Path.GetPathRoot(Environment.SystemDirectory).Substring(0, 2);
            foreach (string root in Environment.GetLogicalDrives())
            {
                string letter = root.Substring(0, 2);
                List<Native.Extent> ex;
                using (SafeFileHandle h = Native.OpenDevice(@"\\.\" + letter, true)) ex = Native.GetExtents(h);
                foreach (Native.Extent e in ex)
                {
                    DiskInfo d = disks.Find(delegate(DiskInfo x) { return x.Number == e.Disk; });
                    if (d == null) continue;
                    if (letter == sys) d.IsSystem = true;
                    PartitionInfo p = d.Partitions.Find(delegate(PartitionInfo x) { return e.Offset >= x.Offset && e.Offset < x.Offset + x.Length; });
                    if (p == null)
                    {
                        p = new PartitionInfo { Offset = e.Offset, Length = e.Length, Number = d.Partitions.Count + 1 };
                        d.Partitions.Add(p);
                    }
                    p.Letter = letter;
                    p.Hidden = false;
                    try
                    {
                        System.IO.DriveInfo di = new System.IO.DriveInfo(letter);
                        if (di.IsReady) { p.Label = di.VolumeLabel; p.FileSystem = di.DriveFormat; p.Free = di.TotalFreeSpace; }
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
        }
    }
}
