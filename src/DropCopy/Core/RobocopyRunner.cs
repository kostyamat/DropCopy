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

        /// <summary>How one robocopy run ended.</summary>
        public class Result
        {
            public int ExitCode = -1;
            public bool Stalled;          // the disk stopped answering and robocopy was stopped
            public string StuckFile;      // the file it was reading then (known only with one thread)
            public Process Held;          // a stopped robocopy Windows has not let go of yet (waits for the disk)
        }

        /// <summary>
        /// Runs robocopy for one unit. Returns when it ends, when it is cancelled, or when nothing moves for
        /// stallSeconds: then robocopy is stopped and, if Windows keeps it alive because a read is still
        /// stuck in the driver, it is left behind in Result.Held instead of being waited for.
        /// </summary>
        public Result Run(CopyUnit unit, JobOptions o, int retries, bool oneThread, IList<string> skipFiles,
                          ProgressState progress, long bytesBefore, CancellationToken ct, Func<bool> isPaused)
        {
            string logDir = Path.Combine(Path.GetTempPath(), "DropCopy");
            Directory.CreateDirectory(logDir);
            unit.LogPath = Path.Combine(logDir, "robocopy-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") + ".log");

            var opts = o.Clone();
            if (oneThread) opts.Threads = 1;
            oneThread = opts.Threads <= 1;   // without /MT robocopy names each file before reading it
            string args = BuildArguments(unit, opts, retries, unit.LogPath);
            if (skipFiles != null && skipFiles.Count > 0)
                args += " /XF " + string.Join(" ", skipFiles.Select(Quote));   // full paths: just these files
            LastArguments = args;

            var psi = new ProcessStartInfo(RobocopyPath, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            var result = new Result();
            var p = new Process { StartInfo = psi };
            p.OutputDataReceived += (s, e) => { };
            p.ErrorDataReceived += (s, e) => { };
            p.Start();
            Native.TieToOurLifetime(p.Handle);
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();

            var tail = new LogTail(unit.LogPath);
            bool suspended = false;
            string lastErrorPath = null, currentFile = null;
            int sameErrorCount = 0;
            ulong lastIo = ulong.MaxValue;
            var lastMove = DateTime.UtcNow;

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

                if (!exited)
                {
                    try
                    {
                        if (Native.GetProcessIoCounters(p.Handle, out var io))
                        {
                            long written = unit.Scanned.IsSet ? (long)Math.Min(io.WriteTransferCount, (ulong)unit.BytesToCopy) : (long)io.WriteTransferCount;
                            progress.DoneBytes = bytesBefore + written;
                            ulong moved = io.ReadTransferCount + io.WriteTransferCount + io.OtherOperationCount;
                            if (moved != lastIo) { lastIo = moved; lastMove = DateTime.UtcNow; }
                        }
                    }
                    catch { }
                }

                foreach (var line in tail.ReadNewLines())
                {
                    lastMove = DateTime.UtcNow;
                    var em = ErrorLine.Match(line);
                    if (em.Success)
                    {
                        int code = int.Parse(em.Groups[1].Value);
                        string rest = em.Groups[2].Value;
                        var pm = PathStart.Match(rest);
                        string path = pm.Success ? rest.Substring(pm.Index).Trim() : rest.Trim();
                        Errors[path] = new KeyValuePair<int, string>(code, Native.ErrorText(code));
                        SawErrors = true;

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
                        currentFile = fm.Groups[2].Value.Trim();
                        lock (Seen) Seen.Add(currentFile);
                        progress.CurrentFile = currentFile;
                        progress.DoneFiles++;
                        if (!progress.DetailIsWarning || sameErrorCount == 0) progress.Detail = "";
                        progress.DetailIsWarning = false;
                        sameErrorCount = 0; lastErrorPath = null;
                    }
                }
                if (exited) break;

                // a silent disk: count the seconds where everyone can see them, and give up in time
                if (suspended) lastMove = DateTime.UtcNow;
                int silent = (int)(DateTime.UtcNow - lastMove).TotalSeconds;
                if (silent >= 2)
                {
                    var um = FileLine.Match(tail.Unfinished.TrimEnd('\r'));
                    if (um.Success && !string.Equals(currentFile, um.Groups[2].Value.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        currentFile = um.Groups[2].Value.Trim();   // the file it is reading now
                        progress.CurrentFile = currentFile;
                    }
                }
                bool waitingOnRetryPause = retries > 0 && sameErrorCount > 0 && silent <= opts.WaitSeconds + 2;
                if (silent >= 5 && !waitingOnRetryPause)
                {
                    progress.DetailIsWarning = true;
                    progress.Detail = oneThread && currentFile != null
                        ? Loc.F("Det.Stalled", silent, Math.Max(0, o.StallSeconds - silent))
                        : Loc.F("Det.StalledNoFile", silent);
                }

                bool stalled = silent >= Math.Max(5, o.StallSeconds) && !waitingOnRetryPause;
                if (ct.IsCancellationRequested || stalled)
                {
                    result.Stalled = stalled && !ct.IsCancellationRequested;
                    if (result.Stalled && oneThread) result.StuckFile = currentFile;
                    if (suspended) Native.NtResumeProcess(p.Handle);
                    try { p.Kill(); } catch { }
                    if (!p.WaitForExit(3000)) result.Held = p;   // Windows waits for the disk; we do not
                    break;
                }
            }

            foreach (var _ in tail.ReadNewLines()) { }
            tail.Dispose();
            if (result.Held == null)
            {
                try { result.ExitCode = p.HasExited ? p.ExitCode : 16; } catch { result.ExitCode = 16; }
                p.Dispose();
            }
            else result.ExitCode = 16;
            return result;
        }

        /// <summary>Every file robocopy logged in this run: it copied it, or tried to. Files it found already there it does not log.</summary>
        public readonly HashSet<string> Seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>robocopy reported at least one ERROR line in this run.</summary>
        public bool SawErrors { get; private set; }

        public string LastArguments { get; private set; }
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

            /// <summary>The line robocopy has begun but not ended: it writes a file's name first and the line break only after the copy.</summary>
            public string Unfinished => _pending.ToString();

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
        /// <summary>Errors of the medium itself (not a lock, not a busy file): the disk is failing and is read as little as possible.</summary>
        public static bool IsMediaDamage(int code) =>
            code == 21 || code == 23 || code == 121 || code == 483 || code == 1117 || code == 1167;

        public static bool IsReadDamage(int code) =>
            code == 0 || code == 21 || code == 23 || code == 33 || code == 121 || code == 483 || code == 1117 || code == 1392 || code == 1784;
    }
}
