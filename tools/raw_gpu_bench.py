"""RAW -> JPEG speed: LibRaw on the CPU (as GALERIA) against a GPU prototype (rawpy unpack + CuPy demosaic + nvJPEG).

python bench_raw.py <folder of RAW> <out folder>
"""
import os, sys, time, subprocess, threading, queue
from concurrent.futures import ThreadPoolExecutor

SRC, OUT = sys.argv[1], sys.argv[2]
G = r'C:\XAMPP\htdocs\GALERIA'
files = sorted(os.path.join(SRC, f) for f in os.listdir(SRC) if f.lower().endswith(('.dng', '.cr3', '.cr2', '.nef', '.arw')))
os.makedirs(OUT, exist_ok=True)
mb = sum(os.path.getsize(f) for f in files) / 2**20
print(f'{len(files)} files, {mb:.0f} MB', flush=True)


def cpu_one(f, tag):
    out = os.path.join(OUT, f'{tag}_{os.path.basename(f)}.jpg')
    cmd = f'"{G}\\dcraw_emu.exe" -w -Z - "{f}" | "{G}\\ffmpeg.exe" -v error -y -f ppm_pipe -i - -q:v 2 "{out}"'
    subprocess.run(cmd, shell=True, check=True)


def cpu(parallel):
    t = time.time()
    with ThreadPoolExecutor(parallel) as ex:
        list(ex.map(lambda f: cpu_one(f, f'cpu{parallel}'), files))
    dt = time.time() - t
    print(f'CPU LibRaw+ffmpeg, {parallel} at once: {dt:.1f} s, {len(files)/dt:.2f} photos/s', flush=True)


# ---------------------------------------------------------------- GPU
import numpy as np
import rawpy, cupy as cp
from nvidia import nvimgcodec

# Malvar-He-Cutler 5x5 kernels (x1/8)
K_G_AT_RB = np.array([[0,0,-1,0,0],[0,0,2,0,0],[-1,2,4,2,-1],[0,0,2,0,0],[0,0,-1,0,0]], np.float32) / 8
K_RB_AT_G_ROW = np.array([[0,0,.5,0,0],[0,-1,0,-1,0],[-1,4,5,4,-1],[0,-1,0,-1,0],[0,0,.5,0,0]], np.float32) / 8
K_RB_AT_G_COL = K_RB_AT_G_ROW.T.copy()
K_RB_AT_BR = np.array([[0,0,-1.5,0,0],[0,2,0,2,0],[-1.5,0,6,0,-1.5],[0,2,0,2,0],[0,0,-1.5,0,0]], np.float32) / 8
from cupyx.scipy.ndimage import convolve
KS = [cp.asarray(k) for k in (K_G_AT_RB, K_RB_AT_G_ROW, K_RB_AT_G_COL, K_RB_AT_BR)]


def srgb(x):
    return cp.where(x <= 0.0031308, 12.92 * x, 1.055 * cp.power(x, 1 / 2.4) - 0.055)


DEV = cp.RawKernel(r'''
__device__ __forceinline__ float px(const unsigned short* raw, int H, int W, int y, int x,
    const int* pat, const float* blk, float scale, const float* wb)
{
    y = y < 0 ? -y : (y >= H ? 2*H-2-y : y);
    x = x < 0 ? -x : (x >= W ? 2*W-2-x : x);
    int c = pat[(y&1)*2 + (x&1)];
    return fminf(fmaxf((raw[y*W+x] - blk[c]) * scale * wb[c], 0.f), 1.f);
}
extern "C" __global__ void dev(const unsigned short* raw, unsigned char* out, int H, int W,
    const int* pat, const float* blk, float scale, const float* wb, const float* m)
{
    int x = blockIdx.x * blockDim.x + threadIdx.x, y = blockIdx.y * blockDim.y + threadIdx.y;
    if (x >= W || y >= H) return;
    #define P(yy, xx) px(raw, H, W, (yy), (xx), pat, blk, scale, wb)
    int c = pat[(y&1)*2 + (x&1)];                 // 0 R, 1 G, 2 B
    float v = P(y, x);
    float n2 = P(y-2,x) + P(y+2,x), w2 = P(y,x-2) + P(y,x+2);
    float n1 = P(y-1,x) + P(y+1,x), w1 = P(y,x-1) + P(y,x+1);
    float d1 = P(y-1,x-1) + P(y-1,x+1) + P(y+1,x-1) + P(y+1,x+1);
    float r, g, b;
    // Malvar-He-Cutler
    float gAtRB  = (4*v + 2*(n1+w1) - (n2+w2)) / 8;
    float rbRow  = (5*v + 4*w1 - (w2) - d1 + 0.5f*(n2)) / 8;   // colour of the row's other sites
    float rbCol  = (5*v + 4*n1 - (n2) - d1 + 0.5f*(w2)) / 8;
    float rbDiag = (6*v + 2*d1 - 1.5f*(n2+w2)) / 8;
    if (c == 1) {
        int rowc = pat[(y&1)*2 + ((x+1)&1)];        // red or blue beside this green in its row
        g = v;
        if (rowc == 0) { r = rbRow; b = rbCol; } else { b = rbRow; r = rbCol; }
    } else if (c == 0) { r = v; g = gAtRB; b = rbDiag; }
    else               { b = v; g = gAtRB; r = rbDiag; }
    float o[3];
    for (int i = 0; i < 3; i++) {
        float t = fminf(fmaxf(m[i*3]*r + m[i*3+1]*g + m[i*3+2]*b, 0.f), 1.f);
        t = t <= 0.0031308f ? 12.92f*t : 1.055f*powf(t, 1.f/2.4f) - 0.055f;
        o[i] = t;
    }
    int k = (y*W + x) * 3;
    out[k] = (unsigned char)(o[0]*255.f + .5f); out[k+1] = (unsigned char)(o[1]*255.f + .5f); out[k+2] = (unsigned char)(o[2]*255.f + .5f);
}
''', 'dev')


T_UP = 0

XYZ_FROM_SRGB = np.array([[0.4124564, 0.3575761, 0.1804375], [0.2126729, 0.7151522, 0.0721750], [0.0193339, 0.1191920, 0.9503041]], np.float32)


def cam_to_srgb(r):
    m = np.array(r.color_matrix, np.float32)[:, :3]
    if np.abs(m).sum() > 0:
        return m.copy()
    # as dcraw: camera-from-sRGB = camera-from-XYZ x XYZ-from-sRGB, rows normalised to 1, then inverted
    cam = np.array(r.rgb_xyz_matrix, np.float32)[:3] @ XYZ_FROM_SRGB
    cam /= cam.sum(1, keepdims=True)
    return np.linalg.inv(cam).astype(np.float32)

def gpu_develop(r):
    t0 = time.time(); host = r.raw_image_visible; global T_UP; raw = cp.asarray(host); T_UP += time.time() - t0
    H, W = raw.shape
    pat = np.array(r.raw_pattern[:2, :2]).flatten(); pat = np.where(pat == 3, 1, pat).astype(np.int32)
    blk = np.array(r.black_level_per_channel[:3], np.float32)
    wb = np.array(r.camera_whitebalance[:3], np.float32); wb /= wb[1]
    m = cam_to_srgb(r)
    out = cp.empty((H, W, 3), cp.uint8)
    DEV(((W + 31) // 32, (H + 7) // 8), (32, 8),
        (raw, out, np.int32(H), np.int32(W), cp.asarray(pat), cp.asarray(blk), np.float32(1 / (r.white_level - blk.mean())),
         cp.asarray(wb), cp.asarray(m)))
    return out

def unpack(f):
    r = rawpy.imread(f)
    r.raw_image_visible   # LibRaw reads and unpacks the sensor data here, on the reader thread
    return r


def gpu():
    enc = nvimgcodec.Encoder()
    params = nvimgcodec.EncodeParams(quality_type=nvimgcodec.QualityType.QUALITY, quality_value=95)
    q = queue.Queue(4)

    def reader():   # LibRaw unpack on the CPU, in parallel with the GPU work
        with ThreadPoolExecutor(4) as ex:
            for r in ex.map(lambda f: (f, unpack(f)), files):
                q.put(r)
        q.put(None)

    t = time.time(); tu = tg = te = 0
    threading.Thread(target=reader, daemon=True).start()
    while True:
        t0 = time.time(); item = q.get(); tu += time.time() - t0
        if item is None:
            break
        f, r = item
        t1 = time.time(); img = gpu_develop(r); cp.cuda.Device().synchronize(); tg += time.time() - t1
        t2 = time.time()
        data = enc.encode(nvimgcodec.as_image(img), 'jpeg', params=params)
        with open(os.path.join(OUT, f'gpu_{os.path.basename(f)}.jpg'), 'wb') as fh:
            fh.write(bytes(data))
        te += time.time() - t2
        r.close()
    dt = time.time() - t
    print(f'GPU prototype (copy to card {T_UP:.1f} s): {dt:.1f} s, {len(files)/dt:.2f} photos/s '
          f'(waiting for LibRaw unpack {tu:.1f} s, GPU develop {tg:.1f} s, nvJPEG+write {te:.1f} s)', flush=True)


which = sys.argv[3] if len(sys.argv) > 3 else 'all'
if which in ('all', 'gpu'):
    gpu_develop(rawpy.imread(files[0]))  # warm-up: kernels compile once
    gpu()
if which in ('all', 'cpu'):
    cpu(1 if len(files) <= 4 else 6)
print('DONE', flush=True)
