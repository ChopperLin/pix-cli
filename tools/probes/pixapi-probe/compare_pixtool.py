"""Compare pixapi-probe output with pixtool's save-event-list CSV (AGENTS.md rule 6).

usage: python -I compare_pixtool.py <probe.json> <pixtool events.csv> [queue id]

Mapping under test (2610.28):
  CSV "Queue ID" (the event index)  == PIX_EVENT_INFO.Index
  CSV "Parent" (-1 for roots)       == PIX_EVENT_INFO.ParentIndex (0xFFFFFFFF for roots)
  CSV "Name"                        == PIX_EVENT_INFO.Name
  CSV "Global ID" (empty if none)   == PIX_EVENT_INFO.GpuId (0xFFFFFFFF if none)
Prints one JSON object.
"""
import csv, io, json, sys

NONE = 0xFFFFFFFF


def load_csv(path):
    text = open(path, encoding="utf-8-sig").read()
    rows = []
    for line in text.splitlines()[1:]:
        if not line.strip():
            continue
        # "index, parent, name, global id": the name may contain commas, so split from both ends.
        head = line.split(", ", 2)
        name, _, gid = head[2].rpartition(", ")
        if not _:  # trailing empty Global ID is written as "name, "
            name, gid = head[2].rstrip(","), ""
        name = name.strip()
        if len(name) >= 2 and name[0] == '"' and name[-1] == '"':  # CSV-quoted (name contains commas)
            name = name[1:-1].replace('""', '"')
        rows.append((int(head[0]), int(head[1]), name, int(gid) if gid.strip() else None))
    return rows


def main():
    probe = json.load(open(sys.argv[1], encoding="utf-8"))
    rows = load_csv(sys.argv[2])
    want_queue = int(sys.argv[3]) if len(sys.argv) > 3 else None
    queues = [q for q in probe["queues"] if q.get("eventsRead", True) and q["events"] is not None]
    if want_queue is not None:
        queues = [q for q in queues if q["id"] == want_queue]
    q = queues[0]
    api = [(e["index"], -1 if e["parentIndex"] == NONE else e["parentIndex"], e["name"],
            None if e["gpuId"] == NONE else e["gpuId"]) for e in q["events"]]
    mismatches, csv_lossy = [], []
    for i, (a, c) in enumerate(zip(api, rows)):
        if a == c:
            continue
        # pixtool separates fields with ", " and trims, so leading/trailing name whitespace is lost.
        if a[:2] == c[:2] and a[3] == c[3] and a[2].strip() == c[2]:
            csv_lossy.append({"position": i, "apiName": a[2]})
        else:
            mismatches.append({"position": i, "api": a, "pixtool": c})
    print(json.dumps({
        "queue": {"id": q["id"], "name": q["name"]},
        "apiEvents": len(api), "pixtoolEvents": len(rows),
        "apiGlobalIds": sum(1 for a in api if a[3] is not None),
        "pixtoolGlobalIds": sum(1 for c in rows if c[3] is not None),
        "mismatchCount": len(mismatches) + abs(len(api) - len(rows)),
        "firstMismatches": mismatches[:10],
        "csvWhitespaceLossCount": len(csv_lossy),
        "csvWhitespaceLoss": csv_lossy[:10],
        "match": not mismatches and len(api) == len(rows),
    }, indent=1))


main()
