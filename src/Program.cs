using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Datino
{
    public static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            System.Globalization.CultureInfo.DefaultThreadCurrentUICulture = System.Threading.Thread.CurrentThread.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo("en-US");      // .NET-Meldungen auf Englisch
            Native.SetErrorMode(1);                                          // keine Windows-Meldung bei leeren Kartenlesern
            bool stay = Array.IndexOf(args, "--no-admin") >= 0; int img = Array.IndexOf(args, "--image");
            if (!stay && img < 0 && !Native.IsAdmin() && Elevate()) return;
            Application a = new Application(); App app = new App();
            a.DispatcherUnhandledException += delegate(object o, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
            {
                Log(e.Exception); e.Handled = true;
                MessageBox.Show("An unexpected error occurred:\n" + e.Exception.Message, "Datino", MessageBoxButton.OK, MessageBoxImage.Warning);
            };
            Window w = app.Create();
#if UITEST
            app.RunUiTest(args);
#else
            if (img >= 0 && img + 1 < args.Length) w.ContentRendered += delegate { app.StartImage(args[img + 1]); };
#endif
            a.Run(w);
        }

        /// <summary>Startet das Programm mit Administratorrechten neu; false, wenn das abgelehnt wurde.</summary>
        public static bool Elevate()
        {
            try { Process.Start(new ProcessStartInfo(Assembly.GetExecutingAssembly().Location) { Verb = "runas", UseShellExecute = true }); return true; }
            catch (Win32Exception) { return false; }
        }

        public static void Log(Exception ex)
        {
            try { Directory.CreateDirectory(Session.Folder); File.AppendAllText(Path.Combine(Session.Folder, "errors.log"), DateTime.Now.ToString("s") + " " + ex + "\r\n\r\n"); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>Moderner Windows-Dialog zur Ordnerauswahl.</summary>
    public static class FolderPicker
    {
        [ComImport, Guid("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7")] class Dialog { }
        [ComImport, Guid("42f85136-db7e-439c-85f1-e4075d135fc8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IFileDialog
        {
            [PreserveSig] int Show(IntPtr parent);
            void SetFileTypes(uint n, IntPtr p); void SetFileTypeIndex(uint i); void GetFileTypeIndex(out uint i); void Advise(IntPtr p, out uint c); void Unadvise(uint c);
            void SetOptions(uint o); void GetOptions(out uint o); void SetDefaultFolder(IShellItem i); void SetFolder(IShellItem i); void GetFolder(out IShellItem i); void GetCurrentSelection(out IShellItem i);
            void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string n); void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string n); void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string t);
            void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string t); void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string t); void GetResult(out IShellItem i);
        }
        [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellItem { void BindToHandler(IntPtr a, ref Guid b, ref Guid c, out IntPtr d); void GetParent(out IShellItem i); void GetDisplayName(uint k, [MarshalAs(UnmanagedType.LPWStr)] out string n); void GetAttributes(uint m, out uint a); void Compare(IShellItem i, uint h, out int o); }
        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
        static extern void SHCreateItemFromParsingName(string path, IntPtr ctx, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IShellItem item);

        public static string Show(Window owner, string start)
        {
            IFileDialog d = (IFileDialog)new Dialog(); uint o; d.GetOptions(out o); d.SetOptions(o | 0x20 | 0x40);      // Ordner, nur Dateisystem
            d.SetTitle("Choose destination folder"); d.SetOkButtonLabel("Save here");
            try
            {
                while (!string.IsNullOrEmpty(start) && !Directory.Exists(start)) start = Path.GetDirectoryName(start);
                if (!string.IsNullOrEmpty(start)) { Guid g = typeof(IShellItem).GUID; IShellItem s; SHCreateItemFromParsingName(start, IntPtr.Zero, ref g, out s); d.SetFolder(s); }
            }
            catch (Exception ex) { Program.Log(ex); }
            if (d.Show(new WindowInteropHelper(owner).Handle) != 0) return null;
            IShellItem r; d.GetResult(out r); string p; r.GetDisplayName(0x80058000, out p); return p;
        }
    }
}
