using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DropCopy.Core;

// End-to-end tests of the copy engine against real robocopy, in a scratch folder.
// Damaged sectors are imitated with byte-range locks: a read of a locked range fails just like a bad block.
// Usage: DropCopy.Tests.exe <scratch folder>
internal static class Program
{
    private static string _root;
    private static int _failed, _passed;

    private static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "bench") return Bench(args);
        _root = Path.Combine(args.Length > 0 ? args[0] : Path.GetTempPath(), "dropcopy-tests-" + DateTime.Now.ToString("HHmmss"));
        Directory.CreateDirectory(_root);
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        Console.WriteLine("Scratch: " + _root);

        Run("copy, skip bad files", CopySkip);
        Run("rescue a file with a bad range", Rescue);
        Run("retry only the failed files", RetryOnly);
        Run("move with hash check", MoveWithHash);
        Run("live progress, pause and cancel on a big file", PauseAndCancel);
        Run("FFmpeg repairs a rescued video", RepairVideo);
        Run("drive-root names and argument quoting", Naming);
        Run("interface languages", Languages);
        Run("a file the disk hangs on is skipped, the rest is copied", HangSkip);
        Run("cancel while the disk hangs returns at once", HangCancel);
        Run("rescue mode survives a file that hangs", HangRescue);
        Run("many small files: copying starts before the count ends", CopyWhileCounting);

        Console.WriteLine();
        Console.WriteLine($"=== {_passed} passed, {_failed} failed ===");
        if (_failed == 0)
        {
            // the scratch folder is ours alone and holds only test data; kept when something failed, for a look
            try { Directory.Delete(_root, true); Console.WriteLine("scratch removed"); } catch (Exception ex) { Console.WriteLine("scratch not removed: " + ex.Message); }
        }
        return _failed == 0 ? 0 : 1;
    }

    private static void Run(string name, Action test)
    {
        Console.WriteLine();
        Console.WriteLine("── " + name);
        var sw = Stopwatch.StartNew();
        try { test(); Console.WriteLine($"   OK ({sw.Elapsed.TotalSeconds:0.0} s)"); _passed++; }
        catch (Exception ex) { Console.WriteLine("   FAILED: " + ex.Message); _failed++; }
    }

    private static void Check(bool cond, string what)
    {
        if (!cond) throw new Exception(what);
        Console.WriteLine("   ✓ " + what);
    }

    // ------------------------------------------------------------------ helpers

    private static string NewDir(string name)
    {
        string d = Path.Combine(_root, name);
        Directory.CreateDirectory(d);
        return d;
    }

    private static void MakeFile(string path, long size, int seed)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        var rnd = new Random(seed);
        var buf = new byte[1 << 20];
        using (var fs = File.Create(path))
            for (long left = size; left > 0; left -= buf.Length)
            {
                rnd.NextBytes(buf);
                fs.Write(buf, 0, (int)Math.Min(buf.Length, left));
            }
        File.SetLastWriteTimeUtc(path, new DateTime(2024, 5, 17, 10, 30, 0, DateTimeKind.Utc));
    }

    private static bool SameBytes(string a, string b)
    {
        var x = File.ReadAllBytes(a); var y = File.ReadAllBytes(b);
        return x.Length == y.Length && x.SequenceEqual(y);
    }

    private static string SampleTree(string name)
    {
        string src = NewDir(name);
        MakeFile(Path.Combine(src, "a.bin"), 3 << 20, 1);
        MakeFile(Path.Combine(src, "sub ї", "фото.jpg"), 200_000, 2);
        MakeFile(Path.Combine(src, "deep", "x", "y", "z.txt"), 12_345, 3);
        MakeFile(Path.Combine(src, "locked.bin"), 100_000, 4);
        MakeFile(Path.Combine(src, "bad.bin"), 5 << 20, 5);
        Directory.CreateDirectory(Path.Combine(src, "emptyDir"));
        return src;
    }

    private static JobReport RunJob(string src, string dst, JobOptions o, ProgressState p = null, CancellationToken ct = default, Func<bool> paused = null, IList<FileEntry> retry = null)
    {
        p = p ?? new ProgressState();
        var item = new SourceItem { Path = src, TargetName = Scanner.TargetNameFor(src) };
        var report = new JobEngine(o, p, ct, paused ?? (() => false)).Run(new[] { item }, dst, retry);
        foreach (var f in report.Files)
            Console.WriteLine($"     {ReportWriter.StatusName(f.Status),-24} {f.RelativePath}  {(f.ErrorCode != 0 ? "code " + f.ErrorCode : "")} {f.Note}");
        if (report.FatalError != null) Console.WriteLine("     fatal: " + report.FatalError);
        return report;
    }

    private static FileEntry F(JobReport r, string name) => r.Files.Single(f => f.RelativePath.EndsWith(name));

    private const long BadOffset = (1 << 20) + 4096;
    private const int BadLength = 8192;

    // ------------------------------------------------------------------ tests

    private static void CopySkip()
    {
        string src = SampleTree("skip-src");
        string dst = NewDir("skip-dst");
        string target = Path.Combine(dst, "skip-src");
        // an identical copy of a.bin is already there
        Directory.CreateDirectory(target);
        File.Copy(Path.Combine(src, "a.bin"), Path.Combine(target, "a.bin"));

        using (File.Open(Path.Combine(src, "locked.bin"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        using (var bad = new FileStream(Path.Combine(src, "bad.bin"), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            bad.Lock(BadOffset, BadLength);
            var r = RunJob(src, dst, new JobOptions { BadMode = BadFileMode.Skip, Threads = 4 });
            Check(F(r, "a.bin").Status == FileStatus.AlreadyThere, "identical file already at the target is not copied again");
            Check(F(r, "фото.jpg").Status == FileStatus.Copied && SameBytes(Path.Combine(src, "sub ї", "фото.jpg"), Path.Combine(target, "sub ї", "фото.jpg")), "Cyrillic names copied byte for byte");
            Check(F(r, "z.txt").Status == FileStatus.Copied, "deep folders copied");
            Check(F(r, "locked.bin").Status == FileStatus.Failed && F(r, "locked.bin").ErrorCode == 32, "file in use: failed with code 32");
            Check(F(r, "bad.bin").Status == FileStatus.Failed && F(r, "bad.bin").ErrorCode == 33, "unreadable range: failed with code 33");
            Check(!File.Exists(Path.Combine(target, "bad.bin")), "no half-written copy of the unreadable file is left");
            Check(Directory.Exists(Path.Combine(target, "emptyDir")), "empty folders are created too");
            Check(File.GetLastWriteTimeUtc(Path.Combine(target, "deep", "x", "y", "z.txt")) == File.GetLastWriteTimeUtc(Path.Combine(src, "deep", "x", "y", "z.txt")), "file dates kept");
        }
    }

    private static JobReport _rescueReport;
    private static string _rescueSrc, _rescueDst;

    private static void Rescue()
    {
        _rescueSrc = SampleTree("rescue-src");
        _rescueDst = NewDir("rescue-dst");
        string target = Path.Combine(_rescueDst, "rescue-src");
        using (File.Open(Path.Combine(_rescueSrc, "locked.bin"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        using (var bad = new FileStream(Path.Combine(_rescueSrc, "bad.bin"), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            bad.Lock(BadOffset, BadLength);
            _rescueReport = RunJob(_rescueSrc, _rescueDst, new JobOptions { BadMode = BadFileMode.Rescue, Retries = 1, Threads = 4 });
        }
        var e = F(_rescueReport, "bad.bin");
        Check(e.Status == FileStatus.Rescued, "damaged file is rescued");
        Check(e.UnreadableBytes == BadLength && e.BadRanges.Count == 1 && e.BadRanges[0].Key == BadOffset, $"exactly the bad {BadLength} bytes at {BadOffset} are zeros (got {e.UnreadableBytes})");
        var orig = File.ReadAllBytes(Path.Combine(_rescueSrc, "bad.bin"));
        var copy = File.ReadAllBytes(Path.Combine(target, "bad.bin"));
        bool restSame = orig.Length == copy.Length;
        for (long i = 0; i < orig.Length && restSame; i++)
        {
            bool inBad = i >= BadOffset && i < BadOffset + BadLength;
            if (inBad ? copy[i] != 0 : copy[i] != orig[i]) restSame = false;
        }
        Check(restSame, "everything outside the bad range is identical");
        Check(File.GetLastWriteTimeUtc(Path.Combine(target, "bad.bin")) == File.GetLastWriteTimeUtc(Path.Combine(_rescueSrc, "bad.bin")), "rescued copy keeps the original date");
        Check(F(_rescueReport, "locked.bin").Status == FileStatus.Failed, "a file in use is not 'rescued' as zeros");
        Check(!Directory.GetFiles(target, "*.dropcopy-part", SearchOption.AllDirectories).Any(), "no temporary files left");
    }

    private static void RetryOnly()
    {
        var failed = _rescueReport.Files.Where(f => f.Status == FileStatus.Failed).ToList();
        Check(failed.Count == 1, "one file left to retry (the one in use)");
        var p = new ProgressState();
        var r = new JobEngine(new JobOptions { BadMode = BadFileMode.Skip }, p, default, () => false)
            .Run(_rescueReport.Sources, _rescueDst, failed);
        Check(r.Files.Count == 1 && r.Files[0].Status == FileStatus.Copied, "after the file is released, the retry copies it");
        Check(SameBytes(Path.Combine(_rescueSrc, "locked.bin"), Path.Combine(_rescueDst, "rescue-src", "locked.bin")), "retried copy is identical");
    }

    private static void MoveWithHash()
    {
        string src = SampleTree("move-src");
        string dst = NewDir("move-dst");
        string target = Path.Combine(dst, "move-src");
        var originals = Directory.GetFiles(src, "*", SearchOption.AllDirectories).ToDictionary(f => f.Substring(src.Length), File.ReadAllBytes);
        JobReport r;
        using (var bad = new FileStream(Path.Combine(src, "bad.bin"), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            bad.Lock(BadOffset, BadLength);
            r = RunJob(src, dst, new JobOptions { Mode = CopyMode.Move, BadMode = BadFileMode.Rescue, VerifyHash = true, Retries = 0 });
        }
        Check(F(r, "bad.bin").Status == FileStatus.Rescued && File.Exists(Path.Combine(src, "bad.bin")), "rescued file stays on the source");
        Check(!File.Exists(Path.Combine(src, "a.bin")) && !File.Exists(Path.Combine(src, "sub ї", "фото.jpg")), "verified files are gone from the source");
        Check(!Directory.Exists(Path.Combine(src, "deep")) && !Directory.Exists(Path.Combine(src, "emptyDir")), "folders that became empty are removed");
        Check(Directory.Exists(src), "source folder stays because the rescued file is still in it");
        foreach (var kv in originals.Where(k => !k.Key.EndsWith("bad.bin")))
            Check(File.ReadAllBytes(target + kv.Key).SequenceEqual(kv.Value), "moved intact: " + kv.Key.TrimStart('\\'));
    }

    private static void PauseAndCancel()
    {
        string src = NewDir("big-src");
        MakeFile(Path.Combine(src, "big.bin"), 1500L << 20, 9);
        string dst = NewDir("big-dst");
        var p = new ProgressState();
        var cts = new CancellationTokenSource();
        bool paused = false;
        var samples = new List<long>();
        var task = Task.Run(() => RunJob(src, dst, new JobOptions { Threads = 1 }, p, cts.Token, () => paused));

        while (p.Phase != Phase.Copy || p.DoneBytes == 0) Thread.Sleep(20);
        Thread.Sleep(200);
        long mid = p.DoneBytes;
        Check(mid > 0 && mid < p.TotalBytes, $"progress moves inside one file: {Fmt.Bytes(mid)} of {Fmt.Bytes(p.TotalBytes)}");

        paused = true;
        Thread.Sleep(600);
        long a = p.DoneBytes;
        Thread.Sleep(1000);
        long b = p.DoneBytes;
        Check(a == b, $"pause freezes robocopy ({Fmt.Bytes(a)} → {Fmt.Bytes(b)})");
        paused = false;
        Thread.Sleep(300);
        cts.Cancel();
        var r = task.Result;
        Check(r.Cancelled, "cancel stops the job and returns a report");
        Check(F(r, "big.bin").Status != FileStatus.Copied, "the unfinished file is not reported as copied");
    }

    private static void RepairVideo()
    {
        string ff = Ffmpeg.Find();
        if (ff == null) throw new Exception("ffmpeg.exe not found next to the tests");
        string src = NewDir("video-src");
        string video = Path.Combine(src, "clip.mp4");
        var mk = Process.Start(new ProcessStartInfo(ff, $"-hide_banner -v error -y -f lavfi -i testsrc2=size=640x360:rate=25 -f lavfi -i sine=frequency=440 -t 20 -c:v libx264 -g 25 -pix_fmt yuv420p -c:a aac -movflags +faststart \"{video}\"") { UseShellExecute = false, CreateNoWindow = true });
        mk.WaitForExit();
        Check(mk.ExitCode == 0 && File.Exists(video), "test clip made");
        long size = new FileInfo(video).Length;
        long badAt = size / 2 / 4096 * 4096;

        string dst = NewDir("video-dst");
        JobReport r;
        using (var bad = new FileStream(video, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            bad.Lock(badAt, 64 * 1024);
            r = RunJob(src, dst, new JobOptions { BadMode = BadFileMode.Rescue, Retries = 0, RepairMedia = true });
        }
        var e = F(r, "clip.mp4");
        Check(e.Status == FileStatus.Rescued, "clip rescued with zeros");
        Check(e.RepairedCopy != null && File.Exists(e.RepairedCopy), "FFmpeg wrote clip.repaired.mp4");
        var check = Process.Start(new ProcessStartInfo(ff, $"-v error -i \"{e.RepairedCopy}\" -f null -") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true });
        string errs = check.StandardError.ReadToEnd();
        check.WaitForExit();
        Check(check.ExitCode == 0, "repaired clip decodes to the end" + (errs.Length > 0 ? $" (warnings: {errs.Split('\n').Length})" : ""));
    }

    private static void Languages()
    {
        var names = Loc.Names();
        Console.WriteLine("     " + string.Join(", ", names.Select(n => n.Key + "=" + n.Value)));
        foreach (var code in new[] { "en", "uk", "es", "ru", "de" })
            Check(names.Any(n => n.Key == code), "language available: " + code);

        Loc.Load("uk");
        Check(Fmt.Files(1) == "1 файл" && Fmt.Files(3) == "3 файли" && Fmt.Files(11) == "11 файлів" && Fmt.Files(21) == "21 файл",
            $"Ukrainian plurals: {Fmt.Files(1)}, {Fmt.Files(3)}, {Fmt.Files(11)}, {Fmt.Files(21)}");
        Check(Fmt.Bytes(1536L << 20).EndsWith("ГБ") && Fmt.Bytes(1536L << 20).Contains(","), "Ukrainian size: " + Fmt.Bytes(1536L << 20));
        Loc.Load("ru");
        Check(Fmt.Files(2) == "2 файла" && Fmt.Files(5) == "5 файлов", $"Russian plurals: {Fmt.Files(2)}, {Fmt.Files(5)}");
        Loc.Load("es");
        Check(Fmt.Files(1) == "1 archivo" && Fmt.Files(2) == "2 archivos" && Fmt.Bytes(1536L << 20) == "1,50 GB", $"Spanish: {Fmt.Files(2)}, {Fmt.Bytes(1536L << 20)}");
        Check(ErrorCodes.Describe(23) == "bloque dañado (error CRC)", "Spanish error text: " + ErrorCodes.Describe(23));
        Loc.Load("de");
        Check(ReportWriter.StatusName(FileStatus.Rescued) == "teilweise gerettet", "German status: " + ReportWriter.StatusName(FileStatus.Rescued));
        Loc.Load("en");
        Check(Fmt.Files(1) == "1 file" && Fmt.Files(1234) == "1,234 files" && Fmt.Bytes(1536L << 20) == "1.50 GB", $"English: {Fmt.Files(1234)}, {Fmt.Bytes(1536L << 20)}");
        Check(Loc.F("Dur.MS", 3, 7) == "3 min 07 s", "durations keep their format: " + Loc.F("Dur.MS", 3, 7));
        Loc.Load("xx");
        Check(Loc.Language == "en", "unknown language falls back to English");
    }

    // ------------------------------------------------------------------ a disk that stops answering
    // A real dying disk holds a read for minutes in the driver. Here an exclusive (batch) oplock does the same to
    // anyone who opens the file: Windows makes the open wait for an answer this test never gives.

    private static string HangTree(string name, out Oplock hold)
    {
        string src = NewDir(name);
        MakeFile(Path.Combine(src, "a1.bin"), 2 << 20, 11);
        MakeFile(Path.Combine(src, "b2.bin"), 2 << 20, 12);
        MakeFile(Path.Combine(src, "c3-hangs.bin"), 3 << 20, 13);
        MakeFile(Path.Combine(src, "d4.bin"), 2 << 20, 14);
        MakeFile(Path.Combine(src, "sub", "e5.txt"), 50_000, 15);
        hold = Oplock.Take(Path.Combine(src, "c3-hangs.bin"));
        return src;
    }

    private static void HangSkip()
    {
        string src = HangTree("hang-src", out var hold);
        try
        {
            string dst = NewDir("hang-dst");
            var p = new ProgressState();
            var sw = Stopwatch.StartNew();
            var r = RunJob(src, dst, new JobOptions { Threads = 8, StallSeconds = 5 }, p);
            Console.WriteLine($"     took {sw.Elapsed.TotalSeconds:0} s");
            var hung = F(r, "c3-hangs.bin");
            Check(hung.Status == FileStatus.Failed && hung.ErrorCode == 121, "the hanging file is reported as skipped (code 121)");
            Check(r.Files.Where(f => f != hung).All(f => f.Status == FileStatus.Copied), "every other file is copied");
            Check(r.Files.Where(f => f != hung).All(f => SameBytes(f.Source, f.Target)), "the copies are identical");
            Check(!File.Exists(hung.Target), "no half copy of the hanging file");
            lock (p.Events) Check(p.Events.Any(e => e.EndsWith(Loc.F("Ev.Careful", "C:"))), "after the first silence: one file at a time");
            Check(sw.Elapsed.TotalSeconds < 60, "the job ends in time instead of hanging");
            Check(!r.Cancelled && r.FatalError == null, "no fatal error");
        }
        finally { hold.Dispose(); }
    }

    private static void HangCancel()
    {
        string src = HangTree("hangc-src", out var hold);
        try
        {
            string dst = NewDir("hangc-dst");
            var p = new ProgressState();
            var cts = new CancellationTokenSource();
            JobReport r = null;
            var job = Task.Run(() => r = new JobEngine(new JobOptions { Threads = 1, StallSeconds = 600 }, p, cts.Token, () => false)
                .Run(new[] { new SourceItem { Path = src, TargetName = "hangc-src" } }, dst));
            var until = DateTime.UtcNow.AddSeconds(30);
            while (!(p.Detail ?? "").Contains("7") && DateTime.UtcNow < until) Thread.Sleep(200);   // "…for 7 s"
            Console.WriteLine("     shown while it hangs: " + p.Detail);
            Check(p.DetailIsWarning && p.CurrentFile.EndsWith("c3-hangs.bin") && p.Detail == Loc.F("Det.Stalled", 7, 593), "the window shows which file the disk hangs on, for how long, and when it gives up");
            var sw = Stopwatch.StartNew();
            cts.Cancel();
            Check(job.Wait(8000), $"cancel returns at once ({sw.Elapsed.TotalSeconds:0.0} s)");
            Check(r.Cancelled, "the report says cancelled");
            Check(F(r, "d4.bin").Status == FileStatus.Pending, "files not reached stay \"not processed\", not \"failed\"");
            Check(F(r, "a1.bin").Status == FileStatus.Copied, "what was copied before is kept");
        }
        finally { hold.Dispose(); }
    }

    private static void HangRescue()
    {
        string src = HangTree("hangr-src", out var hold);
        try
        {
            string dst = NewDir("hangr-dst");
            var sw = Stopwatch.StartNew();
            var r = RunJob(src, dst, new JobOptions { Threads = 1, StallSeconds = 5, BadMode = BadFileMode.Rescue }, new ProgressState());
            Console.WriteLine($"     took {sw.Elapsed.TotalSeconds:0} s");
            Check(sw.Elapsed.TotalSeconds < 90, "the job ends in time");
            Check(F(r, "d4.bin").Status == FileStatus.Copied && F(r, "e5.txt").Status == FileStatus.Copied, "files after the hanging one are copied");
            Check(F(r, "c3-hangs.bin").Status != FileStatus.Copied, "the hanging file is not passed off as copied");
        }
        finally { hold.Dispose(); }
    }

    private static void CopyWhileCounting()
    {
        string src = NewDir("many-src"), dst = NewDir("many-dst");
        string target = Path.Combine(dst, "many-src");
        const int dirs = 400, perDir = 100;
        var body = new byte[200];
        var stamp = new DateTime(2024, 5, 17, 10, 30, 0, DateTimeKind.Utc);
        for (int d = 0; d < dirs; d++)
        {
            string dir = Path.Combine(src, "d" + d.ToString("000"));
            Directory.CreateDirectory(dir);
            for (int i = 0; i < perDir; i++)
            {
                string fp = Path.Combine(dir, "f" + i + ".txt");
                body[0] = (byte)d; body[1] = (byte)i;
                File.WriteAllBytes(fp, body);
                File.SetLastWriteTimeUtc(fp, stamp);
            }
        }
        // part of it is already at the destination
        for (int d = 0; d < 5; d++)
        {
            Directory.CreateDirectory(Path.Combine(target, "d" + d.ToString("000")));
            for (int i = 0; i < perDir; i++)
                File.Copy(Path.Combine(src, "d" + d.ToString("000"), "f" + i + ".txt"), Path.Combine(target, "d" + d.ToString("000"), "f" + i + ".txt"));
        }

        var p = new ProgressState();
        bool overlap = false, done = false;
        var watch = new Thread(() =>
        {
            while (!Volatile.Read(ref done))
            {
                if (p.Counting && p.Phase == Phase.Copy && Directory.Exists(target) &&
                    Directory.EnumerateDirectories(target).Count() > 5) { overlap = true; return; }
                Thread.Sleep(5);
            }
        }) { IsBackground = true };
        watch.Start();
        var sw = Stopwatch.StartNew();
        var item = new SourceItem { Path = src, TargetName = "many-src", Files = dirs * perDir, Bytes = dirs * perDir * 200L };
        var r = new JobEngine(new JobOptions { BadMode = BadFileMode.Skip, Threads = 8 }, p, default, () => false).Run(new[] { item }, dst);
        Volatile.Write(ref done, true);
        Console.WriteLine($"     {r.Files.Count} files in {sw.Elapsed.TotalSeconds:0.0} s, fatal: {r.FatalError ?? "none"}");
        Check(overlap, "robocopy was already copying while the files were still being counted");
        Check(r.Files.Count == dirs * perDir, $"every file is in the report ({r.Files.Count})");
        Check(r.Files.Count(f => f.Status == FileStatus.AlreadyThere) == 5 * perDir, $"the files that were there already are reported as such ({r.Files.Count(f => f.Status == FileStatus.AlreadyThere)})");
        Check(r.Files.Count(f => f.Status == FileStatus.Copied) == (dirs - 5) * perDir, $"the rest is copied ({r.Files.Count(f => f.Status == FileStatus.Copied)})");
        Check(p.TotalFiles == dirs * perDir && p.TotalBytes == (dirs - 5) * perDir * 200L, $"totals are exact once counted ({p.TotalFiles} files, {p.TotalBytes} bytes)");
        Check(Directory.EnumerateFiles(target, "*", SearchOption.AllDirectories).Count() == dirs * perDir, "all files are at the destination");
    }

    /// <summary>
    /// bench make DIR N        : N files of 1-64 KB, 100 per folder
    /// bench copy SRC DST      : the DropCopy engine with default settings, prints seconds
    /// </summary>
    private static int Bench(string[] a)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        if (a[1] == "make")
        {
            int n = int.Parse(a[3]); var rnd = new Random(7); var buf = new byte[64 << 10]; long total = 0;
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < n; i++)
            {
                string dir = Path.Combine(a[2], "d" + (i / 100).ToString("0000"));
                if (i % 100 == 0) Directory.CreateDirectory(dir);
                int size = rnd.Next(1 << 10, 64 << 10); rnd.NextBytes(buf); total += size;
                using (var fs = File.Create(Path.Combine(dir, "f" + i + ".bin"))) fs.Write(buf, 0, size);
                if (i % 10000 == 9999) Console.WriteLine($"  made {i + 1:N0} files, {total / 1048576.0:0} MB, {sw.Elapsed.TotalSeconds:0} s");
            }
            Console.WriteLine($"DONE: {n:N0} files, {total / 1048576.0:0} MB");
            return 0;
        }
        var p = new ProgressState();
        var item = new SourceItem { Path = a[2], TargetName = Path.GetFileName(a[2].TrimEnd('\\')) };
        var timer = Stopwatch.StartNew();
        double firstByte = -1;
        var t = new Thread(() =>
        {
            while (true)
            {
                if (firstByte < 0 && p.DoneBytes > 0) firstByte = timer.Elapsed.TotalSeconds;
                if (p.Phase == Phase.Done) return;
                Thread.Sleep(20);
                if (timer.ElapsedMilliseconds % 5000 < 20) Console.WriteLine($"  {timer.Elapsed.TotalSeconds:0} s: {p.DoneBytes / 1048576.0:0} MB, counted {p.TotalFiles:N0}{(p.Counting ? "…" : "")}");
            }
        }) { IsBackground = true };
        t.Start();
        var r = new JobEngine(new JobOptions(), p, default, () => false).Run(new[] { item }, a[3]);
        Console.WriteLine($"DONE: {timer.Elapsed.TotalSeconds:0.0} s, first byte after {firstByte:0.0} s, copied {r.Files.Count(f => f.Status == FileStatus.Copied):N0}, problems {r.Files.Count(f => f.Status == FileStatus.Failed):N0}, fatal {r.FatalError ?? "none"}");
        return 0;
    }

    private static void Naming()
    {
        Check(RobocopyRunner.Quote(@"C:\") == "\"C:\\\\\"", "trailing backslash is doubled before the quote");
        string t = Scanner.TargetNameFor(@"C:\");
        Check(t.Contains("C"), "drive root gets a folder name: " + t);
        Check(Scanner.TargetNameFor(@"C:\Users\") == "Users", "folder name without trailing slash");
        var u = new CopyUnit { SourceDir = @"E:\DCIM", TargetDir = @"D:\Фото\DCIM" };
        string args = RobocopyRunner.BuildArguments(u, new JobOptions { ExcludeFiles = "*.tmp \"Thumbs.db\"" }, 0, @"C:\t\log.txt");
        Console.WriteLine("     " + args);
        Check(args.Contains("/XF \"*.tmp\" \"Thumbs.db\"") && args.Contains("/XD") && args.Contains("/MT:8") && args.Contains("/R:0"), "options become robocopy switches");
    }
}

/// <summary>An exclusive oplock on a file: other opens of it wait until this is disposed.</summary>
internal sealed class Oplock : IDisposable
{
    [System.Runtime.InteropServices.DllImport("kernel32", SetLastError = true, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFile(string n, uint a, uint s, IntPtr sa, uint c, uint f, IntPtr t);
    [System.Runtime.InteropServices.DllImport("kernel32", SetLastError = true)]
    private static extern unsafe bool DeviceIoControl(Microsoft.Win32.SafeHandles.SafeFileHandle h, uint code, IntPtr i, uint il, IntPtr o, uint ol, IntPtr ret, NativeOverlapped* ov);

    private Microsoft.Win32.SafeHandles.SafeFileHandle _h;
    private ManualResetEvent _ev;
    private IntPtr _ov;

    public static unsafe Oplock Take(string path)
    {
        var o = new Oplock();
        o._h = CreateFile(path, 0x80000000, 7, IntPtr.Zero, 3, 0x40000000 /* overlapped */, IntPtr.Zero);
        if (o._h.IsInvalid) throw new Exception("oplock: open failed " + System.Runtime.InteropServices.Marshal.GetLastWin32Error());
        o._ev = new ManualResetEvent(false);
        o._ov = System.Runtime.InteropServices.Marshal.AllocHGlobal(sizeof(NativeOverlapped));
        var ov = (NativeOverlapped*)o._ov;
        *ov = new NativeOverlapped { EventHandle = o._ev.SafeWaitHandle.DangerousGetHandle() };
        if (DeviceIoControl(o._h, 0x00090008 /* FSCTL_REQUEST_BATCH_OPLOCK */, IntPtr.Zero, 0, IntPtr.Zero, 0, IntPtr.Zero, ov)
            || System.Runtime.InteropServices.Marshal.GetLastWin32Error() != 997)
            throw new Exception("oplock not granted");
        return o;
    }

    public void Dispose()
    {
        _h?.Dispose();
        Thread.Sleep(200);
        // the overlapped block stays allocated: Windows may still write the break into it
    }
}