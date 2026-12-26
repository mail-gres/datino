using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace Datino
{
    /// <summary>Konsolenprogramm nur fuer Tests: durchsucht ein Abbild und stellt alles wieder her.</summary>
    static class Program
    {
        public static void Log(Exception ex) { Console.WriteLine("LOG " + ex); }

        static int Main(string[] a)
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            if (a[0] == "drives")
            {
                foreach (DiskInfo d in DiskInfo.List())
                {
                    Console.WriteLine("{0} | {1} | {2} | {3} | Sektor {4} | System {5} | TRIM {6}", d.Number, d.Model, d.Bus, Fmt.Size(d.Size), d.SectorSize, d.IsSystem, d.Trim);
                    foreach (PartitionInfo p in d.Partitions) Console.WriteLine("    #{0} {1} '{2}' {3} ab {4} {5} frei {6}{7}", p.Number, p.Letter, p.Label, p.FileSystem, p.Offset, Fmt.Size(p.Length), p.Free < 0 ? "?" : Fmt.Size(p.Free), p.Hidden ? " (versteckt)" : "");
                }
                Console.WriteLine("Desktop liegt auf Datenträger: " + string.Join(",", Native.DisksOfPath(Environment.GetFolderPath(Environment.SpecialFolder.Desktop))));
                return 0;
            }
            // test <abbild> <ziel> quick|deep [session]
            BlockSource src; SourceRef rf = new SourceRef { Title = "Test", Image = a[1] };
            if (a[1].StartsWith("geraet:")) { string f0 = a[1].Substring(7); src = new DeviceSource(f0, new FileInfo(f0).Length, 512, "Test"); }      // Datei ueber den Geraetezugriff lesen
            else if (a[1].StartsWith("laufwerk:"))
            {
                rf = null;
                foreach (DiskInfo d in DiskInfo.List()) foreach (PartitionInfo p in d.Partitions) if (p.Letter == a[1].Substring(9) + ":") rf = new SourceRef { Title = "Test", Model = d.Model, DiskSize = d.Size, Offset = p.Offset, Length = p.Length, Letter = p.Letter };
                src = rf.Open(DiskInfo.List()); Console.WriteLine("Quelle {0}, Datenträger {1}, TRIM {3}, Zielprüfung auf Quelle: {2}", src.Path, src.DiskNumbers[0], Recovery.CheckTarget(src, a[1].Substring(9) + ":\\x", 1, 1) != null ? "gesperrt" : "ERLAUBT!", DiskInfo.List().Exists(delegate(DiskInfo x) { return x.Number == src.DiskNumbers[0] && x.Trim; }) ? "ja" : "nein");
            }
            else src = new ImageSource(a[1]);
            Scanner s = new Scanner(src, a[3] == "quick" ? ScanMode.Quick : ScanMode.Deep) { Ref = rf };
            DateTime t = DateTime.Now; s.Start();
            if (a.Length > 4)
            {
                // Unterbrechen, speichern, laden, fortsetzen
                Thread.Sleep(int.Parse(a[4])); s.SessionFile = a[2] + ".suche"; s.Stop(); Console.WriteLine("unterbrochen bei {0}/{1}", s.DoneChunks, s.TotalChunks);
                if (!File.Exists(s.SessionFile)) Session.Save(s, s.SessionFile);
                s = Session.Load(a[2] + ".suche", new ImageSource(a[1])); s.Start();
            }
            while (s.State == ScanState.Running) Thread.Sleep(20);
            Console.WriteLine("{0} {1} | {2:0.0} s | MFT {3} Erg {4} Index {5} FATDir {6} Eintr {7} Kenn {8} Spuren {9} Vol {10}", s.State, s.Message, (DateTime.Now - t).TotalSeconds,
                s.Records.Count, s.Extensions.Count, s.Hints.Count, s.FatDirs.Count, s.Entries.Count, s.Hits.Count, s.Carved.Count, s.Volumes.Count);
            int erst = new ResultBuilder(s, null).Build().Count;      // wie beim Ansehen der Zwischenergebnisse: das zweite Mal muss dasselbe ergeben
            List<FoundFile> f = new ResultBuilder(s, null).Build(); if (f.Count != erst) Console.WriteLine("FEHLER: beim zweiten Mal {0} statt {1} Dateien", f.Count, erst);
            using (StreamWriter w = new StreamWriter(a[2] + ".liste.txt"))
                foreach (FoundFile x in f) w.WriteLine(string.Join("\t", x.Exists ? "vorhanden" : "verloren", x.Quality, x.Origin, x.Size, x.Modified.ToString("s"), x.Dir + "\\" + x.Name, x.QualityText));
            List<FoundFile> lost = f.FindAll(delegate(FoundFile x) { return !x.Exists; });
            Recovery r = new Recovery(); r.Run(s.Source, lost, a[2], true);
            Console.WriteLine("Dateien {0}, verloren {1}, gerettet {2}, leer {3}, Probleme {4} {5}", f.Count, lost.Count, r.Ok, r.Empty, r.Problems.Count, r.Fatal);
            s.Dispose(); return 0;
        }
    }
}
