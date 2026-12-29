using System;
using System.Threading.Tasks;

namespace DropCopy.Core.Raw
{
    /// <summary>
    /// The develop of develop.cu on the CPU, for PCs without an NVIDIA card: the same steps, so a photo looks the
    /// same whichever did it. All cores, row by row. Change one, change both.
    /// </summary>
    public static class CpuDevelop
    {
        private static readonly float[] Srgb8 = Table(255f), Srgb16 = Table(65535f);

        private static float[] Table(float top)
        {
            var t = new float[4097];
            for (int i = 0; i <= 4096; i++)
            {
                double v = i / 4096.0;
                v = v <= 0.0031308 ? 12.92 * v : 1.055 * Math.Pow(v, 1 / 2.4) - 0.055;
                t[i] = (float)(v * top + 0.5);
            }
            return t;
        }

        public static Array Develop(RawFrame f, bool sixteen)
        {
            int W = f.Width, H = f.Height, OW = f.OutWidth, OH = f.OutHeight, flip = f.Flip;
            ushort[] raw = f.Data;
            int[] pat = f.Pattern;
            float scale = f.Scale;
            float[] wb = f.WhiteBalance, m = f.CamToSrgb, lut = sixteen ? Srgb16 : Srgb8;
            byte[] out8 = sixteen ? null : new byte[(long)OW * OH * 3];
            ushort[] out16 = sixteen ? new ushort[(long)OW * OH * 3] : null;

            float P(int y, int x)
            {
                y = y < 0 ? -y : (y >= H ? 2 * H - 2 - y : y);
                x = x < 0 ? -x : (x >= W ? 2 * W - 2 - x : x);
                float v = raw[(long)y * W + x] * scale * wb[pat[(y & 1) * 2 + (x & 1)]];
                return v > 1f ? 1f : v;
            }
            float L(float t) => lut[t <= 0 ? 0 : t >= 1 ? 4096 : (int)(t * 4096f + 0.5f)];

            Parallel.For(0, OH, oy =>
            {
                for (int ox = 0; ox < OW; ox++)
                {
                    int x, y;
                    if (flip == 3) { x = W - 1 - ox; y = H - 1 - oy; }
                    else if (flip == 5) { x = W - 1 - oy; y = ox; }
                    else if (flip == 6) { x = oy; y = H - 1 - ox; }
                    else { x = ox; y = oy; }
                    int c = pat[(y & 1) * 2 + (x & 1)];
                    float v = P(y, x);
                    float n2 = P(y - 2, x) + P(y + 2, x), w2 = P(y, x - 2) + P(y, x + 2);
                    float n1 = P(y - 1, x) + P(y + 1, x), w1 = P(y, x - 1) + P(y, x + 1);
                    float d1 = P(y - 1, x - 1) + P(y - 1, x + 1) + P(y + 1, x - 1) + P(y + 1, x + 1);
                    float r, g, b;
                    if (c == 1)
                    {
                        g = v;
                        float row = (5 * v + 4 * w1 - w2 - d1 + 0.5f * n2) / 8, col = (5 * v + 4 * n1 - n2 - d1 + 0.5f * w2) / 8;
                        if (pat[(y & 1) * 2 + ((x + 1) & 1)] == 0) { r = row; b = col; } else { b = row; r = col; }
                    }
                    else
                    {
                        float gg = (4 * v + 2 * (n1 + w1) - (n2 + w2)) / 8, diag = (6 * v + 2 * d1 - 1.5f * (n2 + w2)) / 8;
                        if (c == 0) { r = v; g = gg; b = diag; } else { b = v; g = gg; r = diag; }
                    }
                    float R = L(m[0] * r + m[1] * g + m[2] * b), G = L(m[3] * r + m[4] * g + m[5] * b), B = L(m[6] * r + m[7] * g + m[8] * b);
                    long k = ((long)oy * OW + ox) * 3;
                    if (sixteen) { out16[k] = (ushort)R; out16[k + 1] = (ushort)G; out16[k + 2] = (ushort)B; }
                    else { out8[k] = (byte)B; out8[k + 1] = (byte)G; out8[k + 2] = (byte)R; }
                }
            });
            return sixteen ? (Array)out16 : out8;
        }
    }
}
