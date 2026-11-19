using System.Globalization;
using System.Text.Json.Nodes;
using PixCli.Operations;

namespace PixCli.Contracts;

/// <summary>Offset cursor paging with explicit totals and truncation.</summary>
public sealed record Page(int Offset, int Limit)
{
    public const int DefaultLimit = 20;
    public const int MaxLimit = 500;

    public static readonly ParameterSpec CursorParameter =
        new("cursor", "string", false, "Opaque cursor from a previous page's nextCursor.");
    public static readonly ParameterSpec LimitParameter =
        new("limit", "int", false, $"Page size, 1..{MaxLimit}.", DefaultLimit.ToString(CultureInfo.InvariantCulture));

    public static Page From(OperationContext context)
    {
        int limit = context.GetInt("limit", DefaultLimit, 1, MaxLimit);
        int offset = 0;
        string? cursor = context.Args.Get("cursor");
        if (cursor != null && (!int.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out offset) || offset < 0))
        {
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"Invalid --cursor '{cursor}'. Pass nextCursor from a previous page.");
        }
        return new Page(offset, limit);
    }

    public JsonObject Apply<T>(IReadOnlyList<T> all, Func<T, JsonNode> project, string itemsName = "items")
    {
        var slice = all.Skip(Offset).Take(Limit).ToList();
        int next = Offset + slice.Count;
        return new JsonObject
        {
            ["total"] = all.Count,
            ["returned"] = slice.Count,
            ["cursor"] = Offset.ToString(CultureInfo.InvariantCulture),
            ["nextCursor"] = next < all.Count ? next.ToString(CultureInfo.InvariantCulture) : null,
            ["truncated"] = next < all.Count,
            [itemsName] = new JsonArray(slice.Select(project).ToArray()),
        };
    }
}
