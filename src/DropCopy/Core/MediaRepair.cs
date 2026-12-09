using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;

namespace DropCopy.Core
{
    /// <summary>Finds FFmpeg: the updated copy in the user's profile first, then the one the installer put next to the program.</summary>
    public static class Ffmpeg
    {
        public static string AppDir => AppDomain.CurrentDomain.BaseDirectory;
        public static string UserDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DropCopy", "ffmpeg");

        public static string Find()
        {
            foreach (var p in new[] { Path.Combine(UserDir, "ffmpeg.exe"), Path.Combine(AppDir, "ffmpeg", "ffmpeg.exe"), Path.Combine(AppDir, "ffmpeg.exe") })
                if (File.Exists(p)) return p;
            return null;
        }

        /// <summary>"8.0.1" from "ffmpeg version 8.0.1-essentials_build-www.gyan.dev ...", or null.</summary>
        public static string Version(string exe)
        {
            if (exe == null) return null;
            try
            {
                var psi = new ProcessStartInfo(exe, "-hide_banner -version")
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
                using (var p = Process.Start(psi))
                {
                    string first = p.StandardOutput.ReadLine() ?? "";
                    p.WaitForExit(5000);
                    var parts = first.Split(' ');
                    int i = Array.IndexOf(parts, "version");
                    if (i < 0 || i + 1 >= parts.Length) return null;
                    string v = parts[i + 1];
                    int dash = v.IndexOf('-');
                    return dash > 0 ? v.Substring(0, dash) : v;
                }
            }
            catch { return null; }
        }
    }

    /// <summary>
    /// After a rescue, a video or a photo has zeros where the disk did not read. Players often stop
    /// at the first damaged spot. FFmpeg rewrites the file around the damage, so that the rest plays
    /// and opens. The rescued file stays as it is; the repaired one is written next to it.
    /// </summary>
    public class MediaRepair
    {
        private static readonly string[] Video = { ".mp4", ".m4v", ".mov", ".3gp", ".mkv", ".webm", ".avi", ".mts", ".m2ts", ".ts", ".mpg", ".mpeg", ".wmv", ".flv" };
        private static readonly string[] Audio = { ".mp3", ".m4a", ".aac", ".wav", ".flac", ".ogg", ".opus", ".wma" };
        private static readonly string[] Photo = { ".jpg", ".jpeg" };

        public static bool IsMedia(string path)
        {
            string ext = Path.GetExtension(path).ToLowerInvariant();
            return Video.Contains(ext) || Audio.Contains(ext) || Photo.Contains(ext);
        }

        private readonly string _exe;
        public MediaRepair(string exe) { _exe = exe; }

        public bool Repair(FileEntry e, ProgressState progress, CancellationToken ct)
        {
            string ext = Path.GetExtension(e.Target).ToLowerInvariant();
            string output = Path.Combine(Path.GetDirectoryName(e.Target),
                Path.GetFileNameWithoutExtension(e.Target) + ".repaired" + ext);

            string common = "-hide_banner -nostdin -y -v error -err_detect ignore_err -fflags +discardcorrupt+genpts";
            string args = Photo.Contains(ext)
                ? $"{common} -i {Q(e.Target)} -frames:v 1 -q:v 2 {Q(output)}"
                : $"{common} -i {Q(e.Target)} -map 0 -c copy -ignore_unknown {Q(output)}";

            progress.CurrentFile = e.Target;
            progress.Detail = Loc.T("Det.Ffmpeg");
            progress.DetailIsWarning = false;

            var psi = new ProcessStartInfo(_exe, args)
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
            var errors = new System.Text.StringBuilder();
            using (var p = new Process { StartInfo = psi })
            {
                p.ErrorDataReceived += (s, a) => { if (a.Data != null && errors.Length < 4000) errors.AppendLine(a.Data); };
                p.OutputDataReceived += (s, a) => { };
                p.Start();
                Native.TieToOurLifetime(p.Handle);
                p.BeginErrorReadLine(); p.BeginOutputReadLine();

                var limit = TimeSpan.FromMinutes(10 + e.Size / (1L << 30));
                var started = DateTime.UtcNow;
                while (!p.WaitForExit(250))
                {
                    progress.Detail = Loc.F("Det.FfmpegTime", Fmt.Duration(DateTime.UtcNow - started));
                    if (ct.IsCancellationRequested || DateTime.UtcNow - started > limit)
                    {
                        try { p.Kill(); } catch { }
                        p.WaitForExit(3000);
                        TryDelete(output);
                        ct.ThrowIfCancellationRequested();
                        e.Note = Loc.T("Note.FfmpegTimeout");
                        return false;
                    }
                }

                var fi = new FileInfo(output);
                if (p.ExitCode == 0 && fi.Exists && fi.Length > 0)
                {
                    e.RepairedCopy = output;
                    return true;
                }
                TryDelete(output);
                string first = errors.ToString().Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
                e.Note = Loc.T("Note.FfmpegFailed") + (first != null ? ": " + first : "");
                return false;
            }
        }

        private static string Q(string s) => "\"" + s + "\"";

        private static void TryDelete(string p) { try { if (File.Exists(p)) File.Delete(p); } catch { } }
    }
}
