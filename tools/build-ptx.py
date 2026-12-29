"""Compile src/DropCopy/Core/Raw/develop.cu to develop.ptx (embedded in DropCopy.exe).

Needs NVRTC once, on the machine that builds: here it comes with CuPy (pip install cupy-cuda13x).
The PTX header is lowered to ISA 7.0 / sm_52 so that older drivers (R450+) and cards from Maxwell on can JIT it;
the kernel uses nothing newer. Run: python tools/build-ptx.py
"""
import os, re
from cupy_backends.cuda.libs import nvrtc

here = os.path.dirname(os.path.abspath(__file__))
cu = os.path.join(here, '..', 'src', 'DropCopy', 'Core', 'Raw', 'develop.cu')
src = open(cu, encoding='utf-8').read()
prog = nvrtc.createProgram(src, 'develop.cu', [], [])
try:
    nvrtc.compileProgram(prog, ['-arch=compute_75', '--use_fast_math'])
except Exception:
    print(nvrtc.getProgramLog(prog)); raise
ptx = nvrtc.getPTX(prog)
if isinstance(ptx, bytes):
    ptx = ptx.decode().rstrip('\x00')
ptx = re.sub(r'^\.version \d+\.\d+', '.version 7.0', ptx, flags=re.M)
ptx = re.sub(r'^\.target sm_\d+', '.target sm_52', ptx, flags=re.M)
out = os.path.join(os.path.dirname(cu), 'develop.ptx')
open(out, 'w', newline='\n').write(ptx)
print('PTX written:', out, len(ptx), 'bytes')
