// RAW develop on the graphics card. Compiled to PTX by tools/build-ptx.py; the PTX goes into DropCopy.exe and
// the NVIDIA driver turns it into code for whatever card it finds, so no CUDA toolkit is needed on the PC.
//
// raw:  one value per photosite, black level already subtracted (LibRaw), width x height
// pat:  colour of the four sites of a 2x2 block (0 red, 1 green, 2 blue), index (y&1)*2 + (x&1)
// out:  8 bits BGR (bits 8) or 16 bits RGB (bits 16), turned by flip (LibRaw: 0, 3 = 180, 5 = 90 left, 6 = 90 right)
// The same steps as CpuDevelop.cs: change one, change both.

__device__ __forceinline__ float site(const unsigned short* raw, int H, int W, int y, int x,
                                      const int* pat, float scale, const float* wb)
{
    y = y < 0 ? -y : (y >= H ? 2 * H - 2 - y : y);
    x = x < 0 ? -x : (x >= W ? 2 * W - 2 - x : x);
    int c = pat[(y & 1) * 2 + (x & 1)];
    return fminf(raw[y * W + x] * scale * wb[c], 1.f);
}

__device__ __forceinline__ float to_srgb(float t)
{
    t = fminf(fmaxf(t, 0.f), 1.f);
    return t <= 0.0031308f ? 12.92f * t : 1.055f * powf(t, 1.f / 2.4f) - 0.055f;
}

extern "C" __global__ void develop(const unsigned short* raw, void* out, int W, int H, const int* pat,
                                   float scale, const float* wb, const float* m, int flip, int bits)
{
    bool swap = flip == 5 || flip == 6;
    int OW = swap ? H : W, OH = swap ? W : H;
    int ox = blockIdx.x * blockDim.x + threadIdx.x, oy = blockIdx.y * blockDim.y + threadIdx.y;
    if (ox >= OW || oy >= OH) return;
    int x, y;
    if (flip == 3)      { x = W - 1 - ox; y = H - 1 - oy; }
    else if (flip == 5) { x = W - 1 - oy; y = ox; }
    else if (flip == 6) { x = oy;         y = H - 1 - ox; }
    else                { x = ox;         y = oy; }

#define P(yy, xx) site(raw, H, W, (yy), (xx), pat, scale, wb)
    int c = pat[(y & 1) * 2 + (x & 1)];
    float v = P(y, x);
    float n2 = P(y - 2, x) + P(y + 2, x), w2 = P(y, x - 2) + P(y, x + 2);
    float n1 = P(y - 1, x) + P(y + 1, x), w1 = P(y, x - 1) + P(y, x + 1);
    float d1 = P(y - 1, x - 1) + P(y - 1, x + 1) + P(y + 1, x - 1) + P(y + 1, x + 1);
    // Malvar-He-Cutler: linear 5x5, sharp and without the zippers of plain bilinear
    float gAtRB = (4 * v + 2 * (n1 + w1) - (n2 + w2)) / 8;
    float rbRow = (5 * v + 4 * w1 - w2 - d1 + 0.5f * n2) / 8;
    float rbCol = (5 * v + 4 * n1 - n2 - d1 + 0.5f * w2) / 8;
    float rbDiag = (6 * v + 2 * d1 - 1.5f * (n2 + w2)) / 8;
    float r, g, b;
    if (c == 1) {
        g = v;
        if (pat[(y & 1) * 2 + ((x + 1) & 1)] == 0) { r = rbRow; b = rbCol; } else { b = rbRow; r = rbCol; }
    } else if (c == 0) { r = v; g = gAtRB; b = rbDiag; }
    else               { b = v; g = gAtRB; r = rbDiag; }

    float R = to_srgb(m[0] * r + m[1] * g + m[2] * b);
    float G = to_srgb(m[3] * r + m[4] * g + m[5] * b);
    float B = to_srgb(m[6] * r + m[7] * g + m[8] * b);
    long k = ((long)oy * OW + ox) * 3;
    if (bits == 16) {
        unsigned short* o = (unsigned short*)out;
        o[k] = (unsigned short)(R * 65535.f + .5f); o[k + 1] = (unsigned short)(G * 65535.f + .5f); o[k + 2] = (unsigned short)(B * 65535.f + .5f);
    } else {
        unsigned char* o = (unsigned char*)out;
        o[k] = (unsigned char)(B * 255.f + .5f); o[k + 1] = (unsigned char)(G * 255.f + .5f); o[k + 2] = (unsigned char)(R * 255.f + .5f);
    }
}
