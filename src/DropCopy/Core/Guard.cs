using System;
using System.Threading;

namespace DropCopy.Core
{
    /// <summary>
    /// Runs work that touches a disk which may stop answering. A damaged disk can hold one read for minutes
    /// while the controller resets, and Windows cannot end a thread or a process until the driver gives that
    /// read back. So such work never runs on the job's own thread: it runs on a worker, and when its progress
    /// stands still for too long the worker's read is cancelled, and if even that does not return, the job
    /// simply stops waiting for it and goes on. The worker ends on its own whenever the disk answers.
    /// </summary>
    public static class Guard
    {
        private static int _held;

        /// <summary>Workers still stuck in a read the disk never answered.</summary>
        public static int Held => Volatile.Read(ref _held);

        public enum Outcome { Done, Stalled, Cancelled }

        /// <param name="probe">any number that changes while the work makes progress</param>
        /// <param name="onSilent">called every half second while nothing moves, with the seconds so far</param>
        public static Outcome Run(Action<CancellationToken> work, Func<long> probe, int stallSeconds, CancellationToken ct, Func<bool> isPaused,
                                  Action<int> onSilent, out Exception error)
        {
            Exception caught = null;
            var own = CancellationTokenSource.CreateLinkedTokenSource(ct);   // tells abandoned work to stop at its next step
            IntPtr nativeThread = IntPtr.Zero;
            var started = new ManualResetEventSlim();
            var done = new ManualResetEventSlim();
            var t = new Thread(() =>
            {
                nativeThread = Native.OpenThread(Native.THREAD_TERMINATE, false, Native.GetCurrentThreadId());
                started.Set();
                try { work(own.Token); }
                catch (Exception ex) { caught = ex; }
                finally
                {
                    done.Set();
                    lock (done) { if (nativeThread != IntPtr.Zero) { Native.CloseHandle(nativeThread); nativeThread = IntPtr.Zero; } }
                }
            }) { IsBackground = true, Name = "disk worker" };
            t.Start();
            started.Wait();

            long last = probe();
            var lastMove = DateTime.UtcNow;
            DateTime? cancelSent = null;
            bool cancelled = false;
            while (!done.Wait(250))
            {
                long now = probe();
                if (now != last || (isPaused != null && isPaused() && !ct.IsCancellationRequested)) { last = now; lastMove = DateTime.UtcNow; cancelSent = null; }
                int silent = (int)(DateTime.UtcNow - lastMove).TotalSeconds;
                if (silent >= 3) onSilent?.Invoke(silent);

                bool give = silent >= stallSeconds;
                if (ct.IsCancellationRequested) { give = true; cancelled = true; }
                if (!give) continue;

                // first ask Windows to cancel the read; give it a few seconds to come back
                if (cancelSent == null)
                {
                    cancelSent = DateTime.UtcNow;
                    lock (done) { if (nativeThread != IntPtr.Zero) Native.CancelSynchronousIo(nativeThread); }
                    continue;
                }
                if ((DateTime.UtcNow - cancelSent.Value).TotalSeconds < 3)
                {
                    lock (done) { if (nativeThread != IntPtr.Zero) Native.CancelSynchronousIo(nativeThread); }
                    continue;
                }

                // the read did not come back: leave the worker to the disk, and tell it to stop when it can
                own.Cancel();
                Interlocked.Increment(ref _held);
                new Thread(() => { done.Wait(); Interlocked.Decrement(ref _held); }) { IsBackground = true, Name = "held read" }.Start();
                error = null;
                return cancelled ? Outcome.Cancelled : Outcome.Stalled;
            }
            error = caught;
            if (cancelled || (caught is OperationCanceledException)) return Outcome.Cancelled;
            if (cancelSent != null && caught != null) return Outcome.Stalled;   // the cancelled read came back as an error
            return Outcome.Done;
        }
    }
}
