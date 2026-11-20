"""Compare the batch-J1 timing atoms (T0.3, T0.4, T1.8-T1.11, T1.16) with PIX's own answers, record by record.

  python -I compare_j1.py --pix-cli <pix-cli.exe> --capture <wpix> --mcp-copy <copy1.wpix>
                          --p3s-exe <timing-p3s-oracle.exe> --p3s-copy <copy2.wpix> [CHECK...]

Oracles (each gets its own run-local copy, never --capture):
  MCP  PixTimingCapturesMcp.exe (tools/probes/timing-mcp-oracle/mcp_client.py)
  P3S  tools/probes/timing-p3s-oracle (PIX's Microsoft.PIX.Storage.Query over PixStorage.dll)
CHECKs (default: all): facts processes inventory health markers-names markers-cpu api-markers gpu-work
  queues gpu-markers api-objects executions links custom frames
Prints one line per check (equal / DIFF with counts); exit code 1 if any check differs.
"""
import argparse
import json
import os
import subprocess
import sys

sys.dont_write_bytecode = True  # no __pycache__ next to the sibling oracle
HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(HERE, "..", "timing-mcp-oracle"))  # run with python -I
from mcp_client import McpOracle  # noqa: E402

ALL = ["facts", "processes", "inventory", "health", "markers-names", "markers-cpu", "api-markers", "gpu-work",
       "queues", "gpu-markers", "api-objects", "executions", "links", "custom", "frames"]


class Ctx:
    def __init__(self, args):
        self.args = args
        self._mcp = None
        self._p3s = {}

    def cli(self, op, *a):
        r = json.loads(subprocess.run([self.args.pix_cli, op, "--capture", self.args.capture, *a],
                                      capture_output=True, text=True, encoding="utf-8").stdout)
        if not r["ok"]:
            raise RuntimeError(json.dumps(r["error"]))
        return r["data"]

    def cli_all(self, op, items, *a):
        out, cursor = [], None
        while True:
            d = self.cli(op, *a, "--limit", "500", *(["--cursor", cursor] if cursor else []))
            out += d[items]
            cursor = d["nextCursor"]
            if not cursor:
                return out, d

    @property
    def mcp(self):
        if self._mcp is None:
            self._mcp = McpOracle(self.args.mcp_copy)
        return self._mcp

    def mcp_items(self, tool, **kw):
        kw.setdefault("maxItems", 100000)
        r = self.mcp.tool(tool, kw)
        return r["items"] if isinstance(r, dict) and "items" in r else r

    def p3s(self, section):
        if section not in self._p3s:
            out = subprocess.run([self.args.p3s_exe, self.args.p3s_copy, section], capture_output=True, text=True, encoding="utf-8")
            if out.returncode != 0:
                raise RuntimeError(out.stderr[-2000:])
            self._p3s[section] = json.loads(out.stdout)[section]
        return self._p3s[section]

    def title_thread(self):
        ts, _ = self.cli_all("timing.inventory", "threads", "--view", "threads", "--instrumented", "true")
        return max(ts, key=lambda t: t["pixMarkerCount"] + t["apiMarkerCount"])["procThreadId"]


def ns(ms):
    return round(ms * 1e6)


def canon(x):
    return sorted(x, key=lambda v: json.dumps(v)) if isinstance(x, list) else x


def report(name, a, b, detail=""):
    """Record-for-record equality as multisets (each side keeps its own order)."""
    a, b = canon(a), canon(b)
    ok = a == b
    na = len(a) if hasattr(a, "__len__") else a
    nb = len(b) if hasattr(b, "__len__") else b
    print(f"{name}: pix-cli {na} oracle {nb} {'equal' if ok else 'DIFF'}{(' ' + detail) if detail else ''}")
    if not ok and isinstance(a, list) and isinstance(b, list):
        for x, y in zip(a, b):
            if x != y:
                print("  first diff", x, y)
                break
    return ok


def check_facts(c):
    h = c.cli("timing.health")
    f = c.mcp.tool("tc_query_capture_facts", {})
    p = c.p3s("facts")
    mine = (h["facts"]["targetProcessId"], h["facts"]["processorCount"], h["facts"]["captureStopTime"], h["facts"]["captureFirstReliableTime"],
            h["health"]["lostEtw"]["lostEvents"], h["health"]["lostEtw"]["lostBuffers"])
    mcp = (f["processId"], f["processorCount"], ns(f["stopTimeMs"]), ns(f["reliableStartTimeMs"]), f["lostEtwEvents"], f["lostEtwBuffers"])
    p3s = (p["ProcID"], p["ProcessorCount"], p["StopTime"], p["ReliableStartTime"], p["LostEtwEvents"], p["LostEtwBuffers"])
    print(f"facts (pid, processors, stop, reliable start, lost ETW events, buffers): pix-cli {mine} mcp {mcp} p3s {p3s} {'equal' if mine == mcp == p3s else 'DIFF'}")
    return mine == mcp == p3s


def check_health(c):
    h = c.cli("timing.health")
    d = c.p3s("dropped")
    fam = {x["family"]: x["dropped"] for x in h["health"]["dropped"]["byType"] if x["family"]}
    unmapped = [x for x in h["health"]["dropped"]["byType"] if not x["family"]]
    mine = {k: fam.get(k, 0) for k in d}
    ok = report("health dropped per family (vs P3SQueryDroppedDataCounts)", sorted(mine.items()), sorted(d.items()), f"unmapped types {len(unmapped)}") and not unmapped
    msgs, _ = c.cli_all("timing.health", "messages", "--view", "messages")
    pm = c.p3s("messages")
    ok &= report("health messages", [(m["id"], m["timestampNs"]) for m in msgs], [(m["InstanceID"], m["Timestamp"]) for m in pm["messages"]])
    ok &= report("health metadata rows", len(h["metadata"]), len(pm["captureData"]))
    return ok


def check_processes(c):
    mine, _ = c.cli_all("timing.inventory", "processes", "--view", "processes")
    theirs = c.mcp_items("tc_query_processes")
    return report("processes (vs MCP)", [(p["pid"], p["image"], p["startNs"], p["endNs"]) for p in mine],
                  [(t["processId"], t["name"], ns(t["startTimeMs"]), ns(t["endTimeMs"])) for t in theirs])


def check_inventory(c):
    p = c.p3s("cores")
    ok = True
    cores, cd = c.cli_all("timing.inventory", "cores", "--view", "cores")
    phys = {x["PhysicalCoreID"]: x["EfficiencyClass"] for x in p["physicalCores"]}
    ok &= report("cores (vs P3S QueryCoreInfo/QueryPhysicalCoreInfo)",
                 [(x["core"], x["contextSwitchCount"], x["sampleCount"], x["maxPixEventLevel"], x["physicalCore"], x["efficiencyClass"], x["startingProcThreadId"]) for x in cores],
                 [(x["CoreID"], x["ContextSwitchCount"], x["SampleCount"], x["MaxPixEventLevel"], x["PhysicalCoreID"], phys.get(x["PhysicalCoreID"]), x["StartingProcThreadID"]) for x in p["cores"]])
    threads, _ = c.cli_all("timing.inventory", "threads", "--view", "threads")
    ok &= report("threads (vs P3S QueryThreads per process)",
                 [(t["procThreadId"], t["maxPixEventLevel"], t["startNs"], t["endNs"], t["pixEventCount"], t["contextSwitchCount"], t["sampleCount"],
                   t["pixMarkerCount"], t["apiMarkerCount"], t["apiObjectEventCount"]) for t in threads],
                 [(t["ProcThreadID"], t["MaxPixEventLevel"], t["StartTime"], t["EndTime"], t["PixEventCount"], t["ContextSwitchCount"], t["SampleCount"],
                   t["PixMarkerCount"], t["ApiMarkerCount"], t["ApiObjectEventCount"]) for t in p["threads"]])
    procs, _ = c.cli_all("timing.inventory", "processes", "--view", "processes")
    ok &= report("processes (vs P3S QueryProcesses)", [(x["pid"], x["startNs"], x["endNs"]) for x in procs],
                 [(x["ProcessID"], x["StartTime"], x["EndTime"]) for x in p["processes"]])
    return ok


def check_markers_names(c):
    mine, _ = c.cli_all("timing.markers", "markers", "--view", "names")
    theirs = c.mcp_items("tc_query_pix_markers")
    return report("marker names (vs MCP tc_query_pix_markers)", [(m["nameId"], m["cpuCount"], m["name"]) for m in mine],
                  [(t["id"], t["count"], t["name"]) for t in theirs])


def check_markers_cpu(c):
    ok = True
    ts, _ = c.cli_all("timing.inventory", "threads", "--view", "threads", "--instrumented", "true")
    for t in [t for t in ts if t["pixMarkerCount"] > 0]:
        mine, _ = c.cli_all("timing.markers", "markers", "--view", "cpu", "--thread", str(t["procThreadId"]), "--range", "all")
        theirs = c.mcp_items("tc_query_markers_in_thread", procThreadId=t["procThreadId"], startMs=0, endMs=1e7)
        ok &= report(f"cpu markers thread {t['procThreadId']} (vs MCP tc_query_markers_in_thread)",
                     [(m["instanceId"], m["timestampNs"], m["name"], m["color"], m["subType"], m["pid"], m["tid"]) for m in mine],
                     [(x["instanceId"], ns(x["timeMs"]), x["name"], x["color"], x["subType"], x["processId"], x["threadId"]) for x in theirs])
    return ok


def check_api_markers(c):
    ok = True
    ts, _ = c.cli_all("timing.inventory", "threads", "--view", "threads", "--instrumented", "true")
    for t in [t for t in ts if t["apiMarkerCount"] > 0]:
        mine, _ = c.cli_all("timing.gpu-work", "apiMarkers", "--view", "api-markers", "--thread", str(t["procThreadId"]), "--range", "all")
        theirs = c.mcp_items("tc_query_api_markers_in_range", procThreadId=t["procThreadId"], startMs=0, endMs=1e7)
        ok &= report(f"api markers thread {t['procThreadId']} (vs MCP tc_query_api_markers_in_range)",
                     [(m["apiMarkerId"], m["timestampNs"], m["name"], m["pid"], m["tid"]) for m in mine],
                     [(x["apiMarkerId"], x["timeNs"], x["name"], x["processId"], x["threadId"]) for x in theirs])
        # marker -> GPU work, against MCP's per-marker tool on a sample of markers with work
        sample = [m for m in mine if m["gpuWork"]][:40]
        diffs = 0
        for m in sample:
            w = c.mcp_items("tc_query_gpu_work_for_api_marker", apiMarkerId=m["apiMarkerId"])
            if sorted(x["gpuWorkId"] for x in w) != sorted(x["gpuWorkId"] for x in m["gpuWork"]):
                diffs += 1
        print(f"  api marker -> gpu work, {len(sample)} markers (vs MCP tc_query_gpu_work_for_api_marker): {'equal' if diffs == 0 else f'{diffs} DIFF'}")
        ok &= diffs == 0
    return ok


def check_gpu_work(c):
    ok = True
    qs, _ = c.cli_all("timing.gpu-work", "queues", "--view", "queues")
    for q in [q for q in qs if q["gpuWorkCount"]]:
        mine, _ = c.cli_all("timing.gpu-work", "work", "--view", "work", "--queue-id", str(q["queueId"]), "--range", "all")
        theirs = []
        for level in range(0, (q["maxGpuWorkLevel"] or 0) + 1):
            theirs += c.mcp_items("tc_query_gpu_work_in_api_queue", apiQueueId=q["queueId"], parallelLevel=level, startMs=0, endMs=1e7)
        ok &= report(f"gpu work queue {q['queueId']} (vs MCP tc_query_gpu_work_in_api_queue, levels 0..{q['maxGpuWorkLevel']})",
                     [(w["gpuWorkId"], w["queueId"], w["apiMarkerId"], w["executionId"], w["hardwareQueueId"], w["parallelLevel"], w["commandListIndex"], w["name"], w["beginNs"], w["endNs"]) for w in mine],
                     [(t["gpuWorkId"], t["apiQueueId"], t["apiMarkerId"], t["executionId"], t["hardwareQueueId"], t["parallelLevel"], t["commandListIndex"], t["name"], t["startTimeNs"], t["endTimeNs"]) for t in theirs])
    return ok


def check_queues(c):
    mine, _ = c.cli_all("timing.gpu-work", "queues", "--view", "queues")
    theirs = c.mcp_items("tc_query_api_queues")
    z = lambda v: v or 0  # noqa: E731  (MCP prints 0 where PIX stored no value)
    return report("api queues (vs MCP tc_query_api_queues)",
                  [(q["queueId"], q["pid"], q["adapterId"], q["name"], q["beginNs"], q["endNs"], z(q["gpuExecutionCount"]), z(q["gpuWorkCount"]), z(q["gpuMarkerCount"]),
                    z(q["apiExecutionCount"]), z(q["commandListCount"]), z(q["maxGpuExecutionLevel"]), z(q["maxGpuWorkLevel"])) for q in mine],
                  [(t["apiQueueId"], t["processId"], t["hardwareAdapterId"], t["name"], ns(t["startTimeMs"]), ns(t["endTimeMs"]), t["gpuExecutionCount"], t["gpuWorkItemCount"],
                    t["gpuMarkerCount"], t["gpuApiExecutionCount"], t["gpuCommandListCount"], t["maxGpuExecutionLevel"], t["maxGpuWorkLevel"]) for t in theirs])


def check_gpu_markers(c):
    ok = True
    qs, _ = c.cli_all("timing.gpu-work", "queues", "--view", "queues")
    for q in qs:
        mine, _ = c.cli_all("timing.markers", "markers", "--view", "gpu", "--queue-id", str(q["queueId"]), "--range", "all")
        theirs = c.mcp_items("tc_query_gpu_markers_in_api_queue", apiQueueId=q["queueId"], startMs=0, endMs=1e7)
        ok &= report(f"gpu markers queue {q['queueId']} (vs MCP)", [(m["instanceId"], m["timestampNs"], m["cpuMarkerId"], m["name"]) for m in mine],
                     [(t["instanceId"], ns(t["timeMs"]), t["cpuMarkerId"], t["name"]) for t in theirs])
    return ok


def check_api_objects(c):
    mine, _ = c.cli_all("timing.api-objects", "objects", "--range", "all")
    theirs = c.mcp_items("tc_query_api_objects")

    def m_row(o):
        r = o.get("resource")
        return (o["apiObjectId"], o["uniqueIdWithinType"], tuple(o["names"]), o["displayName"], o["type"], o["pid"], o["tid"], o["createNs"], o["endNs"], o["hasEndTime"],
                o["allocateNs"] or 0, o["hasAllocation"], o["isAllocationOwner"], int(o["gpuVirtualAddress"] or "0x0", 16), o["sizeBytes"] or 0, o["alignment"] or 0,
                o["flagsValue"] or 0,
                (r["resourceType"], r["dimension"], r["width"], r["height"], r["depthOrArraySize"], r["mipLevels"], r["format"], r["sampleCount"], r["sampleQuality"], r["layout"]) if r else None,
                o["commandAllocator"]["commandListTypeValue"] if o.get("commandAllocator") else None,
                (o["descriptorHeap"]["descriptorHeapTypeValue"], o["descriptorHeap"]["descriptorCount"], o["descriptorHeap"]["nodeMask"]) if o.get("descriptorHeap") else None)

    def t_row(t):
        r = t["resource"]
        return (t["apiObjectId"], t["uniqueIdWithinType"], tuple(t["names"]), t["displayName"], t["type"], t["processId"], t["threadId"], t["startTimeNs"], t["endTimeNs"], t["hasEndTime"],
                t["allocateTimeNs"], t["hasAllocation"], t["isAllocationOwner"], t["gpuVirtualBaseAddress"], t["sizeBytes"], t["alignment"], t["flags"],
                (r["resourceType"], r["dimension"], r["width"], r["height"], r["depthOrArraySize"], r["mipLevels"], r["format"], r["sampleCount"], r["sampleQuality"], r["layout"]) if r else None,
                t["commandAllocator"]["commandListType"] if t["commandAllocator"] else None,
                (t["descriptorHeap"]["descriptorHeapType"], t["descriptorHeap"]["descriptorCount"], t["descriptorHeap"]["nodeMask"]) if t["descriptorHeap"] else None)
    return report("api objects (vs MCP tc_query_api_objects)", [m_row(o) for o in mine], [t_row(t) for t in theirs])


def check_executions(c):
    mine, _ = c.cli_all("timing.gpu-work", "executions", "--view", "executions", "--range", "all")
    ecl = c.p3s("ecl")
    ok = report("ECL executions (vs P3S QueryGpuApiExecutionInApiQueue)",
                [(e["executionId"], e["queueId"], e["procThreadId"], e["submitNs"], e["beginNs"], e["endNs"], e["frameToken"] or 0) for e in mine],
                [(x["InstanceID"], x["ApiQueueID"], x["ProcThreadID"], x["SubmitTime"], x["StartTime"], x["EndTime"], x["FrameToken"]) for x in ecl])
    cls = c.p3s("cmdlists")
    ok &= report("command lists (vs P3S QueryCommandListInApiQueue + QueryCommandListApiMarkers)",
                 [(cl["commandListId"], e["executionId"], cl["index"], cl["beginNs"], cl["endNs"], cl["parallelLevel"], cl["firstApiMarkerId"], cl["lastApiMarkerId"])
                  for e in mine for cl in e["commandLists"]],
                 [(x["Id"], x["ExecutionID"], x["Index"], x["StartTime"], x["EndTime"], x["ParallelLevel"],
                   x["beginApiMarker"]["InstanceID"] if x.get("beginApiMarker") else None, x["endApiMarker"]["InstanceID"] if x.get("endApiMarker") else None) for x in cls])
    return ok


def check_links(c):
    execs, d = c.cli_all("timing.cpu-gpu-links", "executions", "--view", "executions", "--range", "all")
    lg = c.p3s("links-gpu")

    def mk(m):
        return (m["cpuMarkerId"], m["timestampNs"], m["procThreadId"], m["subType"]) if m else None

    def pk(m):
        return (m["InstanceID"], m["Time"], m["ProcThreadID"], m["SubType"]) if m else None
    ok = report("GPU execution -> CPU begin/end markers (vs P3S QueryCpuMarkersForGpuExecution)",
                [(e["gpuExecutionId"], e["eventId"], e["queueId"], e["level"], e["beginNs"], e["endNs"], mk(e["cpuBegin"]), mk(e["cpuEnd"])) for e in execs],
                [(x["gpu"]["InstanceID"], x["gpu"]["EventID"], x["gpu"]["ApiQueueID"], x["gpu"]["StackLevel"], x["gpu"]["StartTime"], x["gpu"]["EndTime"], pk(x["begin"]), pk(x["end"])) for x in lg])
    links, _ = c.cli_all("timing.cpu-gpu-links", "links", "--view", "links", "--range", "all")
    unlinked, _ = c.cli_all("timing.cpu-gpu-links", "markers", "--view", "unlinked", "--range", "all")
    lc = c.p3s("links-cpu")
    mine = sorted([(x["cpuMarkerId"], x["gpu"]["gpuExecutionId"]) for x in links] + [(m["cpuMarkerId"], None) for m in unlinked])
    theirs = sorted([(x["marker"]["InstanceID"], g["InstanceID"]) for x in lc for g in x["gpu"]] +
                    [(x["marker"]["InstanceID"], None) for x in lc if not x["gpu"] and x["marker"]["SubType"] in ("GpuBegin", "GpuEnd")])
    ok &= report(f"CPU marker -> GPU executions (vs P3S QueryGpuExecutionForCpuMarker; linkCount {d['linkCount']})", mine, theirs)
    return ok


def check_custom(c):
    types, _ = c.cli_all("timing.custom-data", "types", "--view", "types")
    pc = c.p3s("custom")
    ok = report("custom data types (vs P3S QueryCustomDataTypes)", [(t["typeId"], t["markerCount"], t["executionCount"]) for t in types],
                [(x["InstanceID"], x["MarkerCount"], x["EventCount"]) for x in pc])
    markers, _ = c.cli_all("timing.custom-data", "markers", "--view", "markers", "--range", "all")
    ok &= report("custom markers (vs P3S QueryCustomMarkersInDataType)", [(m["instanceId"], m["typeId"], m["timestampNs"], m["color"]) for m in markers],
                 [(m["InstanceID"], m["DataTypeID"], m["Time"], "#%08X" % m["Color"]) for x in pc for m in x["markers"]])
    execs, _ = c.cli_all("timing.custom-data", "executions", "--view", "executions", "--range", "all")
    ok &= report("custom executions (vs P3S QueryCustomExecutionsInDataType)", [(e["instanceId"], e["typeId"], e["beginNs"], e["endNs"]) for e in execs],
                 [(m["InstanceID"], m["DataTypeID"], m["StartTime"], m["EndTime"]) for x in pc for m in x["executions"]])
    return ok


def check_frames(c):
    f = c.cli("timing.custom-data", "--view", "frames")
    p = c.p3s("frames")
    mine = (f["state"] == "stored", len(f["frames"] or []))
    theirs = (p["stored"], len(p["frames"]))
    print(f"gpu frames (stored, count): pix-cli {mine} p3s {theirs} {'equal' if mine == theirs else 'DIFF'}")
    return mine == theirs


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--pix-cli", required=True)
    ap.add_argument("--capture", required=True)
    ap.add_argument("--mcp-copy", required=True)
    ap.add_argument("--p3s-exe", required=True)
    ap.add_argument("--p3s-copy", required=True)
    ap.add_argument("checks", nargs="*")
    args = ap.parse_args()
    c = Ctx(args)
    ok = True
    try:
        for name in args.checks or ALL:
            ok &= globals()["check_" + name.replace("-", "_")](c)
    finally:
        if c._mcp:
            c._mcp.close()
    sys.exit(0 if ok else 1)


if __name__ == "__main__":
    main()
