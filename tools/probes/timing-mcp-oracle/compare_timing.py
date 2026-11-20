"""Compare pix-cli timing atoms (T1.4-T1.7) with PIX's own timing MCP server, record by record.

  python -I compare_timing.py --pix-cli <pix-cli.exe> --capture <wpix> --mcp-copy <copy.wpix> CHECK...

CHECK is one of
  switches-thread=<procThreadId>   timing.context-switches --thread  vs tc_query_context_switches_in_thread
                                   + tc_query_context_switch_details per switch (ready info, stack ids)
  switches-core=<core>             timing.context-switches --core    vs tc_query_context_switches_in_core
  samples-thread=<procThreadId>    timing.samples --thread           vs tc_query_cpu_samples_in_thread
  stacks-thread=<procThreadId>     timing.samples --thread --stacks  vs tc_query_stacks (addresses, modules, functions)
  fileio-device=<deviceId>         timing.file-io --view operations  vs tc_query_file_ops_on_io_device (title process)
  memory-allocator=<procAllocId>   timing.memory --view events       vs tc_query_raw_memory_events_in_allocator
The MCP server gets --mcp-copy (a copy of --capture), never the capture pix-cli reads.
Prints one line per check: equal/DIFF with counts. Exit code 1 if any check differs.
"""
import argparse
import json
import subprocess
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))  # run with python -I
from mcp_client import McpOracle  # noqa: E402


def cli_all(pix_cli, op, items, *args, limit=500):
    out, cursor = [], None
    while True:
        cmd = [pix_cli, op, *args, "--limit", str(limit)] + (["--cursor", cursor] if cursor else [])
        r = json.loads(subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8").stdout)
        if not r["ok"]:
            raise RuntimeError(json.dumps(r["error"]))
        out += r["data"][items]
        cursor = r["data"]["nextCursor"]
        if not cursor:
            return out, r["data"]


def ns(ms):
    return round(ms * 1e6)


def check_switches(args, mcp, kind, value):
    if kind == "thread":
        mine, _ = cli_all(args.pix_cli, "timing.context-switches", "switches", "--capture", args.capture, "--thread", value, "--range", "all")
        theirs = mcp.tool("tc_query_context_switches_in_thread", {"procThreadId": int(value), "startMs": 0, "endMs": 1e7, "maxItems": 100000})["items"]
    else:
        mine, _ = cli_all(args.pix_cli, "timing.context-switches", "switches", "--capture", args.capture, "--core", value, "--range", "all")
        theirs = mcp.tool("tc_query_context_switches_in_core", {"coreId": int(value), "startMs": 0, "endMs": 1e7, "maxItems": 100000})["items"]
    a = sorted((m["instanceId"], m["timestampNs"], m["core"], m["from"]["pid"], m["from"]["tid"], m["to"]["pid"], m["to"]["tid"],
                m["from"]["priority"], m["to"]["priority"], m["fromWaitReason"] or str(m["fromWaitReasonValue"])) for m in mine)
    b = sorted((t["instanceId"], ns(t["timeMs"]), t["coreId"], t["fromProcessId"], t["fromThreadId"], t["toProcessId"], t["toThreadId"],
                t["fromThreadPriority"], t["toThreadPriority"], t["fromThreadWaitReason"]) for t in theirs)
    ok = a == b
    print(f"switches-{kind}={value}: pix-cli {len(a)} mcp {len(b)} {'equal' if ok else 'DIFF'}")
    # Ready info and stack ids, per switch.
    diffs = 0
    for m in mine:
        d = mcp.tool("tc_query_context_switch_details", {"instanceId": m["instanceId"]})
        rd = m["ready"]
        want = (d["hasReadyInfo"], d["toStackId"], d["fromStackId"])
        got = (rd is not None, m["toStackId"] or 0, m["fromStackId"] or 0)
        if d["hasReadyInfo"]:
            r = d["readyInfo"]
            want += (ns(r["readyTimeMs"]), r["readyingProcessId"], r["readyingThreadId"], r["readyCoreId"], r["adjustReason"], r["adjustIncrement"], r["readyingStackId"])
            got += (rd["timestampNs"], rd["readyingPid"], rd["readyingTid"], rd["core"], rd["adjustReason"], rd["adjustIncrement"], rd["readyingStackId"] or 0)
        if want != got:
            diffs += 1
            if diffs <= 3:
                print("  detail diff", m["instanceId"], want, got)
    print(f"  details (ready info, toStackId, fromStackId) for {len(mine)} switches: {'equal' if diffs == 0 else f'{diffs} DIFF'}")
    return ok and diffs == 0


def check_samples(args, mcp, value, stacks):
    extra = ["--stacks", "true"] if stacks else []
    mine, _ = cli_all(args.pix_cli, "timing.samples", "samples", "--capture", args.capture, "--thread", value, "--range", "all", *extra, limit=50 if stacks else 500)
    theirs = mcp.tool("tc_query_cpu_samples_in_thread", {"procThreadId": int(value), "startMs": 0, "endMs": 1e7, "limit": 10000})["items"]
    a = [(m["timestampNs"], m["core"], m["pid"], m["tid"], m["stackId"] or None) for m in mine]
    b = [(t["timeNs"], t["coreId"], t["processId"], t["threadId"], t.get("stackId") or None) for t in theirs]
    ok = a == b
    print(f"samples-thread={value}: pix-cli {len(a)} mcp {len(b)} {'equal' if ok else 'DIFF'}")
    for x, y in zip(a, b):
        if x != y:
            print("  sample diff", x, y)
            break
    if not stacks:
        return ok
    with_stack = [m for m in mine if m["stackId"]]
    diffs = frames = resolved = 0
    for i in range(0, len(with_stack), 500):
        chunk = with_stack[i:i + 500]
        res = mcp.tool("tc_query_stacks", {"stacks": [{"stackId": m["stackId"], "processId": m["pid"], "timeNs": m["timestampNs"]} for m in chunk]})["items"]
        for m, t in zip(chunk, res):
            theirs_f = t["kernelFrames"] + t["userFrames"]
            mine_f = m["stack"]
            frames += len(mine_f)
            for x, y in zip(mine_f, theirs_f):
                # MCP: module without extension, function "<unknown>" (or module!<unknown>) when unresolved.
                mod = (x["module"] or "").rsplit(".", 1)[0]
                fn = x["function"]
                yfn = y["function"]  # MCP: "module!function", "module!<unknown>" when unresolved
                yfn = yfn.split("!", 1)[1] if "!" in yfn else yfn
                same_fn = (fn == yfn and x.get("sourceFile") == y.get("sourceFile") and x.get("sourceLine") == y.get("sourceLine")) if fn                     else (yfn == "<unknown>" or yfn == "")
                if fn:
                    resolved += 1
                if int(x["address"], 16) != y["address"] or (mod.lower() != y["module"].lower() and y["module"]) or not same_fn:
                    diffs += 1
                    if diffs <= 5:
                        print("  frame diff", m["stackId"], x, y)
            if len(mine_f) != len(theirs_f):
                diffs += 1
    print(f"  stacks: {len(with_stack)} samples, {frames} frames ({resolved} resolved to a function): {'equal' if diffs == 0 else f'{diffs} DIFF'}")
    return ok and diffs == 0


def check_fileio(args, mcp, value):
    mine, _ = cli_all(args.pix_cli, "timing.file-io", "operations", "--capture", args.capture, "--view", "operations", "--device-id", value, "--range", "all")
    theirs = mcp.tool("tc_query_file_ops_on_io_device", {"ioDeviceId": int(value), "startMs": 0, "endMs": 1e7, "maxItems": 100000})["items"]
    a = sorted((m["instanceId"], m["beginNs"], m["endNs"], m["pid"], m["tid"], m["fileId"], m["path"], m["offset"], m["size"], m["type"],
                m["flags0"], m["flags1"], int(m["status"], 16)) for m in mine)
    b = sorted((t["instanceId"], ns(t["beginTimeMs"]), ns(t["endTimeMs"]), t["processId"], t["threadId"], t["fileId"], t["filePath"], t["offset"], t["size"],
                t["type"], t["flags0"], t["flags1"], int(t["status"].split("(0x")[1].rstrip(")"), 16)) for t in theirs)
    ok = a == b
    print(f"fileio-device={value}: pix-cli {len(a)} mcp {len(b)} {'equal' if ok else 'DIFF'}")
    return ok


def check_memory(args, mcp, value):
    mine, _ = cli_all(args.pix_cli, "timing.memory", "events", "--capture", args.capture, "--view", "events", "--allocator", value, "--range", "all")
    theirs = mcp.tool("tc_query_raw_memory_events_in_allocator", {"procAllocatorId": int(value), "startMs": 0, "endMs": 1e7, "maxItems": 100000})["items"]
    a = sorted((m["instanceId"], m["timestampNs"], int(m["baseAddress"], 16), m["size"], m["flagsValue"], m["tid"], m["isFree"]) for m in mine)
    b = sorted((t["instanceId"], ns(t["timeMs"]), t["baseAddress"], t["size"], t["flagsValue"], t["osThreadId"], t["isFree"]) for t in theirs)
    ok = a == b
    print(f"memory-allocator={value}: pix-cli {len(a)} mcp {len(b)} {'equal' if ok else 'DIFF'}")
    return ok


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--pix-cli", required=True)
    ap.add_argument("--capture", required=True)
    ap.add_argument("--mcp-copy", required=True)
    ap.add_argument("checks", nargs="+")
    args = ap.parse_args()
    mcp = McpOracle(args.mcp_copy)
    ok = True
    try:
        for c in args.checks:
            name, value = c.split("=", 1)
            if name == "switches-thread":
                ok &= check_switches(args, mcp, "thread", value)
            elif name == "switches-core":
                ok &= check_switches(args, mcp, "core", value)
            elif name == "samples-thread":
                ok &= check_samples(args, mcp, value, stacks=False)
            elif name == "stacks-thread":
                ok &= check_samples(args, mcp, value, stacks=True)
            elif name == "fileio-device":
                ok &= check_fileio(args, mcp, value)
            elif name == "memory-allocator":
                ok &= check_memory(args, mcp, value)
            else:
                raise SystemExit(f"unknown check {name}")
    finally:
        mcp.close()
    sys.exit(0 if ok else 1)


if __name__ == "__main__":
    main()
