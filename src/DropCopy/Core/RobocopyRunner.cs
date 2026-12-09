using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace DropCopy.Core
{
    /// <summary>
    /// Runs one robocopy and watches it: live bytes from the process I/O counters, file names and
    /// errors from its Unicode log. Nothing depends on the language of Windows: only the numbers,
    /// tabs, paths and "ERROR nn (0x...)" are read.
    /// </summary>
    public class RobocopyRunner
    {
        public static string RobocopyPath =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "robocopy.exe");

        // "2026/12/09 18:58:43 ERROR 32 (0x00000020) Copiando archivo C:\path\file"
        private static readonly Regex ErrorLine = new Regex(
            @"\b(?:ERROR|ERREUR|FEHLER|ОШИБКА|ПОМИЛКА)\s+(\d+)\s+\(0x[0-9A-Fa-f]{8}\)\s+(.*)$", RegexOptions.Compiled);

        // "\t  \t\t 5242880\tC:\path\file"  (with /NC /BYTES /FP)
        private static readonly Regex FileLine = new Regex(@"^\s*\t+\s*(\d+)\t(.+)$", RegexOptions.Compiled);

        private static readonly Regex PathStart = new Regex(@"([A-Za-z]:\\|\\\\)", RegexOptions.Compiled);

        public readonly Dictionary<string, KeyValuePair<int, string>> Errors =
            new Dictionary<string, KeyValuePair<int, string>>(StringComparer.OrdinalIgnoreCase);

        public static string BuildArguments(CopyUnit unit, JobOptions o, int retries, string logPath)
        {
            var a = new StringBuilder();
            a.Append(Quote(unit.SourceDir)).Append(' ').Append(Quote(unit.TargetDir));
            if (unit.FileNames != null)
                foreach (var n in unit.FileNames) a.Append(' ').Append(Quote(n));
            else
                a.Append(" /E");

            a.Append(o.CopyAttributes ? " /COPY:DAT /DCOPY:DAT" : " /COPY:DT /DCOPY:T");
            a.Append(" /R:").Append(retries).Append(" /W:").Append(Math.Max(0, o.WaitSeconds));
            if (o.Threads > 1) a.Append(" /MT:").Append(Math.Min(128, o.Threads));
            if (o.SkipJunctions) a.Append(" /XJD");
            if (o.Unbuffered) a.Append(" /J");
            a.Append(" /FFT /XX");                  // 2-second times (SD cards); never touch extra files at the target
            a.Append(" /BYTES /FP /NC /NDL /NP /NJH /NJS");

            var xf = Scanner.SplitArgs(o.ExcludeFiles);
            if (xf.Count > 0) a.Append(" /XF ").Append(string.Join(" ", xf.Select(Quote)));
            var xd = Scanner.SplitArgs(o.ExcludeDirs).Concat(Scanner.AlwaysExcludedDirs).ToList();
            a.Append(" /XD ").Append(string.Join(" ", xd.Select(Quote)));

            if (!string.IsNullOrWhiteSpace(o.ExtraArgs)) a.Append(' ').Append(o.ExtraArgs.Trim());
            if (logPath != null) a.Append(" /UNILOG:").Append(Quote(logPath));
            return a.ToString();
        }

        /// <summary>robocopy reads a trailing backslash before a closing quote as an escaped quote.</summary>
        public static string Quote(string s)
        {
            if (s.EndsWith("\\")) s += "\\";
            return "\"" + s + "\"";
        }

        /// <summary>Runs robocopy for one unit and returns its exit code. Blocks until it ends.</summary>
        public int Run(CopyUnit unit, JobOptions o, int retries, ProgressState progress, long bytesBefore,
                       CancellationToken ct, Func<bool> isPaused)
        {
            string logDir = Path.Combine(Path.GetTempPath(), "DropCopy");
            Directory.CreateDirectory(logDir);
            unit.LogPath = Path.Combine(logDir, "robocopy-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") + ".log");

            var psi = new ProcessStartInfo(RobocopyPath, BuildArguments(unit, o, retries, unit.LogPath))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            using (var p = new Process { StartInfo = psi })
            {
                p.OutputDataReceived += (s, e) => { };
                p.ErrorDataReceived += (s, e) => { };
                p.Start();
                Native.TieToOurLifetime(p.Handle);
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();

                var tail = new LogTail(unit.LogPath);
                bool suspended = false;
                string lastErrorPath = null;
                int sameErrorCount = 0;

                while (true)
                {
                    bool exited = p.WaitForExit(250);

                    // pause = freeze robocopy where it is
                    bool wantPause = isPaused();
                    if (!exited && wantPause != suspended)
                    {
                        if (wantPause) Native.NtSuspendProcess(p.Handle); else Native.NtResumeProcess(p.Handle);
                        suspended = wantPause;
                    }

                    if (ct.IsCancellationRequested && !exited)
                    {
                        if (suspended) Native.NtResumeProcess(p.Handle);
                        try { p.Kill(); } catch { }
                        p.WaitForExit(5000);
                        exited = true;
                    }

                    if (!exited)
                    {
                        try
                        {
                            if (Native.GetProcessIoCounters(p.Handle, out var io))
                            {
                                long written = (long)Math.Min(io.WriteTransferCount, (ulong)unit.BytesToCopy);
                                progress.DoneBytes = bytesBefore + written;
                            }
                        }
                        catch { }
                    }

                    foreach (var line in tail.ReadNewLines())
                    {
                        var em = ErrorLine.Match(line);
                        if (em.Success)
                        {
                            int code = int.Parse(em.Groups[1].Value);
                            string rest = em.Groups[2].Value;
                            var pm = PathStart.Match(rest);
                            string path = pm.Success ? rest.Substring(pm.Index).Trim() : rest.Trim();
                            Errors[path] = new KeyValuePair<int, string>(code, Native.ErrorText(code));

                            if (string.Equals(path, lastErrorPath, StringComparison.OrdinalIgnoreCase)) sameErrorCount++;
                            else { lastErrorPath = path; sameErrorCount = 1; }

                            progress.CurrentFile = path;
                            progress.DetailIsWarning = true;
                            progress.Detail = retries > 0 && sameErrorCount <= retries
                                ? Loc.F("Det.Attempt", ErrorCodes.Describe(code), sameErrorCount, retries + 1)
                                : ErrorCodes.Describe(code);
                            if (sameErrorCount == 1)
                                progress.AddEvent(Loc.F("Ev.ErrorAt", ErrorCodes.Describe(code), path));
                            continue;
                        }
                        var fm = FileLine.Match(line);
                        if (fm.Success)
                        {
                            progress.CurrentFile = fm.Groups[2].Value.Trim();
                            progress.DoneFiles++;
                            if (!progress.DetailIsWarning || sameErrorCount == 0) progress.Detail = "";
                            progress.DetailIsWarning = false;
                            sameErrorCount = 0; lastErrorPath = null;
                        }
                    }

                    if (exited) break;
                }

                foreach (var _ in tail.ReadNewLines()) { }
                tail.Dispose();
                try { return p.ExitCode; } catch { return 16; }
            }
        }

        /// <summary>Reads lines a running robocopy appends to its UTF-16 log.</summary>
        private sealed class LogTail : IDisposable
        {
            private readonly string _path;
            private FileStream _fs;
            private Decoder _decoder = Encoding.Unicode.GetDecoder();
            private readonly StringBuilder _pending = new StringBuilder();
            private readonly byte[] _buf = new byte[64 * 1024];
            private readonly char[] _chars = new char[64 * 1024];
            private bool _bomSkipped;

            public LogTail(string path) { _path = path; }

            public IEnumerable<string> ReadNewLines()
            {
                var lines = new List<string>();
                try
                {
                    if (_fs == null)
                    {
                        if (!File.Exists(_path)) return lines;
                        _fs = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    }
                    int n;
                    while ((n = _fs.Read(_buf, 0, _buf.Length)) > 0)
                    {
                        int c = _decoder.GetChars(_buf, 0, n, _chars, 0);
                        int start = 0;
                        if (!_bomSkipped && c > 0) { if (_chars[0] == '\uFEFF') start = 1; _bomSkipped = true; }
                        _pending.Append(_chars, start, c - start);
                    }
                    string text = _pending.ToString();
                    int last = text.LastIndexOf('\n');
                    if (last >= 0)
                    {
                        foreach (var l in text.Substring(0, last).Split('\n')) lines.Add(l.TrimEnd('\r'));
                        _pending.Clear();
                        _pending.Append(text.Substring(last + 1));
                    }
                }
                catch { }
                return lines;
            }

            public void Dispose() { _fs?.Dispose(); }
        }
    }

    public static class ErrorCodes
    {
        /// <summary>Plain-words description of the Windows errors one meets when copying from damaged media.</summary>
        public static string Describe(int code)
        {
            if (code == 3) code = 2;
            return Loc.Has("Err." + code) ? Loc.T("Err." + code) : Loc.F("Err.Other", code);
        }

        /// <summary>Errors where the data on the source cannot be read, so reading it block by block may save most of it.</summary>
        public static bool IsReadDamage(int code) =>
            code == 0 || code == 21 || code == 23 || code == 33 || code == 121 || code == 483 || code == 1117 || code == 1392 || code == 1784;
    }
}
