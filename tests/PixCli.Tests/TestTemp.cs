using System.Runtime.CompilerServices;

namespace PixCli.Tests;

/// <summary>
/// Tests create many temp workspaces (Directory.CreateTempSubdirectory) and the hosts / PIX write
/// capture copies there; nothing deleted them (3,928 directories, 3 GB after a few days). The test
/// process's TEMP / TMP point at one directory per run under %TEMP%\pix-cli-tests, inherited by the
/// hosts and PIX; it is deleted when the process exits, and run directories older than a day (a run
/// that was killed) are removed at the next start. Set PIX_CLI_KEEP_TEST_TEMP=1 to keep a run's files.
/// </summary>
internal static class TestTemp
{
    [ModuleInitializer]
    internal static void Init()
    {
        string root = Path.Combine(Path.GetTempPath(), "pix-cli-tests");
        Directory.CreateDirectory(root);
        foreach (var old in new DirectoryInfo(root).EnumerateDirectories())
        {
            if (old.LastWriteTimeUtc > DateTime.UtcNow.AddDays(-1)) continue;
            try { old.Delete(recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        string run = Path.Combine(root, $"{DateTime.UtcNow:yyyyMMddTHHmmss}-{Environment.ProcessId}");
        Directory.CreateDirectory(run);
        Environment.SetEnvironmentVariable("TEMP", run);
        Environment.SetEnvironmentVariable("TMP", run);
        if (Environment.GetEnvironmentVariable("PIX_CLI_KEEP_TEST_TEMP") == "1") return;
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { Directory.Delete(run, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        };
    }
}
