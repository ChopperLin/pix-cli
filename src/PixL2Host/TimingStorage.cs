using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json.Nodes;

namespace PixL2Host;

/// <summary>
/// Timing-capture operations that exist only in PIX's internal storage layer (Microsoft.PIX.Storage in
/// Microsoft.PIX.TimingCaptures, over PixStorage.dll): the timing Checklist (Query.GetRuleDefinitions / AnalyzeRule =
/// P3SGetRuleDefinitions / P3SRunRule, what NewTimingCaptureChecklistManager runs) and "Extract selected range"
/// (StorageRef.ExtractCapture = P3SExtractCaptureEx, what ExtractNewTimingCaptureRequest runs). No PIXApp, no document,
/// no replay: these calls open the capture file by path. The caller hands only run-local copies. The storage structs are
/// embedded NoPIA types, so everything is reached by reflection on the loaded assembly.
/// </summary>
internal static class TimingStorage
{
    private static Assembly Asm =>
        AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "Microsoft.PIX.TimingCaptures")
        ?? Assembly.Load("Microsoft.PIX.TimingCaptures");

    private static int Code(object hr) => (int)hr.GetType().GetProperty("ErrorCode")!.GetValue(hr)!;

    private static string Hex(int code) => "0x" + ((uint)code).ToString("X8");

    private static object? Field(object o, string name) => o.GetType().GetField(name, BindingFlags.Public | BindingFlags.Instance)?.GetValue(o);

    public static JsonObject Checklist(string capture)
    {
        var query = Asm.GetType("Microsoft.PIX.Storage.Query", true)!;
        var sw = Stopwatch.StartNew();
        var getDefs = query.GetMethods(BindingFlags.Public | BindingFlags.Static).Single(m => m.Name == "GetRuleDefinitions" && m.GetParameters().Length == 2);
        object?[] a = { capture, null };
        int hr = Code(getDefs.Invoke(null, a)!);
        if (hr < 0) throw new HostException("timing.checklist_failed", $"Query.GetRuleDefinitions failed: {Hex(hr)}.");
        var defs = ((Array)a[1]!).Cast<object>().ToList();
        var analyze = query.GetMethods(BindingFlags.Public | BindingFlags.Static).Single(m => m.Name == "AnalyzeRule" && m.GetParameters().Length == 4);
        var rules = new JsonArray();
        foreach (var d in defs)
        {
            uint id = (uint)Field(d, "Id")!;
            object?[] r = { capture, id, null, null };
            var rsw = Stopwatch.StartNew();
            int rhr = Code(analyze.Invoke(null, r)!);
            var rule = new JsonObject
            {
                ["id"] = id,
                ["severity"] = Field(d, "Severity")?.ToString(),
                ["severityValue"] = Convert.ToInt32(Field(d, "Severity")),
                ["title"] = Field(d, "Title") as string,
                ["description"] = Field(d, "Description") as string,
                ["category"] = Field(d, "Category") as string,
                ["docKeyword"] = Field(d, "DocKeyword") as string,
                ["analyzeHResult"] = Hex(rhr),
                ["analyzeMs"] = rsw.ElapsedMilliseconds,
            };
            if (rhr >= 0)
            {
                rule["result"] = Field(r[2]!, "Result")?.ToString();
                rule["violations"] = new JsonArray(((Array?)r[3] ?? Array.Empty<object>()).Cast<object>().Select(v => (JsonNode)new JsonObject
                {
                    ["type"] = Field(v, "Type")?.ToString(),
                    ["typeValue"] = Convert.ToInt32(Field(v, "Type")),
                    ["id"] = Convert.ToUInt64(Field(v, "Id")),
                    ["details"] = Field(v, "Details") as string,
                }).ToArray());
            }
            rules.Add(rule);
        }
        return new JsonObject { ["rules"] = rules, ["elapsedMs"] = sw.ElapsedMilliseconds };
    }

    private static readonly List<JsonObject> Progress = new();

    /// <summary>Progress callback body: records PIX's steps; false = do not cancel.</summary>
    public static bool OnProgress(object step, ulong current, ulong total)
    {
        string s = step.ToString()!;
        var last = Progress.Count > 0 ? Progress[^1] : null;
        if (last != null && last["step"]!.GetValue<string>() == s)
        {
            last["calls"] = last["calls"]!.GetValue<long>() + 1;
            last["lastCurrent"] = current;
            last["approximateTotal"] = total;
        }
        else Progress.Add(new JsonObject { ["step"] = s, ["calls"] = 1L, ["lastCurrent"] = current, ["approximateTotal"] = total });
        return false;
    }

    public static JsonObject Extract(string capture, JsonObject request)
    {
        string target = request["target"]?.GetValue<string>() ?? throw new HostException("host.usage", "request.target is required.");
        if (!Path.IsPathFullyQualified(target)) throw new HostException("host.usage", "request.target must be an absolute path.");
        if (File.Exists(target)) throw new HostException("host.usage", "request.target already exists.");
        long start = request["startNs"]!.GetValue<long>(), end = request["endNs"]!.GetValue<long>();
        var storageRef = Asm.GetType("Microsoft.PIX.Storage.StorageRef", true)!;
        var m = storageRef.GetMethod("ExtractCapture", BindingFlags.Public | BindingFlags.Static)
            ?? throw new HostException("host.incompatible", "StorageRef.ExtractCapture not found.");
        var ps = m.GetParameters();
        var ts = ps[2].ParameterType;
        var toTs = ts.GetMethods(BindingFlags.Public | BindingFlags.Static).Single(x => x.Name == "op_Implicit" && x.ReturnType == ts && x.GetParameters()[0].ParameterType == typeof(long));
        var cbType = ps[4].ParameterType;
        var inv = cbType.GetMethod("Invoke")!.GetParameters();
        var p = inv.Select(x => Expression.Parameter(x.ParameterType)).ToArray();
        var body = Expression.Call(typeof(TimingStorage).GetMethod(nameof(OnProgress))!, Expression.Convert(p[0], typeof(object)), p[1], p[2]);
        var cb = Expression.Lambda(cbType, body, p).Compile();
        var sw = Stopwatch.StartNew();
        int hr = Code(m.Invoke(null, new object?[] { capture, target, toTs.Invoke(null, new object[] { start }), toTs.Invoke(null, new object[] { end }), cb })!);
        GC.KeepAlive(cb);
        var result = new JsonObject
        {
            ["hresult"] = Hex(hr),
            ["elapsedMs"] = sw.ElapsedMilliseconds,
            ["progress"] = new JsonArray(Progress.Select(x => (JsonNode)x.DeepClone()).ToArray()),
            ["targetExists"] = File.Exists(target),
        };
        if (hr < 0) throw new HostException("timing.extract_failed", $"StorageRef.ExtractCapture failed: {Hex(hr)}.", result);
        return result;
    }
}
