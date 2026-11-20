"""Compare pix-cli's timing analysis views (batch J2) with PIX's own native queries, value by value.

  python -I compare_p3s.py --pix-cli <pix-cli.exe> --capture <wpix> --copy <run-local copy.wpix> [--workspace <ws>] CHECK...

CHECK (times ns; start/end default: the capture's reliable range):
  pairs=<pid>:<allocatorId>[:all]   timing.allocations (pages)        vs P3SAnalyzeMemoryAllocations (alloc, base, size, free)
                                    + outstandingSize per alloc event  vs P3SQueryMemoryEventsInAllocatorEx
                                    + unfreed bytes (whole capture)    vs P3SQueryCpuMemoryLeakSizeRange
  cpu-usage[=all]                   timing.cpu-usage cores / threads  vs P3SQueryCoreThreadRuns (every core and thread: what Capture Summary uses)
  switch-stacks=<procThreadId>      timing.waits stalls (switch-in, blocked stack, from thread) vs P3SQueryAggregateContextSwitchStacks
  sample-stacks=<procThreadId>      timing.samples (stack id per sample) vs P3SQueryAggregateStackSamples
  executions=<procThreadId>         timing.event-stacks levels (via timing.executions per event) vs P3SQueryExecutionsInThread
  event-times=<pid>                 timing.event-pivot (process, thread) inclusive duration / execution / stall vs P3SQueryPixEvent*Range
                                    and P3SQueryPixCpuConsolidatedEvent{ScheduledTime,Stall}Range per thread
The oracle opens --copy (a copy of --capture), never the file pix-cli reads. Prints one line per check; exit 1 on any DIFF.
"""
import argparse
import json
import os
import sqlite3
import subprocess
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
ORACLE = os.path.join(HERE, "p3s_oracle.py")
PIX_DIR = os.environ.get("PIX_DIR", r"C:\Program Files\Microsoft PIX\2610.28")


def cli(args, op, *a):
    cmd = [args.pix_cli, op, "--capture", args.capture, *a] + (["--workspace", args.workspace] if args.workspace else [])
    r = json.loads(subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8").stdout)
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
            return out, d


def oracle(args, *a):
    r = subprocess.run([sys.executable, "-I", ORACLE, args.copy, *map(str, a)], capture_output=True, text=True, encoding="utf-8")
    if r.returncode != 0:
        raise RuntimeError(r.stderr)
    return json.loads(r.stdout)


def facts(path):
    c = sqlite3.connect(f"file:{path}?mode=ro&immutable=1", uri=True)
    f = dict(c.execute("select Id, Value from CaptureFacts").fetchall())
    cores = c.execute("select count(*) from Cores").fetchone()[0]
    return f, cores


def report(name, ok, detail):
    print(f"{name}: {detail} {'equal' if ok else 'DIFF'}")
    return ok


def check_pairs(args, spec, rel):
    parts = spec.split(":")
    pid, alloc = int(parts[0]), int(parts[1])
    whole = len(parts) > 2 and parts[2] == "all"
    start, end = (0, 1 << 62) if whole else rel
    win = ["--range", "all"] if whole else ["--begin-ns", str(start), "--end-ns", str(end)]
    pa = (pid << 32) | alloc
    mine, _ = cli_all(args, "timing.allocations", "allocations", "--allocator", str(pa), "--pix-events", "false", *win)
    o = oracle(args, "allocations", pa, start, end)
    a = sorted((m["allocInstanceId"], int(m["baseAddress"], 16), m["size"], m["freeInstanceId"] or 0) for m in mine)
    b = sorted((x["allocEventId"], x["baseAddress"], x["size"], x["freeEventId"]) for x in o["allocations"])
    ok = report(f"pairs={spec}", a == b, f"pix-cli {len(a)} pieces, PIX {len(b)}")
    full, _ = cli_all(args, "timing.allocations", "allocations", "--allocator", str(pa), "--pix-events", "false", "--range", "all")
    mo = {m["allocInstanceId"]: m["outstandingSize"] for m in full}
    ev = oracle(args, "memory-events", pa, 0, 1 << 62)
    po = {e["instanceId"]: e["outstandingSize"] for e in ev if not e["isFree"] and e["instanceId"] in mo}
    commits = [e for e in ev if not e["isFree"]]
    ok &= report(f"  outstandingSize={spec}", all(mo[k] == v for k, v in po.items()) and len(po) == len(mo),
                 f"{len(po)} alloc events of {len(commits)} PIX alloc-side events (reserve-only events have no allocation)")
    leak = oracle(args, "leak-size", pa, 0, 1 << 62)
    unfreed = [m for m in full if m["lifetime"] == "unfreed"]
    per_event = {}
    for m in unfreed:
        per_event[m["allocInstanceId"]] = per_event.get(m["allocInstanceId"], 0) + m["size"]
    ok &= report(f"  leak-size={spec}", sum(per_event.values()) == leak["sum"] and len(per_event) == leak["count"],
                 f"pix-cli unfreed {sum(per_event.values())} B in {len(per_event)} alloc events, PIX {leak['sum']:.0f} B / {leak['count']}")
    return ok


def check_cpu_usage(args, spec, rel, f, ncores):
    start, end = rel if spec != "all" else (f[1], f[3])
    win = ["--begin-ns", str(start), "--end-ns", str(end)]
    cores, d = cli_all(args, "timing.cpu-usage", "cores", "--view", "cores", *win)
    pid = d["pid"]
    threads, td = cli_all(args, "timing.cpu-usage", "threads", "--view", "threads", *win)
    mine_runs = {}
    for t in threads:
        for c in t["cores"]:
            mine_runs[(c["core"], t["procThreadId"])] = c["runNs"]
    diffs, n = 0, 0
    for core in range(ncores):
        theirs = {int(k): v for k, v in oracle(args, "thread-runs", core, start, end).items()}
        title = {k: v for k, v in theirs.items() if k != 0 and k >> 32 == pid and v > 0}
        for k, v in title.items():
            n += 1
            if mine_runs.get((core, k)) != v:
                diffs += 1
        for (c, k), v in mine_runs.items():
            if c == core and k not in title:
                diffs += 1
        mc = next(x for x in cores if x["core"] == core)
        allv = sum(v for k, v in theirs.items() if k != 0)
        if mc["allProcessesRunNs"] != allv or mc["processRunNs"] != sum(title.values()) or mc["idleNs"] != theirs.get(0, 0):
            diffs += 1
            if diffs < 4:
                print("  core", core, mc["processRunNs"], sum(title.values()), mc["allProcessesRunNs"], allv, mc["idleNs"], theirs.get(0, 0))
    return report(f"cpu-usage={spec}", diffs == 0, f"{ncores} cores, {n} title thread × core runs, per-core title / all / idle run ns")


def check_switch_stacks(args, ptid, rel, ncores):
    # PIX files switch-ins without a stack, and those whose (thread, time) carries two stacks, under stack 0.
    start, end = rel
    stalls, d = cli_all(args, "timing.waits", "stalls", "--thread", str(ptid), "--begin-ns", str(start), "--end-ns", str(end))
    mine = {}
    for s in stalls:
        k = (s["blockedStackId"] or 0, s["switchedInFrom"])
        mine[k] = mine.get(k, 0) + 1
    theirs = {}
    for x in oracle(args, "switch-stacks", str(ptid), start, end, ncores):
        k = (x["stackId"], x["from"])
        theirs[k] = theirs.get(k, 0) + x["count"]
    ok = mine == theirs
    if not ok:
        print("  only pix-cli", sorted(set(mine.items()) - set(theirs.items()))[:5], "only PIX", sorted(set(theirs.items()) - set(mine.items()))[:5])
    return report(f"switch-stacks={ptid}", ok, f"pix-cli {sum(mine.values())} switch-ins ({d['ambiguousStack']} with two stacks) in {len(mine)} (stack, from) groups, PIX {sum(theirs.values())} in {len(theirs)}")


def check_sample_stacks(args, ptid, rel):
    # Per stack id: timing.samples stack ids, with samples whose (thread, time) has two stacks moved to stack 0 as PIX's
    # aggregation does; plus timing.call-tree's sample counts (withStack / withoutStack / ambiguousStack).
    start, end = rel
    samples, _ = cli_all(args, "timing.samples", "samples", "--thread", str(ptid), "--begin-ns", str(start), "--end-ns", str(end))
    c = sqlite3.connect(f"file:{args.capture}?mode=ro&immutable=1", uri=True)
    c.enable_load_extension(True)
    c.load_extension(os.path.join(PIX_DIR, "PixStorage.dll"), entrypoint="sqlite3_batchexpand_init")
    n = {}
    for (ts,) in c.execute("select Timestamp from PixThreadCallstack where +OSThreadId = ?", (ptid & 0xFFFFFFFF,)):
        n[ts] = n.get(ts, 0) + 1
    mine = {}
    for s in samples:
        k = s["stackId"] if s["stackId"] is not None and n.get(s["timestampNs"], 0) < 2 else 0
        mine[k] = mine.get(k, 0) + 1
    theirs = {}
    for x in oracle(args, "sample-stacks", str(ptid), start, end):
        theirs[x["stackId"]] = theirs.get(x["stackId"], 0) + x["count"]
    ok = mine == theirs
    if not ok:
        print("  only pix-cli", sorted(set(mine.items()) - set(theirs.items()))[:5], "only PIX", sorted(set(theirs.items()) - set(mine.items()))[:5])
    tree = cli(args, "timing.call-tree", "--thread", str(ptid), "--begin-ns", str(start), "--end-ns", str(end), "--limit", "1")["samples"]
    ok2 = tree["withStack"] == sum(v for k, v in theirs.items() if k != 0) and tree["withoutStack"] + tree["ambiguousStack"] == theirs.get(0, 0)
    return report(f"sample-stacks={ptid}", ok and ok2,
                  f"pix-cli {sum(mine.values())} samples in {len(mine)} stacks ({mine.get(0, 0)} under stack 0), PIX {sum(theirs.values())} in {len(theirs)} ({theirs.get(0, 0)}); call-tree withStack {tree['withStack']}, ambiguous {tree['ambiguousStack']}")


def check_executions(args, ptid, rel):
    # The executions the event-stack attribution walks: PixCpuExecution rows of the thread = P3SQueryExecutionsInThread.
    c = sqlite3.connect(f"file:{args.capture}?mode=ro&immutable=1", uri=True)
    c.enable_load_extension(True)
    c.load_extension(os.path.join(PIX_DIR, "PixStorage.dll"), entrypoint="sqlite3_batchexpand_init")
    mine = sorted(c.execute("select e.BeginTimestamp, e.EndTimestamp, e.EventId, e.Level from PixCpuExecution e join Threads t on t.Id = e.ThreadRowId where t.ProcThreadId = ?", (ptid,)).fetchall())
    theirs = []
    levels = 1 + max((m[3] for m in mine), default=-1)
    for lvl in range(levels):
        theirs += [(x["beginNs"], x["endNs"], x["eventId"], x["level"]) for x in oracle(args, "executions", ptid, lvl, 0, 1 << 62)]
    return report(f"executions={ptid}", mine == sorted(theirs), f"pix-cli source {len(mine)} executions in {levels} levels, PIX {len(theirs)}")


def check_event_times(args, pid, rel):
    start, end = 0, 1 << 62
    rows, _ = cli_all(args, "timing.event-pivot", "events", "--group-by", "process", "--range", "all")
    ok, n = True, 0
    for r in rows:
        if r["pid"] != pid:
            continue
        o = oracle(args, "event-times", r["eventId"], pid, start, end)
        n += 1
        same = (r["count"] == o["duration"]["count"] and r["inclusiveNs"] == o["duration"]["sum"]
                and r["inclusiveExecutionNs"] == o["scheduled"]["sum"] and r["inclusiveStallNs"] == o["stalled"]["sum"])
        if not same:
            print("  event", r["eventId"], r["count"], r["inclusiveNs"], r["inclusiveExecutionNs"], r["inclusiveStallNs"], o)
        ok &= same
    trows, _ = cli_all(args, "timing.event-pivot", "events", "--group-by", "thread", "--range", "all")
    m = 0
    for r in trows:
        if r["thread"]["pid"] != pid:
            continue
        o = oracle(args, "thread-event-times", r["eventId"], r["thread"]["procThreadId"], start, end, 0, 64)
        m += 1
        same = r["inclusiveExecutionNs"] == o["scheduled"]["sum"] and r["inclusiveStallNs"] == o["stalled"]["sum"] and r["count"] == o["scheduled"]["count"]
        if not same:
            print("  thread event", r["eventId"], r["thread"]["procThreadId"], r["count"], r["inclusiveExecutionNs"], r["inclusiveStallNs"], o)
        ok &= same
    return report(f"event-times={pid}", ok, f"{n} events per process and {m} event × thread rows: count, inclusive duration / execution / stall")


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--pix-cli", required=True)
    ap.add_argument("--capture", required=True)
    ap.add_argument("--copy", required=True)
    ap.add_argument("--workspace")
    ap.add_argument("checks", nargs="+")
    args = ap.parse_args()
    f, ncores = facts(args.copy)
    rel = (f[2], f[24])
    ok = True
    for c in args.checks:
        k, _, v = c.partition("=")
        if k == "pairs":
            ok &= check_pairs(args, v, rel)
        elif k == "cpu-usage":
            ok &= check_cpu_usage(args, v, rel, f, ncores)
        elif k == "switch-stacks":
            ok &= check_switch_stacks(args, int(v), rel, ncores)
        elif k == "sample-stacks":
            ok &= check_sample_stacks(args, int(v), rel)
        elif k == "executions":
            ok &= check_executions(args, int(v), rel)
        elif k == "event-times":
            ok &= check_event_times(args, int(v), rel)
        else:
            raise SystemExit(f"unknown check {c}")
    sys.exit(0 if ok else 1)


if __name__ == "__main__":
    main()
