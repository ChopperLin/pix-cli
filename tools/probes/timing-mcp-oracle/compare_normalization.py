"""T2.10: compare pix-cli timing.normalization --view executions with PIX's own PixEventNormalizedExecution metric.

  python -I compare_normalization.py --pix-cli <pix-cli.exe> --capture <wpix> --mcp-copy <run-local copy.wpix> [--per-event N]

For every CPU PIX event of the title process: the aggregate (count, sum, min, max, average) over the reliable
range and over the whole capture (which includes executions before the first delivered-performance point), and
per execution (MCP tc_query_metric_value on [begin, begin] of the execution: PIX's value for that execution,
or count 0 when PIX leaves it out as unavailable). --per-event limits the per-execution checks (0 = all).
Prints one line per check; exit code 1 if anything differs.
"""
import argparse
import json
import os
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
    out, cursor, d = [], None, None
    while True:
        d = cli(args, op, *a, "--limit", "500", *(["--cursor", cursor] if cursor else []))
        out += d[items]
        cursor = d["nextCursor"]
        if not cursor:
            return out, d


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--pix-cli", required=True)
    ap.add_argument("--capture", required=True)
    ap.add_argument("--mcp-copy", required=True)
    ap.add_argument("--per-event", type=int, default=0)
    args = ap.parse_args()

    mcp = McpOracle(args.mcp_copy)
    for _ in range(60):  # the metric tree loads asynchronously after tc_open_capture
        s = mcp.tool("tc_search_metrics", {"nameFilter": "", "limit": 1})
        if isinstance(s, dict) and s.get("totalMatched"):
            break
        time.sleep(1)
    names = {m["universalId"]["name"] for m in mcp.tool("tc_search_metrics", {"nameFilter": "", "limit": 500})["items"]
             if m["universalId"]["type"] == "PixEventDuration" and m.get("isTitleProcess")}  # CPU PIX events (the normalized metric is resolved by name)
    info = cli(args, "timing.info")
    end_all = info["facts"]["captureLastEventTime"]
    diffs = checks = 0
    summary = cli(args, "timing.normalization", "--limit", "1")["normalization"]
    print("normalization:", summary["state"], summary["model"], summary["reference"])
    for name in sorted(names):
        for label, rng, mcp_rng in (("reliable", [], {}), ("all", ["--range", "all"], {"startMs": 0, "endMs": end_all / 1e6})):
            ex, d = cli_all(args, "timing.normalization", "executions", "--view", "executions", "--event-name", name, *rng)
            theirs = mcp.tool("tc_query_metric_value", {"metricName": name, "metricType": "PixEventNormalizedExecution", **mcp_rng})
            m = d["metric"]
            ours = (m["count"], m["sum"], m["min"], m["max"], m["average"])
            th = (theirs["count"], theirs["sum"], theirs["min"], theirs["max"], theirs["average"])
            if theirs["count"] == 0:
                th = (0, None, None, None, None)
            ok = ours[0] == th[0] and (ours[0] == 0 or all(abs(a - b) <= 1e-6 * max(1, abs(b)) for a, b in zip(ours[1:], th[1:])))
            checks += 1
            diffs += not ok
            print(f"{'equal' if ok else 'DIFF '} {name} [{label}] aggregate pix-cli {ours} PIX {th}; unavailable {d['unavailableByReason']}")
            if label != "all":
                continue
            sel = ex
            if args.per_event and len(ex) > args.per_event:
                step = len(ex) / args.per_event
                sel = [ex[int(i * step)] for i in range(args.per_event)]
            bad = 0
            for x in sel:
                t = mcp.tool("tc_query_metric_value", {"metricName": name, "metricType": "PixEventNormalizedExecution",
                                                       "startMs": x["beginNs"] / 1e6, "endMs": x["beginNs"] / 1e6})
                want = None if t["count"] == 0 else t["sum"]
                if t["count"] > 1 or want != x["normalizedExecutionNs"]:
                    bad += 1
                    print(f"  DIFF {name} execution {x['executionRowId']} @{x['beginNs']}: pix-cli {x['normalizedExecutionNs']} ({x['state']} {x['unavailableReason']}), PIX {want} (count {t['count']})")
            checks += 1
            diffs += bad > 0
            print(f"{'equal' if not bad else 'DIFF '} {name} per execution: {len(sel) - bad} / {len(sel)} equal")
    mcp.close()
    print(f"checks {checks}, different {diffs}")
    return 1 if diffs else 0


if __name__ == "__main__":
    sys.exit(main())
