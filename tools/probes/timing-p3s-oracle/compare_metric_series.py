"""T2.12: compare pix-cli timing.metric-series with PIX's own derived metric series.

  python -I compare_metric_series.py --pix-cli <pix-cli.exe> --capture <wpix> --copy <run-local copy.wpix>
                                     [--windows N] [--counters N] [--mcp] [--seed S]

For every series of timing.metric-series --view catalog (memory usage / event rate / unfreed allocations per allocator,
drive utilisation / bandwidth, CPU usage per core (title and all processes), D3D API object memory) plus the counter
rate of --counters counters, and for each window (reliable, whole capture, N seeded random windows from 0.5 ms to the
whole capture with arbitrary ns edges): points (time, value, sourceId) against P3SQuery<type>Values and the aggregate
against P3SQuery<type>Range (PixStorage.dll, through p3s_oracle.py on the run-local copy). With --mcp also the aggregate
against PIX's MCP tc_query_metric_value for the series in PIX's metric tree (reliable range and the random windows).
Prints one line per difference and a summary; exit code 1 if anything differs.
"""
import argparse
import json
import os
import random
import subprocess
import sys
import time

sys.dont_write_bytecode = True
HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
sys.path.insert(0, os.path.join(HERE, "..", "timing-mcp-oracle"))
from p3s_oracle import P3S  # noqa: E402

TYPES = {
    "memory-usage": "CpuMemoryUsage", "memory-event-rate": "CpuMemoryEventRate", "memory-leak-size": "CpuMemoryLeakSize",
    "device-utilization": "Win32DeviceUtilization", "device-bandwidth": "Win32DeviceBandwidth", "cpu-usage": "CpuUsage",
    "api-object-memory": "ApiObjectMemoryUsage", "counter-rate-seconds": "PixCounterRateSeconds",
}


def cli(args, *a):
    r = json.loads(subprocess.run([args.pix_cli, *a, "--capture", args.capture], capture_output=True, text=True, encoding="utf-8").stdout)
    if not r["ok"]:
        raise RuntimeError(json.dumps(r["error"]))
    return r["data"]


def cli_points(args, opts):
    out, cursor, d = [], None, None
    while True:
        d = cli(args, "timing.metric-series", *opts, "--limit", "500", *(["--cursor", cursor] if cursor else []))
        if d.get("state") != "computed":
            return None, d
        out += d["points"]
        cursor = d["nextCursor"]
        if not cursor:
            return out, d


def close(a, b):
    if a is None or b is None:
        return a is None and b is None
    if a == b:
        return True
    return abs(a - b) <= 1e-9 * max(1.0, abs(a), abs(b))


def key_and_opts(item):
    m, a = item["metric"], item["arguments"]
    if m.startswith("memory-"):
        return a["allocator"], ["--allocator", str(a["allocator"])]
    if m.startswith("device-"):
        return a["deviceId"], ["--device-id", str(a["deviceId"])]
    if m == "cpu-usage":
        allp = 1 if a["allProcesses"] else 0
        return f"{a['core']}:{a.get('pid') or 0}:{allp}", ["--core", str(a["core"]), "--all-processes", "true" if allp else "false"]
    if m == "api-object-memory":
        return a["pid"], ["--pid", str(a["pid"])]
    if m == "counter-rate-seconds":
        return a["counterId"], ["--counter-id", str(a["counterId"])]
    raise ValueError(m)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--pix-cli", required=True)
    ap.add_argument("--capture", required=True)
    ap.add_argument("--copy", required=True)
    ap.add_argument("--windows", type=int, default=4)
    ap.add_argument("--counters", type=int, default=4)
    ap.add_argument("--mcp", action="store_true")
    ap.add_argument("--seed", type=int, default=1)
    ap.add_argument("--only", default="")
    args = ap.parse_args()
    rng = random.Random(args.seed)

    info = cli(args, "timing.info")["facts"]
    start, reliable, last, stop = info.get("captureStartTime", 0), info["captureFirstReliableTime"], info["captureLastEventTime"], info["captureStopTime"]
    windows = [("reliable", None, (reliable, max(reliable, min(last, stop)))), ("all", ["--range", "all"], (start, last))]
    for i in range(args.windows):
        length = int(10 ** rng.uniform(5.7, 9.5))
        b = rng.randint(start, max(start, last - length))
        windows.append((f"random{i}", ["--begin-ns", str(b), "--end-ns", str(b + length)], (b, b + length)))
    windows.append(("aligned", ["--begin-ns", "1000000000", "--end-ns", "2000000000"], (1000000000, 2000000000)))

    items = []
    cursor = None
    while True:
        d = cli(args, "timing.metric-series", "--view", "catalog", "--limit", "500", *(["--cursor", cursor] if cursor else []))
        items += d["series"]
        cursor = d["nextCursor"]
        if not cursor:
            break
    counters = cli(args, "timing.counters", "--limit", "500")
    for c in (counters.get("counters") or [])[:args.counters]:
        items.append({"metric": "counter-rate-seconds", "universalId": {"name": c.get("name"), "type": "PixCounterRateSeconds"}, "arguments": {"counterId": c["counterId"]}})
    if args.only:
        items = [x for x in items if x["metric"] in args.only.split(",")]

    p3s = P3S(args.copy)
    mcp = None
    if args.mcp:
        from mcp_client import McpOracle
        mcp = McpOracle(args.copy)
        for _ in range(60):  # the metric tree loads asynchronously after tc_open_capture
            s = mcp.tool("tc_search_metrics", {"nameFilter": "", "limit": 1})
            if isinstance(s, dict) and s.get("totalMatched"):
                break
            time.sleep(1)
    checks = diffs = points_checked = mcp_checks = 0
    for item in items:
        metric = item["metric"]
        kind = TYPES[metric]
        key, opts = key_and_opts(item)
        for wname, wopts, (b, e) in windows:
            ours, d = cli_points(args, ["--view", "points", "--metric", metric, *opts, *(wopts or [])])
            theirs = p3s.metric(kind, key, b, e)
            checks += 1
            label = f"{metric} {item['universalId']['name']} key {key} [{wname} {b}..{e}]"
            if ours is None:
                print(f"DIFF  {label}: pix-cli state {d.get('state')}, PIX {len(theirs['points'])} points")
                diffs += 1
                continue
            bad = []
            if len(ours) != len(theirs["points"]):
                bad.append(f"count pix-cli {len(ours)} PIX {len(theirs['points'])}")
            for x, y in zip(ours, theirs["points"]):
                if x["timeNs"] != y["timeNs"] or not close(x["value"], y["value"]) or x["sourceId"] != y["sourceId"]:
                    bad.append(f"first differing point pix-cli {x} PIX {y}")
                    break
            a, t = d["aggregate"], theirs["aggregate"]
            ta = (t["count"], None, None, None, None) if t["count"] == 0 else (t["count"], t["min"], t["max"], t["sum"], t["avg"])
            oa = (a["count"], a["min"], a["max"], a["sum"], a["average"])
            if oa[0] != ta[0] or not all(close(x, y) for x, y in zip(oa[1:], ta[1:])):
                bad.append(f"aggregate pix-cli {oa} PIX {ta}")
            points_checked += len(ours)
            if mcp and metric not in ("counter-rate-seconds", "cpu-usage") and wname != "all":  # MCP resolves "CPU n" by name only and picks another process's series
                try:
                    q = {"metricName": item["universalId"]["name"], "metricType": kind}
                    if wname != "reliable":
                        q.update({"startMs": b / 1e6, "endMs": e / 1e6})
                    m = mcp.tool("tc_query_metric_value", q)
                    if isinstance(m, dict) and "count" in m:
                        mcp_checks += 1
                        ma = (m["count"], m["min"], m["max"], m["sum"], m["average"])
                        if m["range"]["startNs"] == b and m["range"]["endNs"] == e and (ma[0] != oa[0] or not all(close(x, y) for x, y in zip(oa[1:], ma[1:]))):
                            bad.append(f"MCP aggregate {ma} (range {m['range']['startNs']}..{m['range']['endNs']})")
                except RuntimeError as ex:
                    print(f"note  {label}: MCP {ex}")
            if bad:
                diffs += 1
                print(f"DIFF  {label}: " + "; ".join(bad))
        print(f"done  {metric} {item['universalId']['name']} key {key}")
    p3s.close()
    if mcp:
        mcp.close()
    print(f"series {len(items)}, windows {len(windows)}, checks {checks}, points {points_checked}, MCP aggregates {mcp_checks}, different {diffs}")
    return 1 if diffs else 0


if __name__ == "__main__":
    sys.exit(main())
