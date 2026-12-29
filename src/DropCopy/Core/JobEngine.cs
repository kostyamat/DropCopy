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

        // A damaged disk is read as little as possible: one thread, no second reading for the hash,
        // never written to (a move does not delete from it). A silent one is not read any more at all.
        private readonly HashSet<string> _damaged = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _dead = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly List<System.Diagnostics.Process> _heldRobocopy = new List<System.Diagnostics.Process>();
        private bool _oneThread;

        /// <summary>A stuck read lets go after 84–436 s on the disks we met: wait that long before calling the disk gone.</summary>
        private int DiskWaitSeconds => Math.Max(480, _o.StallSeconds * 2);
        private int Stall => Math.Max(5, _o.StallSeconds);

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
                if (_o.Mode == CopyMode.Convert) { ConvertOnly(items, destination); return Finish(); }

                List<CopyUnit> units;
                if (retryOnly != null)
                {
                    units = PlanRetry(retryOnly);
                    _report.Files.AddRange(units.SelectMany(u => u.Files));
                    foreach (var u in units) u.Scanned.Set();
                    if (!CheckFreeSpace(destination)) return Finish();
                    Begin(Phase.Copy, _o.Mode == CopyMode.Move ? Loc.T("Job.MovingCopying") : Loc.T("Job.Copying"), units.Sum(u => u.BytesToCopy), units.Sum(u => u.Files.Count));
                }
                else
                {
                    units = StartCounting(items, destination);
                    if (units == null) return Finish();
                }

                if (_o.ConvertRaw) StartConverter();
                CopyPhase(units);
                _scanStop?.Cancel();
                if (_o.BadMode == BadFileMode.Rescue) RescuePhase();
                if (_o.BadMode == BadFileMode.Rescue && _o.RepairMedia) RepairPhase();
                if (_conv != null) ConvertPhase();
                if (_o.VerifyHash) VerifyPhase();
                if (_o.Mode == CopyMode.Move) DeleteSourcePhase(units);
            }
            catch (OperationCanceledException)
            {
                // stopped by the user, or by the count finding there is no room at the destination
                if (_ct.IsCancellationRequested || _report.FatalError == null)
                {
                    _report.Cancelled = true;
                    _p.AddEvent(Loc.T("Ev.Cancelled"));
                }
            }
            catch (Exception ex)
            {
                _report.FatalError = ex.Message;
                _p.AddEvent(Loc.F("Ev.Error", ex.Message));
            }
            finally
            {
                _scanStop?.Cancel();
                _feedStop?.Cancel();
                _conv?.Dispose();
                _p.Counting = false;
                Native.SetThreadExecutionState(Native.ES_CONTINUOUS);
            }
            return Finish();
        }

        private JobReport Finish()
        {
            _report.Finished = DateTime.Now;
            _report.DeadDrives.AddRange(_dead);
            _report.HeldReads = Guard.Held + _heldRobocopy.Count(p => { try { return !p.HasExited; } catch { return false; } });
            if (_report.HeldReads > 0) _p.AddEvent(Loc.F("Ev.Held", _report.HeldReads));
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

        private CancellationTokenSource _scanStop;    // ends the background count
        private CancellationTokenSource _copyStop;    // stops robocopy when the count finds no room

        /// <summary>
        /// Plans the robocopy runs without walking any folder, so the copy starts at once, and lists the files
        /// on a background thread while robocopy is already copying. The totals grow while it counts; the window
        /// shows what it measured before the start until the count is done.
        /// </summary>
        private List<CopyUnit> StartCounting(IList<SourceItem> items, string destination)
        {
            Begin(Phase.Copy, _o.Mode == CopyMode.Move ? Loc.T("Job.MovingCopying") : Loc.T("Job.Copying"), 0, 0);
            _p.AlreadyThere = 0;
            _p.EstimateBytes = items.Sum(i => i.Bytes);
            _p.EstimateFiles = items.Sum(i => i.Files);
            var units = new Scanner(_o).PlanUnits(items, destination);

            long free;
            try
            {
                Directory.CreateDirectory(destination);
                free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(destination))).AvailableFreeSpace;
            }
            catch (Exception ex)
            {
                _report.FatalError = Loc.F("Ev.DestUnavailable", ex.Message);
                _p.AddEvent(_report.FatalError);
                return null;
            }
            // nothing of it at the destination yet and it surely does not fit: say so before copying anything
            bool nothingThere = units.All(u => u.FileNames == null ? !Directory.Exists(u.TargetDir)
                                                                   : u.FileNames.All(n => !File.Exists(Path.Combine(u.TargetDir, n))));
            if (nothingThere && _p.EstimateBytes > free)
            {
                _report.FatalError = Loc.F("Ev.NoSpace", Fmt.Bytes(_p.EstimateBytes), Fmt.Bytes(free));
                _p.AddEvent(_report.FatalError);
                return null;
            }

            _p.Counting = true;
            _scanStop = CancellationTokenSource.CreateLinkedTokenSource(_ct);
            _copyStop = CancellationTokenSource.CreateLinkedTokenSource(_ct);
            var tok = _scanStop.Token;
            new Thread(() =>
            {
                bool complete = false;
                try
                {
                    var scanner = new Scanner(_o);
                    foreach (var u in units) scanner.Fill(u, _report, _p, tok);
                    complete = true;
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { _p.AddEvent(Loc.F("Ev.Error", ex.Message)); }
                finally
                {
                    foreach (var u in units) u.Scanned.Set();   // whatever happened, nobody waits for it any more
                    _p.Counting = false;
                }
                if (!complete) return;

                lock (_report.SkippedFolders) foreach (var s in _report.SkippedFolders) _p.AddEvent(Loc.F("Ev.FolderUnreadable", s));
                _p.AddEvent(Loc.F("Ev.ToCopy", Fmt.Files(_p.TotalFiles - _p.AlreadyThere), Fmt.Bytes(_p.TotalBytes)) +
                            (_p.AlreadyThere > 0 ? Loc.F("Ev.ToCopyThere", Fmt.Files(_p.AlreadyThere)) : ""));
                // the full count: does the rest fit?
                try
                {
                    long left = _p.TotalBytes - _p.DoneBytes;
                    long freeNow = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(destination))).AvailableFreeSpace;
                    if (left > freeNow + (64L << 20))
                    {
                        _report.FatalError = Loc.F("Ev.NoSpace", Fmt.Bytes(left), Fmt.Bytes(freeNow));
                        _p.AddEvent(_report.FatalError);
                        _copyStop.Cancel();
                    }
                }
                catch { }
            }) { IsBackground = true, Name = "count" }.Start();
            return units;
        }

        /// <summary>Waits until the file list of a run is complete. A count stuck on a silent disk is not waited for.</summary>
        private void WaitCounted(CopyUnit unit, string drive)
        {
            var lastMove = DateTime.UtcNow;
            long last = -1;
            while (!unit.Scanned.Wait(250))
            {
                if (_ct.IsCancellationRequested || _dead.Contains(drive)) return;
                long now = _p.TotalFiles;
                if (now != last) { last = now; lastMove = DateTime.UtcNow; }
                int silent = (int)(DateTime.UtcNow - lastMove).TotalSeconds;
                _p.Detail = Loc.T("Job.Counting"); _p.DetailIsWarning = false;
                if (silent >= Stall)
                {
                    _p.AddEvent(Loc.F("Ev.ScanStalled", unit.SourceDir));
                    MarkDead(drive);
                    return;
                }
            }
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
            _units = units;   // the RAW feed watches their copies
            var stop = _copyStop?.Token ?? _ct;
            int retries = _o.BadMode == BadFileMode.Retry ? Math.Max(0, _o.Retries) : 0;
            long bytesBefore = 0;
            int filesBefore = 0;
            foreach (var unit in units)
            {
                WaitIfPaused();
                if (stop.IsCancellationRequested) throw new OperationCanceledException();
                if (unit.Scanned.IsSet && unit.Files.All(f => f.Status == FileStatus.AlreadyThere))
                {
                    filesBefore += unit.Files.Count; _p.DoneFiles = filesBefore;
                    continue;
                }
                string drive = DriveOf(unit.SourceDir);

                var started = DateTime.UtcNow;
                var errors = new Dictionary<string, KeyValuePair<int, string>>(StringComparer.OrdinalIgnoreCase);
                var stuck = new List<string>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);   // files robocopy took up
                bool dead = _dead.Contains(drive), cancelled = false;
                int silentWithoutFile = 0;

                // the same unit again after every stall: robocopy skips what is already there, and never
                // touches a file the disk hung on again (it costs the disk more each time)
                while (!dead)
                {
                    var runner = new RobocopyRunner();
                    var r = runner.Run(unit, _o, retries, _oneThread, stuck, _p, bytesBefore, stop, _isPaused);
                    seen.UnionWith(runner.Seen);
                    _report.CommandLine = "robocopy " + runner.LastArguments.Replace(unit.LogPath, "…");
                    _report.RobocopyLogs.Add(unit.LogPath);
                    foreach (var kv in runner.Errors) errors[kv.Key] = kv.Value;
                    if (runner.Errors.Values.Any(v => ErrorCodes.IsMediaDamage(v.Key))) MarkDamaged(drive);
                    if (r.ExitCode >= 16 && !r.Stalled && !stop.IsCancellationRequested) _p.AddEvent(Loc.F("Ev.RobocopyExit", r.ExitCode, unit.SourceDir));

                    if (r.Held != null && !WaitForDisk(r.Held, drive)) { dead = !stop.IsCancellationRequested; cancelled = stop.IsCancellationRequested; break; }
                    if (stop.IsCancellationRequested) { cancelled = true; break; }
                    if (!r.Stalled) break;

                    MarkDamaged(drive);
                    if (r.StuckFile != null)
                    {
                        stuck.Add(r.StuckFile);
                        silentWithoutFile = 0;
                        _p.AddEvent(Loc.F("Ev.Stalled", Stall, r.StuckFile));
                    }
                    else if (++silentWithoutFile >= 2) { dead = true; break; }   // silent even before naming a file
                }
                if (dead) MarkDead(drive);

                WaitCounted(unit, drive);
                FileEntry[] todo;
                lock (unit.Files) todo = unit.Files.ToArray();
                foreach (var e in todo)
                {
                    // the count looked at the destination while robocopy was copying into it: robocopy's log decides
                    if (TargetMatches(e))
                    {
                        bool countedThere = e.Status == FileStatus.AlreadyThere;
                        e.Status = seen.Contains(e.Source) || !countedThere ? FileStatus.Copied : FileStatus.AlreadyThere;
                        if (countedThere && e.Status == FileStatus.Copied)
                        {
                            // robocopy was there first: its bytes belong to the copy after all
                            unit.BytesToCopy += e.Size; lock (_p) { _p.TotalBytes += e.Size; _p.AlreadyThere--; }
                        }
                        continue;
                    }
                    RemovePartialCopy(e, started);
                    if (stuck.Contains(e.Source, StringComparer.OrdinalIgnoreCase))
                    {
                        e.Status = FileStatus.Failed; e.ErrorCode = 121; e.Note = Loc.F("Rsn.Stalled", Stall);
                    }
                    else if (errors.TryGetValue(e.Source, out var err))
                    {
                        e.Status = FileStatus.Failed; e.ErrorCode = err.Key; e.ErrorText = err.Value;
                    }
                    else if (dead)
                    {
                        e.Status = FileStatus.Failed; e.ErrorCode = 121; e.Note = Loc.T("Rsn.DiskDead");
                    }
                    else if (cancelled) { }   // never reached: stays "not processed", not "failed"
                    else
                    {
                        e.Status = FileStatus.Failed; e.ErrorText = Loc.T("Ev.RobocopyMissed");
                    }
                }

                if (_conv != null)
                    foreach (var e in todo)
                        if ((e.Status == FileStatus.Copied || e.Status == FileStatus.AlreadyThere) && Raw.RawConverter.IsRaw(e.Source))
                            _conv.Enqueue(e.Target, ConvertOutput(unit, e.RelativePath));
                bytesBefore += unit.BytesToCopy;
                filesBefore += todo.Length;
                _p.DoneBytes = bytesBefore;
                _p.DoneFiles = filesBefore;
                lock (_report.Files) _p.BadFiles = _report.Files.Count(f => f.Status == FileStatus.Failed);
                _p.Detail = ""; _p.DetailIsWarning = false;
                if (cancelled) throw new OperationCanceledException();
            }
        }

        // ---------------------------------------------------------------- RAW conversion

        private Raw.RawConverter _conv;
        private CancellationTokenSource _feedStop;
        private volatile List<CopyUnit> _units;
        private readonly Dictionary<string, FileEntry> _convEntry = new Dictionary<string, FileEntry>(StringComparer.OrdinalIgnoreCase);

        private string FormatName => _o.ConvertFormat == Raw.ConvertFormat.Tiff16 ? "TIFF" : _o.ConvertFormat == Raw.ConvertFormat.Png ? "PNG" : "JPEG";

        /// <summary>
        /// Where the photo of a copied RAW goes: a folder next to the copy, "DCIM (JPEG)" beside "DCIM", same
        /// subfolders. Never next to the RAW itself: the camera's own IMG_0001.JPG would be overwritten.
        /// </summary>
        private string ConvertOutput(CopyUnit unit, string rel)
        {
            string root = unit.FileNames == null ? unit.TargetDir.TrimEnd('\\') + " (" + FormatName + ")" : Path.Combine(unit.TargetDir, FormatName);
            lock (_report.ConvertRoots) if (!_report.ConvertRoots.Contains(root, StringComparer.OrdinalIgnoreCase)) _report.ConvertRoots.Add(root);
            return Path.Combine(root, Path.ChangeExtension(rel, Raw.ImageWriter.Extension(_o.ConvertFormat)));
        }

        private void StartConverter()
        {
            try
            {
                _conv = new Raw.RawConverter(_o.ConvertMethod, _o.ConvertFormat, _o.ConvertQuality, _o.ConvertLongSide, _ct);
                _report.ConvertEngine = _conv.Engine;
                _p.AddEvent(Loc.F("Ev.ConvertStart", _conv.Engine) + (_conv.HasExif ? "" : " " + Loc.T("Ev.ConvertNoExif")));
            }
            catch (Exception e)
            {
                _p.AddEvent(Loc.F("Ev.ConvertCannot", e.Message));
                _conv = null;
                return;
            }
            _feedStop = CancellationTokenSource.CreateLinkedTokenSource(_ct);
            var tok = _feedStop.Token;
            new Thread(() => FeedWhileCopying(tok)) { IsBackground = true, Name = "raw feed" }.Start();
        }

        /// <summary>
        /// The pipeline: a RAW robocopy has finished (the copy has the size and date of the original) is converted
        /// from the copy at once, while the rest of the card is still being copied. The card is read only once.
        /// </summary>
        private void FeedWhileCopying(CancellationToken tok)
        {
            // robocopy /MT writes its log in batches, so the copies themselves are watched: a RAW whose copy
            // has the size and the date of the original is complete (robocopy dates a file only when it is done)
            var fed = new HashSet<FileEntry>();
            while (!tok.IsCancellationRequested)
            {
                try { Task.Delay(250, tok).Wait(); } catch { return; }
                var conv = _conv; var units = _units;
                if (conv == null) return;
                _p.ConvertTotal = conv.Total; _p.ConvertDone = conv.Done; _p.ConvertFailed = conv.Failed;
                if (units == null) continue;
                foreach (var u in units)
                {
                    FileEntry[] files;
                    lock (u.Files) files = u.Files.ToArray();
                    foreach (var e in files)
                    {
                        if (fed.Contains(e) || !Raw.RawConverter.IsRaw(e.Source)) continue;
                        try
                        {
                            var ti = new FileInfo(e.Target);
                            if (!ti.Exists || ti.Length != e.Size || !Scanner.SameTime(ti.LastWriteTimeUtc, e.ModifiedUtc)) continue;
                        }
                        catch { continue; }
                        fed.Add(e);
                        conv.Enqueue(e.Target, ConvertOutput(u, e.RelativePath));
                        _p.ConvertTotal = conv.Total;
                    }
                }
            }
        }
        private static string RelativeOf(CopyUnit u, string source)
        {
            if (u.FileNames != null) return Path.GetFileName(source);
            string root = u.SourceDir.TrimEnd('\\') + "\\";
            return source.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? source.Substring(root.Length) : null;
        }

        /// <summary>After the copy: the photos still in the queue, with their own progress.</summary>
        private void ConvertPhase()
        {
            _feedStop?.Cancel();
            Begin(Phase.Convert, Loc.T("Job.Converting"), 0, _conv.Total);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            _conv.Finish(() =>
            {
                _p.TotalFiles = _conv.Total; _p.DoneFiles = _conv.Done + _conv.Failed;
                _p.ConvertTotal = _conv.Total; _p.ConvertDone = _conv.Done; _p.ConvertFailed = _conv.Failed;
                _p.CurrentFile = _conv.Current ?? "";
            });
            _ct.ThrowIfCancellationRequested();
            CollectConversions(sw.Elapsed.TotalSeconds);
        }

        private void CollectConversions(double seconds)
        {
            var bySource = new Dictionary<string, FileEntry>(StringComparer.OrdinalIgnoreCase);
            lock (_report.Files) foreach (var e in _report.Files) { bySource[e.Target] = e; bySource[e.Source] = e; }
            foreach (var res in _conv.Results)
            {
                if (!bySource.TryGetValue(res.Source, out var e)) continue;
                if (res.Error == null) e.ConvertedTo = res.Output;
                else { e.ConvertError = res.Error; _p.AddEvent(Loc.F("Ev.ConvertFailed", Path.GetFileName(res.Source), res.Error)); }
            }
            _report.Converted = _conv.Done; _report.ConvertFailed = _conv.Failed; _report.ConvertSeconds = seconds;
            _p.ConvertTotal = _conv.Total; _p.ConvertDone = _conv.Done; _p.ConvertFailed = _conv.Failed;
            _p.AddEvent(Loc.F("Ev.ConvertDone", Fmt.Files(_conv.Done), _conv.Engine));
        }

        /// <summary>Mode "Convert": no copy, every RAW of the dropped folders is developed into the destination.</summary>
        private void ConvertOnly(IList<SourceItem> items, string destination)
        {
            Begin(Phase.Scan, Loc.T("Job.Counting"), 0, 0);
            Directory.CreateDirectory(destination);
            var units = new Scanner(_o).Plan(items, destination, _report, _p, _ct);
            foreach (var u in units) u.Scanned.Set();   // Plan put the files in the report already
            StartConverter();
            if (_conv == null) { _report.FatalError = Loc.T("Conv.NoLibRaw"); return; }
            string ext = Raw.ImageWriter.Extension(_o.ConvertFormat);
            lock (_report.Files) _report.Files.RemoveAll(e => !Raw.RawConverter.IsRaw(e.Source));   // the rest is not touched at all
            foreach (var e in _report.Files)
            {
                e.Status = FileStatus.Pending;
                _conv.Enqueue(e.Source, Path.ChangeExtension(e.Target, ext));
            }
            foreach (var it in items) _report.ConvertRoots.Add(it.IsFile ? destination : Path.Combine(destination, it.TargetName));
            Begin(Phase.Convert, Loc.T("Job.Converting"), 0, _conv.Total);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            _conv.Finish(() =>
            {
                _p.TotalFiles = _conv.Total; _p.DoneFiles = _conv.Done + _conv.Failed;
                _p.ConvertTotal = _conv.Total; _p.ConvertDone = _conv.Done; _p.ConvertFailed = _conv.Failed;
                _p.CurrentFile = _conv.Current ?? "";
            });
            _ct.ThrowIfCancellationRequested();
            CollectConversions(sw.Elapsed.TotalSeconds);
            var skipped = new HashSet<string>(_conv.Results.Where(x => x.Skipped).Select(x => x.Source), StringComparer.OrdinalIgnoreCase);
            foreach (var e in _report.Files)
            {
                if (e.ConvertedTo != null) e.Status = skipped.Contains(e.Source) ? FileStatus.AlreadyThere : FileStatus.Copied;
                else if (e.ConvertError != null) { e.Status = FileStatus.Failed; e.ErrorText = e.ConvertError; }
                else if (File.Exists(Path.ChangeExtension(e.Target, ext))) { e.Status = FileStatus.AlreadyThere; e.ConvertedTo = Path.ChangeExtension(e.Target, ext); }
            }
            lock (_report.Files) _p.BadFiles = _report.Files.Count(f => f.Status == FileStatus.Failed);
        }

        private static string DriveOf(string path)
        {
            try { return Path.GetPathRoot(Path.GetFullPath(path)).TrimEnd('\\').ToUpperInvariant(); }
            catch { return path; }
        }

        private void MarkDamaged(string drive)
        {
            if (!_damaged.Add(drive)) return;
            if (_o.Threads > 1) _p.AddEvent(Loc.F("Ev.Careful", drive));
            _oneThread = true;
        }

        private void MarkDead(string drive)
        {
            if (!_dead.Add(drive)) return;
            _damaged.Add(drive);
            _p.AddEvent(Loc.F("Ev.DiskDead", drive));
        }

        /// <summary>
        /// A stopped robocopy Windows still keeps: it lets go once the disk gives its read back. Until then the
        /// disk queues every other read behind it, so the next robocopy would only hang too. Counts the seconds
        /// where they can be seen; false: the disk did not answer in time, or the job was cancelled.
        /// </summary>
        private bool WaitForDisk(System.Diagnostics.Process held, string drive)
        {
            var since = DateTime.UtcNow;
            while (!held.WaitForExit(500))
            {
                int s = (int)(DateTime.UtcNow - since).TotalSeconds;
                _p.DetailIsWarning = true;
                _p.Detail = Loc.F("Det.WaitDisk", s, Math.Max(0, DiskWaitSeconds - s));
                if (_ct.IsCancellationRequested || s >= DiskWaitSeconds)
                {
                    _heldRobocopy.Add(held);
                    return false;
                }
            }
            held.Dispose();
            _p.Detail = ""; _p.DetailIsWarning = false;
            return true;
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
                if (t.Exists && (t.LastWriteTimeUtc >= runStartedUtc.AddSeconds(-5) || t.LastWriteTimeUtc.Year <= 1980))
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

            long before = 0;
            foreach (var e in bad)
            {
                WaitIfPaused();
                string drive = DriveOf(e.Source);
                if (_dead.Contains(drive)) { e.Note = Loc.T("Rsn.DiskDead"); before += e.Size; _p.DoneFiles++; continue; }

                // every read of a damaged file happens on a worker the job can leave behind
                var reader = new RescueReader(_p, _isPaused, Math.Min(30, Stall));
                bool ok = false;
                long fileBase = before;
                var outcome = Guard.Run(tok => ok = reader.Rescue(e, Math.Max(1, _o.Retries), fileBase, tok),
                    () => Interlocked.Read(ref reader.Heartbeat), Stall + Math.Min(30, Stall) + 5, _ct, _isPaused, null, out var err);
                if (outcome == Guard.Outcome.Cancelled)
                {
                    TryDelete(e.Target + ".dropcopy-part");
                    throw new OperationCanceledException();
                }
                if (outcome == Guard.Outcome.Stalled)
                {
                    e.ErrorCode = 121; e.Note = Loc.T("Rsn.DiskDead");
                    MarkDead(drive);
                }
                else if (err != null)
                {
                    TryDelete(e.Target + ".dropcopy-part");
                    e.Note = Loc.F("Ev.RescueFailed", err.Message);
                    _p.AddEvent(Loc.F("Ev.NotRescued", err.Message, e.Source));
                }
                else if (ok)
                {
                    e.Status = e.UnreadableBytes > 0 ? FileStatus.Rescued : FileStatus.Recovered;
                    _p.AddEvent(e.UnreadableBytes > 0
                        ? Loc.F("Ev.RescuedExcept", Fmt.Bytes(e.UnreadableBytes), e.Source)
                        : Loc.F("Ev.RecoveredFull", e.Source));
                }
                else _p.AddEvent(Loc.F("Ev.NotRescued", e.Note, e.Source));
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
                string drive = DriveOf(e.Source);
                if (_damaged.Contains(drive))
                {
                    // read a damaged disk once: size and date were checked, the content is not read a second time
                    e.Note = _dead.Contains(drive) ? Loc.T("Rsn.DiskDead") : Loc.T("Rsn.HashSkipped");
                    if (_dead.Contains(drive)) e.Status = FileStatus.VerifyFailed;
                    before += e.Size * 2; _p.DoneBytes = before; _p.DoneFiles++;
                    continue;
                }

                long baseBytes = before;
                long srcRead = 0, dstRead = 0;
                byte[] h1 = null, h2 = null;
                var outcome = Guard.Run(tok =>
                    {
                        var t1 = Task.Run(() => h1 = Hash(e.Source, n => { Interlocked.Add(ref srcRead, n); _p.DoneBytes = baseBytes + Interlocked.Read(ref srcRead) + Interlocked.Read(ref dstRead); }, tok));
                        var t2 = Task.Run(() => h2 = Hash(e.Target, n => { Interlocked.Add(ref dstRead, n); _p.DoneBytes = baseBytes + Interlocked.Read(ref srcRead) + Interlocked.Read(ref dstRead); }, tok));
                        Task.WaitAll(t1, t2);
                    },
                    () => Interlocked.Read(ref srcRead) + Interlocked.Read(ref dstRead), Stall, _ct, _isPaused,
                    s => { _p.DetailIsWarning = true; _p.Detail = Loc.F("Det.StalledNoFile", s); }, out var err);
                _p.Detail = ""; _p.DetailIsWarning = false;
                if (outcome == Guard.Outcome.Cancelled) throw new OperationCanceledException();
                if (outcome == Guard.Outcome.Stalled)
                {
                    e.Status = FileStatus.VerifyFailed; e.ErrorCode = 121; e.Note = Loc.T("Rsn.DiskDead");
                    MarkDead(drive);
                }
                else if (err != null)
                {
                    e.Status = FileStatus.VerifyFailed;
                    e.ErrorText = Loc.F("Ev.CannotVerify", err is AggregateException a ? a.InnerException.Message : err.Message);
                    _p.AddEvent(Loc.F("Ev.NotVerified", e.ErrorText, e.Target));
                }
                else if (!h1.SequenceEqual(h2))
                {
                    e.Status = FileStatus.VerifyFailed;
                    e.ErrorText = Loc.T("Ev.DiffContent");
                    _p.AddEvent(Loc.F("Ev.CopyDiffers", e.Target));
                }
                before += e.Size * 2;
                _p.DoneBytes = before;
                _p.DoneFiles++;
            }
        }
        private byte[] Hash(string path, Action<int> onRead, CancellationToken tok)
        {
            using (var sha = new SHA256Cng())
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20, FileOptions.SequentialScan))
            {
                var buf = new byte[1 << 20];
                int n;
                while ((n = fs.Read(buf, 0, buf.Length)) > 0)
                {
                    WaitIfPaused();
                    tok.ThrowIfCancellationRequested();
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

            // the whole loop on a worker: deleting on a disk that stops answering must not hang the job,
            // and once it is left behind it must not go on deleting by itself
            var outcome = Guard.Run(tok =>
                {
                    foreach (var e in safe)
                    {
                        WaitIfPaused();
                        tok.ThrowIfCancellationRequested();
                        DeleteOne(e);
                        _p.DoneBytes += e.Size; _p.DoneFiles++;
                    }
                },
                () => _p.DoneFiles, Stall, _ct, _isPaused,
                s => { _p.DetailIsWarning = true; _p.Detail = Loc.F("Det.StalledNoFile", s); }, out var err);
            _p.Detail = ""; _p.DetailIsWarning = false;
            if (outcome == Guard.Outcome.Cancelled) throw new OperationCanceledException();
            if (outcome == Guard.Outcome.Stalled)
            {
                foreach (var e in safe.Where(x => !x.SourceDeleted && x.Note == null)) e.Note = Loc.T("Rsn.DiskDead");
                foreach (var d in safe.Select(x => DriveOf(x.Source)).Distinct()) MarkDead(d);
                return;
            }
            if (err != null) throw err;
            if (!_o.RemoveEmptySourceDirs) return;
            foreach (var unit in units.Where(u => u.FileNames == null && !_damaged.Contains(DriveOf(u.SourceDir))))
            {
                RemoveEmptyDirs(unit.SourceDir);
            }
        }

        private void DeleteOne(FileEntry e)
        {
            _p.CurrentFile = e.Source;
            if (_damaged.Contains(DriveOf(e.Source)))
            {
                // a damaged disk is never written to, and a delete is a write
                e.Note = Loc.T("Rsn.DamagedKept");
                return;
            }
            // the last check right before deleting: the copy is still there and still the same
            if (!TargetMatches(e))
            {
                e.Note = Loc.T("Ev.CopyChanged");
                _p.AddEvent(Loc.F("Ev.ErrorAt", e.Note, e.Source));
                return;
            }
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
