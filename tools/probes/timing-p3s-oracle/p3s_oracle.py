"""Oracle only: PIX's own native timing queries (P3S* exports of PixStorage.dll, PIX 2610.28).

pix-cli never calls these exports (they are internal and undocumented; AGENTS.md rule 1 and 7).
This probe asks PIX's engine for the numbers the timing GUI shows (Capture Summary "CPU
Utilization %" and "Thread core usage", memory pivot pairing, sampled-function and
context-switch stack aggregation, PIX event scheduled / stalled time) so the pix-cli atoms and
wrappers can be compared with them value by value.

  python -I p3s_oracle.py <run-local copy.wpix> COMMAND [args]

Commands (times in ns, the capture timebase; JSON on stdout):
  cores                                     number of logical cores
  thread-runs  <core> <start> <end>         P3SQueryCoreThreadRuns: run ns per procThreadId on a core
  cpu-usage    <core> <pid> <start> <end> <all:0|1>   P3SQueryCpuUsageRange (aggregate)
  allocations  <procAllocatorId> <start> <end>         P3SAnalyzeMemoryAllocations: events + pairs
  memory-events <procAllocatorId> <start> <end>        P3SQueryMemoryEventsInAllocatorEx (outstandingSize)
  leak-size    <procAllocatorId> <start> <end>         P3SQueryCpuMemoryLeakSizeRange
  sample-stacks <ptid,ptid..> <start> <end>            P3SQueryAggregateStackSamples (profile source 0)
  switch-stacks <ptid,ptid..> <start> <end> <cores>    P3SQueryAggregateContextSwitchStacks
  executions   <ptid> <level> <start> <end>            P3SQueryExecutionsInThread
  event-times  <eventId> <pid> <start> <end>           P3SQueryPixEvent{Duration,ScheduledTime,StalledTime}Range
  thread-event-times <eventId> <ptid> <start> <end> <minLevel> <maxLevel>
                                            P3SQueryPixCpuConsolidatedEvent{ScheduledTime,Stall}Range for one thread
  metric <type> <key> <start> <end>         a derived metric series: P3SQuery<type>Values points and P3SQuery<type>Range
                                            (type CpuMemoryUsage | CpuMemoryEventRate | CpuMemoryLeakSize <procAllocatorId>,
                                            Win32DeviceUtilization | Win32DeviceBandwidth <deviceId>, CpuUsage <core:pid:all>,
                                            ApiObjectMemoryUsage <pid>, TitleMemoryUsage 0, PixCounterRateSeconds | PixCounterRateSclks <counterId>)

Always pass a run-local copy (PIX may write to captures it opens; rule 12). The storage is opened
read-only (CaptureOpenConfig.Writable = 0).
"""
import ctypes as C
import json
import os
import sys

PIX = os.environ.get("PIX_DIR", r"C:\Program Files\Microsoft PIX\2610.28")


class Agg(C.Structure):
    _fields_ = [("StartTime", C.c_int64), ("EndTime", C.c_int64), ("Count", C.c_uint64), ("Min", C.c_double), ("Max", C.c_double),
                ("Avg", C.c_double), ("Sum", C.c_double), ("MinId", C.c_int64), ("MaxId", C.c_int64)]


class RawMem(C.Structure):
    _fields_ = [("InstanceID", C.c_uint64), ("ProcAllocatorID", C.c_uint64), ("Timestamp", C.c_int64), ("BaseAddress", C.c_uint64),
                ("Size", C.c_uint64), ("Flags", C.c_uint64), ("OSThreadId", C.c_uint32), ("IsFree", C.c_int8)]


class MemEx(C.Structure):
    _fields_ = [("InstanceID", C.c_uint64), ("ProcAllocatorID", C.c_uint64), ("Timestamp", C.c_int64), ("BaseAddress", C.c_uint64),
                ("Size", C.c_uint64), ("OutstandingSize", C.c_uint64), ("Flags", C.c_uint64), ("OSThreadId", C.c_uint32), ("IsFree", C.c_int8)]


class Alloc(C.Structure):
    _fields_ = [("AllocEventID", C.c_uint64), ("BaseAddress", C.c_uint64), ("Size", C.c_uint64), ("FreeEventID", C.c_uint64)]


class SampleAgg(C.Structure):
    _fields_ = [("StackID", C.c_uint64), ("ProcThreadID", C.c_uint64), ("Count", C.c_uint64), ("FirstTimestamp", C.c_int64),
                ("CoreID", C.c_uint32), ("Reserved", C.c_uint32)]


class SwitchAgg(C.Structure):
    _fields_ = [("StackID", C.c_uint64), ("FromProcThreadID", C.c_uint64), ("ToProcThreadID", C.c_uint64), ("Count", C.c_uint64),
                ("FirstTimestamp", C.c_int64), ("WaitReason", C.c_uint32), ("Reserved", C.c_uint32)]


class Exec(C.Structure):
    _fields_ = [("InstanceID", C.c_uint64), ("StartTime", C.c_int64), ("EndTime", C.c_int64), ("EventID", C.c_uint64), ("NameID", C.c_uint64),
                ("ProcThreadID", C.c_uint64), ("Color", C.c_uint32), ("StackLevel", C.c_uint32)]


class CounterValue(C.Structure):
    _fields_ = [("Time", C.c_int64), ("Value", C.c_double), ("SourceId", C.c_int64)]


class ExecRange(C.Structure):
    _fields_ = [("ProcThreadID", C.c_uint64), ("StartTime", C.c_int64), ("EndTime", C.c_int64)]


def agg(a):
    return {"count": a.Count, "min": a.Min, "max": a.Max, "avg": a.Avg, "sum": a.Sum, "startNs": a.StartTime, "endNs": a.EndTime}


class P3S:
    def __init__(self, path):
        os.add_dll_directory(PIX)
        self.dll = C.WinDLL(os.path.join(PIX, "PixStorage.dll"))
        self.h = C.c_void_p()
        writable = C.c_int(0)
        hr = self.dll.P3SOpenStorage(C.c_wchar_p(os.path.abspath(path)), C.byref(writable), C.byref(self.h))
        self.check(hr, "P3SOpenStorage")

    @staticmethod
    def check(hr, what):
        if hr & 0xFFFFFFFF >= 0x80000000:
            raise RuntimeError(f"{what} failed: 0x{hr & 0xFFFFFFFF:08x}")

    def close(self):
        self.dll.P3SCloseStorage(self.h)

    def cores(self):
        n = C.c_uint32()
        self.check(self.dll.P3SQueryNumCores(self.h, C.byref(n)), "P3SQueryNumCores")
        return n.value

    def thread_runs(self, core, start, end):
        out = {}
        CB = C.CFUNCTYPE(None, C.c_void_p, C.c_uint64, C.c_int64)

        def cb(_, ptid, run):
            out[ptid] = out.get(ptid, 0) + run
        f = CB(cb)
        self.check(self.dll.P3SQueryCoreThreadRuns(self.h, C.c_uint32(core), C.c_int64(start), C.c_int64(end), None, f), "P3SQueryCoreThreadRuns")
        return {str(k): v for k, v in sorted(out.items())}

    def cpu_usage(self, core, pid, start, end, all_processes):
        a = Agg()
        self.check(self.dll.P3SQueryCpuUsageRange(self.h, C.c_uint32(core), C.c_uint32(pid), C.c_int64(start), C.c_int64(end),
                                                  C.c_int(1 if all_processes else 0), C.byref(a)), "P3SQueryCpuUsageRange")
        return agg(a)

    def allocations(self, pa, start, end):
        events, allocs = [], []
        ECB = C.CFUNCTYPE(C.c_int, C.c_void_p, C.POINTER(RawMem))   # struct > 8 bytes: passed by reference on x64
        ACB = C.CFUNCTYPE(C.c_int, C.c_void_p, C.POINTER(Alloc))

        def ecb(_, e):
            e = e.contents
            events.append({"instanceId": e.InstanceID, "timestampNs": e.Timestamp, "baseAddress": e.BaseAddress, "size": e.Size,
                           "flags": e.Flags, "tid": e.OSThreadId, "isFree": bool(e.IsFree)})
            return 1

        def acb(_, a):
            a = a.contents
            allocs.append({"allocEventId": a.AllocEventID, "baseAddress": a.BaseAddress, "size": a.Size, "freeEventId": a.FreeEventID})
            return 1
        fe, fa = ECB(ecb), ACB(acb)
        self.check(self.dll.P3SAnalyzeMemoryAllocations(self.h, C.c_uint64(pa), C.c_int64(start), C.c_int64(end), fe, fa, None), "P3SAnalyzeMemoryAllocations")
        return {"events": events, "allocations": allocs}

    def memory_events(self, pa, start, end):
        need = C.c_uint64()
        self.dll.P3SQueryMemoryEventsInAllocatorEx(self.h, None, C.c_uint64(0), C.byref(need), C.c_uint64(pa), C.c_int64(start), C.c_int64(end), C.c_uint8(0))
        buf = (MemEx * max(1, need.value))()
        self.check(self.dll.P3SQueryMemoryEventsInAllocatorEx(self.h, buf, C.c_uint64(need.value), C.byref(need), C.c_uint64(pa), C.c_int64(start), C.c_int64(end),
                                                              C.c_uint8(0)), "P3SQueryMemoryEventsInAllocatorEx")
        return [{"instanceId": e.InstanceID, "timestampNs": e.Timestamp, "baseAddress": e.BaseAddress, "size": e.Size,
                 "outstandingSize": e.OutstandingSize, "isFree": bool(e.IsFree), "tid": e.OSThreadId} for e in buf[:need.value]]

    def leak_size(self, pa, start, end):
        a = Agg()
        self.check(self.dll.P3SQueryCpuMemoryLeakSizeRange(self.h, C.c_uint64(pa), C.c_int64(start), C.c_int64(end), C.byref(a)), "P3SQueryCpuMemoryLeakSizeRange")
        return agg(a)

    def sample_stacks(self, ptids, start, end):
        out = []
        CB = C.CFUNCTYPE(C.c_int, C.c_void_p, C.c_uint64, C.c_void_p)

        def cb(p, n, _):
            arr = C.cast(p, C.POINTER(SampleAgg))
            for i in range(n):
                s = arr[i]
                out.append({"stackId": s.StackID, "procThreadId": s.ProcThreadID, "count": s.Count, "firstTimestampNs": s.FirstTimestamp, "core": s.CoreID})
            return 0
        f = CB(cb)
        ids = (C.c_uint64 * len(ptids))(*ptids)
        self.check(self.dll.P3SQueryAggregateStackSamples(self.h, ids, C.c_uint32(len(ptids)), C.c_uint32(0), None, C.c_uint32(0), C.c_int(0),
                                                          C.c_int64(start), C.c_int64(end), f, None), "P3SQueryAggregateStackSamples")
        return out

    def switch_stacks(self, ptids, start, end, cores):
        out = []
        CB = C.CFUNCTYPE(C.c_int, C.c_void_p, C.c_uint64, C.c_void_p)

        def cb(p, n, _):
            arr = C.cast(p, C.POINTER(SwitchAgg))
            for i in range(n):
                s = arr[i]
                out.append({"stackId": s.StackID, "from": s.FromProcThreadID, "to": s.ToProcThreadID, "count": s.Count,
                            "firstTimestampNs": s.FirstTimestamp, "waitReason": s.WaitReason})
            return 0
        f = CB(cb)
        ids = (C.c_uint64 * len(ptids))(*ptids)
        self.check(self.dll.P3SQueryAggregateContextSwitchStacks(self.h, ids, C.c_uint32(len(ptids)), C.c_uint32(cores), None, C.c_uint32(0), C.c_int(0),
                                                                 C.c_int64(start), C.c_int64(end), f, None), "P3SQueryAggregateContextSwitchStacks")
        return out

    def executions(self, ptid, level, start, end):
        need = C.c_uint64()
        self.dll.P3SQueryExecutionsInThread(self.h, None, C.c_uint64(0), C.byref(need), C.c_uint64(ptid), C.c_uint32(level), C.c_int64(start), C.c_int64(end))
        buf = (Exec * max(1, need.value))()
        self.check(self.dll.P3SQueryExecutionsInThread(self.h, buf, C.c_uint64(need.value), C.byref(need), C.c_uint64(ptid), C.c_uint32(level),
                                                       C.c_int64(start), C.c_int64(end)), "P3SQueryExecutionsInThread")
        return [{"instanceId": e.InstanceID, "beginNs": e.StartTime, "endNs": e.EndTime, "eventId": e.EventID, "level": e.StackLevel} for e in buf[:need.value]]

    def event_times(self, event_id, pid, start, end):
        r = {}
        for name, fn in (("duration", "P3SQueryPixEventDurationRange"), ("scheduled", "P3SQueryPixEventScheduledTimeRange"), ("stalled", "P3SQueryPixEventStalledTimeRange")):
            a = Agg()
            self.check(getattr(self.dll, fn)(self.h, C.c_uint64(event_id), C.c_uint32(pid), C.c_int64(start), C.c_int64(end), C.byref(a)), fn)
            r[name] = agg(a)
        return r

    def thread_event_times(self, event_id, ptid, start, end, min_level, max_level):
        CB = C.CFUNCTYPE(C.c_int, C.c_void_p, C.c_int64)
        f = CB(lambda _, eid: 1 if eid == event_id else 0)
        r = {}
        for name, fn in (("scheduled", "P3SQueryPixCpuConsolidatedEventScheduledTimeRange"), ("stalled", "P3SQueryPixCpuConsolidatedEventStallRange")):
            a = Agg()
            self.check(getattr(self.dll, fn)(self.h, C.c_int64(start), C.c_int64(end), C.c_uint32(min_level), C.c_uint32(max_level), C.c_uint64(ptid),
                                             C.byref(a), None, f), fn)
            r[name] = agg(a)
        return r

    def metric(self, kind, key, start, end):
        """(points, aggregate) of one derived metric series; the native functions take the key, then start / end (CpuUsage: core, pid, start, end, all)."""
        if kind in ("CpuMemoryUsage", "CpuMemoryEventRate", "CpuMemoryLeakSize"):
            pre, post, name = [C.c_uint64(int(key))], [], kind
        elif kind in ("Win32DeviceUtilization", "Win32DeviceBandwidth"):
            pre, post, name = [C.c_uint64(int(key)), C.c_int(1 if kind.endswith("Bandwidth") else 0)], [], "Win32DeviceUsage"
        elif kind == "CpuUsage":
            core, pid, allp = (int(x) for x in str(key).split(":"))
            pre, post, name = [C.c_uint32(core), C.c_uint32(pid)], [C.c_int(allp)], kind
        elif kind == "ApiObjectMemoryUsage":
            pre, post, name = [C.c_uint32(int(key))], [], kind
        elif kind == "TitleMemoryUsage":
            pre, post, name = [], [], kind
        elif kind in ("PixCounterRateSeconds", "PixCounterRateSclks", "PixCounter"):
            pre, post, name = [C.c_uint64(int(key))], [], kind
        else:
            raise SystemExit(f"unknown metric type {kind}")
        f = getattr(self.dll, f"P3SQuery{name}Values")
        need, got = C.c_uint64(), C.c_uint64()
        f(self.h, None, C.c_uint64(0), C.byref(need), *pre, C.c_int64(start), C.c_int64(end), *post)
        buf = (CounterValue * max(1, need.value))()
        self.check(f(self.h, buf, C.c_uint64(need.value), C.byref(got), *pre, C.c_int64(start), C.c_int64(end), *post), f"P3SQuery{name}Values")
        points = [{"timeNs": b.Time, "value": b.Value, "sourceId": b.SourceId} for b in buf[:got.value]]   # got = elements written
        a = Agg()
        self.check(getattr(self.dll, f"P3SQuery{name}Range")(self.h, *pre, C.c_int64(start), C.c_int64(end), *post, C.byref(a)), f"P3SQuery{name}Range")
        return {"points": points, "aggregate": agg(a)}


def main(argv):
    path, cmd, args = argv[1], argv[2], argv[3:]
    p = P3S(path)
    try:
        i = [int(a) for a in args if a.lstrip("-").isdigit()]
        if cmd == "cores":
            r = p.cores()
        elif cmd == "thread-runs":
            r = p.thread_runs(*i[:3])
        elif cmd == "cpu-usage":
            r = p.cpu_usage(i[0], i[1], i[2], i[3], i[4] != 0)
        elif cmd == "allocations":
            r = p.allocations(*i[:3])
        elif cmd == "memory-events":
            r = p.memory_events(*i[:3])
        elif cmd == "leak-size":
            r = p.leak_size(*i[:3])
        elif cmd in ("sample-stacks", "switch-stacks"):
            ptids = [int(x) for x in args[0].split(",")]
            rest = [int(a) for a in args[1:]]
            r = p.sample_stacks(ptids, *rest[:2]) if cmd == "sample-stacks" else p.switch_stacks(ptids, *rest[:3])
        elif cmd == "executions":
            r = p.executions(*i[:4])
        elif cmd == "event-times":
            r = p.event_times(*i[:4])
        elif cmd == "thread-event-times":
            r = p.thread_event_times(*i[:6])
        elif cmd == "metric":
            r = p.metric(args[0], args[1], int(args[2]), int(args[3]))
        else:
            raise SystemExit(f"unknown command {cmd}")
    finally:
        p.close()
    json.dump(r, sys.stdout)


if __name__ == "__main__":
    main(sys.argv)
