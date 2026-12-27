using System.Diagnostics;

namespace ThreeCommerce.IntegrationTests;

/// <summary>
/// Unit-lane guard (audit E15) running <c>scripts/check-test-hygiene.sh --check</c>, so CI's build-test enforces it:
/// e2e-verify's generated test inventory names every test class and Playwright spec (regenerate with <c>--write</c>
/// after adding, removing or renaming one), no Playwright spec sleeps a fixed time without saying why, and no C# test reads a
/// MassTransit harness list synchronously (audit E18: <c>Consumed.Select&lt;T&gt;()</c> can deadlock; use the async API).
/// </summary>
public sealed class TestHygieneTests
{
    [Fact]
    public async Task The_test_inventory_is_current_and_specs_wait_for_conditions()
    {
        var root = RepoRoot();
        var start = new ProcessStartInfo("bash")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = root,
        };
        start.ArgumentList.Add(Path.Combine(root, "scripts", "check-test-hygiene.sh"));
        start.ArgumentList.Add("--check");
        using var process = Process.Start(start)!;
        var stderr = process.StandardError.ReadToEndAsync();
        var stdout = process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync(new CancellationTokenSource(TimeSpan.FromSeconds(60)).Token);

        Assert.True(process.ExitCode == 0, await stderr + await stdout);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "3commerce.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("3commerce.sln not found above the test output");
    }
}
