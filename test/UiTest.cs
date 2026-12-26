using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Datino
{
    /// <summary>Klickt sich ausserhalb des sichtbaren Bildschirms durch alle Seiten und speichert Bilder davon.
    /// Aufruf: uitest.exe --no-admin &lt;abbild&gt; &lt;bildordner&gt; &lt;zielordner&gt; [breite hoehe]</summary>
    public partial class App
    {
        string shots;
        static TextBlock Find(DependencyObject o, string text)
        {
            TextBlock t = o as TextBlock; if (t != null && t.Text == text) return t;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(o); i++) { t = Find(VisualTreeHelper.GetChild(o, i), text); if (t != null) return t; }
            return null;
        }
        void Shot(string name)
        {
            Win.UpdateLayout(); FrameworkElement e = (FrameworkElement)Win.Content;
            RenderTargetBitmap r = new RenderTargetBitmap((int)e.ActualWidth, (int)e.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            DrawingVisual v = new DrawingVisual(); using (DrawingContext d = v.RenderOpen()) { d.DrawRectangle(Win.Background, null, new Rect(0, 0, e.ActualWidth, e.ActualHeight)); }
            r.Render(v); r.Render(e);
            PngBitmapEncoder p = new PngBitmapEncoder(); p.Frames.Add(BitmapFrame.Create(r)); using (FileStream f = File.Create(Path.Combine(shots, name + ".png"))) p.Save(f);
        }
        void Click(string n) { Button b = F<Button>(n); if (!b.IsEnabled || !b.IsVisible) throw new Exception(n + " ist nicht klickbar"); b.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)); }
        async Task Until(string page) { for (int i = 0; i < 600 && F<UIElement>(page).Visibility != Visibility.Visible; i++) await Task.Delay(100); if (F<UIElement>(page).Visibility != Visibility.Visible) throw new Exception(page + " erscheint nicht: " + lastError); await Task.Delay(400); }

        public void RunUiTest(string[] a)
        {
            Quiet = true; shots = a[2]; Win.WindowStartupLocation = WindowStartupLocation.Manual; Win.Left = -30000; Win.Top = 0; Win.ShowInTaskbar = false; Win.ShowActivated = false;
            if (a.Length > 5) { Win.Width = int.Parse(a[4]); Win.Height = int.Parse(a[5]); }
            Win.ContentRendered += async delegate
            {
                int code = 0;
                try
                {
                    await Task.Delay(500); bool known = Accepted; Page("PageNotice", 0); await Task.Delay(200); Shot("0-hinweis"); Click("BtnAccept"); if (!known) File.Delete(NoticeFile);
                    Click("BtnBeta"); await Task.Delay(300); Shot("0-erklaerung-beta"); F<ScrollViewer>("PageHelp").ScrollToEnd(); await Task.Delay(200); Shot("0-erklaerung-ende"); if (!F<Button>("BtnSupport").IsVisible) throw new Exception("PayPal-Knopf fehlt"); F<ScrollViewer>("PageHelp").ScrollToTop(); await Task.Delay(200); Shot("0-erklaerung-oben");
                    F<ScrollViewer>("PageHelp").ScrollToVerticalOffset(560); await Task.Delay(200); Shot("0-erklaerung-mitte"); F<RadioButton>("TabRecover").IsChecked = true; await Until("PageStart");
                    foreach (DiskVm d in (List<DiskVm>)F<ItemsControl>("DiskList").ItemsSource) { d.Rows[0].Chosen = true; break; }
                    F<ItemsControl>("DiskList").Items.Refresh(); await Task.Delay(300); Shot("1-start");
                    StartImage(a[1]); while (scan.DoneChunks < 60 && scan.State == ScanState.Running) await Task.Delay(5); Click("BtnPause"); await Task.Delay(500); Shot("2-suche"); F<RadioButton>("TabHelp").IsChecked = true; Tick(); if (F<UIElement>("PageScan").Visibility == Visibility.Visible) throw new Exception("Erklaerung verdeckt die Suche nicht"); F<RadioButton>("TabRecover").IsChecked = true; await Until("PageScan"); Click("BtnPeek"); await Until("PageResults"); Shot("3-zwischenstand");
                    Click("BtnContinue"); F<RadioButton>("TabHelp").IsChecked = true;     // Suche endet, waehrend die Erklaerung offen ist
                    for (int i = 0; i < 600 && page != "PageResults"; i++) await Task.Delay(100); if (F<UIElement>("PageHelp").Visibility != Visibility.Visible) throw new Exception("Erklaerung wurde weggeschaltet"); F<RadioButton>("TabRecover").IsChecked = true; await Until("PageResults"); await Task.Delay(300); Shot("4-ergebnis");
                    FoundFile pic = shown.Find(delegate(FoundFile f) { return f.Category == Category.Pictures && f.Quality == Quality.Gut; });
                    if (Find(F<ListView>("Files"), shown[0].Name) == null) throw new Exception("Dateiname fehlt in der Liste");
                    F<ListView>("Files").SelectedItem = pic; F<ListView>("Files").ScrollIntoView(pic); pic.Selected = true; await Task.Delay(1200); Shot("5-vorschau");
                    F<TextBox>("Search").Text = ".txt"; await Task.Delay(900); if (shown.Count > 0) F<ListView>("Files").SelectedItem = shown[0]; await Task.Delay(500); Shot("6-suche-text");
                    F<TextBox>("Search").Text = "gibt es nicht"; await Task.Delay(700); Shot("7-leer"); F<TextBox>("Search").Text = ""; await Task.Delay(700);
                    F<CheckBox>("ShowBad").IsChecked = true; F<CheckBox>("ShowBad").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)); await Task.Delay(300);
                    CheckBox all1 = F<CheckBox>("SelectAll"); all1.IsChecked = true; all1.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)); await Task.Delay(300); Shot("8-alle");
                    Console.WriteLine("ausgewaehlt " + selCount + " von " + all.Count + ", " + Tb("SelText").Text);
                    Click("BtnRestore"); await Task.Delay(300); Shot("9-ziel"); F<TextBox>("TargetBox").Text = a[3]; await Task.Delay(200);
                    Click("BtnSave"); for (int i = 0; i < 600 && F<Button>("BtnRunBack").Visibility != Visibility.Visible; i++) await Task.Delay(100); await Task.Delay(300); Shot("10-fertig");
                    Console.WriteLine(Tb("RunTitle").Text + " | " + Tb("RunFacts").Text + " | " + Tb("RunProblemText").Text);
                    Click("BtnRunBack"); await Task.Delay(200); Click("BtnNew"); await Until("PageStart"); Shot("11-start-mit-verlauf");
                    List<SessionVm> h = (List<SessionVm>)F<ItemsControl>("SessionList").ItemsSource; SessionVm mine = h.Find(delegate(SessionVm x) { return x.Info.Ref.Image == a[1]; });
                    OpenSession(mine.Info); await Until("PageResults"); Console.WriteLine("Suche erneut geoeffnet: " + all.Count + " Dateien"); Click("BtnNew"); await Until("PageStart"); File.Delete(mine.Info.File);
                    if (lastError != "") throw new Exception("Meldung: " + lastError);
                    Console.WriteLine("UI-Test in Ordnung");
                }
                catch (Exception ex) { Console.WriteLine("FEHLER " + ex); try { Shot("fehler"); } catch (Exception) { } code = 1; }
                Environment.Exit(code);
            };
        }
    }
}
