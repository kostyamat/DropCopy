using System;
using System.IO;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace DropCopy
{
    public partial class App : Application
    {
        public static bool Dark { get; private set; }
        public static Color Accent { get; private set; }

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            DispatcherUnhandledException += (s, a) =>
            {
                a.Handled = true;
                // one error that comes back at once (a layout pass, a timer) must not become a flood:
                // the third time within ten seconds the program closes instead of showing it again
                var now = DateTime.UtcNow;
                _crashes = (now - _lastCrash).TotalSeconds < 10 ? _crashes + 1 : 1;
                _lastCrash = now;
                if (_crashes > 3) return;
                LogCrash(a.Exception);
                if (_crashes == 3) { Shutdown(1); return; }
                MessageBox.Show(Core.Loc.F("App.UnexpectedError", a.Exception.Message), "DropCopy",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            };
            AppDomain.CurrentDomain.UnhandledException += (s, a) => LogCrash(a.ExceptionObject as Exception);

            ApplyTheme();
            InitLanguage(Core.Settings.Load().Language);
            var w = new MainWindow(e.Args);
            MainWindow = w;
            w.Show();
        }

        /// <summary>Puts every interface string into the resources as "L.Key", so XAML follows a language switch at once.</summary>
        public void InitLanguage(string saved)
        {
            Core.Loc.Changed -= PushStrings;
            Core.Loc.Changed += PushStrings;
            Core.Loc.Load(Core.Loc.StartLanguage(saved));
        }

        private void PushStrings()
        {
            foreach (var kv in Core.Loc.Strings) Resources["L." + kv.Key] = kv.Value;
        }

        private static int _crashes;
        private static DateTime _lastCrash;

        /// <summary>Appends to %APPDATA%\DropCopy\crash.log; the log never grows past about 1 MB.</summary>
        public static void LogCrash(Exception ex)
        {
            try
            {
                Directory.CreateDirectory(Core.Settings.Folder);
                string log = Path.Combine(Core.Settings.Folder, "crash.log");
                var fi = new FileInfo(log);
                if (fi.Exists && fi.Length > 1024 * 1024)
                {
                    // keep the newest 256 KB
                    var keep = new byte[256 * 1024];
                    using (var fs = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    {
                        fs.Seek(-keep.Length, SeekOrigin.End);
                        int n = 0, r;
                        while (n < keep.Length && (r = fs.Read(keep, n, keep.Length - n)) > 0) n += r;
                    }
                    File.WriteAllBytes(log, keep);
                }
                File.AppendAllText(log, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}\n{ex}\n\n");
            }
            catch { }
        }

        /// <summary>Follows the Windows light/dark setting and accent colour.</summary>
        private void ApplyTheme()
        {
            Dark = false;
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                    Dark = k?.GetValue("AppsUseLightTheme") is int v && v == 0;
            }
            catch { }

            Accent = Color.FromRgb(0x2F, 0x7D, 0xF6);
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\DWM"))
                    if (k?.GetValue("AccentColor") is int abgr)
                        Accent = Color.FromRgb((byte)(abgr & 0xFF), (byte)((abgr >> 8) & 0xFF), (byte)((abgr >> 16) & 0xFF));
            }
            catch { }
            // very dark or very light accents read badly as button colour: pull them to the middle
            double lum = (0.299 * Accent.R + 0.587 * Accent.G + 0.114 * Accent.B) / 255;
            if (lum < 0.25) Accent = Mix(Accent, Colors.White, 0.35);
            if (lum > 0.75) Accent = Mix(Accent, Colors.Black, 0.35);

            Color bg, card, border, text, sub, field, hover, track, button;
            if (Dark)
            {
                bg = C("#1B1B1F"); card = C("#25252A"); border = C("#34343B"); text = C("#F2F2F5"); sub = C("#A3A3AE");
                field = C("#1F1F24"); hover = C("#303037"); track = C("#3B3B44"); button = C("#2C2C32");
            }
            else
            {
                bg = C("#F3F3F6"); card = C("#FFFFFF"); border = C("#E2E2E8"); text = C("#1B1B1F"); sub = C("#6A6A75");
                field = C("#F8F8FA"); hover = C("#ECECF1"); track = C("#E2E2E9"); button = C("#F4F4F7");
            }

            var r = Resources;
            r["BgColor"] = bg;
            r["BgBrush"] = B(bg); r["CardBrush"] = B(card); r["CardBorderBrush"] = B(border);
            r["TextBrush"] = B(text); r["SubBrush"] = B(sub); r["FieldBrush"] = B(field);
            r["HoverBrush"] = B(hover); r["TrackBrush"] = B(track); r["ButtonBrush"] = B(button);
            r["AccentBrush"] = B(Accent);
            r["AccentHoverBrush"] = B(Mix(Accent, Dark ? Colors.White : Colors.Black, 0.12));
            r["AccentSoftBrush"] = B(Color.FromArgb((byte)(Dark ? 0x30 : 0x1C), Accent.R, Accent.G, Accent.B));
            r["OkBrush"] = B(C(Dark ? "#4CC26A" : "#1F8A3B"));
            r["WarnBrush"] = B(C(Dark ? "#E3B341" : "#9A6700"));
            r["DangerBrush"] = B(C(Dark ? "#F47067" : "#C9372C"));
        }

        private static Color C(string hex) => (Color)ColorConverter.ConvertFromString(hex);

        private static SolidColorBrush B(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

        private static Color Mix(Color a, Color b, double t) => Color.FromRgb(
            (byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));
    }
}
