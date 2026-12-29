using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace DropCopy.Core
{
    /// <summary>
    /// Lists every file robocopy is going to copy, with the same exclusions, so that the program knows the
    /// totals and can check each file afterwards. It runs next to robocopy, not before it.
    /// </summary>
    public class Scanner
    {
        /// <summary>Folders nobody wants copied and that only produce "access denied".</summary>
        public static readonly string[] AlwaysExcludedDirs = { "System Volume Information", "$RECYCLE.BIN" };

        public const double TimeToleranceSeconds = 2.0; // matches robocopy /FFT (FAT and exFAT SD cards)

        private readonly JobOptions _options;
        private readonly List<Regex> _fileMasks;
        private readonly List<Regex> _dirMasks;

        public Scanner(JobOptions options)
        {
            _options = options;
            _fileMasks = SplitArgs(options.ExcludeFiles).Select(WildcardToRegex).ToList();
            _dirMasks = SplitArgs(options.ExcludeDirs).Concat(AlwaysExcludedDirs).Select(WildcardToRegex).ToList();
        }

        /// <summary>Folder name for a dropped item at the destination: its own name, or the volume label for a drive root.</summary>
        public static string TargetNameFor(string path)
        {
            string full = Path.GetFullPath(path).TrimEnd('\\');
            string root = Path.GetPathRoot(full + "\\")?.TrimEnd('\\');
            if (string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
            {
                string letter = full.TrimEnd(':', '\\');
                string label = "";
                try { label = new DriveInfo(full + "\\").VolumeLabel; } catch { }
                label = string.Concat((label ?? "").Split(Path.GetInvalidFileNameChars())).Trim();
                return string.IsNullOrEmpty(label) ? "Disk_" + letter : label + " (" + letter + ")";
            }
            return Path.GetFileName(full);
        }

        /// <summary>Quick size count for the source list, before any destination is chosen.</summary>
        public void Measure(SourceItem item, CancellationToken ct, Action onProgress)
        {
            item.Bytes = 0; item.Files = 0; item.Error = null;
            try
            {
                if (item.IsFile)
                {
                    var fi = new FileInfo(item.Path);
                    item.Bytes = fi.Length; item.Files = 1;
                    return;
                }
                var last = DateTime.UtcNow;
                Walk(item.Path, "", ct, (fi, rel) =>
                {
                    item.Bytes += fi.Length; item.Files++;
                    if ((DateTime.UtcNow - last).TotalMilliseconds > 200) { last = DateTime.UtcNow; onProgress?.Invoke(); }
                }, null);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) { item.Error = e.Message; }
        }

        /// <summary>Builds the robocopy runs and the full file list for a destination.</summary>
        public List<CopyUnit> Plan(IList<SourceItem> items, string destination, JobReport report, ProgressState progress, CancellationToken ct)
        {
            var units = PlanUnits(items, destination);
            foreach (var u in units) Fill(u, report, progress, ct);
            return units;
        }

        /// <summary>The robocopy runs only, without walking any folder: robocopy can start at once.</summary>
        public List<CopyUnit> PlanUnits(IList<SourceItem> items, string destination)
        {
            var units = new List<CopyUnit>();
            var loose = new Dictionary<string, CopyUnit>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in items)
            {
                if (item.IsFile)
                {
                    string dir = Path.GetDirectoryName(Path.GetFullPath(item.Path));
                    if (!loose.TryGetValue(dir, out var unit) || CommandLength(unit) > 24000)
                    {
                        unit = new CopyUnit { SourceDir = dir, TargetDir = destination, FileNames = new List<string>(), Item = item };
                        loose[dir] = unit;
                        units.Add(unit);
                    }
                    unit.FileNames.Add(Path.GetFileName(item.Path));
                }
                else
                {
                    string src = Path.GetFullPath(item.Path).TrimEnd('\\');
                    if (src.EndsWith(":")) src += "\\";
                    units.Add(new CopyUnit { SourceDir = src, TargetDir = Path.Combine(destination, item.TargetName), Item = item });
                }
            }
            return units;
        }

        /// <summary>Lists the files of one run (it may already be running) and adds them to the report.</summary>
        public void Fill(CopyUnit unit, JobReport report, ProgressState progress, CancellationToken ct)
        {
            try
            {
                if (unit.FileNames != null)
                {
                    foreach (var name in unit.FileNames)
                    {
                        ct.ThrowIfCancellationRequested();
                        var fi = new FileInfo(Path.Combine(unit.SourceDir, name));
                        if (fi.Exists) AddFile(unit, fi, name, Path.Combine(unit.TargetDir, name), progress);
                    }
                }
                else
                {
                    Walk(unit.SourceDir, "", ct,
                        (fi, rel) => AddFile(unit, fi, rel, Path.Combine(unit.TargetDir, rel), progress),
                        (dir, error) => { lock (report.SkippedFolders) report.SkippedFolders.Add(dir + " — " + error); });
                }
            }
            finally
            {
                lock (report.Files) report.Files.AddRange(unit.Files);
                unit.Scanned.Set();
            }
        }
        private static int CommandLength(CopyUnit u) => u.FileNames.Sum(n => n.Length + 3) + u.SourceDir.Length * 2;

        private void AddFile(CopyUnit unit, FileInfo fi, string rel, string target, ProgressState progress)
        {
            var e = new FileEntry
            {
                Source = fi.FullName,
                Target = target,
                RelativePath = rel,
                Size = fi.Length,
                ModifiedUtc = fi.LastWriteTimeUtc,
                CreatedUtc = fi.CreationTimeUtc,
                Attributes = fi.Attributes,
                Unit = unit,
            };
            try
            {
                var t = new FileInfo(target);
                if (t.Exists && t.Length == e.Size && SameTime(t.LastWriteTimeUtc, e.ModifiedUtc))
                    e.Status = FileStatus.AlreadyThere;
            }
            catch { }
            lock (unit.Files) unit.Files.Add(e);
            if (e.Status != FileStatus.AlreadyThere) unit.BytesToCopy += e.Size;

            lock (progress)   // the copy thread corrects these too
            {
                progress.TotalFiles++;
                if (e.Status == FileStatus.AlreadyThere) progress.AlreadyThere++;
                else progress.TotalBytes += e.Size;
            }
        }

        public static bool SameTime(DateTime a, DateTime b) => Math.Abs((a - b).TotalSeconds) <= TimeToleranceSeconds;

        /// <summary>Recursive listing that survives unreadable folders and skips what robocopy skips.</summary>
        private void Walk(string root, string relRoot, CancellationToken ct, Action<FileInfo, string> onFile, Action<string, string> onDirError)
        {
            var stack = new Stack<KeyValuePair<string, string>>();
            stack.Push(new KeyValuePair<string, string>(root, relRoot));
            while (stack.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var cur = stack.Pop();
                FileSystemInfo[] entries;
                try { entries = new DirectoryInfo(cur.Key).GetFileSystemInfos(); }
                catch (Exception ex) { onDirError?.Invoke(cur.Key, ex.Message); continue; }

                foreach (var fsi in entries)
                {
                    string rel = cur.Value.Length == 0 ? fsi.Name : cur.Value + "\\" + fsi.Name;
                    if (fsi is DirectoryInfo di)
                    {
                        if (_options.SkipJunctions && (di.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                        if (_dirMasks.Any(m => m.IsMatch(di.Name) || m.IsMatch(di.FullName))) continue;
                        stack.Push(new KeyValuePair<string, string>(di.FullName, rel));
                    }
                    else if (fsi is FileInfo fi)
                    {
                        if (_fileMasks.Any(m => m.IsMatch(fi.Name) || m.IsMatch(fi.FullName))) continue;
                        onFile(fi, rel);
                    }
                }
            }
        }

        /// <summary>Splits "a b \"c d\"" the way a command line does.</summary>
        public static List<string> SplitArgs(string s)
        {
            var list = new List<string>();
            if (string.IsNullOrWhiteSpace(s)) return list;
            foreach (Match m in Regex.Matches(s, "\"([^\"]*)\"|(\\S+)"))
                list.Add(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value);
            return list;
        }

        private static Regex WildcardToRegex(string mask) =>
            new Regex("^" + Regex.Escape(mask).Replace("\\*", ".*").Replace("\\?", ".") + "$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }
}
