"""T2.14: compare pix-cli timing.bookmarks with PIX's MCP pix_get_bookmarks.

  python -I compare_bookmarks.py --pix-cli <pix-cli.exe> --capture <wpix> --mcp-copy <run-local copy.wpix>

Every bookmark: id, author (MCP name), comment (MCP description), start / end ns, lane type and id, effective viewport.
Exit code 1 if anything differs.
"""
import argparse
import json
import os
import subprocess
import sys

sys.dont_write_bytecode = True
sys.stdout.reconfigure(encoding="utf-8")
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from mcp_client import McpOracle  # noqa: E402


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--pix-cli", required=True)
    ap.add_argument("--capture", required=True)
    ap.add_argument("--mcp-copy", required=True)
    args = ap.parse_args()
    ours, cursor = [], None
    while True:
        r = json.loads(subprocess.run([args.pix_cli, "timing.bookmarks", "--capture", args.capture, "--limit", "500", *(["--cursor", cursor] if cursor else [])],
                                      capture_output=True, text=True, encoding="utf-8").stdout)
        d = r["data"]
        ours += d["bookmarks"]
        cursor = d["nextCursor"]
        if not cursor:
            break
    mcp = McpOracle(args.mcp_copy)
    theirs = mcp.tool("pix_get_bookmarks", {})
    mcp.close()
    diffs = 0
    if theirs["totalCount"] != len(ours):
        diffs += 1
        print(f"DIFF count pix-cli {len(ours)} PIX {theirs['totalCount']}")
    for a, b in zip(ours, theirs["items"]):
        mine = (a["id"], a["author"], a["comment"], a["startNs"], a["endNs"], a["lane"]["type"], a["lane"]["locationId"], a["viewport"]["startNs"] / 1e6, a["viewport"]["endNs"] / 1e6)
        pix = (b["id"], b["name"], b["description"], b["startTimeNs"], b["endTimeNs"], b["locationType"], b["locationId"], b["startViewportMs"], b["endViewportMs"])
        same = mine == pix
        diffs += not same
        print(("equal " if same else "DIFF  ") + json.dumps(mine, ensure_ascii=False) + ("" if same else "  PIX " + json.dumps(pix, ensure_ascii=False)))
    print(f"bookmarks {len(ours)}, PIX {theirs['totalCount']}, different {diffs}, pix-cli state {d['state']}")
    return 1 if diffs else 0


if __name__ == "__main__":
    sys.exit(main())
