"""T2.15 probe: what PIX's P3SExtractCaptureEx keeps, family by family (timing SQLite, read only).

  python -I extract_families.py <input.wpix> <extracted.wpix> <beginNs> <endNs>

For each timestamped family: rows in the extracted capture, rows of the input inside [begin, end] (by timestamp, or for
intervals fully inside / overlapping), and rows of the extracted capture outside the range. Prints one JSON document.
"""
import json
import os
import sqlite3
import sys

PIX = os.environ.get("PIX_DIR", r"C:\Program Files\Microsoft PIX\2610.28")

POINT = {   # family: (table, time column, key columns for equality)
    "ContextSwitch": ("ContextSwitch", "Timestamp", "Core, Timestamp, FromProcThreadId, ToProcThreadId"),
    "CpuSample": ("CpuSample", "Timestamp", "Core, Timestamp, ProcThreadId"),
    "PixCounters": ("PixCounters c join PixCounterInfo i on i.Id = c.CounterId join Strings n on n.Id = i.NameId", "Timestamp", "n.Value, Timestamp, c.Value"),
    "CpuMemoryEvent": ("CpuMemoryEvent", "Timestamp", "OSProcessId, AllocatorId, Timestamp, BaseAddress, Size, IsFree"),
    "PixThreadCallstack": ("PixThreadCallstack p join Stacks s on s.Id = p.StackId", "Timestamp", "OSThreadId, Timestamp, s.Addresses"),
    "CustomMarker": ("CustomMarker", "Timestamp", "MarkerInfoId, Timestamp"),
    "PixCpuMarker": ("PixCpuMarker", "Timestamp", "Timestamp, Color"),
}
SPAN = {
    "PixCpuExecution": ("PixCpuExecution x join PixEventInfo i on i.Id = x.EventId join Strings n on n.Id = i.NameId", "BeginTimestamp", "EndTimestamp", "n.Value, BeginTimestamp, EndTimestamp"),
    "PixGpuExecution": ("PixGpuExecution x join PixEventInfo i on i.Id = x.EventId join Strings n on n.Id = i.NameId", "BeginTimestamp", "EndTimestamp", "n.Value, BeginTimestamp, EndTimestamp"),
    "FileEvents": ("FileEvents", "BeginTimestamp", "EndTimestamp", "DeviceId, BeginTimestamp, EndTimestamp, Offset, Size, TypeId"),
}


def open_db(p):
    c = sqlite3.connect(f"file:{p}?mode=ro", uri=True)
    c.enable_load_extension(True)
    c.load_extension(os.path.join(PIX, "PixStorage.dll"), entrypoint="sqlite3_batchexpand_init")
    return c


def rows(c, sql):
    try:
        return c.execute(sql).fetchall()
    except sqlite3.Error as e:
        return str(e)


def main():
    src, dst, b, e = sys.argv[1], sys.argv[2], int(sys.argv[3]), int(sys.argv[4])
    a, x = open_db(src), open_db(dst)
    out = {"facts": {"input": dict(a.execute("select Id, Value from CaptureFacts where Id in (1,2,3,4,24)").fetchall()),
                     "output": dict(x.execute("select Id, Value from CaptureFacts where Id in (1,2,3,4,24)").fetchall())}}
    for fam, (t, col, keys) in POINT.items():
        o = rows(x, f"select {keys} from {t}")
        i = rows(a, f"select {keys} from {t} where +{col} >= {b} and +{col} <= {e}")
        if isinstance(o, str) or isinstance(i, str):
            out[fam] = {"error": o if isinstance(o, str) else i}
            continue
        so, si = set(o), set(i)
        tcol = keys.split(", ").index(col)
        extra = sorted(so - si)
        if fam == "PixCounters" and extra:   # neighbours: the last sample before and the first after the range, per counter
            allc = rows(a, f"select {keys} from {t} order by Timestamp")
            nb = set()
            for name in {r[0] for r in allc}:
                ser = [r for r in allc if r[0] == name]
                before = [r for r in ser if r[1] < b]
                after = [r for r in ser if r[1] > e]
                if before: nb.add(before[-1])
                if after: nb.add(after[0])
            out.setdefault("notes", {})["PixCounters outside = one neighbour each side per counter"] = set(extra) == nb
        out[fam] = {"output": len(o), "inputInRange": len(i), "equalSets": so == si, "outputOnly": len(so - si), "inputOnly": len(si - so),
                    "outputOutside": sum(1 for r in o if not (b <= r[tcol] <= e)),
                    "outputMinMax": [min((r[tcol] for r in o), default=None), max((r[tcol] for r in o), default=None)]}
    for fam, (t, bc, ec, keys) in SPAN.items():
        o = rows(x, f"select {keys} from {t}")
        inside = rows(a, f"select {keys} from {t} where +{bc} >= {b} and +{ec} <= {e}")
        overl = rows(a, f"select {keys} from {t} where +{bc} <= {e} and +{ec} >= {b}")
        begins = rows(a, f"select {keys} from {t} where +{bc} >= {b} and +{bc} <= {e}")
        if any(isinstance(v, str) for v in (o, inside, overl, begins)):
            out[fam] = {"error": [v for v in (o, inside, overl, begins) if isinstance(v, str)][0]}
            continue
        so = set(o)
        out.setdefault("notes", {})[fam + " output - overlapping"] = [list(r) for r in sorted(so - set(overl))][:3]
        out["notes"][fam + " overlapping - output"] = [list(r) for r in sorted(set(overl) - so)][:3]
        bi, ei = keys.split(", ").index(bc), keys.split(", ").index(ec)
        out[fam] = {"output": len(o), "inputInside": len(inside), "inputOverlapping": len(overl), "inputBeginsInside": len(begins),
                    "equalsInside": so == set(inside), "equalsOverlapping": so == set(overl), "equalsBeginsInside": so == set(begins),
                    "outputNotOverlapping": sum(1 for r in o if not (r[bi] <= e and r[ei] >= b)),
                    "outputBeginMinMax": [min((r[bi] for r in o), default=None), max((r[bi] for r in o), default=None)],
                    "outputEndMax": max((r[ei] for r in o), default=None)}
    for t in ("Processes", "Threads", "Cores", "Images", "ApiObjects", "Strings", "PixEventInfo", "PixCounterInfo", "Bookmarks", "Messages", "MemoryAllocatorInfo", "Win32Device"):
        out.setdefault("tables", {})[t] = {"input": rows(a, f"select count(*) from {t}")[0][0], "output": rows(x, f"select count(*) from {t}")[0][0]}
    print(json.dumps(out, indent=1))


if __name__ == "__main__":
    main()
