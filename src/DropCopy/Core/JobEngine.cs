using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace DropCopy.Core
{
    /// <summary>
    /// One whole job: scan, robocopy, rescue, FFmpeg, verification and, when moving, deleting the source.
    /// The source loses a file only after its copy at the destination has been checked.
    /// </summary>
    public class JobEngine
    {
        private readonly JobOptions _o;
        private readonly ProgressState _p;
        private readonly CancellationToken _ct;
        private readonly Func<bool> _isPaused;
        private readonly JobReport _report;

        public JobEngine(JobOptions options, ProgressState progress, CancellationToken ct, Func<bool> isPaused)
        {
            _o = options.Clone(); _p = progress; _ct = ct; _isPaused = isPaused;
            _report = new JobReport { Mode = _o.Mode };
        }

        /// <summary>Copies dropped folders and files. retryOnly: only these files, from a previous report.</summary>
        public JobReport Run(IList<SourceItem> items, string destination, IList<FileEntry> retryOnly = null)
        {
            _report.Started = DateTime.Now;
            _report.Destination = destination;
            _report.Sources.AddRange(items);
            Native.SetThreadExecutionState(Native.ES_CONTINUOUS | Native.ES_SYSTEM_REQUIRED);
            try
            {
                var units = retryOnly != null ? PlanRetry(retryOnly) : ScanPhase(items, destination);
                _report.Files.AddRange(units.SelectMany(u => u.Files));
                if (!CheckFreeSpace(destination)) return Finish();

                CopyPhase(units);
                if (_o.BadMode == BadFileMode.Rescue) RescuePhase();
                if (_o.BadMode == BadFileMode.Rescue && _o.RepairMedia) RepairPhase();
                if (_o.VerifyHash) VerifyPhase();
                if (_o.Mode == CopyMode.Move) DeleteSourcePhase(units);
            }
            catch (OperationCanceledException)
            {
                _report.Cancelled = true;
                _p.AddEvent(Loc.T("Ev.Cancelled"));
            }
            catch (Exception ex)
            {
                _report.FatalError = ex.Message;
                _p.AddEvent(Loc.F("Ev.Error", ex.Message));
            }
            finally
            {
                Native.SetThreadExecutionState(Native.ES_CONTINUOUS);
            }
            return Finish();
        }

        private JobReport Finish()
        {
            _report.Finished = DateTime.Now;
            _p.Phase = Phase.Done;
            _p.Detail = ""; _p.DetailIsWarning = false;
            return _report;
        }

        private void Begin(Phase phase, string text, long totalBytes, int totalFiles)
        {
            _p.Phase = phase; _p.PhaseText = text;
            _p.TotalBytes = totalBytes; _p.DoneBytes = 0;
            _p.TotalFiles = totalFiles; _p.DoneFiles = 0;
            _p.Detail = ""; _p.DetailIsWarning = false; _p.CurrentFile = "";
        }

        private void WaitIfPaused()
        {
            while (_isPaused()) { _ct.ThrowIfCancellationRequested(); Thread.Sleep(200); }
            _ct.ThrowIfCancellationRequested();
        }

        // ---------------------------------------------------------------- scan

        private List<CopyUnit> ScanPhase(IList<SourceItem> items, string destination)
        {
            Begin(Phase.Scan, Loc.T("Job.Counting"), 0, 0);
            _p.AlreadyThere = 0;
            var units = new Scanner(_o).Plan(items, destination, _report, _p, _ct);
            foreach (var s in _report.SkippedFolders) _p.AddEvent(Loc.F("Ev.FolderUnreadable", s));
            _p.AddEvent(Loc.F("Ev.ToCopy", Fmt.Files(_p.TotalFiles - _p.AlreadyThere), Fmt.Bytes(_p.TotalBytes)) +
                        (_p.AlreadyThere > 0 ? Loc.F("Ev.ToCopyThere", Fmt.Files(_p.AlreadyThere)) : ""));
            return units;
        }

        private List<CopyUnit> PlanRetry(IList<FileEntry> files)
        {
            Begin(Phase.Scan, Loc.T("Job.PreparingRetry"), 0, 0);
            var units = new List<CopyUnit>();
            foreach (var g in files.GroupBy(f => Path.GetDirectoryName(f.Source) + "|" + Path.GetDirectoryName(f.Target), StringComparer.OrdinalIgnoreCase))
            {
                CopyUnit unit = null;
                foreach (var old in g)
                {
                    if (unit == null || unit.FileNames.Count >= 400)
                    {
                        unit = new CopyUnit { SourceDir = Path.GetDirectoryName(old.Source), TargetDir = Path.GetDirectoryName(old.Target), FileNames = new List<string>(), Item = old.Unit?.Item };
                        units.Add(unit);
                    }
                    var fi = new FileInfo(old.Source);
                    if (!fi.Exists) continue;
                    unit.FileNames.Add(fi.Name);
                    var e = new FileEntry
                    {
                        Source = old.Source, Target = old.Target, RelativePath = old.RelativePath, Size = fi.Length,
                        ModifiedUtc = fi.LastWriteTimeUtc, CreatedUtc = fi.CreationTimeUtc, Attributes = fi.Attributes, Unit = unit,
                    };
                    unit.Files.Add(e);
                    unit.BytesToCopy += e.Size;
                    _p.TotalFiles++; _p.TotalBytes += e.Size;
                }
            }
            return units;
        }

        private bool CheckFreeSpace(string destination)
        {
            try
            {
                Directory.CreateDirectory(destination);
                long need = _report.Files.Where(f => f.Status == FileStatus.Pending).Sum(f => f.Size);
                long free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(destination))).AvailableFreeSpace;
                if (need > free)
                {
                    _report.FatalError = Loc.F("Ev.NoSpace", Fmt.Bytes(need), Fmt.Bytes(free));
                    _p.AddEvent(_report.FatalError);
                    return false;
                }
            }
            catch (Exception ex)
            {
                _report.FatalError = Loc.F("Ev.DestUnavailable", ex.Message);
                _p.AddEvent(_report.FatalError);
                return false;
            }
            return true;
        }

        // ---------------------------------------------------------------- copy

        private void CopyPhase(List<CopyUnit> units)
        {
            var pending = _report.Files.Where(f => f.Status == FileStatus.Pending).ToList();
            Begin(Phase.Copy, _o.Mode == CopyMode.Move ? Loc.T("Job.MovingCopying") : Loc.T("Job.Copying"), pending.Sum(f => f.Size), pending.Count);

            int retries = _o.BadMode == BadFileMode.Retry ? Math.Max(0, _o.Retries) : 0;
            long bytesBefore = 0;
            int filesBefore = 0;
            foreach (var unit in units)
            {
                WaitIfPaused();
                var todo = unit.Files.Where(f => f.Status == FileStatus.Pending).ToList();
                if (todo.Count == 0) continue;

                var started = DateTime.UtcNow;
                var runner = new RobocopyRunner();
                _report.CommandLine = "robocopy " + RobocopyRunner.BuildArguments(unit, _o, retries, "…");
                unit.ExitCode = runner.Run(unit, _o, retries, _p, bytesBefore, _ct, _isPaused);
                _report.RobocopyLogs.Add(unit.LogPath);
                if (unit.ExitCode >= 16) _p.AddEvent(Loc.F("Ev.RobocopyExit", unit.ExitCode, unit.SourceDir));

                foreach (var e in todo)
                {
                    if (TargetMatches(e)) { e.Status = FileStatus.Copied; continue; }
                    e.Status = FileStatus.Failed;
                    if (runner.Errors.TryGetValue(e.Source, out var err)) { e.ErrorCode = err.Key; e.ErrorText = err.Value; }
                    else e.ErrorText = Loc.T("Ev.RobocopyMissed");
                    RemovePartialCopy(e, started);
                }

                bytesBefore += unit.BytesToCopy;
                filesBefore += todo.Count;
                _p.DoneBytes = bytesBefore;
                _p.DoneFiles = filesBefore;
                _p.BadFiles = _report.Files.Count(f => f.Status == FileStatus.Failed);
                _ct.ThrowIfCancellationRequested();
            }
        }

        private static bool TargetMatches(FileEntry e)
        {
            try
            {
                var t = new FileInfo(e.Target);
                return t.Exists && t.Length == e.Size && Scanner.SameTime(t.LastWriteTimeUtc, e.ModifiedUtc);
            }
            catch { return false; }
        }

        /// <summary>A half-written file robocopy left behind must not look like a good copy. An older file it never touched stays.</summary>
        private static void RemovePartialCopy(FileEntry e, DateTime runStartedUtc)
        {
            try
            {
                var t = new FileInfo(e.Target);
                if (t.Exists && t.LastWriteTimeUtc >= runStartedUtc.AddSeconds(-5))
                {
                    t.Attributes = FileAttributes.Normal;
                    t.Delete();
                }
            }
            catch { }
        }

        // ---------------------------------------------------------------- rescue

        private void RescuePhase()
        {
            var bad = _report.Files.Where(f => f.Status == FileStatus.Failed && ErrorCodes.IsReadDamage(f.ErrorCode)).ToList();
            if (bad.Count == 0) return;
            Begin(Phase.Rescue, Loc.T("Job.Rescuing"), bad.Sum(f => f.Size), bad.Count);
            _p.AddEvent(Loc.F("Ev.RescueStart", Fmt.Files(bad.Count)));

            var reader = new RescueReader(_p, _ct, _isPaused);
            long before = 0;
            foreach (var e in bad)
            {
                WaitIfPaused();
                try
                {
                    if (reader.Rescue(e, Math.Max(1, _o.Retries), before))
                    {
                        e.Status = e.UnreadableBytes > 0 ? FileStatus.Rescued : FileStatus.Recovered;
                        _p.AddEvent(e.UnreadableBytes > 0
                            ? Loc.F("Ev.RescuedExcept", Fmt.Bytes(e.UnreadableBytes), e.Source)
                            : Loc.F("Ev.RecoveredFull", e.Source));
                    }
                    else _p.AddEvent(Loc.F("Ev.NotRescued", e.Note, e.Source));
                }
                catch (OperationCanceledException)
                {
                    TryDelete(e.Target + ".dropcopy-part");
                    throw;
                }
                catch (Exception ex)
                {
                    TryDelete(e.Target + ".dropcopy-part");
                    e.Note = Loc.F("Ev.RescueFailed", ex.Message);
                    _p.AddEvent(Loc.F("Ev.NotRescued", ex.Message, e.Source));
                }
                before += e.Size;
                _p.DoneBytes = before;
                _p.DoneFiles++;
            }
            _p.BadFiles = _report.Files.Count(f => f.Status == FileStatus.Failed || f.Status == FileStatus.Rescued);
        }

        private void RepairPhase()
        {
            string exe = Ffmpeg.Find();
            var media = _report.Files.Where(f => f.Status == FileStatus.Rescued && MediaRepair.IsMedia(f.Target)).ToList();
            if (media.Count == 0) return;
            if (exe == null) { _p.AddEvent(Loc.T("Ev.FfmpegMissing")); return; }

            Begin(Phase.Repair, Loc.T("Job.Repairing"), media.Sum(f => f.Size), media.Count);
            var repair = new MediaRepair(exe);
            foreach (var e in media)
            {
                WaitIfPaused();
                if (repair.Repair(e, _p, _ct)) _p.AddEvent(Loc.F("Ev.Repaired", e.RepairedCopy));
                else _p.AddEvent(Loc.F("Ev.ErrorAt", e.Note, e.Target));
                _p.DoneBytes += e.Size; _p.DoneFiles++;
            }
        }

        // ---------------------------------------------------------------- verify

        private void VerifyPhase()
        {
            var check = _report.Files.Where(f => f.Status == FileStatus.Copied || f.Status == FileStatus.Recovered ||
                                                 (f.Status == FileStatus.AlreadyThere && _o.Mode == CopyMode.Move)).ToList();
            if (check.Count == 0) return;
            Begin(Phase.Verify, Loc.T("Job.Verifying"), check.Sum(f => f.Size) * 2, check.Count);
            long before = 0;
            foreach (var e in check)
            {
                WaitIfPaused();
                _p.CurrentFile = e.Target;
                try
                {
                    long baseBytes = before;
                    long srcRead = 0, dstRead = 0;
                    var t1 = Task.Run(() => Hash(e.Source, n => { Interlocked.Add(ref srcRead, n); _p.DoneBytes = baseBytes + Interlocked.Read(ref srcRead) + Interlocked.Read(ref dstRead); }));
                    var t2 = Task.Run(() => Hash(e.Target, n => { Interlocked.Add(ref dstRead, n); _p.DoneBytes = baseBytes + Interlocked.Read(ref srcRead) + Interlocked.Read(ref dstRead); }));
                    Task.WaitAll(t1, t2);
                    if (!t1.Result.SequenceEqual(t2.Result))
                    {
                        e.Status = FileStatus.VerifyFailed;
                        e.ErrorText = Loc.T("Ev.DiffContent");
                        _p.AddEvent(Loc.F("Ev.CopyDiffers", e.Target));
                    }
                }
                catch (AggregateException ae) when (ae.InnerException is OperationCanceledException) { throw ae.InnerException; }
                catch (Exception ex)
                {
                    e.Status = FileStatus.VerifyFailed;
                    e.ErrorText = Loc.F("Ev.CannotVerify", ex is AggregateException a ? a.InnerException.Message : ex.Message);
                    _p.AddEvent(Loc.F("Ev.NotVerified", e.ErrorText, e.Target));
                }
                before += e.Size * 2;
                _p.DoneBytes = before;
                _p.DoneFiles++;
            }
        }

        private byte[] Hash(string path, Action<int> onRead)
        {
            using (var sha = new SHA256Cng())
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20, FileOptions.SequentialScan))
            {
                var buf = new byte[1 << 20];
                int n;
                while ((n = fs.Read(buf, 0, buf.Length)) > 0)
                {
                    WaitIfPaused();
                    sha.TransformBlock(buf, 0, n, null, 0);
                    onRead(n);
                }
                sha.TransformFinalBlock(buf, 0, 0);
                return sha.Hash;
            }
        }

        // ---------------------------------------------------------------- move: delete the source

        private void DeleteSourcePhase(List<CopyUnit> units)
        {
            var safe = _report.Files.Where(f => f.Status == FileStatus.Copied || f.Status == FileStatus.AlreadyThere).ToList();
            Begin(Phase.DeleteSource, Loc.T("Job.Deleting"), safe.Sum(f => f.Size), safe.Count);

            foreach (var e in safe)
            {
                WaitIfPaused();
                _p.CurrentFile = e.Source;
                // the last check right before deleting: the copy is still there and still the same
                if (!TargetMatches(e))
                {
                    e.Note = Loc.T("Ev.CopyChanged");
                    _p.AddEvent(Loc.F("Ev.ErrorAt", e.Note, e.Source));
                }
                else
                {
                    try
                    {
                        var fi = new FileInfo(e.Source);
                        if (fi.Exists && fi.Length == e.Size && Scanner.SameTime(fi.LastWriteTimeUtc, e.ModifiedUtc))
                        {
                            if ((fi.Attributes & FileAttributes.ReadOnly) != 0) fi.Attributes &= ~FileAttributes.ReadOnly;
                            fi.Delete();
                            e.SourceDeleted = true;
                        }
                        else e.Note = Loc.T("Ev.SourceChanged");
                    }
                    catch (Exception ex)
                    {
                        e.Note = Loc.F("Ev.DeleteFailed", ex.Message);
                        _p.AddEvent(Loc.F("Ev.ErrorAt", e.Note, e.Source));
                    }
                }
                _p.DoneBytes += e.Size; _p.DoneFiles++;
            }

            if (!_o.RemoveEmptySourceDirs) return;
            foreach (var unit in units.Where(u => u.FileNames == null))
            {
                RemoveEmptyDirs(unit.SourceDir);
            }
        }

        private void RemoveEmptyDirs(string root)
        {
            List<string> dirs;
            try { dirs = Directory.GetDirectories(root, "*", SearchOption.AllDirectories).ToList(); }
            catch { dirs = new List<string>(); }
            dirs.Add(root);
            bool isDriveRoot = string.Equals(Path.GetPathRoot(root)?.TrimEnd('\\'), root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

            foreach (var d in dirs.OrderByDescending(x => x.Length))
            {
                if (isDriveRoot && d == root) continue;
                try
                {
                    var di = new DirectoryInfo(d);
                    if (!di.Exists) continue;
                    if ((di.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    if (di.EnumerateFileSystemInfos().Any())
                    {
                        if (d == root) _report.KeptSourceDirs.Add(d);
                        continue;
                    }
                    if ((di.Attributes & FileAttributes.ReadOnly) != 0) di.Attributes &= ~FileAttributes.ReadOnly;
                    di.Delete();
                    _report.RemovedSourceDirs.Add(d);
                }
                catch { if (d == root) _report.KeptSourceDirs.Add(d); }
            }
        }

        private static void TryDelete(string p) { try { if (File.Exists(p)) File.Delete(p); } catch { } }
    }
}
