"""Compare the batch-P timing atoms (T1.13, T1.15, T1.17, T1.18) with PIX's own answers, record by record.

  python -I compare_p.py --pix-cli <pix-cli.exe> --capture <wpix> --mcp-copy <copy1.wpix>
                         --p3s-exe <timing-p3s-oracle.exe> --p3s-copy <copy2.wpix> CHECK...

Oracles (each gets its own run-local copy, never --capture):
  MCP  PixTimingCapturesMcp.exe (tools/probes/timing-mcp-oracle/mcp_client.py)
  P3S  tools/probes/timing-p3s-oracle (PIX's Microsoft.PIX.Storage.Query over PixStorage.dll)
CHECKs:
  pagefaults   timing.page-faults --process all       vs P3S QueryPageFaultsInThread over every thread
  custom       timing.memory allocators / events of every CustomAlloc allocator
                                                      vs MCP tc_query_memory_allocators, tc_query_raw_memory_events_in_allocator
  residency    timing.gpu-residency (every view)      vs P3S QueryResidenceOperations, Query*Stored; MCP tc_query_residence_operations
  ds14         timing.directstorage (every view)      vs P3S QueryDS14*; MCP tc_query_ds14_queues / files / queue / processing operations
Prints one line per comparison (equal / DIFF with counts); exit code 1 if any differs.
"""
import argparse
import json
import os
import subprocess
import sys

sys.dont_write_bytecode = True
HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(HERE, "..", "timing-mcp-oracle"))
from mcp_client import McpOracle  # noqa: E402

ALL_MS = (0.0, 1.0e9)


class Ctx:
    def __init__(self, args):
        self.args = args
        self._mcp = None
        self._p3s = {}
        self.ok = True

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
            if d.get("state") == "not-stored":
                return None, d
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

    def report(self, name, a, b):
        same = a == b
        self.ok &= same
        n = len(a) if isinstance(a, (list, dict)) else a
        m = len(b) if isinstance(b, (list, dict)) else b
        print(f"{name}: pix-cli {n}, PIX {m} {'equal' if same else 'DIFF'}")
        if not same and isinstance(a, list) and isinstance(b, list):
            for x, y in zip(a, b):
                if x != y:
                    print(f"   first difference: pix-cli {x}\n                     PIX     {y}")
                    break


def hexint(s):
    return int(s, 16) if isinstance(s, str) else s


def u64(v):
    return v & 0xFFFFFFFFFFFFFFFF


def check_pagefaults(c):
    mine, _ = c.cli_all("timing.page-faults", "faults", "--process", "all", "--range", "all")
    mine = mine or []
    a = sorted((f["pageFaultId"], f["procThreadId"], f["timestampNs"], f["type"], hexint(f["faultingAddress"]), hexint(f["faultedPageAddress"])) for f in mine)
    b = sorted((f["Id"], f["ProcThreadID"], f["Timestamp"], f["FaultType"], f["FaultingAddress"], f["FaultedPageAddress"]) for f in c.p3s("pagefaults"))
    c.report("pagefaults (id, thread, time, type, faulting, page)", a, b)


def check_custom(c):
    allocs, _ = c.cli_all("timing.memory", "allocators", "--view", "allocators")
    custom = [x for x in allocs if x["allocatorId"] >= 32]
    m = [x for x in c.mcp_items("tc_query_memory_allocators") if str(x["allocatorId"]).startswith("CustomAlloc")]
    c.report("custom allocators (procAllocatorId, pid, kind, commits, decommits, maxLeak)",
             sorted((x["procAllocatorId"], x["pid"], x["kind"], x["commitCount"], x["decommitCount"], x["maxLeakSize"]) for x in custom),
             sorted((x["procAllocatorId"], x["processId"], x["allocatorId"], x["commitEventCount"], x["decommitEventCount"], x["maxLeakSize"]) for x in m))
    for x in custom:
        ev, _ = c.cli_all("timing.memory", "events", "--view", "events", "--allocator", str(x["procAllocatorId"]), "--range", "all")
        me = c.mcp_items("tc_query_raw_memory_events_in_allocator", procAllocatorId=x["procAllocatorId"], startMs=ALL_MS[0], endMs=ALL_MS[1])
        c.report(f"  events {x['kind']} (instanceId, time, base, size, flags, tid, isFree)",
                 sorted((e["instanceId"], round(e["timestampNs"] / 1e6, 6), hexint(e["baseAddress"]), e["size"], e["flagsValue"], e["tid"], e["isFree"]) for e in ev),
                 sorted((e["instanceId"], round(e["timeMs"], 6), e["baseAddress"], e["size"], e["flagsValue"], e["osThreadId"], e["isFree"]) for e in me))


def check_residency(c):
    p = c.p3s("residency")
    views = {"operations": ("residenceOperations", "residenceOperationsStored"), "demotions": ("demotedAllocations", "demotedAllocationsStored"),
             "migrations": ("allocationMigrations", "allocationMigrationsStored"), "usage-samples": (None, "memoryUsageSamplesStored")}
    for view, (items, flag) in views.items():
        mine, d = c.cli_all("timing.gpu-residency", {"operations": "operations", "demotions": "demotions", "migrations": "migrations", "usage-samples": "samples"}[view],
                            "--view", view, "--range", "all")
        c.report(f"residency {view} stored", d["state"] == "stored", p[flag])
        if view == "operations" and mine is not None:
            c.report("  residence operations (id, uniqueId, object, time, count, op, type, pid)",
                     sorted((o["id"], o["uniqueIdWithinType"], o["objectId"], o["timestampNs"], o["residencyCount"], o["operation"], o["objectType"], o["pid"]) for o in mine),
                     sorted((o["Id"], o["UniqueIdWithinType"], o["ObjectId"], o["Timestamp"], o["ResidencyCount"], o["OperationType"], o["ObjectType"], o["ProcessID"]) for o in p[items]))
            mm = c.mcp_items("tc_query_residence_operations", startMs=ALL_MS[0], endMs=ALL_MS[1])
            c.report("  residence operations vs MCP",
                     sorted((o["id"], o["uniqueIdWithinType"], o["objectId"], round(o["timestampNs"] / 1e6, 6), o["residencyCount"], o["operation"], o["objectType"], o["pid"]) for o in mine),
                     sorted((o["id"], o["uniqueIdWithinType"], o["objectId"], round(o["timeMs"], 6), o["residencyCount"], o["operationType"], o["objectType"], o["processId"]) for o in mm))
        elif mine is not None and items:
            c.report(f"  {view} count", len(mine), len(p[items]))
    _, snap = c.cli_all("timing.gpu-residency", "snapshots", "--view", "snapshots", "--range", "all")
    print(f"residency snapshots: {snap['state']} (no PIX query)")


QTYPE = {"Submit": "DS14Submit"}


def check_ds14(c):
    p = c.p3s("ds14")
    queues, d = c.cli_all("timing.directstorage", "queues", "--view", "queues")
    if queues is None:
        c.report("ds14 queues stored", False, len(p["queues"]) > 0)
        return
    c.report("ds14 queues (id, pid, handle, source, capacity, priority, device, flags, start, end, queueOps, processingOps)",
             [(q["queueId"], q["pid"], hexint(q["queueHandle"]), {"File": 0, "Memory": 1}[q["sourceType"]], q["capacity"], q["priorityValue"], hexint(q["deviceHandle"]), q["flags"],
               q["createNs"], q["closeNs"], q["queueOperationCount"], q["processingOperationCount"]) for q in queues],
             [(q["QueueID"], q["ProcessID"], q["QueueHandle"], q["SourceType"], q["Capacity"], q["Priority"], q["DeviceHandle"], q["Flags"], q["StartTime"], q["EndTime"],
               q["QueueOperationCount"], q["ProcessingOperationCount"]) for q in p["queues"]])
    mq = c.mcp_items("tc_query_ds14_queues")
    c.report("  queues vs MCP (id, pid, handle, name, start, end, counts)",
             [(q["queueId"], q["pid"], hexint(q["queueHandle"]), q["name"], q["createNs"], q["closeNs"], q["queueOperationCount"], q["processingOperationCount"]) for q in queues],
             [(q["queueId"], q["processId"], q["queueHandle"], q["name"], q["startTimeNs"], q["endTimeNs"], q["queueOperationCount"], q["processingOperationCount"]) for q in mq])
    files, _ = c.cli_all("timing.directstorage", "files", "--view", "files")
    c.report("ds14 files (id, pid, handle, open, close)",
             [(f["fileId"], f["pid"], hexint(f["fileHandle"]), f["openNs"], f["closeNs"]) for f in files],
             [(f["FileID"], f["ProcessID"], f["FileHandle"], f["OpenTimestamp"], f["CloseTimestamp"]) for f in p["files"]])
    mf = c.mcp_items("tc_query_ds14_files", queueId=queues[0]["queueId"])
    c.report("  files vs MCP (id, pid, handle, path, open, close)",
             [(f["fileId"], f["pid"], hexint(f["fileHandle"]), f["path"], f["openNs"], f["closeNs"]) for f in files],
             [(f["fileId"], f["processId"], f["fileHandle"], f["path"], f["openTimeNs"], f["closeTimeNs"]) for f in mf])
    sa, sd = c.cli_all("timing.directstorage", "statusArrays", "--view", "status-arrays")
    c.report("ds14 status arrays", sa if sa is not None else [], p["statusArrays"])
    qkeys = ["InstanceID", "QueueID", "Type", "ProcThreadID", "Timestamp", "RequestID", "FileID", "Offset", "SourceSize", "UncompressedSize", "SourceType", "DestinationType",
             "CompressionFormat", "StatusArrayHandle", "StatusIndex", "Hresult", "FenceHandle", "FenceValue", "NumRequests", "EventHandle"]
    pkeys = ["InstanceID", "QueueID", "RequestID", "Type", "ProcThreadID", "BeginTimestamp", "EndTimestamp", "FileID", "Offset", "SourceSize", "UncompressedSize",
             "CompressionFormat", "DestinationType", "Hresult"]
    src = {"File": 0, "Memory": 1}
    dst = {"Memory": 0, "Buffer": 1, "TextureRegion": 2, "MultipleSubresources": 3, "Tiles": 4, "MultipleSubresourcesRange": 5}
    cmp = {"None": 0, "GDeflate": 1}

    def mine_q(o):
        hr = o.get("hresult")
        return (o["instanceId"], o["queueId"], QTYPE.get(o["type"], o["type"]), o["procThreadId"], o["timestampNs"], o.get("requestId", 0), o.get("fileId", 0), o.get("offset", 0),
                o.get("sourceSize", 0), o.get("uncompressedSize", 0), src.get(o.get("sourceType"), 0), dst.get(o.get("destinationType"), 0), cmp.get(o.get("compressionFormat"), 0),
                hexint(o.get("statusArrayHandle", 0)), o.get("statusIndex", 0), u64(int(hr, 16)) & 0xFFFFFFFF if hr else 0, hexint(o.get("fenceHandle", 0)), o.get("fenceValue", 0),
                o.get("numRequests", 0), hexint(o.get("eventHandle", 0)))

    def mine_p(o):
        hr = o.get("hresult")
        return (o["instanceId"], o["queueId"], o["requestId"], o["type"], o["procThreadId"], o["beginNs"], o["endNs"], o.get("fileId", 0), o.get("offset", 0), o.get("sourceSize", 0),
                o.get("uncompressedSize", 0), cmp.get(o.get("compressionFormat"), 0), dst.get(o.get("destinationType"), 0), int(hr, 16) if hr else 0)

    def pix(o, keys):
        return tuple((o[k] & 0xFFFFFFFF) if k == "Hresult" else o[k] for k in keys)

    for q in queues:
        pq = next(x for x in p["queues"] if x["QueueID"] == q["queueId"])
        qo, qd = c.cli_all("timing.directstorage", "queueOps", "--view", "queue-ops", "--queue", str(q["queueId"]), "--range", "all")
        c.report(f"ds14 queue {q['queueId']} queue ops (all fields)", [mine_q(o) for o in qo], [pix(o, qkeys) for o in pq["queueOps"]])
        po, pd = c.cli_all("timing.directstorage", "processingOps", "--view", "processing-ops", "--queue", str(q["queueId"]), "--range", "all")
        c.report(f"ds14 queue {q['queueId']} processing ops (all fields)", [mine_p(o) for o in po], [pix(o, pkeys) for o in pq["processingOps"]])
        c.report(f"  undecoded records queue {q['queueId']}", qd["undecodedRecords"] + pd["undecodedRecords"], 0)
        mqo = c.mcp_items("tc_query_ds14_queue_operations", queueId=q["queueId"], startMs=ALL_MS[0], endMs=ALL_MS[1])
        mpo = c.mcp_items("tc_query_ds14_processing_operations", queueId=q["queueId"], startMs=ALL_MS[0], endMs=ALL_MS[1])
        c.report(f"  queue {q['queueId']} op counts vs MCP (queue, processing)", (len(qo), len(po)), (len(mqo), len(mpo)))
    print(f"ds14 legacy family: {d['legacy']['state']}; P3S QueryDsQueueInfos: {len(p['legacyQueues'])} queues")


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--pix-cli", required=True)
    ap.add_argument("--capture", required=True)
    ap.add_argument("--mcp-copy", required=True)
    ap.add_argument("--p3s-exe", required=True)
    ap.add_argument("--p3s-copy", required=True)
    ap.add_argument("checks", nargs="+")
    args = ap.parse_args()
    for p in (args.mcp_copy, args.p3s_copy):
        if os.path.abspath(p) == os.path.abspath(args.capture):
            sys.exit("oracle copies must differ from --capture")
    c = Ctx(args)
    try:
        for ch in args.checks:
            {"pagefaults": check_pagefaults, "custom": check_custom, "residency": check_residency, "ds14": check_ds14}[ch](c)
    finally:
        if c._mcp:
            c._mcp.close()
    sys.exit(0 if c.ok else 1)


if __name__ == "__main__":
    main()
