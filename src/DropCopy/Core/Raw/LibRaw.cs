using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace DropCopy.Core.Raw
{
    /// <summary>The sensor data of one RAW photo, ready for <see cref="GpuDevelop"/> or <see cref="CpuDevelop"/>.</summary>
    public sealed class RawFrame
    {
        public int Width, Height;
        public ushort[] Data;          // one value per photosite, black level subtracted
        public int[] Pattern;          // colour of the 2x2 sites: (y&1)*2 + (x&1) -> 0 R, 1 G, 2 B
        public float Scale;            // 1 / white level
        public float[] WhiteBalance;   // R, G, B, green = 1
        public float[] CamToSrgb;      // 3x3, rows
        public int Flip;               // LibRaw: 0, 3 (180), 5 (90 left), 6 (90 right)
        public int OutWidth => Flip == 5 || Flip == 6 ? Height : Width;
        public int OutHeight => Flip == 5 || Flip == 6 ? Width : Height;
    }

    /// <summary>
    /// LibRaw through its C API (libraw.dll next to the program, LGPL 2.1 / CDDL 1.0). It reads every camera's RAW:
    /// here it unpacks the sensor data (the develop is ours, on the graphics card or the CPU), hands out the
    /// camera's own JPEG, or develops the photo itself for the best quality.
    /// </summary>
    public static class LibRaw
    {
        private const string Dll = "libraw.dll";

        [DllImport(Dll)] private static extern IntPtr libraw_init(uint flags);
        [DllImport(Dll, CharSet = CharSet.Unicode)] private static extern int libraw_open_wfile(IntPtr h, string path);
        [DllImport(Dll)] private static extern int libraw_unpack(IntPtr h);
        [DllImport(Dll)] private static extern int libraw_raw2image(IntPtr h);
        [DllImport(Dll)] private static extern void libraw_subtract_black(IntPtr h);
        [DllImport(Dll)] private static extern int libraw_get_iheight(IntPtr h);
        [DllImport(Dll)] private static extern int libraw_get_iwidth(IntPtr h);
        [DllImport(Dll)] private static extern int libraw_get_color_maximum(IntPtr h);
        [DllImport(Dll)] private static extern float libraw_get_cam_mul(IntPtr h, int i);
        [DllImport(Dll)] private static extern float libraw_get_rgb_cam(IntPtr h, int i, int j);
        [DllImport(Dll)] private static extern int libraw_COLOR(IntPtr h, int row, int col);
        [DllImport(Dll)] private static extern int libraw_unpack_thumb(IntPtr h);
        [DllImport(Dll)] private static extern int libraw_unpack_thumb_ex(IntPtr h, int index);
        [DllImport(Dll)] private static extern IntPtr libraw_dcraw_make_mem_thumb(IntPtr h, out int err);
        [DllImport(Dll)] private static extern IntPtr libraw_dcraw_make_mem_image(IntPtr h, out int err);
        [DllImport(Dll)] private static extern void libraw_dcraw_clear_mem(IntPtr img);
        [DllImport(Dll)] private static extern int libraw_dcraw_process(IntPtr h);
        [DllImport(Dll)] private static extern void libraw_set_user_mul(IntPtr h, int index, float val);
        [DllImport(Dll)] private static extern void libraw_set_output_bps(IntPtr h, int value);
        [DllImport(Dll)] private static extern void libraw_set_demosaic(IntPtr h, int value);
        [DllImport(Dll)] private static extern IntPtr libraw_strerror(int err);
        [DllImport(Dll)] private static extern IntPtr libraw_version();
        [DllImport(Dll)] private static extern void libraw_close(IntPtr h);

        public static string Version
        {
            get { try { return Marshal.PtrToStringAnsi(libraw_version()); } catch { return null; } }
        }

        public static bool Available => Version != null;

        private static string Error(int code) => Marshal.PtrToStringAnsi(libraw_strerror(code)) ?? ("LibRaw " + code);

        private static IntPtr Open(string path)
        {
            IntPtr h = libraw_init(0);
            if (h == IntPtr.Zero) throw new OutOfMemoryException("LibRaw");
            int r = libraw_open_wfile(h, path);
            if (r != 0) { libraw_close(h); throw new IOException(Error(r)); }
            return h;
        }

        /// <summary>
        /// libraw_data_t starts with the image pointer, followed by libraw_image_sizes_t (8 ushort, raw_pitch,
        /// pixel_aspect, flip). The C API has no getter for flip: it is read there, and only when the sizes
        /// around it match what the getters say, so another LibRaw layout gives "no turn", never garbage.
        /// </summary>
        private static int ReadFlip(IntPtr h)
        {
            int ih = (ushort)Marshal.ReadInt16(h, 8 + 12), iw = (ushort)Marshal.ReadInt16(h, 8 + 14);
            if (ih != libraw_get_iheight(h) || iw != libraw_get_iwidth(h)) return 0;
            int flip = Marshal.ReadInt32(h, 8 + 32);
            return flip == 3 || flip == 5 || flip == 6 ? flip : 0;
        }

        /// <summary>Sensor data for our own develop.</summary>
        public static RawFrame Unpack(string path)
        {
            IntPtr h = Open(path);
            try
            {
                int r = libraw_unpack(h);
                if (r != 0) throw new IOException(Error(r));
                r = libraw_raw2image(h);
                if (r != 0) throw new IOException(Error(r));
                libraw_subtract_black(h);
                int H = libraw_get_iheight(h), W = libraw_get_iwidth(h);
                var f = new RawFrame { Width = W, Height = H, Flip = ReadFlip(h), Data = new ushort[(long)W * H] };
                f.Pattern = new int[4];
                for (int i = 0; i < 4; i++) { int c = libraw_COLOR(h, i >> 1, i & 1); f.Pattern[i] = c == 3 ? 1 : c; }
                int max = libraw_get_color_maximum(h);
                f.Scale = 1f / Math.Max(1, max);
                float g = libraw_get_cam_mul(h, 1);
                if (g <= 0) g = 1;
                f.WhiteBalance = new[] { libraw_get_cam_mul(h, 0) / g, 1f, libraw_get_cam_mul(h, 2) / g };
                if (f.WhiteBalance[0] <= 0 || f.WhiteBalance[2] <= 0) f.WhiteBalance = new[] { 1f, 1f, 1f };
                f.CamToSrgb = new float[9];
                for (int i = 0; i < 3; i++) for (int j = 0; j < 3; j++) f.CamToSrgb[i * 3 + j] = libraw_get_rgb_cam(h, i, j);
                if (Math.Abs(f.CamToSrgb[0]) + Math.Abs(f.CamToSrgb[4]) + Math.Abs(f.CamToSrgb[8]) < 0.01f)
                    f.CamToSrgb = new float[] { 1, 0, 0, 0, 1, 0, 0, 0, 1 };

                // image[][4]: the value of each site sits in the channel of its colour; keep that one
                IntPtr img = Marshal.ReadIntPtr(h);
                var pat4 = new int[4];
                for (int i = 0; i < 4; i++) pat4[i] = libraw_COLOR(h, i >> 1, i & 1);
                unsafe
                {
                    ushort* src = (ushort*)img;
                    ushort[] dst = f.Data;
                    for (int y = 0; y < H; y++)   // one thread: several photos are unpacked at once anyway
                    {
                        ushort* row = src + (long)y * W * 4;
                        int c0 = pat4[(y & 1) * 2], c1 = pat4[(y & 1) * 2 + 1];
                        long o = (long)y * W;
                        for (int x = 0; x < W; x += 2)
                        {
                            dst[o + x] = row[x * 4 + c0];
                            if (x + 1 < W) dst[o + x + 1] = row[(x + 1) * 4 + c1];
                        }
                    }
                }
                return f;
            }
            finally { libraw_close(h); }
        }

        /// <summary>The largest JPEG the camera stored in the RAW, with its size; null if there is none.</summary>
        public static byte[] CameraJpeg(string path, out int width, out int height)
        {
            width = height = 0;
            byte[] best = null;
            IntPtr h = Open(path);
            try
            {
                // a RAW holds several: a small thumbnail, a preview, often the full-size JPEG; take the largest
                for (int i = 0; i < 8; i++)
                {
                    if (libraw_unpack_thumb_ex(h, i) != 0) { if (i == 0 && libraw_unpack_thumb(h) != 0) break; if (i > 0) break; }
                    IntPtr t = libraw_dcraw_make_mem_thumb(h, out int err);
                    if (t == IntPtr.Zero) continue;
                    try
                    {
                        // libraw_processed_image_t: ushort type, height, width, colors, bits; uint data_size; data
                        int type = Marshal.ReadInt16(t, 0);
                        int th = (ushort)Marshal.ReadInt16(t, 2), tw = (ushort)Marshal.ReadInt16(t, 4);
                        int size = Marshal.ReadInt32(t, 12);
                        if (type != 1 || size <= 0 || (best != null && size <= best.Length)) continue;   // 1 = JPEG
                        best = new byte[size];
                        Marshal.Copy(t + 16, best, 0, size);
                        width = tw; height = th;
                    }
                    finally { libraw_dcraw_clear_mem(t); }
                }
                if (best != null && (width == 0 || height == 0))
                {
                    var dec = new System.Windows.Media.Imaging.JpegBitmapDecoder(new MemoryStream(best),
                        System.Windows.Media.Imaging.BitmapCreateOptions.DelayCreation, System.Windows.Media.Imaging.BitmapCacheOption.None);
                    width = dec.Frames[0].PixelWidth; height = dec.Frames[0].PixelHeight;
                }
                return best;
            }
            finally { libraw_close(h); }
        }
        /// <summary>Photo size as the camera made it (for "is its own JPEG full size?").</summary>
        public static void Size(string path, out int width, out int height)
        {
            IntPtr h = Open(path);
            try { width = libraw_get_iwidth(h); height = libraw_get_iheight(h); }
            finally { libraw_close(h); }
        }

        /// <summary>
        /// LibRaw's own develop (AHD, highlights clipped, camera white balance, sRGB), turned as shot.
        /// Slow (seconds per photo, CPU) but the reference. Returns BGR 8 bit or RGB 16 bit, as the other develops.
        /// </summary>
        public static Array DevelopBest(string path, bool sixteen, out int width, out int height)
        {
            IntPtr h = Open(path);
            try
            {
                int r = libraw_unpack(h);
                if (r != 0) throw new IOException(Error(r));
                for (int i = 0; i < 4; i++) libraw_set_user_mul(h, i, libraw_get_cam_mul(h, i));   // as dcraw -w
                libraw_set_output_bps(h, sixteen ? 16 : 8);
                libraw_set_demosaic(h, 3);   // AHD
                r = libraw_dcraw_process(h);
                if (r != 0) throw new IOException(Error(r));
                IntPtr img = libraw_dcraw_make_mem_image(h, out int err);
                if (img == IntPtr.Zero) throw new IOException(Error(err));
                try
                {
                    height = (ushort)Marshal.ReadInt16(img, 2); width = (ushort)Marshal.ReadInt16(img, 4);
                    int size = Marshal.ReadInt32(img, 12);
                    if (sixteen)
                    {
                        var px = new ushort[size / 2];
                        unsafe { fixed (ushort* p = px) Buffer.MemoryCopy((void*)(img + 16), p, size, size); }
                        return px;
                    }
                    var rgb = new byte[size];
                    Marshal.Copy(img + 16, rgb, 0, size);
                    for (int i = 0; i + 2 < size; i += 3) { byte t = rgb[i]; rgb[i] = rgb[i + 2]; rgb[i + 2] = t; }   // RGB -> BGR
                    return rgb;
                }
                finally { libraw_dcraw_clear_mem(img); }
            }
            finally { libraw_close(h); }
        }
    }
}
