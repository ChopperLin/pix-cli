// PIX API probe (P2 re-plan, PIX 2610.28). Question it answers:
//   1. Can an external net10.0 process create the PIX API factory from the install directory?
//   2. What does IPixCaptureFileConverter report for pre-2610 and 2610 captures?
//   3. Does OpenGpuCaptureDocument accept them, and does opening/closing touch the file?
//   4. What are PIX_EVENT_INFO.Index / ParentIndex / GpuId for every event of every queue, so they
//      can be compared row by row with pixtool's save-event-list (AGENTS.md rule 6)?
// Static document facts only: no analysis/replay is started.
//
// Usage: pixapi-probe --pix-dir <dir> --capture <file.wpix> --work <empty dir> [--events-limit N]
// The capture is copied into --work; PIX only ever sees the copy. One JSON object on stdout.

using Microsoft.PIX;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PixApiProbe;

internal static class Program
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetDllDirectory(string path);

    private static int Main(string[] args)
    {
        var a = ParseArgs(args);
        string pixDir = a.GetValueOrDefault("pix-dir") ?? @"C:\Program Files\Microsoft PIX\2610.28";
        // pixapi reports relative paths as PIX_GPU_CAPTURE_FILE_FORMAT_NO_FILE: always pass absolute paths.
        string capture = Path.GetFullPath(a.GetValueOrDefault("capture") ?? ".");
        string work = Path.GetFullPath(a.GetValueOrDefault("work") ?? ".");
        int eventsLimit = int.Parse(a.GetValueOrDefault("events-limit") ?? "1000000");
        // gpu (default): read events of GPU queues only. On DLSSRR-OFF, GetEvent on the
        // "CPU Timeline" queue (PIX_QUEUE_TYPE_CPU) crashes the process (0xC0000005 at index 69).
        string queuesMode = a.GetValueOrDefault("queues") ?? "gpu";

        // Reserve real stdout; PIX or its callbacks must not interleave text with our JSON.
        var realOut = Console.Out;
        var log = new StringWriter();
        Console.SetOut(log);

        SetDllDirectory(pixDir);
        AssemblyLoadContext.Default.Resolving += (ctx, name) =>
        {
            string p = Path.Combine(pixDir, name.Name + ".dll");
            return File.Exists(p) ? ctx.LoadFromAssemblyPath(p) : null;
        };

        if (a.TryGetValue("dump-types", out var typeNames))
        {
            DumpTypes(realOut, typeNames);
            return 0;
        }
        var result = new JsonObject { ["probe"] = "pixapi-probe", ["pixDir"] = pixDir };


        try
        {
            Run(pixDir, capture, work, eventsLimit, queuesMode, result);
            result["ok"] = true;
        }
        catch (Exception ex)
        {
            result["ok"] = false;
            result["exception"] = ex.ToString();
        }
        result["capturedConsole"] = log.ToString();
        realOut.WriteLine(result.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        realOut.Flush();
        return result["ok"]!.GetValue<bool>() ? 0 : 1;
    }

    /// <summary>Public method signatures (with return types) of the named PixApiCsExt types.</summary>
    private static void DumpTypes(TextWriter output, string typeNames)
    {
        var asmX = typeof(Microsoft.PIX.Extension.PixApiExtensions).Assembly;
        foreach (var tn in typeNames.Split(','))
        {
            var t = asmX.GetType(tn) ?? asmX.GetTypes().FirstOrDefault(x => x.Name == tn);
            output.WriteLine("TYPE " + (t?.FullName ?? tn + " (not found)"));
            if (t == null) continue;
            foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                output.WriteLine($"  {m.ReturnType.Name} {m.Name}{(m.IsGenericMethod ? "<T>" : "")}({string.Join(", ", m.GetParameters().Select(p => p.ParameterType.Name + " " + p.Name))})");
            foreach (var f in t.GetFields(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance))
                output.WriteLine($"  field {f.FieldType.Name} {f.Name}");
        }
    }

    private static void Run(string pixDir, string capture, string work, int eventsLimit, string queuesMode, JsonObject result)
    {
        Directory.CreateDirectory(work);
        string copy = Path.Combine(work, "capture" + Path.GetExtension(capture));
        File.Copy(capture, copy, overwrite: false);
        string originalHash = Sha256(capture);
        string copyHash = Sha256(copy);
        result["capture"] = new JsonObject { ["original"] = capture, ["copy"] = copy, ["sha256"] = originalHash, ["copyMatches"] = copyHash == originalHash, ["bytes"] = new FileInfo(copy).Length };

        var asm = typeof(Microsoft.PIX.Extension.PixApiExtensions).Assembly;
        result["pixApiCsExt"] = new JsonObject
        {
            ["location"] = asm.Location,
            ["fileVersion"] = asm.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version,
        };

        var sw = System.Diagnostics.Stopwatch.StartNew();
        Microsoft.PIX.IPixFactory? factory = Microsoft.PIX.Extension.PixApiExtensions.PixCreateFactory<Microsoft.PIX.IPixFactory>();
        result["factoryMs"] = sw.ElapsedMilliseconds;
        result["factoryType"] = factory?.GetType().FullName;

        // Format check through the official converter (no upgrade is performed here).
        try
        {
            var converter = Microsoft.PIX.Extension.PixApiExtensions.CreatePixCaptureFileConverter<Microsoft.PIX.IPixCaptureFileConverter>(factory!);
            var format = converter.GetGpuCaptureFileFormat(copy);
            result["fileFormat"] = format.ToString();
        }
        catch (Exception ex) { result["fileFormatError"] = ex.GetType().Name + ": " + ex.Message; }

        sw.Restart();
        Microsoft.PIX.IPixGpuCaptureDocument? doc = Microsoft.PIX.Extension.PixApiExtensions.OpenGpuCaptureDocument<Microsoft.PIX.IPixGpuCaptureDocument>(factory!, copy, null, null);
        result["openMs"] = sw.ElapsedMilliseconds;
        result["documentType"] = doc?.GetType().FullName;

        try
        {
            var fi = Microsoft.PIX.Extension.GpuCapture.PixApiExtensionsGpuCapture.GetFileInfo<Microsoft.PIX.IPixGpuCaptureFileInfo>(doc!);
            var info = new JsonObject
            {
                ["captureDevice"] = Str(fi.GetCaptureDevice()),
                ["fileSize"] = fi.GetFileSize(),
                ["captureTime"] = Str(Microsoft.PIX.Extension.GpuCapture.PixApiExtensionsGpuCapture.GetCaptureDateTime(fi)),
            };
            var pairs = new JsonArray();
            ulong n = fi.GetNumFileInfoStringPairs();
            for (ulong i = 0; i < n; i++)
            {
                Microsoft.PIX.Extension.GpuCapture.PixApiExtensionsGpuCapture.GetFileInfoStringPair(fi, i, out var name, out var value);
                pairs.Add(new JsonObject { ["name"] = Str(name), ["value"] = Str(value) });
            }
            info["stringPairs"] = pairs;
            result["fileInfo"] = info;
        }
        catch (Exception ex) { result["fileInfoError"] = ex.GetType().Name + ": " + ex.Message; }

        sw.Restart();
        var queues = Microsoft.PIX.Extension.GpuCapture.PixApiExtensionsGpuCapture.GetQueues(doc!);
        var qArr = new JsonArray();
        foreach (var q in Enumerate(queues))
        {
            uint count = q.GetEventCount();
            uint qid = q.GetId();
            Console.Error.WriteLine($"queue {qid} '{Str(q.GetName())}' {q.GetType()} count={count}");
            bool read = queuesMode == "all" || q.GetType() != Microsoft.PIX.PIX_QUEUE_TYPE.PIX_QUEUE_TYPE_CPU;
            var events = new JsonArray();
            for (uint i = 0; read && i < count && i < eventsLimit; i++)
            {
                var e = Microsoft.PIX.Extension.GpuCapture.PixApiExtensionsGpuCapture.GetEvent(q, i);
                events.Add(new JsonObject
                {
                    ["i"] = i,
                    ["name"] = Str(e.Name),
                    ["gpuId"] = e.GpuId,
                    ["effectiveGpuIdIndex"] = e.EffectiveGpuIdIndex,
                    ["index"] = e.Index,
                    ["parentIndex"] = e.ParentIndex,
                    ["commandListId"] = e.CommandListId,
                    ["moment"] = e.MomentHandle,
                    ["apiCallData"] = Str(e.ApiCallData),
                });
            }
            qArr.Add(new JsonObject
            {
                ["id"] = q.GetId(),
                ["name"] = Str(q.GetName()),
                ["type"] = q.GetType().ToString(),
                ["adapterName"] = Str(q.GetAdapterName()),
                ["eventCount"] = count,
                ["eventsRead"] = read,
                ["events"] = read ? events : null,
            });
        }
        result["eventsMs"] = sw.ElapsedMilliseconds;
        result["queues"] = qArr;

        // Close: drop every reference and let the RCWs go before checking the file.
        queues = null!; doc = null; factory = null;
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        Thread.Sleep(500);
        result["afterClose"] = new JsonObject
        {
            ["copyExists"] = File.Exists(copy),
            ["copyUnchanged"] = File.Exists(copy) && Sha256(copy) == originalHash,
            ["originalUnchanged"] = Sha256(capture) == originalHash,
        };
    }

    // The CsWin32 projections differ per collection type; enumerate whatever GetQueues returned.
    private static IEnumerable<Microsoft.PIX.IPixGpuCaptureQueueInfo> Enumerate(object queues)
    {
        if (queues is IEnumerable<Microsoft.PIX.IPixGpuCaptureQueueInfo> e) return e;
        if (queues is Microsoft.PIX.IPixCollection c)
        {
            var list = new List<Microsoft.PIX.IPixGpuCaptureQueueInfo>();
            ulong n = c.GetCount();
            for (ulong i = 0; i < n; i++)
                list.Add(Microsoft.PIX.Extension.PixApiExtensions.Get<Microsoft.PIX.IPixGpuCaptureQueueInfo>(c, i));
            return list;
        }
        throw new InvalidOperationException("Unexpected GetQueues return type: " + queues.GetType().FullName);
    }

    private static string? Str(object? v) => v switch
    {
        null => null,
        string s => s,
        _ => v.ToString(),
    };

    private static string Sha256(string path)
    {
        using var s = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(s)).ToLowerInvariant();
    }

    private static Dictionary<string, string> ParseArgs(string[] args)
    {
        var d = new Dictionary<string, string>();
        for (int i = 0; i + 1 < args.Length; i += 2)
            d[args[i].TrimStart('-')] = args[i + 1];
        return d;
    }
}
