using System;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DropCopy.Core.Raw
{
    public enum ConvertFormat { Jpeg, Tiff16, Png }

    /// <summary>Writes a developed photo with Windows' own codecs (WIC): JPEG, 16-bit TIFF, PNG; optionally smaller.</summary>
    public static class ImageWriter
    {
        public static string Extension(ConvertFormat f) => f == ConvertFormat.Jpeg ? ".jpg" : f == ConvertFormat.Tiff16 ? ".tif" : ".png";

        /// <summary>pixels: BGR 8 bit (byte[]) or RGB 16 bit (ushort[]).</summary>
        public static void Write(string path, Array pixels, int width, int height, ConvertFormat format, int quality, int longSide)
        {
            BitmapSource bmp = pixels is ushort[] p16
                ? BitmapSource.Create(width, height, 300, 300, PixelFormats.Rgb48, null, p16, width * 6)
                : BitmapSource.Create(width, height, 300, 300, PixelFormats.Bgr24, null, (byte[])pixels, width * 3);
            WriteBitmap(path, bmp, format, quality, longSide);
        }

        /// <summary>The camera's own JPEG: written as it is when the size is kept, else decoded, made smaller and encoded.</summary>
        public static void WriteJpegBytes(string path, byte[] jpeg, ConvertFormat format, int quality, int longSide, int width, int height)
        {
            if (format == ConvertFormat.Jpeg && (longSide <= 0 || Math.Max(width, height) <= longSide))
            {
                File.WriteAllBytes(path, jpeg);
                return;
            }
            var dec = new JpegBitmapDecoder(new MemoryStream(jpeg), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            BitmapSource bmp = dec.Frames[0];
            if (format == ConvertFormat.Tiff16) bmp = new FormatConvertedBitmap(bmp, PixelFormats.Rgb48, null, 0);
            WriteBitmap(path, bmp, format, quality, longSide);
        }

        private static void WriteBitmap(string path, BitmapSource bmp, ConvertFormat format, int quality, int longSide)
        {
            int big = Math.Max(bmp.PixelWidth, bmp.PixelHeight);
            if (longSide > 0 && big > longSide)
            {
                double s = (double)longSide / big;
                // WIC scales 48-bit RGB down to 8-bit Pbgra32; via Rgba64 it keeps floats, so 16 bits survive
                bool deep = bmp.Format.BitsPerPixel > 32;
                var src = deep ? new FormatConvertedBitmap(bmp, PixelFormats.Rgba64, null, 0) : bmp;
                var scaled = new TransformedBitmap(src, new ScaleTransform(s, s));
                RenderOptions.SetBitmapScalingMode(scaled, BitmapScalingMode.HighQuality);
                // back to plain RGB: no alpha channel in the file
                bmp = new FormatConvertedBitmap(scaled, deep ? PixelFormats.Rgb48 : PixelFormats.Bgr24, null, 0);
            }
            BitmapEncoder enc;
            switch (format)
            {
                case ConvertFormat.Tiff16: enc = new TiffBitmapEncoder { Compression = TiffCompressOption.Zip }; break;
                case ConvertFormat.Png: enc = new PngBitmapEncoder(); break;
                default: enc = new JpegBitmapEncoder { QualityLevel = Math.Max(1, Math.Min(100, quality)) }; break;
            }
            enc.Frames.Add(BitmapFrame.Create(bmp));
            using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
                enc.Save(fs);
        }
    }
}
