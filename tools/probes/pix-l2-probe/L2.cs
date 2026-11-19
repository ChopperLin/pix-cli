using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.PIX;
using Microsoft.PIX.Engine.TypeDefs;
using Microsoft.PIX.Requests;

namespace PixL2Probe;

/// <summary>Engine request with an explicit opcode and blob, as PIX's own private request classes do.</summary>
internal sealed class RawRequest : EngineRequest<GpuBaseDocument>
{
    public RawRequest(GpuBaseDocument doc, PixOpcode opcode, byte[] blob) : base(doc, false)
    {
        RequestOpcode = opcode;
        RequestBlob = blob;
    }
}

internal static class L2
{
    private static PIXApp? app;
    private static Thread? pixThread;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Run(string capture, ulong apiObjectId, List<(uint X, uint Y)> pixels, TimeSpan stepTimeout)
    {
        Program.Step("start-headless", () => StartHeadless(stepTimeout));
        if (app == null) return;
        Program.Step("detach-layout", () => Ui(DetachLayout, stepTimeout));

        GpuBaseDocument? doc = Program.Step("open-document", () => Open(capture, stepTimeout));
        if (doc != null)
        {
            Program.Step("document-info", () => Ui(() => new JsonObject
            {
                ["type"] = doc.GetType().FullName,
                ["isOpenRequestComplete"] = doc.IsOpenRequestComplete,
                ["analysisState"] = doc.AnalysisState.ToString(),
                ["analysisDevice"] = doc.AnalysisDevice?.ToString(),
            }, stepTimeout));
            bool started = Program.Step("start-analysis", () =>
            {
                var task = Ui(() => doc.StartAnalysis(false, ignoreIncompatibilities: true), stepTimeout);
                if (!task.Wait(stepTimeout)) throw new TimeoutException("StartAnalysis did not complete.");
                var hr = task.Result;
                if (hr.Failed) throw new InvalidOperationException("StartAnalysis: " + hr);
                return true;
            });
            if (started)
            {
                var map = Program.Step("prefetch-all-resources", () => Resources(doc, stepTimeout));
                if (map != null)
                {
                    var target = map.FirstOrDefault(r => r.ApiRef == apiObjectId);
                    Program.Step("resolve-resource", () => target.Id == 0 && target.ApiRef == 0
                        ? throw new InvalidOperationException($"No engine resource with ApiRef {apiObjectId}.")
                        : new JsonObject { ["apiObjectId"] = apiObjectId, ["engineId"] = target.Id, ["type"] = target.Type.ToString(), ["width"] = target.Image.Width, ["height"] = target.Image.Height });
                    foreach (var r in map.Where(r => r.ApiRef == apiObjectId))
                        foreach (var (x, y) in pixels)
                            Program.Step($"pixel-history engine {r.Id} {x},{y}", () => PixelHistory(doc, r.Id, x, y, stepTimeout));
                }
            }
            Program.Step("close-document", () =>
            {
                var t = Ui(() => doc.CloseAsync(), stepTimeout);
                if (!t.Wait(stepTimeout)) throw new TimeoutException("CloseAsync did not complete.");
                return true;
            });
        }
        Program.Step("shutdown", () =>
        {
            app!.Dispatcher.Invoke(() => app.Shutdown());
            if (!pixThread!.Join(stepTimeout)) throw new TimeoutException("PIX thread did not exit.");
            return true;
        });
    }

    private static T Ui<T>(Func<T> f, TimeSpan timeout)
    {
        var op = app!.Dispatcher.InvokeAsync(f);
        if (op.Wait(timeout) != System.Windows.Threading.DispatcherOperationStatus.Completed)
            throw new TimeoutException($"PIX dispatcher call did not complete ({op.Status}).");
        return op.Result;
    }

    private static JsonObject StartHeadless(TimeSpan timeout)
    {
        using var started = new ManualResetEventSlim(false);
        Exception? failure = null;
        pixThread = new Thread(() =>
        {
            try
            {
                PIX.PixAppMode = AppMode.Headless;
                app = new PIXApp();
                app.CommandLineArgs = new[] { "HeadlessApi" };
                PixOptions.Instance.DebugEnginePrompt = false;
                app.Startup += (_, _) => started.Set();
                app.Run();
            }
            catch (Exception ex)
            {
                failure = ex;
                started.Set();
            }
        }) { Name = "PIX headless", IsBackground = true };
        pixThread.SetApartmentState(ApartmentState.STA);
        pixThread.Start();
        if (!started.Wait(timeout)) throw new TimeoutException("Headless PIX did not raise Startup.");
        if (failure != null) throw new InvalidOperationException("Headless PIX failed to start.", failure);
        return new JsonObject
        {
            ["mainWindow"] = Ui(() => app!.PixMainWindow?.GetType().FullName, timeout),
            ["launchMonitorOwner"] = Ui(() => app!.LaunchMonitor?.IsOwner, timeout),
        };
    }

    /// <summary>2505.30 finding: LayoutManager reacts to ActiveDocumentChanged and throws on the never-shown main window.</summary>
    private static JsonObject DetachLayout()
    {
        var dm = app!.DocumentManager;
        var field = typeof(DocumentManager).GetField("ActiveDocumentChanged", BindingFlags.Instance | BindingFlags.NonPublic);
        var handlers = (Delegate?)field?.GetValue(dm);
        int removed = 0;
        var kept = new JsonArray();
        foreach (var h in handlers?.GetInvocationList() ?? Array.Empty<Delegate>())
        {
            if (h.Target?.GetType().FullName == "Microsoft.PIX.Docking.LayoutManager")
            {
                dm.ActiveDocumentChanged -= (EventHandler<ActiveDocumentChangedEventArgs>)h;
                removed++;
            }
            else kept.Add(h.Target?.GetType().FullName + "." + h.Method.Name);
        }
        return new JsonObject { ["fieldFound"] = field != null, ["removed"] = removed, ["kept"] = kept };
    }

    private static GpuBaseDocument Open(string path, TimeSpan timeout)
    {
        var tcs = new TaskCompletionSource<(HResult, Document?)>(TaskCreationOptions.RunContinuationsAsynchronously);
        Ui(() =>
        {
            app!.PixMainWindow.OpenDocument(path, false, (hr, d) => tcs.TrySetResult((hr, d)));
            return true;
        }, timeout);
        if (!tcs.Task.Wait(timeout)) throw new TimeoutException("OpenDocument did not complete.");
        var (hr, doc) = tcs.Task.Result;
        if (hr.Failed || doc == null) throw new InvalidOperationException("OpenDocument: " + hr);
        return doc as GpuBaseDocument ?? throw new InvalidOperationException("Opened document is " + doc.GetType().FullName);
    }

    private static RawRequest Send(GpuBaseDocument doc, PixOpcode op, byte[] blob, TimeSpan timeout)
    {
        var req = new RawRequest(doc, op, blob);
        Ui(() => doc.RequestProcessor.Enqueue(req), timeout);
        if (!req.Task.Wait(timeout)) throw new TimeoutException($"{op} did not complete.");
        if (req.Result.Failed) throw new InvalidOperationException($"{op}: {req.Result}");
        return req;
    }

    private static PixGpuResourceDesc[] Resources(GpuBaseDocument doc, TimeSpan timeout)
    {
        var req = Send(doc, PixOpcode.PIX_OP_PREFETCH_ALL_RESOURCES, new BlobBuilder().Append(0).ToBlob(), timeout);
        var p = new BlobParser(req.ResponseBlob);
        if (!p.ParseStruct<uint>(out uint n)) throw new InvalidOperationException("No resource count.");
        var arr = new PixGpuResourceDesc[n];
        if (!p.ParseStructArray(arr)) throw new InvalidOperationException("Resource array did not parse.");
        Program.Report["engineResources"] = new JsonArray(arr.Select(r => (JsonNode)new JsonObject
        {
            ["engineId"] = r.Id, ["apiRef"] = r.ApiRef, ["type"] = r.Type.ToString(), ["sizeBytes"] = r.SizeBytes,
            ["format"] = r.FormatX, ["width"] = r.Image.Width, ["height"] = r.Image.Height,
            ["image"] = System.Text.Json.JsonSerializer.SerializeToNode(r.Image, new System.Text.Json.JsonSerializerOptions { IncludeFields = true }),
        }).ToArray());
        return arr;
    }

    private static JsonObject PixelHistory(GpuBaseDocument doc, ulong engineId, uint x, uint y, TimeSpan timeout)
    {
        var args = new PixOpGetPixelHistory { GpuResourceId = engineId, X = x, Y = y };
        var req = Send(doc, PixOpcode.PIX_OP_GET_PIXEL_HISTORY, new BlobBuilder().Append(args).ToBlob(), timeout);
        var p = new BlobParser(req.ResponseBlob);
        if (!p.ParseStruct<PixelHistoryHeader>(out var header)) throw new InvalidOperationException("No pixel history header.");
        var records = new PixelModificationRecord[header.NumRecords];
        if (!p.ParseStructArray(records)) throw new InvalidOperationException("Records did not parse.");
        return new JsonObject
        {
            ["status"] = header.ResultStatus.ToString(),
            ["records"] = new JsonArray(records.Select(r => (JsonNode)new JsonObject
            {
                ["modType"] = r.ModType.ToString(),
                ["gpuId"] = r.GpuId,
                ["engineContext"] = r.EngineContext,
                ["timelineIndex"] = r.TimelineIndex,
                ["beforeHex"] = $"{r.Before.hi:X16}{r.Before.lo:X16}",
                ["afterHex"] = $"{r.After.hi:X16}{r.After.lo:X16}",
                ["pixelFormat"] = r.PixelFormatX,
                ["killReason"] = r.KillReason.ToString(),
                ["slotStage"] = r.Slot.Stage.Type.ToString(),
                ["xy"] = $"{r.X},{r.Y}",
            }).ToArray()),
        };
    }
}
