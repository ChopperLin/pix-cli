using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;

namespace PixL2Host;

/// <summary>
/// U3: several L2 requests on ONE open document and ONE StartAnalysis (one replay instead of one per
/// request). Items are ordinary single requests of a few replay ops; each runs through the same
/// handler as on its own and re-establishes its own scope on the shared session (pixel history
/// re-reads the engine resource table, shader debugging generates its own trace, state requests
/// name their Global ID). An item PIX refuses keeps its error and the batch goes on; a timeout, a
/// device removal / hang or an unexpected exception stops it and the remaining items are "not_run".
/// </summary>
internal static class Batch
{
    public const int MaxItems = 32;

    /// <summary>Ops whose handler has no session state that outlives its own request (no breakpoints, no gather pass).</summary>
    private static readonly HashSet<string> Allowed = new(StringComparer.Ordinal)
    {
        "gpu.pixel-history", "gpu.shader-debug", "gpu.shader-disassembly", "gpu.root-constants",
    };

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static JsonObject Run(string capture, JsonObject request, TimeSpan timeout, bool ignore, int lockMs)
    {
        var items = (request["items"] as JsonArray ?? throw new HostException("host.usage", "request.items is required.")).Select(i => i as JsonObject
            ?? throw new HostException("host.usage", "Every batch item is a request object.")).ToList();
        if (items.Count == 0 || items.Count > MaxItems) throw new HostException("host.usage", $"A batch has 1..{MaxItems} items, got {items.Count}.");
        foreach (var it in items)
        {
            string op = it["op"]?.GetValue<string>() ?? throw new HostException("host.usage", "Every batch item needs op.");
            if (!Allowed.Contains(op)) throw new HostException("host.usage", $"'{op}' cannot run in a batch (allowed: {string.Join(", ", Allowed)}).");
            if (it["startAnalysis"]?.GetValue<bool>() == false) throw new HostException("host.usage", "Batch items run on the batch's analysis; startAnalysis false is not allowed.");
        }

        using var session = Session.Open(capture, timeout, ignore, lockMs);
        var results = new JsonArray();
        var total = Stopwatch.StartNew();
        string? stoppedBy = null;
        Session.Shared = session;
        try
        {
            for (int i = 0; i < items.Count; i++)
            {
                var o = new JsonObject { ["index"] = i, ["op"] = items[i]["op"]!.GetValue<string>() };
                if (stoppedBy != null)
                {
                    o["ok"] = false;
                    o["error"] = new JsonObject { ["code"] = "batch.not_run", ["message"] = $"Not run: the batch stopped at an earlier item ({stoppedBy})." };
                    results.Add(o);
                    continue;
                }
                var item = (JsonObject)items[i].DeepClone();
                var sw = Stopwatch.StartNew();
                Session.Trace($"batch item {i} begin ({o["op"]})");
                try
                {
                    o["data"] = Requests.Dispatch(o["op"]!.GetValue<string>(), capture, item, timeout, ignore, lockMs);
                    o["ok"] = true;
                }
                catch (HostException ex)
                {
                    o["ok"] = false;
                    o["error"] = new JsonObject { ["code"] = ex.Code, ["message"] = ex.Message, ["details"] = ex.Details?.DeepClone() };
                    if (Fatal(ex)) stoppedBy = $"item {i}: {ex.Code}";
                }
                catch (Exception ex)
                {
                    o["ok"] = false;
                    o["error"] = new JsonObject { ["code"] = "host.internal", ["message"] = ex.ToString() };
                    stoppedBy = $"item {i}: unexpected {ex.GetType().Name}";
                }
                o["elapsedMs"] = sw.ElapsedMilliseconds;
                Session.Trace($"batch item {i} end ({sw.ElapsedMilliseconds} ms, ok={o["ok"]})");
                results.Add(o);
            }
        }
        finally
        {
            Session.Shared = null;
        }
        return new JsonObject
        {
            ["itemCount"] = items.Count,
            ["items"] = results,
            ["stoppedBy"] = stoppedBy,
            ["itemsMs"] = total.ElapsedMilliseconds,
            ["session"] = session.Steps.DeepClone(),
        };
    }

    /// <summary>PIX or the device can no longer be trusted for the next item: a bounded step expired, or the device was removed / hung / reset.</summary>
    private static bool Fatal(HostException ex)
    {
        if (ex.Code is "l2.timeout" or "l2.startup_failed" or "host.internal") return true;
        string? hr = ex.Details?["hresult"]?.GetValue<string>();
        return hr is "0x887A0005" or "0x887A0006" or "0x887A0007" or "0x887A0020";
    }
}
