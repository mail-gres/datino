using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;

namespace Datino
{
    public enum Category { Pictures, Videos, Music, Documents, Archives, Other }
    public enum Quality { Gut, Unsicher, Schlecht }
    public enum Origin { Ntfs, Fat, ExFat, Spur }

    /// <summary>Zusammenhaengendes Stueck einer Datei. Pos = -1: Luecke (Nullen).</summary>
    public struct Run
    {
        public long Pos, Len;
        public Run(long p, long l) { Pos = p; Len = l; }
    }

    public class FoundFile : INotifyPropertyChanged
    {
        public string Name { get; set; }
        public string Dir = "", Ext = "", Info = "";
        public long Size;
        public long InitSize = -1;              // danach nur Nullen (NTFS "valid data length")
        public DateTime Modified, Created;
        public Origin Origin;
        public Run[] Runs;
        public byte[] Resident;
        public int CompUnit;                    // Bytes je Kompressionseinheit, 0 = unkomprimiert
        public bool Encrypted, Exists;
        public Quality Quality;
        public string QualityText = "";
        public Category Category;
        public string RecoveredTo;

        bool sel;
        public bool Selected
        {
            get { return sel; }
            set
            {
                if (sel == value) return;
                sel = value;
                PropertyChangedEventHandler h = PropertyChanged;
                if (h != null) h(this, new PropertyChangedEventArgs("Selected"));
                Action<FoundFile> c = SelectionChanged; if (c != null) c(this);
            }
        }
        public void SetSelectedQuiet(bool v)
        {
            sel = v;
            PropertyChangedEventHandler h = PropertyChanged;
            if (h != null) h(this, new PropertyChangedEventArgs("Selected"));
        }
        public static Action<FoundFile> SelectionChanged;
        public event PropertyChangedEventHandler PropertyChanged;

        public long StartPos { get { return Runs != null && Runs.Length > 0 ? Runs[0].Pos : -1; } }

        // Anzeige
        public string SizeText { get { return Fmt.Size(Size); } }
        public string DateText { get { return Modified.Year > 1980 ? Modified.ToString("yyyy-MM-dd HH:mm") : ""; } }
        public string DirText { get { return Dir == "" ? "\\" : Dir; } }
        public string QualityName
        {
            get { return Exists ? "Present" : Quality == Quality.Gut ? "Good" : Quality == Quality.Unsicher ? "Uncertain" : "Damaged"; }
        }
        public string QualityColor
        {
            get { return Exists ? "#5B6B7F" : Quality == Quality.Gut ? "#1E8E5A" : Quality == Quality.Unsicher ? "#B7791F" : "#C0392B"; }
        }
    }

    public static class Fmt
    {
        public static string Size(long b)
        {
            if (b < 1024) return b + " B";
            double v = b; string[] u = { "KB", "MB", "GB", "TB" }; int i = -1;
            do { v /= 1024; i++; } while (v >= 1000 && i < 3);
            return v.ToString(v < 10 ? "0.0" : "0", System.Globalization.CultureInfo.InvariantCulture) + " " + u[i];
        }
        public static string Count(long n) { return n.ToString("#,##0", System.Globalization.CultureInfo.InvariantCulture); }
        /// <summary>Grobe Angabe fuer Schaetzungen.</summary>
        public static string Rough(double sec)
        {
            if (sec < 90) return "about a minute";
            if (sec < 5400) { double m = sec / 60; return "about " + (m < 10 ? Math.Round(m) : Math.Round(m / 5) * 5) + " minutes"; }
            return "about " + Math.Round(sec / 3600) + " hours";
        }
        public static string Left(double sec) { return sec < 60 ? "Less than a minute left" : "About " + Time(sec) + " left"; }
        public static string Time(double sec)
        {
            if (double.IsNaN(sec) || double.IsInfinity(sec) || sec < 0) return "–";
            if (sec < 60) return "less than a minute";
            long m = (long)Math.Round(sec / 60);
            if (m < 60) return m + (m == 1 ? " minute" : " minutes");
            return m / 60 + " h " + (m % 60).ToString("00") + " min";
        }
    }

    public static class Types
    {
        static readonly Dictionary<string, Category> cat = new Dictionary<string, Category>(StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<string, Sig> sig = new Dictionary<string, Sig>(StringComparer.OrdinalIgnoreCase);

        static void C(Category c, string exts) { foreach (string e in exts.Split(' ')) cat[e] = c; }
        static void S(Sig s, string exts) { foreach (string e in exts.Split(' ')) sig[e] = s; }

        static Types()
        {
            C(Category.Pictures, "jpg jpeg jpe jfif png gif bmp tif tiff webp heic heif avif psd psb raw cr2 cr3 crw nef nrw arw srf sr2 dng orf rw2 raf pef srw svg ico xcf ai eps jp2 thm");
            C(Category.Videos, "mp4 m4v mov avi mkv webm wmv asf mpg mpeg vob mts m2ts ts 3gp 3g2 flv f4v ogv rm rmvb divx mod tod insv lrv mxf dv");
            C(Category.Music, "mp3 wav wma m4a aac flac ogg oga opus aif aiff mid midi amr ape m4b m3u cda");
            C(Category.Documents, "pdf doc docx docm dot dotx xls xlsx xlsm xlsb xlt csv ppt pptx pptm pps ppsx odt ods odp odg rtf txt md log tex epub mobi azw3 pages numbers key xps djvu htm html xml json pst ost eml msg mbox vcf ics one pub vsd vsdx wps mdb accdb kdbx");
            C(Category.Archives, "zip rar 7z gz tar tgz bz2 xz iso img vhd vhdx vmdk cab dmg bak");
            S(Sig.Jpeg, "jpg jpeg jpe jfif thm"); S(Sig.Png, "png"); S(Sig.Gif, "gif"); S(Sig.Bmp, "bmp");
            S(Sig.Tiff, "tif tiff cr2 nef nrw arw sr2 dng orf rw2 pef srw"); S(Sig.Raf, "raf");
            S(Sig.Riff, "avi wav webp divx"); S(Sig.Bmff, "mp4 m4v mov m4a m4b 3gp 3g2 heic heif avif cr3 insv lrv");
            S(Sig.Mkv, "mkv webm mka"); S(Sig.Flac, "flac"); S(Sig.Ogg, "ogg oga ogv opus"); S(Sig.Pdf, "pdf");
            S(Sig.Zip, "zip docx docm dotx xlsx xlsm xlsb pptx pptm ppsx odt ods odp odg epub jar apk vsdx pages numbers key");
            S(Sig.Ole, "doc dot xls xlt ppt pps msg vsd pub msi"); S(Sig.Rar, "rar"); S(Sig.SevenZip, "7z");
            S(Sig.Psd, "psd psb"); S(Sig.Rtf, "rtf"); S(Sig.Asf, "wmv wma asf"); S(Sig.Pst, "pst ost"); S(Sig.Aiff, "aif aiff");
            S(Sig.Exe, "exe dll sys"); S(Sig.Gz, "gz tgz");
        }

        public static string ExtOf(string name)
        {
            if (name.StartsWith("._")) return "";               // Beidatei von macOS: heisst wie ein Bild, enthaelt aber keines
            int i = name.LastIndexOf('.');
            return i <= 0 || i == name.Length - 1 || name.Length - i > 11 ? "" : name.Substring(i + 1).ToLowerInvariant();
        }
        public static Category CategoryOf(string ext) { Category c; return cat.TryGetValue(ext, out c) ? c : Category.Other; }
        /// <summary>Erwartete Kennung am Dateianfang; None = fuer diesen Typ nicht pruefbar.</summary>
        public static Sig SigOf(string ext) { Sig s; return sig.TryGetValue(ext, out s) ? s : Sig.None; }
    }
}
