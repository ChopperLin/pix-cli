"""Deterministic file-I/O and memory oracle for PIX timing captures (Windows, CPython 3.10+).

Launched by pixtool as the timing-capture target (command line: docs/survey.md, "Batch E"). One named thread
("OracleWorker") repeats the same round every 100 ms for --seconds:

  file I/O (unbuffered, one ReadFile/WriteFile per call) on <dir>/oracle-io.bin:
      create/truncate, write 65536 bytes at offset 0, read 4096 bytes at offset 8192,
      read 512 bytes at offset 60000, close
  VirtualAlloc 1 MiB (MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE), touch it, VirtualFree (MEM_RELEASE)
  HeapAlloc 12345 bytes and 777 bytes on a private heap, HeapFree both

So every complete round inside a capture yields exactly these operations, sizes and offsets.
The script writes only below <dir>.
"""
import ctypes
import ctypes.wintypes as wt
import os
import sys
import time

k32 = ctypes.WinDLL("kernel32", use_last_error=True)
k32.VirtualAlloc.restype = ctypes.c_void_p
k32.VirtualAlloc.argtypes = [ctypes.c_void_p, ctypes.c_size_t, wt.DWORD, wt.DWORD]
k32.VirtualFree.argtypes = [ctypes.c_void_p, ctypes.c_size_t, wt.DWORD]
k32.HeapCreate.restype = wt.HANDLE
k32.HeapCreate.argtypes = [wt.DWORD, ctypes.c_size_t, ctypes.c_size_t]
k32.HeapAlloc.restype = ctypes.c_void_p
k32.HeapAlloc.argtypes = [wt.HANDLE, wt.DWORD, ctypes.c_size_t]
k32.HeapFree.argtypes = [wt.HANDLE, wt.DWORD, ctypes.c_void_p]
k32.GetCurrentThread.restype = wt.HANDLE
k32.SetThreadDescription.argtypes = [wt.HANDLE, wt.LPCWSTR]

MEM_COMMIT, MEM_RESERVE, MEM_RELEASE, PAGE_READWRITE = 0x1000, 0x2000, 0x8000, 0x04
VIRTUAL_BYTES = 1 << 20
HEAP_SIZES = (12345, 777)
WRITE_BYTES = 65536
READS = ((8192, 4096), (60000, 512))


def round_once(path, heap, payload):
    fd = os.open(path, os.O_RDWR | os.O_CREAT | os.O_TRUNC | os.O_BINARY)
    try:
        os.write(fd, payload)
        for offset, size in READS:
            os.lseek(fd, offset, os.SEEK_SET)
            os.read(fd, size)
    finally:
        os.close(fd)
    p = k32.VirtualAlloc(None, VIRTUAL_BYTES, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE)
    if not p:
        raise OSError(ctypes.get_last_error(), "VirtualAlloc")
    ctypes.memset(p, 0xAB, VIRTUAL_BYTES)
    k32.VirtualFree(p, 0, MEM_RELEASE)
    blocks = [k32.HeapAlloc(heap, 0, n) for n in HEAP_SIZES]
    for b in blocks:
        k32.HeapFree(heap, 0, b)


def main():
    out_dir = sys.argv[1] if len(sys.argv) > 1 else os.getcwd()
    seconds = float(sys.argv[2]) if len(sys.argv) > 2 else 8.0
    k32.SetThreadDescription(k32.GetCurrentThread(), "OracleWorker")
    heap = k32.HeapCreate(0, 0, 0)
    payload = bytes(i & 0xFF for i in range(WRITE_BYTES))
    path = os.path.join(out_dir, "oracle-io.bin")
    deadline = time.perf_counter() + seconds
    rounds = 0
    while time.perf_counter() < deadline:
        round_once(path, heap, payload)
        rounds += 1
        time.sleep(0.1)
    with open(os.path.join(out_dir, "oracle-rounds.txt"), "w", encoding="ascii") as f:
        f.write(f"{rounds}\n")


if __name__ == "__main__":
    main()
