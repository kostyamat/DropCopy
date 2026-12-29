using System;
using System.IO;
using System.Runtime.InteropServices;

namespace DropCopy.Core.Raw
{
    /// <summary>
    /// RAW develop on an NVIDIA card through the driver's own CUDA (nvcuda.dll comes with every NVIDIA driver;
    /// nothing else is installed). The kernel is develop.cu, embedded as PTX. One photo at a time: the card
    /// needs ~40 ms for 32 MP, the rest of the work (unpack, JPEG) runs on CPU threads around it.
    /// No card, an old driver or an error: <see cref="Available"/> is false and the CPU develops.
    /// </summary>
    public static class GpuDevelop
    {
        private const string Cu = "nvcuda.dll";
        [DllImport(Cu)] private static extern int cuInit(uint flags);
        [DllImport(Cu)] private static extern int cuDeviceGetCount(out int count);
        [DllImport(Cu)] private static extern int cuDeviceGet(out int device, int ordinal);
        [DllImport(Cu, CharSet = CharSet.Ansi)] private static extern int cuDeviceGetName(byte[] name, int len, int dev);
        [DllImport(Cu, EntryPoint = "cuCtxCreate_v2")] private static extern int cuCtxCreate(out IntPtr ctx, uint flags, int dev);
        [DllImport(Cu)] private static extern int cuCtxSetCurrent(IntPtr ctx);
        [DllImport(Cu)] private static extern int cuCtxSynchronize();
        [DllImport(Cu)] private static extern int cuModuleLoadData(out IntPtr module, byte[] image);
        [DllImport(Cu, CharSet = CharSet.Ansi)] private static extern int cuModuleGetFunction(out IntPtr fn, IntPtr module, string name);
        [DllImport(Cu, EntryPoint = "cuMemAlloc_v2")] private static extern int cuMemAlloc(out IntPtr dptr, UIntPtr size);
        [DllImport(Cu, EntryPoint = "cuMemFree_v2")] private static extern int cuMemFree(IntPtr dptr);
        [DllImport(Cu, EntryPoint = "cuMemcpyHtoD_v2")] private static extern int cuMemcpyHtoD(IntPtr dst, IntPtr src, UIntPtr size);
        [DllImport(Cu, EntryPoint = "cuMemcpyDtoH_v2")] private static extern int cuMemcpyDtoH(IntPtr dst, IntPtr src, UIntPtr size);
        [DllImport(Cu)] private static extern int cuLaunchKernel(IntPtr f, uint gx, uint gy, uint gz, uint bx, uint by, uint bz,
                                                                 uint shared, IntPtr stream, IntPtr[] args, IntPtr extra);

        private static readonly object Gate = new object();
        private static bool _tried;
        private static IntPtr _ctx, _fn;
        private static IntPtr _dRaw, _dOut, _dSmall;   // reused buffers, grown when a larger photo comes
        private static long _rawCap, _outCap;

        public static string DeviceName { get; private set; }
        public static string FailReason { get; private set; }
        public static bool ForceOff;   // tests and the "CPU" choice

        public static bool Available
        {
            get
            {
                if (ForceOff) return false;
                lock (Gate) { Init(); return _fn != IntPtr.Zero; }
            }
        }

        private static void Check(int r, string what)
        {
            if (r != 0) throw new InvalidOperationException("CUDA " + what + ": error " + r);
        }

        private static void Init()
        {
            if (_tried) return;
            _tried = true;
            try
            {
                Check(cuInit(0), "init");
                Check(cuDeviceGetCount(out int n), "devices");
                if (n < 1) throw new InvalidOperationException("no NVIDIA card");
                Check(cuDeviceGet(out int dev, 0), "device");
                var name = new byte[128];
                cuDeviceGetName(name, name.Length, dev);
                DeviceName = System.Text.Encoding.ASCII.GetString(name).TrimEnd('\0');
                Check(cuCtxCreate(out _ctx, 0, dev), "context");
                byte[] ptx;
                using (var s = typeof(GpuDevelop).Assembly.GetManifestResourceStream("DropCopy.Core.Raw.develop.ptx"))
                using (var m = new MemoryStream()) { s.CopyTo(m); m.WriteByte(0); ptx = m.ToArray(); }
                Check(cuModuleLoadData(out IntPtr mod, ptx), "PTX (driver too old?)");
                Check(cuModuleGetFunction(out _fn, mod, "develop"), "kernel");
                Check(cuMemAlloc(out _dSmall, (UIntPtr)256), "memory");
            }
            catch (DllNotFoundException) { FailReason = "no NVIDIA driver"; _fn = IntPtr.Zero; }
            catch (EntryPointNotFoundException) { FailReason = "NVIDIA driver too old"; _fn = IntPtr.Zero; }
            catch (Exception e) { FailReason = e.Message; _fn = IntPtr.Zero; }
        }

        private static void Ensure(ref IntPtr buf, ref long cap, long need)
        {
            if (need <= cap) return;
            if (buf != IntPtr.Zero) cuMemFree(buf);
            buf = IntPtr.Zero; cap = 0;
            Check(cuMemAlloc(out buf, (UIntPtr)need), "memory (" + (need >> 20) + " MB)");
            cap = need;
        }

        /// <summary>BGR 8 bit (byte[]) or RGB 16 bit (ushort[]), turned as shot: OutWidth x OutHeight x 3.</summary>
        public static Array Develop(RawFrame f, bool sixteen)
        {
            lock (Gate)
            {
                Init();
                if (_fn == IntPtr.Zero) throw new InvalidOperationException(FailReason ?? "no GPU");
                Check(cuCtxSetCurrent(_ctx), "context");
                long rawBytes = (long)f.Width * f.Height * 2;
                long outBytes = (long)f.Width * f.Height * 3 * (sixteen ? 2 : 1);
                Ensure(ref _dRaw, ref _rawCap, rawBytes);
                Ensure(ref _dOut, ref _outCap, outBytes);

                // small constants in one buffer: pattern (4 int), white balance (3 float), matrix (9 float)
                var small = new byte[64];
                Buffer.BlockCopy(f.Pattern, 0, small, 0, 16);
                Buffer.BlockCopy(f.WhiteBalance, 0, small, 16, 12);
                Buffer.BlockCopy(f.CamToSrgb, 0, small, 28, 36);
                var hs = GCHandle.Alloc(small, GCHandleType.Pinned);
                var hr = GCHandle.Alloc(f.Data, GCHandleType.Pinned);
                try
                {
                    Check(cuMemcpyHtoD(_dSmall, hs.AddrOfPinnedObject(), (UIntPtr)64), "copy");
                    Check(cuMemcpyHtoD(_dRaw, hr.AddrOfPinnedObject(), (UIntPtr)rawBytes), "copy");
                }
                finally { hs.Free(); hr.Free(); }

                IntPtr dPat = _dSmall, dWb = _dSmall + 16, dM = _dSmall + 28;
                object[] vals = { _dRaw, _dOut, f.Width, f.Height, dPat, f.Scale, dWb, dM, f.Flip, sixteen ? 16 : 8 };
                var args = new IntPtr[vals.Length];
                var mem = new IntPtr[vals.Length];
                try
                {
                    for (int i = 0; i < vals.Length; i++)
                    {
                        mem[i] = Marshal.AllocHGlobal(8);
                        switch (vals[i])
                        {
                            case IntPtr p: Marshal.WriteIntPtr(mem[i], p); break;
                            case int n: Marshal.WriteInt32(mem[i], n); break;
                            case float x: Marshal.Copy(new[] { x }, 0, mem[i], 1); break;
                        }
                        args[i] = mem[i];
                    }
                    int ow = f.OutWidth, oh = f.OutHeight;
                    Check(cuLaunchKernel(_fn, (uint)((ow + 31) / 32), (uint)((oh + 7) / 8), 1, 32, 8, 1, 0, IntPtr.Zero, args, IntPtr.Zero), "launch");
                    Check(cuCtxSynchronize(), "develop");
                }
                finally { foreach (var m in mem) if (m != IntPtr.Zero) Marshal.FreeHGlobal(m); }

                Array result = sixteen ? (Array)new ushort[outBytes / 2] : new byte[outBytes];
                var ho = GCHandle.Alloc(result, GCHandleType.Pinned);
                try { Check(cuMemcpyDtoH(ho.AddrOfPinnedObject(), _dOut, (UIntPtr)outBytes), "copy back"); }
                finally { ho.Free(); }
                return result;
            }
        }
    }
}
