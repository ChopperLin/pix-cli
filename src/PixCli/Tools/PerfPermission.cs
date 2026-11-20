using System.Security.Principal;
using System.Text.Json.Nodes;
using PixCli.Contracts;

namespace PixCli.Tools;

/// <summary>
/// Facts behind <see cref="ErrorCodes.CounterPermissionMissing"/> for the PIX API path. PIX returns
/// 0x8ABC0076, which PIX 2610.28's own error enum (Microsoft.PIX.Engine.TypeDefs PixErrorCode) names
/// E_PIX_MISSING_PERFORMANCE_LOGGING_PERMISSIONS, the same name pixtool prints. The token facts are
/// read-only: which of the groups that may log performance data are enabled in this process token.
/// Nothing here changes a system setting.
/// </summary>
public static class PerfPermission
{
    public const string HResult = "0x8ABC0076";
    public const string PixErrorName = "E_PIX_MISSING_PERFORMANCE_LOGGING_PERMISSIONS";
    private const string PerformanceLogUsersSid = "S-1-5-32-559";
    private const string AdministratorsSid = "S-1-5-32-544";

    public static JsonObject Evidence()
    {
        var o = new JsonObject
        {
            ["hresult"] = HResult,
            ["pixError"] = PixErrorName,
            ["mappingSource"] = "PIX 2610.28 PixErrorCode enum (Microsoft.PIX.Engine.TypeDefs): E_PIX_MISSING_PERFORMANCE_LOGGING_PERMISSIONS = -1967390602 = 0x8ABC0076; pixtool prints the same name.",
        };
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            // WindowsIdentity.Groups lists only enabled groups (deny-only and logon SIDs are excluded).
            var enabled = id.Groups?.Select(g => g.Value).ToHashSet(StringComparer.OrdinalIgnoreCase) ?? new HashSet<string>();
            o["token"] = new JsonObject
            {
                ["performanceLogUsersEnabled"] = enabled.Contains(PerformanceLogUsersSid),
                ["administratorsEnabled"] = enabled.Contains(AdministratorsSid),
                ["elevated"] = new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator),
            };
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            o["token"] = new JsonObject { ["error"] = ex.Message };
        }
        return o;
    }

    public static PixCliException Exception(string message, JsonObject details) => new(
        ErrorCodes.CounterPermissionMissing, message,
        PixCliException.RecoveryAction("grant_counter_permission",
            "PIX refused performance-data collection for this user (E_PIX_MISSING_PERFORMANCE_LOGGING_PERMISSIONS). PIX's remedy: add the user to the local 'Performance Log Users' group and sign in again, or run elevated. Catalog-only requests (--collect false) still work."),
        AddEvidence(details));

    private static JsonObject AddEvidence(JsonObject details)
    {
        details["permissionEvidence"] = Evidence();
        return details;
    }
}
