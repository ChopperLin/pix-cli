using System.Globalization;
using System.Text.Json.Nodes;
using PixCli.Contracts;

namespace PixCli.Operations;

/// <summary>
/// U1: which way the caller's texel coordinates run. PIX and every texture atom address texels as
/// stored (row 0 = the texture's first row). A game may store intermediate render targets bottom-up
/// relative to the screen (DLSSRR-ON: texture row = 1079 − screen row), which is a property of how
/// the game renders, not of the texture, so pix-cli never guesses it: --origin screen converts only
/// when the caller asserts it (e.g. from gpu.orientation's measured best orientation flip_y).
/// Default texture: coordinates are used unchanged.
/// </summary>
internal static class TextureOrigin
{
    public static readonly ParameterSpec Parameter = new("origin", "string", false,
        "texture: coordinates are texture rows/columns as stored (PIX's convention). screen: the caller asserts this texture is stored bottom-up relative to the screen "
        + "(see gpu.orientation, best = flip_y); y is given top-down and converted to texture row H-1-y (a region x,y,w,h to x,H-y-h,w,h), x unchanged. Never inferred.", "texture");

    public static bool Screen(OperationContext context) => (context.Args.Get("origin") ?? "texture") switch
    {
        "texture" => false,
        "screen" => true,
        var v => throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--origin must be texture or screen, got '{v}'."),
    };

    /// <summary>Texture row of a screen row in a texture of <paramref name="height"/> rows.</summary>
    public static int FlipY(int y, int height) => height - 1 - y;

    public static List<(int X, int Y)> Pixels(IReadOnlyList<(int X, int Y)> pixels, bool screen, int height, string what)
    {
        if (!screen) return pixels.ToList();
        return pixels.Select(p => p.Y < height ? (p.X, FlipY(p.Y, height))
            : throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"{what}: screen row {p.Y} is outside the texture's {height} rows.")).ToList();
    }

    /// <summary>A --region spec (x,y,w,h;...) converted from screen to texture rows; validation of the result stays with the region parser.</summary>
    public static string? Regions(string? spec, bool screen, int height)
    {
        if (!screen || string.IsNullOrWhiteSpace(spec)) return spec;
        var parts = new List<string>();
        foreach (var part in spec.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var v = part.Split(',', StringSplitOptions.TrimEntries);
            if (v.Length != 4 || !v.All(s => int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out _)))
                throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--region entries are x,y,w,h (non-negative integers), separated by ';'; got '{part}'.");
            var n = v.Select(s => int.Parse(s, CultureInfo.InvariantCulture)).ToArray();
            if ((long)n[1] + n[3] > height)
                throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--region {part} (screen rows) is outside the texture's {height} rows.");
            parts.Add(string.Join(",", n[0], height - n[1] - n[3], n[2], n[3]));
        }
        return string.Join(";", parts);
    }

    /// <summary>Labels each converted texel object (same order) with the screen coordinates the caller gave.</summary>
    public static JsonArray Annotate(JsonArray texels, IReadOnlyList<(int X, int Y)> screenPixels)
    {
        for (int i = 0; i < texels.Count && i < screenPixels.Count; i++)
            if (texels[i] is JsonObject o) o["screen"] = new JsonObject { ["x"] = screenPixels[i].X, ["y"] = screenPixels[i].Y };
        return texels;
    }

    /// <summary>The conversion this result used, stated in the output.</summary>
    public static JsonObject Describe(bool screen, int? height) => screen
        ? new JsonObject
        {
            ["origin"] = "screen",
            ["assertedBy"] = "caller (--origin screen)",
            ["textureRows"] = height,
            ["conversion"] = "texture y = H - 1 - screen y (regions: y' = H - y - h); x unchanged; every coordinate in the result is a texture coordinate unless labelled screen",
        }
        : new JsonObject { ["origin"] = "texture", ["conversion"] = "none: coordinates are texture rows/columns as stored" };
}
