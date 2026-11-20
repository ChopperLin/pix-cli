using System.Security.Cryptography;

namespace PixCli.Tools;

/// <summary>
/// Short fingerprint of the code that produced a cached answer (pix-cli plus both hosts). Part of
/// every answer-cache path, so a changed parser or host never serves stale cached output.
/// </summary>
public static class CacheFingerprint
{
    private static readonly Lazy<string> Value = new(Compute);

    public static string Current => Value.Value;

    private static string Compute()
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        string baseDir = AppContext.BaseDirectory;
        foreach (var rel in new[] { "pix-cli.dll", Path.Combine("api-host", "pix-api-host.dll"), Path.Combine("l2-host", "pix-l2-host.dll") })
        {
            string p = Path.Combine(baseDir, rel);
            sha.AppendData(System.Text.Encoding.UTF8.GetBytes(rel));
            if (File.Exists(p)) sha.AppendData(File.ReadAllBytes(p));
        }
        return "code-" + Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant()[..12];
    }
}
