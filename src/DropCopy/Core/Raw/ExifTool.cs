using System;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace DropCopy.Core.Raw
{
    /// <summary>
    /// One exiftool kept running for the whole job (-stay_open: a new one per photo costs a third of a second).
    /// It copies the camera's data (date, camera, lens, exposure, GPS...) from the RAW into the converted photo.
    /// </summary>
    public sealed class ExifTool : IDisposable
    {
        private readonly Process _p;
        private readonly object _gate = new object();

        public static string Find()
        {
            string dir = AppDomain.CurrentDomain.BaseDirectory;
            foreach (var p in new[] { Path.Combine(dir, "exiftool", "exiftool.exe"), Path.Combine(dir, "exiftool.exe") })
                if (File.Exists(p)) return p;
            return null;
        }

        public static ExifTool Start()
        {
            string exe = Find();
            if (exe == null) return null;
            try { return new ExifTool(exe); } catch { return null; }
        }

        private ExifTool(string exe)
        {
            var psi = new ProcessStartInfo(exe, "-stay_open True -@ -")
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
            };
            _p = Process.Start(psi);
            _p.ErrorDataReceived += (s, e) => { };
            _p.BeginErrorReadLine();
        }

        /// <summary>Copies the tags. keepOrientation: the pixels are the camera's, not turned by us.</summary>
        public bool CopyTags(string from, string to, bool keepOrientation)
        {
            lock (_gate)
            {
                if (_p.HasExited) return false;
                var sb = new StringBuilder();
                // no -q: it would silence the {ready} line this waits for
                sb.Append("-charset\nfilename=utf8\n-m\n-overwrite_original\n-TagsFromFile\n").Append(from).Append('\n')
                  .Append("-all:all\n");
                if (!keepOrientation) sb.Append("--Orientation\n");
                sb.Append("--ThumbnailImage\n--PreviewImage\n--JpgFromRaw\n--OtherImage\n").Append(to).Append("\n-execute\n");
                var bytes = Encoding.UTF8.GetBytes(sb.ToString());
                _p.StandardInput.BaseStream.Write(bytes, 0, bytes.Length);
                _p.StandardInput.BaseStream.Flush();
                string line;
                while ((line = _p.StandardOutput.ReadLine()) != null)
                    if (line.StartsWith("{ready")) return true;
                return false;
            }
        }

        public void Dispose()
        {
            try
            {
                lock (_gate)
                {
                    if (!_p.HasExited)
                    {
                        var b = Encoding.UTF8.GetBytes("-stay_open\nFalse\n");
                        _p.StandardInput.BaseStream.Write(b, 0, b.Length);
                        _p.StandardInput.BaseStream.Flush();
                        if (!_p.WaitForExit(3000)) _p.Kill();
                    }
                }
            }
            catch { }
        }
    }
}
