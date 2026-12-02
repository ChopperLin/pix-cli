namespace PixCli.Tests;

/// <summary>The test runner reports this as skipped locally or failed in a required-fixture job.</summary>
internal sealed class FixtureUnavailableException(string reason) : Exception(reason)
{
    internal static void RequireInteractiveDesktop()
    {
        if (Environment.GetEnvironmentVariable("PIX_CLI_INTERACTIVE_TESTS") != "1")
            throw new FixtureUnavailableException("This test opens a visible application or uses keyboard focus. Set PIX_CLI_INTERACTIVE_TESTS=1 on an interactive test machine.");
    }
}
