using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.PIX;
using Microsoft.PIX.Extension;
using Microsoft.PIX.Extension.TimingCapture;
using Windows.Win32.Foundation;

namespace PixApiHost;

/// <summary>
/// Timing-capture requests (official PIX API timing document). The only fact-producing call the
/// 2610.28 timing document has is <c>IPixTimingCaptureDocument::ResolveSymbols</c>, which writes
/// the resolved symbols into the capture (SQLite tables FunctionInformation, SourceLine, ...);
/// facts are then read through the timing SQLite path. The caller hands this host a run-local
/// copy only.
/// </summary>
internal static class TimingSymbols
{
    public static JsonObject Execute(IPixFactory factory, string op, string capture, JsonObject request, JsonObject timings) => op switch
    {
        "timing.resolve-symbols" => Resolve(factory, capture, request, timings),
        _ => throw new HostException("host.usage", $"Unknown request op '{op}'."),
    };

    private static JsonObject Resolve(IPixFactory factory, string capture, JsonObject request, JsonObject timings)
    {
        string pdbSearchPath = request["pdbSearchPath"]?.GetValue<string>() ?? "";
        bool ntSymbolPath = request["useNtSymbolPath"]?.GetValue<bool>() ?? false;
        bool source = request["includeSourceData"]?.GetValue<bool>() ?? true;
        bool kernel = request["includeKernelSymbols"]?.GetValue<bool>() ?? false;

        var sw = Stopwatch.StartNew();
        var doc = PixApiExtensions.OpenTimingCaptureDocument<IPixTimingCaptureDocument>(factory, capture, null);
        timings["openMs"] = sw.ElapsedMilliseconds;

        var statuses = new List<string>();
        float lastProgress = -1;
        var settings = new TimingCaptureSymbolSettings
        {
            UseNTSymbolPath = new BOOL(ntSymbolPath ? 1 : 0),
            IncludeSourceData = new BOOL(source ? 1 : 0),
            IncludeTypeData = new BOOL(0),
            IncludeKernelSymbols = new BOOL(kernel ? 1 : 0),
        };
        sw.Restart();
        try
        {
            doc.ResolveSymbols(pdbSearchPath, settings,
                s => { lock (statuses) { if (statuses.Count < 200) statuses.Add(s); } },
                p => lastProgress = p);
            timings["resolveMs"] = sw.ElapsedMilliseconds;
            sw.Restart();
            doc.Save();
            timings["saveMs"] = sw.ElapsedMilliseconds;
        }
        finally
        {
            doc.Close();
        }

        JsonArray status;
        lock (statuses) status = new JsonArray(statuses.Select(s => (JsonNode)JsonValue.Create(s)!).ToArray());
        return new JsonObject
        {
            ["settings"] = new JsonObject
            {
                ["pdbSearchPath"] = pdbSearchPath,
                ["useNtSymbolPath"] = ntSymbolPath,
                ["includeSourceData"] = source,
                ["includeTypeData"] = false,
                ["includeKernelSymbols"] = kernel,
            },
            ["statusMessages"] = status,
            ["lastProgress"] = lastProgress < 0 ? null : lastProgress,
            ["timings"] = timings,
        };
    }
}
