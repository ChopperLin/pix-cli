"""T2.5: compare pix-cli timing.hot-path with PIX's own managed HotPath.TryCalculatePath, block for block.

  python -I compare_hotpath.py --pix-cli <pix-cli.exe> --capture <wpix> --p3s-exe <timing-p3s-oracle.exe>
                               --p3s-copy <run-local copy.wpix> [--per-event N] [--random N] [--seed S]

Inputs: every CPU PIX event's executions (at most --per-event per event, evenly spread; 0 = all), plus --random
windows (thread, begin, end) on random threads of any process that have context switches, the GUI's three inputs.
The oracle (timing-p3s-oracle section hotpath) runs PIX's code on the run-local copy, never on --capture.
Prints totals and every difference; exit code 1 if any input differs.
"""
import argparse
import json
import random
import subprocess
import sys

sys.dont_write_bytecode = True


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


def kebab(s):
    return "".join(("-" + c.lower()) if c.isupper() and i else c.lower() for i, c in enumerate(s))


def sid(s):
    return None if not s or not s.get("InstanceID") else s["InstanceID"]


def theirs_block(b):
    return (b["procThreadId"], b["core"], b["startTime"], kebab(b["startReason"]), b["startClipped"], sid(b["switchIn"]),
            None if b["readying"] is None else (b["readying"]["time"], b["readying"]["procThreadId"]), sid(b["contendingReadiedSwitch"]),
            b["endTime"], kebab(b["endReason"]), b["endClipped"], sid(b["switchOut"]), sid(b["readiedSwitch"]))


def ours_block(b):
    s, e = b["start"], b["end"]
    rd = s["readying"]
    return (b["procThreadId"], b["core"], b["startNs"], s["reason"], s["clipped"], s["switchInInstanceId"],
            None if rd is None else (rd["timestampNs"], rd["procThreadId"]), (s["contendingReadiedSwitch"] or {}).get("instanceId"),
            b["endNs"], e["reason"], e["clipped"], e["switchOutInstanceId"], (e["readiedSwitch"] or {}).get("instanceId"))


def oracle(args, keys):
    out = {}
    for i in range(0, len(keys), 120):
        chunk = keys[i:i + 120]
        p = subprocess.run([args.p3s_exe, args.p3s_copy, *chunk], capture_output=True, text=True, encoding="utf-8")
        if p.returncode != 0:
            raise RuntimeError(p.stderr[-2000:])
        out.update(json.loads(p.stdout))
    return out


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--pix-cli", required=True)
    ap.add_argument("--capture", required=True)
    ap.add_argument("--p3s-exe", required=True)
    ap.add_argument("--p3s-copy", required=True)
    ap.add_argument("--per-event", type=int, default=0)
    ap.add_argument("--random", type=int, default=0)
    ap.add_argument("--seed", type=int, default=1)
    args = ap.parse_args()

    inputs = []  # (label, pix-cli args)
    events = [e for e in cli_all(args, "timing.events", "events", "--range", "all") if e.get("cpu")]
    for e in events:
        ex = cli_all(args, "timing.executions", "executions", "--event-id", str(e["eventId"]), "--side", "cpu", "--range", "all")
        if args.per_event and len(ex) > args.per_event:
            step = len(ex) / args.per_event
            ex = [ex[int(i * step)] for i in range(args.per_event)]
        inputs += [(f"{e['name']}#{x['executionRowId']}", ["--execution", str(x["executionRowId"])]) for x in ex]
    if args.random:
        rnd = random.Random(args.seed)
        info = cli(args, "timing.info")
        t0, t1 = info["facts"]["captureFirstReliableTime"], info["facts"]["captureLastEventTime"]
        procs = cli_all(args, "timing.inventory", "processes", "--view", "processes")
        pids = [p["pid"] for p in procs if p.get("pid")]
        threads = []
        for pid in rnd.sample(pids, min(12, len(pids))) + [info["facts"]["targetProcessId"]]:
            threads += [t["procThreadId"] for t in cli_all(args, "timing.context-switches", "threads", "--view", "threads", "--pid", str(pid), "--range", "all")]
        runs = {}  # thread -> [(in, out)] run intervals (switch-in .. next switch-out)
        busy = [t for t in threads if t != 0]
        rnd.shuffle(busy)
        for t in busy[:40]:
            sw = cli_all(args, "timing.context-switches", "switches", "--thread", str(t), "--range", "all")
            r, since = [], None
            for x in sw:
                if x["to"]["procThreadId"] == t:
                    since = x["timestampNs"]
                elif since is not None:
                    r.append((since, x["timestampNs"]))
                    since = None
            if len(r) >= 2:
                runs[t] = r
        for i in range(args.random):
            if i % 2 == 0 or not runs:  # any window (mostly PIX failures: thread not running at an edge)
                b = rnd.randint(t0, t1 - 1)
                inputs.append((f"random#{i}", ["--thread", str(rnd.choice(threads)), "--begin-ns", str(b), "--end-ns", str(min(t1, b + rnd.choice([10 ** 5, 10 ** 6, 10 ** 7, 5 * 10 ** 7])))]))
            else:  # both edges inside run intervals of the thread: a computed path
                t = rnd.choice(sorted(runs))
                r = runs[t]
                j = rnd.randrange(len(r) - 1)
                k = rnd.randrange(j + 1, min(len(r), j + 1 + rnd.choice([1, 5, 50, 500])))
                b, e = rnd.randint(*r[j]), rnd.randint(*r[k])
                inputs.append((f"runs#{i}", ["--thread", str(t), "--begin-ns", str(b), "--end-ns", str(e)]))

    ours = {}
    for label, a in inputs:
        d = cli(args, "timing.hot-path", *a, "--limit", "500")
        while d.get("nextCursor"):
            more = cli(args, "timing.hot-path", *a, "--limit", "500", "--cursor", d["nextCursor"])
            d["blocks"] += more["blocks"]
            d["nextCursor"] = more["nextCursor"]
        key = f"hotpath:{d['thread']['procThreadId']}:{d['window']['beginNs']}:{d['window']['endNs']}"
        ours[label] = (key, d)
    theirs = oracle(args, sorted({k for k, _ in ours.values()}))

    equal = diff = blocks = unavailable = 0
    for label, (key, d) in ours.items():
        t = theirs[key]
        if t["hr"] != 0 or d["state"] != "computed":
            ok = t["hr"] != 0 and d["state"] == "unavailable" and (d["reason"] == "E_NOTIMPL") == (t["hr"] == 0x80004001)
            unavailable += 1
            if ok:
                equal += 1
            else:
                diff += 1
                print(f"DIFF {label} {key}: PIX hr 0x{t['hr']:08X}, pix-cli {d['state']} {d.get('reason')}")
            continue
        a = [ours_block(b) for b in d["blocks"]]
        b = [theirs_block(x) for x in t["blocks"]]
        blocks += len(b)
        if a == b:
            equal += 1
        else:
            diff += 1
            print(f"DIFF {label} {key}: pix-cli {len(a)} blocks, PIX {len(b)}")
            for i, (x, y) in enumerate(zip(a, b)):
                if x != y:
                    print("  first difference at", i, "\n   pix-cli", x, "\n   PIX    ", y)
                    break
    print(f"inputs {len(ours)}: equal {equal}, different {diff}; PIX blocks compared {blocks}; PIX failures (E_NOTIMPL etc.) {unavailable}")
    return 1 if diff else 0


if __name__ == "__main__":
    sys.exit(main())
