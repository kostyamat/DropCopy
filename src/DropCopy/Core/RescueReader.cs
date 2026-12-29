using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace DropCopy.Core
{
    /// <summary>
    /// Copies a damaged file the way ddrescue does: first a fast pass in 1 MB blocks that steps over
    /// whatever does not read, then a slow pass sector by sector over the bad blocks only. What still
    /// does not read is left as zeros in the copy, and the exact ranges go to the report.
    /// Reads bypass the Windows cache, so a failed sector is really asked of the disk again.
    /// </summary>
    public class RescueReader
    {
        private const int BigBlock = 1024 * 1024;
        private const int Sector = 4096;
        private const int SlowReadSeconds = 5;        // a read that fails this slowly is a hanging zone, not a bad sector
        private const int MaxSkip = 64 * 1024 * 1024;   // pass 1 jumps over a hanging zone, up to this far at a time
        private const int PassTwoMinutes = 10;          // sector by sector per file, at most this long

        private readonly ProgressState _progress;
        private readonly Func<bool> _isPaused;
        private readonly int _readTimeoutSeconds;
        private CancellationToken _ct;

        /// <summary>Counts finished reads, good or bad: the job knows the reader is alive while it moves.</summary>
        public long Heartbeat;

        public RescueReader(ProgressState progress, Func<bool> isPaused, int readTimeoutSeconds)
        {
            _progress = progress; _isPaused = isPaused; _readTimeoutSeconds = Math.Max(3, readTimeoutSeconds);
        }

        /// <summary>Returns true if the copy was written. Fills e.BadRanges and e.UnreadableBytes.</summary>
        public bool Rescue(FileEntry e, int sectorRetries, long bytesBefore, CancellationToken ct)
        {
            _ct = ct;
            string part = e.Target + ".dropcopy-part";
            Directory.CreateDirectory(Path.GetDirectoryName(e.Target));

            using (var src = Native.CreateFile(LongPath(e.Source), Native.GENERIC_READ,
                       Native.FILE_SHARE_READ | Native.FILE_SHARE_WRITE | Native.FILE_SHARE_DELETE,
                       IntPtr.Zero, Native.OPEN_EXISTING, Native.FILE_FLAG_NO_BUFFERING | Native.FILE_FLAG_SEQUENTIAL_SCAN, IntPtr.Zero))
            {
                if (src.IsInvalid)
                {
                    int err = Marshal.GetLastWin32Error();
                    e.ErrorCode = err; e.ErrorText = Native.ErrorText(err);
                    e.Note = Loc.T("Det.SourceWontOpen");
                    return false;
                }

                IntPtr buffer = Native.VirtualAlloc(IntPtr.Zero, (UIntPtr)BigBlock, Native.MEM_COMMIT | Native.MEM_RESERVE, Native.PAGE_READWRITE);
                var managed = new byte[BigBlock];
                var bad = new List<KeyValuePair<long, long>>();
                StartWatchdog();
                try
                {
                    using (var dst = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
                    {
                        dst.SetLength(e.Size);   // unwritten parts read back as zeros

                        // pass 1: big blocks, step over failures; after a slow failure jump further each time
                        long skip = 0;
                        for (long off = 0; off < e.Size; )
                        {
                            WaitIfPaused();
                            int want = (int)Math.Min(BigBlock, e.Size - off);
                            _progress.CurrentFile = e.Source;
                            var t0 = DateTime.UtcNow;
                            if (ReadAt(src, off, buffer, Align(want), out int got, out int err) && got >= want)
                            {
                                Marshal.Copy(buffer, managed, 0, want);
                                dst.Position = off; dst.Write(managed, 0, want);
                                skip = 0;
                                off += want;
                            }
                            else
                            {
                                _progress.DetailIsWarning = true;
                                _progress.Detail = Loc.F("Det.BadBlockAt", Fmt.Bytes(off), ErrorCodes.Describe(err));
                                long len = want;
                                if ((DateTime.UtcNow - t0).TotalSeconds >= SlowReadSeconds)
                                {
                                    skip = Math.Min(MaxSkip, Math.Max(2L * BigBlock, skip * 2));
                                    len = Math.Min(e.Size - off, want + skip);   // the zone around it is not touched now
                                }
                                AddRange(bad, off, len);
                                off += len;
                            }
                            _progress.DoneBytes = bytesBefore + off;
                        }

                        // pass 2: sector by sector inside the bad blocks
                        var stillBad = new List<KeyValuePair<long, long>>();
                        long badTotal = bad.Sum(b => b.Value), badDone = 0;
                        var deadline = DateTime.UtcNow.AddMinutes(PassTwoMinutes);
                        foreach (var block in bad)
                        {
                            int slowInRow = 0;
                            for (long off = block.Key; off < block.Key + block.Value; off += Sector)
                            {
                                WaitIfPaused();
                                int want = (int)Math.Min(Sector, block.Key + block.Value - off);
                                if (slowInRow >= 3 || DateTime.UtcNow > deadline)
                                {
                                    // the rest of this zone hangs the disk: reading on would cost the disk more than it saves
                                    AddRange(stillBad, off, block.Key + block.Value - off);
                                    badDone += block.Key + block.Value - off;
                                    break;
                                }
                                bool ok = false;
                                for (int attempt = 0; attempt <= sectorRetries && !ok; attempt++)
                                {
                                    _ct.ThrowIfCancellationRequested();
                                    _progress.DetailIsWarning = true;
                                    _progress.Detail = Loc.F("Det.Rereading", Fmt.Bytes(badDone), Fmt.Bytes(badTotal)) +
                                                       (attempt > 0 ? Loc.F("Det.RereadingAttempt", attempt + 1) : "");
                                    var t0 = DateTime.UtcNow;
                                    if (ReadAt(src, off, buffer, Sector, out int got, out _) && got >= want)
                                    {
                                        Marshal.Copy(buffer, managed, 0, want);
                                        dst.Position = off; dst.Write(managed, 0, want);
                                        ok = true;
                                        slowInRow = 0;
                                    }
                                    else if ((DateTime.UtcNow - t0).TotalSeconds >= SlowReadSeconds)
                                    {
                                        slowInRow++;
                                        break;   // a sector that hangs is not asked again
                                    }
                                }
                                if (!ok) AddRange(stillBad, off, want);
                                badDone += want;
                            }
                        }

                        e.BadRanges = stillBad;
                        e.UnreadableBytes = stillBad.Sum(b => b.Value);
                    }
                }
                finally
                {
                    StopWatchdog();
                    Native.VirtualFree(buffer, UIntPtr.Zero, Native.MEM_RELEASE);
                }
            }

            // same name, times and attributes as the original
            if (File.Exists(e.Target))
            {
                File.SetAttributes(e.Target, FileAttributes.Normal);
                File.Delete(e.Target);
            }
            File.Move(part, e.Target);
            File.SetCreationTimeUtc(e.Target, e.CreatedUtc);
            File.SetLastWriteTimeUtc(e.Target, e.ModifiedUtc);
            try { File.SetAttributes(e.Target, e.Attributes & ~FileAttributes.ReparsePoint); } catch { }
            _progress.Detail = ""; _progress.DetailIsWarning = false;
            return true;
        }

        private static int Align(int n) => (n + Sector - 1) / Sector * Sector;

        private static void AddRange(List<KeyValuePair<long, long>> list, long off, long len)
        {
            if (list.Count > 0)
            {
                var last = list[list.Count - 1];
                if (last.Key + last.Value == off) { list[list.Count - 1] = new KeyValuePair<long, long>(last.Key, last.Value + len); return; }
            }
            list.Add(new KeyValuePair<long, long>(off, len));
        }

        private void WaitIfPaused()
        {
            while (_isPaused()) { _ct.ThrowIfCancellationRequested(); Thread.Sleep(200); }
            _ct.ThrowIfCancellationRequested();
        }

        // ---- one watchdog per rescue: cancels a read the disk does not answer, so nothing ever freezes ----
        private IntPtr _readerThread;
        private long _readStartedTicks;   // 0 while no read is in flight
        private long _readOffset;
        private volatile bool _stopWatchdog;

        private void StartWatchdog()
        {
            _readerThread = Native.OpenThread(Native.THREAD_TERMINATE, false, Native.GetCurrentThreadId());
            _stopWatchdog = false;
            new Thread(() =>
            {
                while (!_stopWatchdog)
                {
                    Thread.Sleep(500);
                    long started = Interlocked.Read(ref _readStartedTicks);
                    if (started == 0) continue;
                    int secs = (int)TimeSpan.FromTicks(DateTime.UtcNow.Ticks - started).TotalSeconds;
                    if (secs >= 3)
                    {
                        _progress.DetailIsWarning = true;
                        _progress.Detail = Loc.F("Det.DiskHangs", Fmt.Bytes(Interlocked.Read(ref _readOffset)), secs);
                    }
                    if (secs >= _readTimeoutSeconds || _ct.IsCancellationRequested)
                        Native.CancelSynchronousIo(_readerThread);
                }
            }) { IsBackground = true, Name = "read watchdog" }.Start();
        }

        private void StopWatchdog()
        {
            _stopWatchdog = true;
            if (_readerThread != IntPtr.Zero) { Native.CloseHandle(_readerThread); _readerThread = IntPtr.Zero; }
        }

        /// <summary>One unbuffered read at an aligned offset.</summary>
        private bool ReadAt(Microsoft.Win32.SafeHandles.SafeFileHandle h, long offset, IntPtr buffer, int length, out int got, out int error)
        {
            got = 0; error = 0;
            if (!Native.SetFilePointerEx(h, offset, out _, 0)) { error = Marshal.GetLastWin32Error(); return false; }
            Interlocked.Exchange(ref _readOffset, offset);
            Interlocked.Exchange(ref _readStartedTicks, DateTime.UtcNow.Ticks);
            bool ok = Native.ReadFile(h, buffer, (uint)length, out uint read, IntPtr.Zero);
            if (!ok) error = Marshal.GetLastWin32Error();
            Interlocked.Exchange(ref _readStartedTicks, 0);
            Interlocked.Increment(ref Heartbeat);
            got = (int)read;
            return ok;
        }

        private static string LongPath(string p) =>
            p.StartsWith(@"\\?\") ? p : p.StartsWith(@"\\") ? @"\\?\UNC\" + p.Substring(2) : @"\\?\" + p;
    }
}
