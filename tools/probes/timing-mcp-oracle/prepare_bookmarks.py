"""T2.14 fixture preparation (one-off, effectful): copy a timing capture and write bookmarks into the COPY through PIX's
own path (PixTimingCapturesMcp.exe pix_set_bookmark, which persists them with PIX's P3SCaptureUpdater).

  python -I prepare_bookmarks.py <source.wpix> <new target.wpix>

The target must not exist (never overwrites); the source is only read (copied byte for byte first, then hashed again).
Writes bookmarks on several lane types, one update (author / comment only, id kept) and one replace (range change, new id),
and prints PIX's own pix_get_bookmarks of the result. pix-cli's timing.bookmarks stays read-only; this is probe code.
"""
import hashlib
import json
import os
import shutil
import sys

sys.dont_write_bytecode = True
sys.stdout.reconfigure(encoding="utf-8")
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from mcp_client import McpOracle  # noqa: E402


def sha(p):
    h = hashlib.sha256()
    with open(p, "rb") as f:
        for b in iter(lambda: f.read(1 << 20), b""):
            h.update(b)
    return h.hexdigest()


def main():
    src, dst = sys.argv[1], os.path.abspath(sys.argv[2])
    if os.path.exists(dst):
        raise SystemExit(f"{dst} exists; refusing to overwrite")
    before = sha(src)
    shutil.copyfile(src, dst)
    mcp = McpOracle(dst)
    set_ = lambda **a: mcp.tool("pix_set_bookmark", a)  # noqa: E731
    main_thread = (31176 << 32) | 47032   # fixture-timing.wpix: d3d12-fixture.exe main thread
    made = [
        set_(name="pix-cli", description="CpuFrame on the main thread", startMs=500.0, endMs=507.25, locationType="cpu_thread", locationId=main_thread),
        set_(name="pix-cli", description="core 16 busy", startMs=1200.5, endMs=1300.0, locationType="cpu_core", locationId=16),
        set_(name="agent", description="GPU queue frame", startMs=2000.0, endMs=2006.5, locationType="api_queue", locationId=1),
        set_(name="agent", description="VSync lane", startMs=2500.0, endMs=2500.0, locationType="custom_data", locationId=1),
        set_(name="", description="", startMs=3000.123456, endMs=2999.0, locationType="metrics_view", locationId=0),
        set_(name="Ünïcødé ✓", description="line one\nline two, \"quoted\"", startMs=100.0, endMs=150.0, locationType="memory_usage", locationId=7),
    ]
    upd = set_(id=made[1]["id"], name="pix-cli (edited)", description="core 16 busy, renamed", startMs=1200.5, endMs=1300.0, locationType="cpu_core", locationId=16)
    rep = set_(id=made[2]["id"], name="agent", description="GPU queue frame, moved", startMs=2100.0, endMs=2106.5, locationType="api_queue", locationId=1)
    got = mcp.tool("pix_get_bookmarks", {})
    mcp.close()
    after = sha(src)
    print(json.dumps({"source": src, "sourceSha256Before": before, "sourceSha256After": after, "target": dst, "targetSha256": sha(dst),
                      "created": made, "updated": upd, "replaced": rep, "pixGetBookmarks": got}, indent=1, ensure_ascii=False))
    return 0 if before == after else 1


if __name__ == "__main__":
    sys.exit(main())
