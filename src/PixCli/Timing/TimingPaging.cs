using System.Globalization;
using System.Text.Json.Nodes;
using PixCli.Contracts;

namespace PixCli.Timing;

/// <summary>Page helpers where the items of a page are projected in one batch (one query per page).</summary>
public static class TimingPaging
{
    public static JsonObject ApplyBatch<T>(Page page, IReadOnlyList<T> all, Func<IReadOnlyList<T>, IEnumerable<JsonObject>> project, string itemsName)
    {
        var slice = all.Skip(page.Offset).Take(page.Limit).ToList();
        int next = page.Offset + slice.Count;
        return new JsonObject
        {
            ["total"] = all.Count,
            ["returned"] = slice.Count,
            ["cursor"] = page.Offset.ToString(CultureInfo.InvariantCulture),
            ["nextCursor"] = next < all.Count ? next.ToString(CultureInfo.InvariantCulture) : null,
            ["truncated"] = next < all.Count,
            [itemsName] = new JsonArray(project(slice).Select(o => (JsonNode)o).ToArray()),
        };
    }
}
