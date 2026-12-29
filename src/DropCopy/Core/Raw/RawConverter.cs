using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace DropCopy.Core.Raw
{
    /// <summary>How a RAW becomes a photo.</summary>
    public enum ConvertMethod
    {
        Fast,     // our develop: on the NVIDIA card, else on all CPU cores
        Camera,   // the JPEG the camera stored in the RAW (its colours and style), our develop when it has none full size
        Best,     // LibRaw's own develop (AHD): the reference, seconds per photo on the CPU
    }

    public sealed class ConvertResult
    {
        public string Source, Output, Error;
        public bool Skipped;   // an up-to-date output was already there
    }

    /// <summary>
    /// Converts RAW photos on several threads: LibRaw unpacks on the CPU, the card (or the CPU) develops, Windows
    /// encodes, exiftool copies the camera's data. Photos can be queued while the job is still copying, so the
    /// first ones are done long before the card is.
    /// </summary>
    public sealed class RawConverter : IDisposable
    {
        public static readonly HashSet<string> RawExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".cr2", ".cr3", ".crw", ".nef", ".nrw", ".arw", ".srf", ".sr2", ".dng", ".raf", ".orf", ".rw2", ".pef",
            ".srw", ".x3f", ".3fr", ".iiq", ".rwl", ".erf", ".mef", ".mos", ".kdc", ".dcr", ".raw",
        };

        public static bool IsRaw(string path) => RawExtensions.Contains(Path.GetExtension(path) ?? "");

        public const string TempMark = ".dropcopy-tmp";

        private readonly ConvertMethod _method;
        private readonly ConvertFormat _format;
        private readonly int _quality, _longSide;
        private readonly CancellationToken _ct;
        private readonly BlockingCollection<KeyValuePair<string, string>> _queue = new BlockingCollection<KeyValuePair<string, string>>();
        private readonly List<Thread> _workers = new List<Thread>();
        private readonly BlockingCollection<ExifTool> _exifPool = new BlockingCollection<ExifTool>();
        private readonly List<ExifTool> _exifAll = new List<ExifTool>();
        private readonly ConcurrentQueue<ConvertResult> _results = new ConcurrentQueue<ConvertResult>();
        private readonly HashSet<string> _queued = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private int _done, _failed, _total;
        private long _ms;
        public long TUnpack, TDevelop, TEncode, TExif;   // ms summed over threads, for the bench

        public string Engine { get; }
        public bool HasExif => _exifAll.Count > 0;
        public int Total => _total;
        public int Done => _done;
        public int Failed => _failed;
        public string Current;   // file being converted, for the window
        public List<ConvertResult> Results => _results.ToList();
        public double PhotosPerSecond => _ms > 0 ? _done * 1000.0 / _ms : 0;

        public RawConverter(ConvertMethod method, ConvertFormat format, int quality, int longSide, CancellationToken ct)
        {
            _method = method; _format = format; _quality = quality; _longSide = longSide; _ct = ct;
            if (!LibRaw.Available) throw new InvalidOperationException(Loc.T("Conv.NoLibRaw"));
            Engine = method == ConvertMethod.Best ? "LibRaw (" + Loc.T("Conv.Cpu") + ")"
                   : GpuDevelop.Available ? GpuDevelop.DeviceName : Loc.T("Conv.Cpu");
            // exiftool takes ~0.3 s a photo: a few of them side by side, or it holds everything up
            for (int i = 0; i < 4; i++) { var e = ExifTool.Start(); if (e == null) break; _exifAll.Add(e); _exifPool.Add(e); }
            // a 32 MP photo holds ~250 MB while it is worked on; the card does one at a time anyway
            // each thread holds up to ~600 MB while it unpacks a 32 MP photo: as many as the free memory allows
            int byMemory = (int)Math.Max(1, FreeMemoryMB() / 700);
            int n = Math.Max(2, Math.Min(Math.Min(8, Math.Max(2, Environment.ProcessorCount / 2)), byMemory));
            for (int i = 0; i < n; i++)
            {
                var t = new Thread(Work) { IsBackground = true, Name = "convert " + i, Priority = ThreadPriority.BelowNormal };
                _workers.Add(t);
                t.Start();
            }
        }

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct MemStatus { public uint Length, Load; public ulong TotalPhys, AvailPhys, TotalPage, AvailPage, TotalVirtual, AvailVirtual, AvailExtended; }
        [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern bool GlobalMemoryStatusEx(ref MemStatus s);
        private static long FreeMemoryMB()
        {
            var s = new MemStatus { Length = (uint)System.Runtime.InteropServices.Marshal.SizeOf(typeof(MemStatus)) };
            return GlobalMemoryStatusEx(ref s) ? (long)(s.AvailPhys >> 20) : 4096;
        }

        /// <summary>Queues one RAW; a second call for the same output is ignored.</summary>
        public bool Enqueue(string source, string output)
        {
            lock (_queued) { if (!_queued.Add(output)) return false; }
            Interlocked.Increment(ref _total);
            _queue.Add(new KeyValuePair<string, string>(source, output));
            return true;
        }

        public bool IsQueued(string output) { lock (_queued) return _queued.Contains(output); }

        /// <summary>No more photos: waits for the queue to empty. onTick runs every 250 ms meanwhile.</summary>
        public void Finish(Action onTick)
        {
            _queue.CompleteAdding();
            foreach (var t in _workers)
                while (!t.Join(250)) { onTick?.Invoke(); if (_ct.IsCancellationRequested) return; }
        }

        private void Work()
        {
            var sw = new System.Diagnostics.Stopwatch();
            try
            {
                foreach (var job in _queue.GetConsumingEnumerable(_ct))
                {
                    var res = new ConvertResult { Source = job.Key, Output = job.Value };
                    Current = job.Key;
                    sw.Restart();
                    try { ConvertOne(job.Key, job.Value, res); Interlocked.Increment(ref _done); }
                    catch (Exception e) when (!(e is OperationCanceledException))
                    {
                        res.Error = e.Message;
                        Interlocked.Increment(ref _failed);
                    }
                    Interlocked.Add(ref _ms, sw.ElapsedMilliseconds / Math.Max(1, _workers.Count));
                    _results.Enqueue(res);
                }
            }
            catch (OperationCanceledException) { }
        }

        private void ConvertOne(string src, string output, ConvertResult res)
        {
            var si = new FileInfo(src);
            var oi = new FileInfo(output);
            if (oi.Exists && oi.Length > 0 && oi.LastWriteTimeUtc >= si.LastWriteTimeUtc) { res.Skipped = true; return; }
            Directory.CreateDirectory(Path.GetDirectoryName(output));
            string tmp = Path.Combine(Path.GetDirectoryName(output),
                Path.GetFileNameWithoutExtension(output) + TempMark + Path.GetExtension(output));
            bool sixteen = _format == ConvertFormat.Tiff16;
            bool keepOrientation = false;
            try
            {
                bool done = false;
                if (_method == ConvertMethod.Camera)
                {
                    byte[] jpeg = LibRaw.CameraJpeg(src, out int jw, out int jh);
                    LibRaw.Size(src, out int rw, out int rh);
                    // its own JPEG counts when it is (nearly) the photo's size; a small preview is not a photo
                    if (jpeg != null && Math.Max(jw, jh) >= Math.Max(rw, rh) * 0.9)
                    {
                        ImageWriter.WriteJpegBytes(tmp, jpeg, _format, _quality, _longSide, jw, jh);
                        keepOrientation = true;
                        done = true;
                    }
                }
                if (!done)
                {
                    Array px; int w, h;
                    if (_method == ConvertMethod.Best) px = LibRaw.DevelopBest(src, sixteen, out w, out h);
                    else
                    {
                        _ct.ThrowIfCancellationRequested();
                        var t0 = System.Diagnostics.Stopwatch.StartNew();
                        var f = LibRaw.Unpack(src);
                        Interlocked.Add(ref TUnpack, t0.ElapsedMilliseconds); t0.Restart();
                        w = f.OutWidth; h = f.OutHeight;
                        px = null;
                        if (GpuDevelop.Available)
                        {
                            try { px = GpuDevelop.Develop(f, sixteen); }
                            catch (Exception) { px = null; }   // the card ran out of memory or failed: the CPU does this one
                        }
                        if (px == null) px = CpuDevelop.Develop(f, sixteen);
                        Interlocked.Add(ref TDevelop, t0.ElapsedMilliseconds);
                    }
                    _ct.ThrowIfCancellationRequested();
                    var t1 = System.Diagnostics.Stopwatch.StartNew();
                    ImageWriter.Write(tmp, px, w, h, _format, _quality, _longSide);
                    Interlocked.Add(ref TEncode, t1.ElapsedMilliseconds);
                }
                var t2 = System.Diagnostics.Stopwatch.StartNew();
                if (_exifAll.Count > 0)
                {
                    var et = _exifPool.Take();
                    try { et.CopyTags(src, tmp, keepOrientation); } finally { _exifPool.Add(et); }
                }
                Interlocked.Add(ref TExif, t2.ElapsedMilliseconds);
                File.SetLastWriteTimeUtc(tmp, si.LastWriteTimeUtc);
                if (File.Exists(output)) File.Delete(output);
                File.Move(tmp, output);
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }

        public void Dispose()
        {
            try { _queue.CompleteAdding(); } catch { }
            foreach (var e in _exifAll) e.Dispose();
        }
    }
}
