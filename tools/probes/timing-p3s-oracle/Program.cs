// Usage: timing-p3s-oracle <run-local-copy.wpix> <section>...
//   sections: facts dropped messages cores ecl cmdlists links-gpu links-cpu custom frames pagefaults residency ds14
//   parameterised: hotpath:<ptid>:<start>:<end> (PIX's managed HotPath, the GUI "Calculate hot path"),
//     thread-switches:<ptid>:<start>:<end>, core-switches:<core>:<start>:<end>, core-at:<ptid>:<t>[:<t>...]
// Prints one JSON object {section: ...}. Never pass the caller's capture: PIX opens the file itself.
//
// The P3S structs (CaptureFacts, GpuApiExecutionInfo, ...) are embedded NoPIA types inside
// Microsoft.PIX.TimingCaptures.dll and cannot be named at compile time, so every call goes through
// reflection on the loaded PIX assembly. Results are the structs' public fields, unchanged.
using System.Collections;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.Json.Nodes;

internal static class Program
{
    private const string InstallDir = @"C:\Program Files\Microsoft PIX\2610.28";

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetDllDirectory(string path);

    private static int Main(string[] args)
    {
        SetDllDirectory(InstallDir);
        AssemblyLoadContext.Default.Resolving += (ctx, name) =>
        {
            string p = Path.Combine(InstallDir, name.Name + ".dll");
            return File.Exists(p) ? ctx.LoadFromAssemblyPath(p) : null;
        };
        var asm = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(InstallDir, "Microsoft.PIX.TimingCaptures.dll"));
        return new Oracle(asm).Run(args);
    }
}

internal sealed class Oracle
{
    private const int BufferTooSmall = unchecked((int)0x8007007A);
    private readonly Assembly asm;
    private readonly Type query;
    private object s;

    public Oracle(Assembly asm)
    {
        this.asm = asm;
        query = asm.GetType("Microsoft.PIX.Storage.Query", true);
    }

    private Type T(string name) => asm.GetType("Microsoft.PIX.Storage." + name, true);

    // ---- reflection helpers --------------------------------------------------------------------

    private static int Hr(object hr) => (int)hr.GetType().GetProperty("ErrorCode").GetValue(hr);

    private static void Ok(object hr, string what)
    {
        int code = Hr(hr);
        if (code < 0 && code != BufferTooSmall) throw new InvalidOperationException($"{what} failed: 0x{(uint)code:X8}");
    }

    /// <summary>Calls Query.name; arguments are converted to the parameter types (implicit operators).</summary>
    private object[] Call(string name, params object[] args)
    {
        var m = query.GetMethods(BindingFlags.Public | BindingFlags.Static).Where(x => x.Name == name && x.GetParameters().Length == args.Length + 1).ToList();
        if (m.Count != 1) throw new MissingMethodException($"Query.{name}/{args.Length + 1}: {m.Count} overloads");
        var ps = m[0].GetParameters();
        var full = new object[ps.Length];
        full[0] = s;
        for (int i = 0; i < args.Length; i++) full[i + 1] = Convert(args[i], ps[i + 1].ParameterType);
        object hr = m[0].Invoke(null, full);
        full[0] = hr; // slot 0 returns the HResult; out values stay in place
        return full;
    }

    private static object Convert(object v, Type target)
    {
        if (v == null) return null;
        Type t = target.IsByRef ? target.GetElementType() : target;
        if (t.IsInstanceOfType(v)) return v;
        var op = t.GetMethods(BindingFlags.Public | BindingFlags.Static).FirstOrDefault(x => x.Name == "op_Implicit" && x.ReturnType == t && x.GetParameters()[0].ParameterType == v.GetType());
        if (op != null) return op.Invoke(null, new[] { v });
        return System.Convert.ChangeType(v, t);
    }

    /// <summary>The two-call (count, then fill) pattern; bufIndex is the argument index of the buffer.</summary>
    private Array Fetch(string name, string elem, int bufIndex, params object[] args)
    {
        var a = (object[])args.Clone();
        a[bufIndex] = null;
        var r = Call(name, a);
        Ok(r[0], name + " (count)");
        ulong n = (ulong)r[bufIndex + 2];
        var buf = Array.CreateInstance(T(elem), (int)n);
        if (n == 0) return buf;
        a[bufIndex] = buf;
        r = Call(name, a);
        Ok(r[0], name);
        ulong n2 = (ulong)r[bufIndex + 2];
        if (n2 != 0 && n2 < n)
        {
            var cut = Array.CreateInstance(T(elem), (int)n2);
            Array.Copy(buf, cut, (int)n2);
            return cut;
        }
        return buf;
    }

    private static JsonNode J(object o)
    {
        if (o == null) return null;
        var t = o.GetType();
        if (t.IsPrimitive || o is string) return JsonValue.Create(o switch { float f => (double)f, _ => o });
        if (t.IsEnum) return o.ToString();
        if (o is IEnumerable e) return new JsonArray(e.Cast<object>().Select(J).ToArray());
        var obj = new JsonObject();
        foreach (var f in t.GetFields(BindingFlags.Public | BindingFlags.Instance))
        {
            object v = f.GetValue(o);
            if (v != null && !v.GetType().IsPrimitive && !v.GetType().IsEnum && v is not string && v.GetType().GetFields(BindingFlags.Public | BindingFlags.Instance).Length == 1 && v.GetType().Namespace == "Microsoft.PIX.Storage")
                v = v.GetType().GetFields(BindingFlags.Public | BindingFlags.Instance)[0].GetValue(v); // Query*ID wrapper → its value
            obj[f.Name] = J(v);
        }
        return obj;
    }

    private static ulong U(object structOrValue, string field)
    {
        object v = structOrValue.GetType().GetField(field).GetValue(structOrValue);
        if (v.GetType().Namespace == "Microsoft.PIX.Storage") v = v.GetType().GetFields()[0].GetValue(v);
        return System.Convert.ToUInt64(v);
    }

    // ---- sections ------------------------------------------------------------------------------

    public int Run(string[] args)
    {
        string path = Path.GetFullPath(args[0]);
        var poolType = T("StorageRefPool");
        object pool = Activator.CreateInstance(poolType, path);
        var lease = (IDisposable)poolType.GetMethod("OpenStorage").Invoke(pool, null);
        var outp = new JsonObject();
        try
        {
            s = lease.GetType().GetProperty("Connection").GetValue(lease);
            var fr = Call("QueryCaptureFacts", new object[] { null });
            Ok(fr[0], "QueryCaptureFacts");
            object facts = fr[1];
            long t0 = (long)U(facts, "StartTime");
            long t1 = Math.Max((long)U(facts, "StopTime"), (long)U(facts, "LastEventTime")) + 1;
            var queues = Fetch("QueryApiQueueIDs", "QueryApiQueueID", 0, new object[] { null, null }).Cast<object>().Select(q => System.Convert.ToUInt64(q.GetType().GetFields()[0].GetValue(q))).ToList();
            foreach (string section in args.Skip(1)) outp[section] = Section(path, section, facts, t0, t1, queues);
        }
        finally
        {
            lease.Dispose();
            ((IDisposable)pool).Dispose();
        }
        Console.Out.Write(outp.ToJsonString());
        return 0;
    }

    private JsonNode Section(string path, string section, object facts, long t0, long t1, List<ulong> queues)
    {
        switch (section)
        {
            case "facts":
            {
                var o = J(facts).AsObject();
                var r = Call("QueryGpuFramesStored", new object[] { null });
                Ok(r[0], "QueryGpuFramesStored");
                o["gpuFramesStored"] = (bool)r[1];
                return o;
            }
            case "dropped":
            {
                var m = T("StorageRef").GetMethod("QueryDroppedDataCounts", BindingFlags.Public | BindingFlags.Static);
                var a = new object[] { path, null };
                Ok(m.Invoke(null, a), "QueryDroppedDataCounts");
                return J(a[1]);
            }
            case "messages":
                return new JsonObject { ["messages"] = Paged("QueryNextCaptureMessages", "LogMessageInfo"), ["captureData"] = Paged("QueryNextCaptureData", "CaptureDataInfo") };
            case "cores":
            {
                var r = Call("QueryNumCores", new object[] { null });
                Ok(r[0], "QueryNumCores");
                uint nc = (uint)U(new Box(r[1]), "V");
                r = Call("QueryNumPhysicalCores", new object[] { null });
                Ok(r[0], "QueryNumPhysicalCores");
                uint np = (uint)U(new Box(r[1]), "V");
                var cores = new JsonArray();
                for (uint i = 0; i < nc; i++) { var c = Call("QueryCoreInfo", null, i); Ok(c[0], "QueryCoreInfo"); cores.Add(J(c[1])); }
                var phys = new JsonArray();
                for (uint i = 0; i < np; i++) { var c = Call("QueryPhysicalCoreInfo", null, i); Ok(c[0], "QueryPhysicalCoreInfo"); phys.Add(J(c[1])); }
                return new JsonObject
                {
                    ["cores"] = cores,
                    ["physicalCores"] = phys,
                    ["processes"] = J(Fetch("QueryProcesses", "ProcessInfo", 0, null, null)),
                    ["threads"] = J(AllThreads()),
                };
            }
            case "ecl":
            {
                var arr = new JsonArray();
                foreach (var q in queues)
                    foreach (var e in Fetch("QueryGpuApiExecutionInApiQueue", "GpuApiExecutionInfo", 0, null, null, q, t0, t1)) arr.Add(J(e));
                return arr;
            }
            case "cmdlists":
            {
                var arr = new JsonArray();
                foreach (var q in queues)
                    foreach (var e in Fetch("QueryCommandListInApiQueue", "GpuCmdListInfo", 0, null, null, q, t0, t1))
                    {
                        var o = J(e).AsObject();
                        o["apiQueueId"] = q;
                        var r = Call("QueryCommandListApiMarkers", U(e, "Id"), null, null, null);
                        o["markersHr"] = (uint)Hr(r[0]);
                        if (Hr(r[0]) >= 0) { o["beginApiMarker"] = J(r[2]); o["endApiMarker"] = J(r[3]); o["execution"] = J(r[4]); }
                        arr.Add(o);
                    }
                return arr;
            }
            case "links-gpu":
            {
                var arr = new JsonArray();
                foreach (var q in queues)
                    foreach (uint level in Enumerable.Range(0, 8).Select(l => (uint)l))
                    foreach (var g in Fetch("QueryGpuExecutionsInApiQueue", "GpuExecutionInfo", 0, null, null, q, level, t0, t1).Cast<object>().Where(g => U(g, "StackLevel") == level))
                    {
                        var r = Call("QueryCpuMarkersForGpuExecution", null, null, U(g, "InstanceID"));
                        bool ok = Hr(r[0]) >= 0;
                        arr.Add(new JsonObject { ["gpu"] = J(g), ["hr"] = (uint)Hr(r[0]), ["begin"] = ok ? J(r[1]) : null, ["end"] = ok ? J(r[2]) : null });
                    }
                return arr;
            }
            case "links-cpu":
            {
                var arr = new JsonArray();
                foreach (var t in AllThreads().Where(t => U(t, "PixMarkerCount") > 0))
                    foreach (var m in Fetch("QueryMarkersInThread", "MarkerInfo", 0, null, null, U(t, "ProcThreadID"), t0, t1))
                    {
                        ulong id = U(m, "InstanceID");
                        var r = Call("QueryGpuExecutionForCpuMarker", id, null);
                        var gm = Fetch("QueryGpuMarkerForCpuMarker", "GpuMarkerInfo", 0, null, null, id);
                        arr.Add(new JsonObject { ["marker"] = J(m), ["hr"] = (uint)Hr(r[0]), ["gpu"] = J(r[2]), ["gpuMarkers"] = J(gm) });
                    }
                return arr;
            }
            case "custom":
            {
                var arr = new JsonArray();
                foreach (var t in Fetch("QueryCustomDataTypes", "CustomDataTypeInfo", 0, null, null))
                {
                    var o = J(t).AsObject();
                    ulong id = U(t, "InstanceID");
                    o["markers"] = J(Fetch("QueryCustomMarkersInDataType", "CustomMarkerInfo", 0, null, null, id, t0, t1));
                    o["executions"] = J(Fetch("QueryCustomExecutionsInDataType", "CustomExecutionInfo", 0, null, null, id, t0, t1));
                    arr.Add(o);
                }
                return arr;
            }
            case "frames":
            {
                var r = Call("QueryGpuFramesStored", new object[] { null });
                Ok(r[0], "QueryGpuFramesStored");
                return new JsonObject { ["stored"] = (bool)r[1], ["frames"] = J(Fetch("QueryGpuFrames", "GpuFrameInfo", 0, null, null, t0, t1)) };
            }
            case "pagefaults": // batch P (T1.13): QueryPageFaultsInThread for every thread of every process
            {
                var arr = new JsonArray();
                foreach (var t in AllThreads())
                    foreach (var f in Fetch("QueryPageFaultsInThread", "PageFaultInfo", 0, null, null, U(t, "ProcThreadID"), t0, t1)) arr.Add(J(f));
                return arr;
            }
            case "residency": // batch P (T1.17): residence operations, demotions, migrations and the *Stored flags
            {
                bool Stored(string name) { var r = Call(name, new object[] { null }); Ok(r[0], name); return (bool)r[1]; }
                return new JsonObject
                {
                    ["residenceOperationsStored"] = Stored("QueryResidenceOperationsStored"),
                    ["demotedAllocationsStored"] = Stored("QueryDemotedAllocationsStored"),
                    ["allocationMigrationsStored"] = Stored("QueryAllocationMigrationsStored"),
                    ["memoryUsageSamplesStored"] = Stored("QueryMemoryUsageSamplesStored"),
                    ["residenceOperations"] = J(Fetch("QueryResidenceOperations", "ResidenceQueryInfo", 0, null, null, t0, t1)),
                    ["demotedAllocations"] = J(Fetch("QueryDemotedAllocations", "DemotedAllocationInfo", 0, null, null, t0, t1)),
                    ["allocationMigrations"] = J(Fetch("QueryAllocationMigrations", "AllocationMigrationInfo", 0, null, null, t0, t1)),
                };
            }
            case "ds14": // batch P (T1.18): DirectStorage queues, files, status arrays, queue-side and processing-side operations
            {
                var qs = new JsonArray();
                foreach (var q in Fetch("QueryDS14QueueInfos", "DS14QueueInfo", 0, null, null))
                {
                    var o = J(q).AsObject();
                    ulong id = U(q, "QueueID");
                    o["queueOps"] = J(Fetch("QueryDS14QueueOpsInQueue", "DS14QueueOpInfo", 0, null, null, id));
                    o["processingOps"] = J(Fetch("QueryDS14ProcessingOpsInQueue", "DS14ProcessingOpInfo", 0, null, null, id));
                    o["queueOpsInRange"] = Fetch("QueryDS14QueueOpsInQueueRange", "DS14QueueOpInfo", 0, null, null, id, t0, t1).Length;
                    o["processingOpsInRange"] = Fetch("QueryDS14ProcessingOpsInQueueRange", "DS14ProcessingOpInfo", 0, null, null, id, t0, t1).Length;
                    qs.Add(o);
                }
                return new JsonObject
                {
                    ["queues"] = qs,
                    ["files"] = J(Fetch("QueryDS14FileInfos", "DS14FileInfo", 0, null, null)),
                    ["statusArrays"] = J(Fetch("QueryDS14StatusArrayInfos", "DS14StatusArrayInfo", 0, null, null)),
                    ["legacyQueues"] = J(Fetch("QueryDsQueueInfos", "DsQueueInfo", 0, null, null)),
                };
            }
            default:
                return ParamSection(section);
        }
    }

    // ---- parameterised sections (name:arg:arg...) -----------------------------------------------

    private static long A(string[] p, int i) => long.Parse(p[i], System.Globalization.CultureInfo.InvariantCulture);

    private JsonNode ParamSection(string section)
    {
        string[] p = section.Split(':');
        switch (p[0])
        {
            case "hotpath": // hotpath:<procThreadId>:<start>:<end>  PIX's managed HotPath.TryCalculatePath (the GUI's "Calculate hot path")
            {
                var hp = asm.GetType("Microsoft.PIX.HotPath", true);
                var m = hp.GetMethod("TryCalculatePath", BindingFlags.Public | BindingFlags.Static);
                var ps = m.GetParameters();
                var a = new object[] { s, A(p, 2), A(p, 3), Convert((ulong)A(p, 1), ps[3].ParameterType), CancellationToken.None, null };
                object hr = m.Invoke(null, a);
                var o = new JsonObject { ["hr"] = (uint)Hr(hr) };
                if (Hr(hr) < 0) return o;
                var arr = new JsonArray();
                foreach (var b in (IEnumerable)a[5]) arr.Add(HotBlock(b));
                o["blocks"] = arr;
                return o;
            }
            case "thread-switches": // thread-switches:<procThreadId>:<start>:<end>  QueryContextSwitchesInThread
                return J(Fetch("QueryContextSwitchesInThread", "ContextSwitchInfo", 0, null, null, (ulong)A(p, 1), A(p, 2), A(p, 3)));
            case "core-switches": // core-switches:<core>:<start>:<end>  QueryContextSwitchesInCore
                return J(Fetch("QueryContextSwitchesInCore", "ContextSwitchInfo", 0, null, null, (uint)A(p, 1), A(p, 2), A(p, 3)));
            case "core-at": // core-at:<procThreadId>:<t>[:<t>...]  QueryCoreForThreadAtTime
            {
                var arr = new JsonArray();
                foreach (string t in p.Skip(2))
                {
                    var r = Call("QueryCoreForThreadAtTime", (ulong)A(p, 1), long.Parse(t, System.Globalization.CultureInfo.InvariantCulture), null);
                    arr.Add(new JsonObject { ["t"] = long.Parse(t, System.Globalization.CultureInfo.InvariantCulture), ["hr"] = (uint)Hr(r[0]), ["core"] = Hr(r[0]) >= 0 ? (long)U(new Box(r[3]), "V") : null });
                }
                return arr;
            }
            default:
                throw new ArgumentException("unknown section " + section);
        }
    }

    private static object P(object o, string name) => o?.GetType().GetProperty(name)?.GetValue(o) ?? o?.GetType().GetField(name)?.GetValue(o);

    private static JsonNode Switch(object cs) => cs == null ? null : J(cs);

    private static JsonObject HotBlock(object b)
    {
        object start = P(b, "Start"), end = P(b, "End");
        object ns = P(start, "NextStart"), pe = P(end, "PrevEnd");
        object ready = P(ns, "ReadyingEvent");
        return new JsonObject
        {
            ["procThreadId"] = System.Convert.ToUInt64(P(b, "ProcThreadId")),
            ["core"] = System.Convert.ToUInt32(P(b, "CoreId")),
            ["startTime"] = (long)P(ns, "Time"),
            ["startReason"] = P(ns, "Reason").ToString(),
            ["startClipped"] = (bool)P(ns, "IsClipped"),
            ["switchIn"] = Switch(P(ns, "SwitchIn")),
            ["contendingReadiedSwitch"] = Switch(P(ns, "ContendingReadiedSwitch")),
            ["readying"] = ready == null ? null : new JsonObject { ["time"] = (long)P(ready, "Time"), ["procThreadId"] = U(new Box(P(ready, "ReadyingProcThreadId")), "V") },
            ["endTime"] = (long)P(pe, "Time"),
            ["endReason"] = P(pe, "Reason").ToString(),
            ["endClipped"] = (bool)P(pe, "IsClipped"),
            ["switchOut"] = Switch(P(pe, "SwitchOut")),
            ["readiedSwitch"] = Switch(P(pe, "ReadiedSwitch")),
        };
    }

    /// <summary>QueryThreads(processId 0) returns only pid 0's threads (observed), so ask per process.</summary>
    private List<object> AllThreads() => Fetch("QueryProcesses", "ProcessInfo", 0, null, null).Cast<object>()
        .Select(p => (uint)U(p, "ProcessID")).Distinct()
        .SelectMany(pid => Fetch("QueryThreads", "ThreadInfo", 0, null, null, pid).Cast<object>()).ToList();

    private JsonArray Paged(string name, string elem)
    {
        var arr = new JsonArray();
        ulong prev = 0;
        while (true)
        {
            var buf = Array.CreateInstance(T(elem), 256);
            var r = Call(name, buf, null, prev);
            Ok(r[0], name);
            ulong got = (ulong)r[2];
            if (got == 0) return arr;
            for (int i = 0; i < (int)got; i++) arr.Add(J(buf.GetValue(i)));
            prev = U(buf.GetValue((int)got - 1), "InstanceID");
        }
    }

    /// <summary>Wraps a Query*ID out value so U() can read its single field.</summary>
    private sealed class Box
    {
        public object V;
        public Box(object v) { V = v; }
    }
}
