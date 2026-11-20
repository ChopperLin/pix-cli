"""T2.3: compare the significance part of pix-cli timing.compare with PIX's MCP tc_compare_metric ("welch-t").

  python -I compare_significance.py --pix-cli <pix-cli.exe> --capture <wpix> --mcp-copy <run-local copy.wpix> [--windows N] [--seed S]

Window pairs: the two halves of the reliable range, then N random pairs (random lengths, including very short
windows so that small and empty samples occur). Each pair is compared for every CPU PIX event (PixEventDuration),
GPU PIX event (PixGpuEventDuration) and counter (PixCounter) that PIX's metric tree lists by a unique name:
count, mean, stdDev, min, max per side, delta mean, percent change, p-value and note.
Prints one line per window pair; exit code 1 if anything differs.
"""
import argparse
import json
import math
import os
import random
import subprocess
import sys
import time

sys.dont_write_bytecode = True
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from mcp_client import McpOracle  # noqa: E402


def cli(args, op, *a):
    r = json.loads(subprocess.run([args.pix_cli, op, "--capture", args.capture, *a], capture_output=True, text=True, encoding="utf-8").stdout)
    if not r["ok"]:
        raise RuntimeError(json.dumps(r["error"]))
    return r["data"]


def cli_all(args, op, items, *a):
    out, cursor = [], None
    while True:
        d = cli(args, op, *a, "--limit", "500", *(["--cursor", cursor] if cursor else []))
        out += d[items]
        cursor = d["nextCursor"]
        if not cursor:
            return out


def close(a, b):
    if a is None or b is None:
        return a is None and b is None
    return a == b or abs(a - b) <= 1e-9 * max(1.0, abs(a), abs(b))


def side(s):
    return (s["count"], s["mean"], s["stdDev"], s["min"], s["max"])


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--pix-cli", required=True)
    ap.add_argument("--capture", required=True)
    ap.add_argument("--mcp-copy", required=True)
    ap.add_argument("--windows", type=int, default=6)
    ap.add_argument("--seed", type=int, default=1)
    args = ap.parse_args()

    mcp = McpOracle(args.mcp_copy)
    items = []
    for _ in range(60):  # the metric tree loads asynchronously after tc_open_capture
        s = mcp.tool("tc_search_metrics", {"nameFilter": "", "limit": 500})
        if isinstance(s, dict) and s.get("totalMatched"):
            items = s["items"]
            offset = len(items)
            while s.get("hasMore"):
                s = mcp.tool("tc_search_metrics", {"nameFilter": "", "limit": 500, "offset": offset})
                items += s["items"]
                offset += len(s["items"])
            break
        time.sleep(1)
    seen = {}
    for m in items:
        k = (m["universalId"]["name"], m["universalId"]["type"])
        seen[k] = seen.get(k, 0) + 1
    metrics = sorted(k for k, n in seen.items() if n == 1 and k[1] in ("PixEventDuration", "PixGpuEventDuration", "PixCounter"))
    info = cli(args, "timing.info")
    b0, b1 = info["facts"]["captureFirstReliableTime"], info["facts"]["captureStopTime"]
    mid = (b0 + b1) // 2
    pairs = [((b0, mid), (mid, b1))]
    rnd = random.Random(args.seed)
    for _ in range(args.windows):
        ln = rnd.choice([2 * 10 ** 6, 10 ** 7, 10 ** 8, 10 ** 9])
        a, b = rnd.randint(b0, b1 - ln), rnd.randint(b0, b1 - ln)
        pairs.append(((a, a + ln), (b, b + rnd.choice([ln, ln // 2]))))

    checks = diffs = 0
    for (l0, l1), (r0, r1) in pairs:
        rows = {}
        for section in ("events", "counters"):
            for r in cli_all(args, "timing.compare", section, "--section", section, "--begin-ns", str(l0), "--end-ns", str(l1),
                             "--other-begin-ns", str(r0), "--other-end-ns", str(r1), "--bins", "0"):
                if section == "events":
                    if r["significance"]["cpu"]:
                        rows[(r["name"], "PixEventDuration")] = r["significance"]["cpu"]
                    if r["significance"]["gpu"]:
                        rows[(r["name"], "PixGpuEventDuration")] = r["significance"]["gpu"]
                else:
                    rows[(r["name"], "PixCounter")] = r["significance"]
        bad = n = 0
        for name, mtype in metrics:
            t = mcp.tool("tc_compare_metric", {"metricName": name, "metricType": mtype, "leftStartMs": l0 / 1e6, "leftEndMs": l1 / 1e6,
                                               "rightStartMs": r0 / 1e6, "rightEndMs": r1 / 1e6})
            o = rows.get((name, mtype))
            if o is None:
                if t["left"]["count"] or t["right"]["count"]:
                    bad += 1
                    print(f"  DIFF {name} {mtype}: no pix-cli row, PIX counts {t['left']['count']} / {t['right']['count']}")
                continue
            n += 1
            mine = side(o["left"]) + side(o["right"]) + (o["deltaMean"], o["percentChange"], o["pValue"], o["note"])
            theirs = side(t["left"]) + side(t["right"]) + (t["delta"]["mean"], t["delta"]["percentChange"], t["significance"]["pValue"], t["significance"]["note"])
            ok = all(close(a, b) if not isinstance(a, str) and not isinstance(b, str) else a == b for a, b in zip(mine, theirs))
            if not ok:
                bad += 1
                print(f"  DIFF {name} {mtype}:\n    pix-cli {mine}\n    PIX     {theirs}")
        checks += 1
        diffs += bad > 0
        pv = sorted(v["pValue"] for v in rows.values() if v["pValue"] is not None)
        print(f"{'equal' if not bad else 'DIFF '} left [{l0}, {l1}] right [{r0}, {r1}]: {n} metrics compared, {bad} different; "
              f"p-values {len(pv)} (min {pv[0] if pv else None}), insufficient {sum(v['insufficientSamples'] for v in rows.values())}")
    mcp.close()
    print(f"window pairs {checks}, different {diffs}")
    return 1 if diffs else 0


if __name__ == "__main__":
    sys.exit(main())
