using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.PIX;
using Microsoft.PIX.Engine.TypeDefs;
using Microsoft.PIX.Requests;

namespace PixL2Host;

/// <summary>
/// G1.9: PIX's "Copy as HLSL define" / "Copy as HLSL state object" of a root signature
/// (RootSignatureToHlslRequest: PIX_OP_GET_ROOTSIGNATURE_HLSL, blob u64 API object id +
/// PixRootSigHlslFormat, response one UTF-16 string). The GUI enables both commands only for
/// root-signature objects. Opens the document without a replay.
/// </summary>
internal static class RootSignatureHlsl
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static JsonObject Run(string capture, JsonObject request, TimeSpan timeout, bool ignore, int lockMs)
    {
        ulong id = request["apiObjectId"]?.GetValue<ulong>() ?? throw new HostException("host.usage", "request.apiObjectId is required.");
        using var session = Session.Open(capture, timeout, ignore, lockMs, startAnalysis: request["startAnalysis"]?.GetValue<bool>() ?? false);
        var formats = new JsonObject();
        foreach (var (name, format) in new[] { ("define", PixRootSigHlslFormat.ROOTSIG_HLSL_FORMAT_DEFINE), ("stateObject", PixRootSigHlslFormat.ROOTSIG_HLSL_FORMAT_STATEOBJECT) })
        {
            var r = session.TrySend(PixOpcode.PIX_OP_GET_ROOTSIGNATURE_HLSL, new BlobBuilder().Append(id).Append(format).ToBlob());
            if (r.Result.Failed)
            {
                formats[name] = new JsonObject { ["state"] = "unavailable", ["hresult"] = $"0x{r.Result.ErrorCode:X8}", ["pixError"] = r.Result.ErrorCodeName, ["pixMessage"] = ErrorText(r.ResponseBlob) };
                continue;
            }
            var p = new BlobParser(r.ResponseBlob ?? Array.Empty<byte>());
            if (!p.ParseUnicodeString(out string text)) throw new HostException("l2.unexpected_shape", $"PIX_OP_GET_ROOTSIGNATURE_HLSL ({name}) did not return a string.");
            formats[name] = new JsonObject
            {
                ["state"] = text.Length == 0 ? "empty" : "present",
                ["hlsl"] = text,
                ["unparsedBytes"] = p.BytesRemaining,
            };
        }
        return new JsonObject { ["apiObjectId"] = id, ["formats"] = formats, ["session"] = session.Steps.DeepClone() };
    }

    internal static string? ErrorText(byte[]? blob)
    {
        if (blob == null || blob.Length == 0) return null;
        try { return new BlobParser(blob).ParseAsciiString(); } catch (Exception) { return null; }
    }
}
