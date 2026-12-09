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
        private const int ReadTimeoutSeconds = 30;

        private readonly ProgressState _progress;
        private readonly CancellationToken _ct;
        private readonly Func<bool> _isPaused;

        public RescueReader(ProgressState progress, CancellationToken ct, Func<bool> isPaused)
        {
            _progress = progress; _ct = ct; _isPaused = isPaused;
        }

        /// <summary>Returns true if the copy was written. Fills e.BadRanges and e.UnreadableBytes.</summary>
        public bool Rescue(FileEntry e, int sectorRetries, long bytesBefore)
        {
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

                        // pass 1: big blocks, step over failures
                        for (long off = 0; off < e.Size; off += BigBlock)
                        {
                            WaitIfPaused();
                            int want = (int)Math.Min(BigBlock, e.Size - off);
                            _progress.CurrentFile = e.Source;
                            if (ReadAt(src, off, buffer, Align(want), out int got, out int err) && got >= want)
                            {
                                Marshal.Copy(buffer, managed, 0, want);
                                dst.Position = off; dst.Write(managed, 0, want);
                            }
                            else
                            {
                                bad.Add(new KeyValuePair<long, long>(off, want));
                                _progress.DetailIsWarning = true;
                                _progress.Detail = Loc.F("Det.BadBlockAt", Fmt.Bytes(off), ErrorCodes.Describe(err));
                            }
                            _progress.DoneBytes = bytesBefore + off + want;
                        }

                        // pass 2: sector by sector inside the bad blocks
                        var stillBad = new List<KeyValuePair<long, long>>();
                        long badTotal = bad.Sum(b => b.Value), badDone = 0;
                        foreach (var block in bad)
                        {
                            for (long off = block.Key; off < block.Key + block.Value; off += Sector)
                            {
                                WaitIfPaused();
                                int want = (int)Math.Min(Sector, block.Key + block.Value - off);
                                bool ok = false;
                                for (int attempt = 0; attempt <= sectorRetries && !ok; attempt++)
                                {
                                    _ct.ThrowIfCancellationRequested();
                                    _progress.DetailIsWarning = true;
                                    _progress.Detail = Loc.F("Det.Rereading", Fmt.Bytes(badDone), Fmt.Bytes(badTotal)) +
                                                       (attempt > 0 ? Loc.F("Det.RereadingAttempt", attempt + 1) : "");
                                    if (ReadAt(src, off, buffer, Sector, out int got, out _) && got >= want)
                                    {
                                        Marshal.Copy(buffer, managed, 0, want);
                                        dst.Position = off; dst.Write(managed, 0, want);
                                        ok = true;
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
                    if (secs >= ReadTimeoutSeconds || _ct.IsCancellationRequested)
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
            got = (int)read;
            return ok;
        }

        private static string LongPath(string p) =>
            p.StartsWith(@"\\?\") ? p : p.StartsWith(@"\\") ? @"\\?\UNC\" + p.Substring(2) : @"\\?\" + p;
    }
}
