"""T2.15: run pix-cli timing.extract-range on windows of a capture and verify each extracted capture with the timing atoms.

  python -I compare_extract.py --pix-cli <pix-cli.exe> --capture <wpix> --out-dir <dir under .local> [--windows N] [--seed S]

Per window [b, e] (the reliable range's middle half, an aligned 500 ms window, N seeded random windows):
- the input is unchanged (sha256 before / after) and only --out is written;
- the output's CaptureFacts: reliable start = b, stop = e;
- the atoms on the output (--range all) against the same atoms on the input over [b, e]:
  timing.context-switches and timing.samples of the busiest title thread, timing.file-io operations (beginning in [b, e]), timing.memory
  events (PIX keeps each allocator's history from the capture start plus some later frees), the counter samples of
  timing.counters --counter-id 1 (input [b, e] plus PIX's one neighbour each side), timing.executions of every event
  (output = input executions overlapping [b, e]);
- extract_families.py's SQLite family check: nothing outside [b, e] except kept neighbours / straddling executions.
Exit code 1 if anything differs.
"""
import argparse
import hashlib
import json
import os
import random
import subprocess
import sys

sys.dont_write_bytecode = True
HERE = os.path.dirname(os.path.abspath(__file__))


def sha(p):
    h = hashlib.sha256()
    with open(p, "rb") as f:
        for blk in iter(lambda: f.read(1 << 20), b""):
            h.update(blk)
    return h.hexdigest()


def cli(args, *a):
    r = json.loads(subprocess.run([args.pix_cli, *a], capture_output=True, text=True, encoding="utf-8").stdout)
    if not r["ok"]:
        raise RuntimeError(json.dumps(r["error"]))
    return r["data"]


def all_items(args, items, *a):
    out, cursor = [], None
    while True:
        d = cli(args, *a, "--limit", "500", *(["--cursor", cursor] if cursor else []))
        if d.get(items) is None:
            return None, d
        out += d[items]
        cursor = d.get("nextCursor")
        if not cursor:
            return out, d


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--pix-cli", required=True)
    ap.add_argument("--capture", required=True)
    ap.add_argument("--out-dir", required=True)
    ap.add_argument("--windows", type=int, default=3)
    ap.add_argument("--seed", type=int, default=1)
    args = ap.parse_args()
    rng = random.Random(args.seed)
    os.makedirs(args.out_dir, exist_ok=True)
    src_hash = sha(args.capture)
    info = cli(args, "timing.info", "--capture", args.capture)
    f = info["facts"]
    r0, r1 = f["captureFirstReliableTime"], f["captureStopTime"]
    q = (r1 - r0) // 4
    wins = [(r0 + q, r1 - q), (1_000_000_000, 1_500_000_000)]
    for _ in range(args.windows):
        L = int(10 ** rng.uniform(7, 9.2))
        b = rng.randint(r0, max(r0, r1 - L))
        wins.append((b, min(r1, b + L)))
    title = f["targetProcessId"]
    diffs = checks = 0

    def check(ok, what):
        nonlocal diffs, checks
        checks += 1
        diffs += not ok
        print(("equal " if ok else "DIFF  ") + what)

    for (b, e) in wins:
        out = os.path.join(args.out_dir, f"{os.path.splitext(os.path.basename(args.capture))[0]}-{b}-{e}.wpix")
        if os.path.exists(out):
            os.remove(out)   # our own output from an earlier run of this script
        d = cli(args, "timing.extract-range", "--capture", args.capture, "--begin-ns", str(b), "--end-ns", str(e), "--out", out)
        w = f"[{b}..{e}]"
        check(sha(args.capture) == src_hash, f"{w} input unchanged")
        of = d["outputFacts"]
        check(of["captureFirstReliableTime"] == b and of["captureStopTime"] == e, f"{w} output reliable start / stop = range ({of['captureFirstReliableTime']}, {of['captureStopTime']})")
        win = ["--begin-ns", str(b), "--end-ns", str(e)]
        # context switches of the title's busiest thread
        threads = cli(args, "timing.context-switches", "--capture", args.capture, "--view", "threads", "--pid", str(title), *win, "--limit", "1")
        if threads.get("threads"):
            t = threads["threads"][0]["procThreadId"]
            a, _ = all_items(args, "switches", "timing.context-switches", "--capture", args.capture, "--thread", str(t), *win)
            o, _ = all_items(args, "switches", "timing.context-switches", "--capture", out, "--thread", str(t), "--range", "all")
            # stack ids are renumbered in the extracted capture; the stacks themselves are compared by extract_families.py
            key = lambda s: (s["timestampNs"], s["core"], s["from"]["procThreadId"], s["to"]["procThreadId"], s["toStackId"] is None, s["fromWaitReasonValue"])  # noqa: E731
            check([key(s) for s in a] == [key(s) for s in o], f"{w} timing.context-switches thread {t}: input {len(a)} / output {len(o)}")
            sa, _ = all_items(args, "samples", "timing.samples", "--capture", args.capture, "--thread", str(t), *win)
            so, _ = all_items(args, "samples", "timing.samples", "--capture", out, "--thread", str(t), "--range", "all")
            if sa is not None and so is not None:
                check([(s["timestampNs"], s["core"], s.get("stackId") is None) for s in sa] == [(s["timestampNs"], s["core"], s.get("stackId") is None) for s in so],
                      f"{w} timing.samples thread {t} (time, core, has stack): input {len(sa)} / output {len(so)}")
        # counter 1 samples: input in range plus one neighbour each side
        ca, _ = all_items(args, "samples", "timing.counters", "--capture", args.capture, "--counter-id", "1", "--range", "all")
        co, _ = all_items(args, "samples", "timing.counters", "--capture", out, "--counter-id", "1", "--range", "all")
        if ca is not None:
            inside = [s for s in ca if b <= s["timestampNs"] <= e]
            before = [s for s in ca if s["timestampNs"] < b][-1:]
            after = [s for s in ca if s["timestampNs"] > e][:1]
            exp = before + inside + after
            check([(s["timestampNs"], s["value"]) for s in exp] == [(s["timestampNs"], s["value"]) for s in co],
                  f"{w} timing.counters counter 1: input {len(inside)} in range + {len(before) + len(after)} neighbours / output {len(co)}")
        # events per name: output = input executions overlapping the range
        ids_in = {x["name"]: x["eventId"] for x in cli(args, "timing.events", "--capture", args.capture, "--range", "all", "--limit", "500")["events"]}
        names = cli(args, "timing.events", "--capture", out, "--range", "all", "--limit", "500")
        for ev in names.get("events", []):
            for side in ("cpu", "gpu"):
                if ev["name"] not in ids_in:
                    check(False, f"{w} event '{ev['name']}' of the output is not in the input")
                    continue
                xa, _ = all_items(args, "executions", "timing.executions", "--capture", args.capture, "--event-id", str(ids_in[ev["name"]]), "--side", side, "--range", "all")
                xo, _ = all_items(args, "executions", "timing.executions", "--capture", out, "--event-id", str(ev["eventId"]), "--side", side, "--range", "all")
                if xa is None or xo is None:
                    continue
                exp = sorted((x["beginNs"], x["endNs"]) for x in xa if x["beginNs"] <= e and x["endNs"] >= b)
                got = sorted((x["beginNs"], x["endNs"]) for x in xo)
                if exp or got:
                    check(exp == got, f"{w} timing.executions {side} '{ev['name']}': input overlapping {len(exp)} / output {len(got)}")
        # file I/O and memory, when recorded
        for op, items, extra in (("timing.file-io", "operations", ["--view", "operations", "--process", "all"]),):
            fa, da = all_items(args, items, op, "--capture", args.capture, *extra, *win)
            if fa is not None:
                fo, _ = all_items(args, items, op, "--capture", out, *extra, "--range", "all")
                check(sorted((x["beginNs"], x["endNs"], x["size"]) for x in fa) == sorted((x["beginNs"], x["endNs"], x["size"]) for x in fo),
                      f"{w} timing.file-io operations: input {len(fa)} / output {len(fo)}")
        mem = cli(args, "timing.memory", "--capture", args.capture)
        for al in (mem.get("allocators") or []):
            pa = str(al["procAllocatorId"])
            # PIX keeps the allocator's events from the start of the stored block (MemoryEventRanges row) holding the range
            # start up to the range end, plus some later frees: every event in [b, e], a contiguous run before it, frees after.
            mx, _ = all_items(args, "events", "timing.memory", "--capture", args.capture, "--view", "events", "--allocator", pa, "--range", "all")
            mo, _ = all_items(args, "events", "timing.memory", "--capture", out, "--view", "events", "--allocator", pa, "--range", "all")
            if mx is not None and mo is not None:
                k = lambda x: (x["timestampNs"], x["baseAddress"], x["size"], x["isFree"])  # noqa: E731
                upto = [k(x) for x in mo if x["timestampNs"] <= e]
                full = [k(x) for x in mx if x["timestampNs"] <= e]
                after = [x for x in mo if x["timestampNs"] > e]
                later = {k(x) for x in mx if x["timestampNs"] > e}
                suffix = len(upto) > 0 and full[-len(upto):] == upto
                inside = sum(1 for x in mx if b <= x["timestampNs"] <= e)
                first = min((x["timestampNs"] for x in mo), default=None)
                check(suffix and len(upto) >= inside and all(x["isFree"] and k(x) in later for x in after) or (not mo and inside == 0),
                      f"{w} timing.memory allocator {pa}: output = the input's last {len(upto)} events up to the range end (from {first}; {inside} inside) + {len(after)} later frees (max +{max((x['timestampNs'] - e for x in after), default=0)} ns)")
        fam = json.loads(subprocess.run([sys.executable, "-I", os.path.join(HERE, "extract_families.py"), args.capture, out, str(b), str(e)],
                                        capture_output=True, text=True).stdout)
        for k in ("ContextSwitch", "CpuSample", "PixThreadCallstack", "CustomMarker"):
            v = fam[k]
            if "error" not in v:
                check(v["equalSets"] and v["outputOutside"] == 0, f"{w} SQLite {k}: output {v['output']} = input in range {v['inputInRange']}, outside {v['outputOutside']}")
        for k in ("PixCpuExecution", "PixGpuExecution"):
            v = fam[k]
            if "error" not in v:
                check(v["equalsOverlapping"], f"{w} SQLite {k}: output {v['output']} = input overlapping {v['inputOverlapping']} (inside {v['inputInside']})")
        v = fam["FileEvents"]   # file operations: those that begin inside the range (kept whole)
        if "error" not in v:
            check(v["equalsBeginsInside"], f"{w} SQLite FileEvents: output {v['output']} = input beginning inside {v['inputBeginsInside']} (inside {v['inputInside']}, overlapping {v['inputOverlapping']})")
        check(fam["notes"].get("PixCounters outside = one neighbour each side per counter", True), f"{w} SQLite PixCounters: extra rows are one neighbour each side per counter")
    print(f"windows {len(wins)}, checks {checks}, different {diffs}")
    return 1 if diffs else 0


if __name__ == "__main__":
    sys.exit(main())
