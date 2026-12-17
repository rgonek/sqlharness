using System.Diagnostics;

namespace SqlHarness.Tests;

public sealed class SmokeTests
{
    [Fact]
    public async Task Snapshot_help_lists_name_diff_and_force_options()
    {
        var (exit, standardOutput, standardError) = await RunCliAsync("snapshot", "--help");

        Assert.True(exit == 0, standardError);
        Assert.Contains("--name", standardOutput, StringComparison.Ordinal);
        Assert.Contains("--diff", standardOutput, StringComparison.Ordinal);
        Assert.Contains("--force", standardOutput, StringComparison.Ordinal);
        Assert.Contains("--file", standardOutput, StringComparison.Ordinal);
        Assert.Contains("--json", standardOutput, StringComparison.Ordinal);
    }

    private static async Task<(int ExitCode, string StandardOutput, string StandardError)> RunCliAsync(params string[] args)
    {
        var cliAssembly = Path.Combine(AppContext.BaseDirectory, "sqlharness.dll");
        using var process = Process.Start(new ProcessStartInfo("dotnet", $"\"{cliAssembly}\" {string.Join(' ', args)}")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        });

        Assert.NotNull(process);
        var standardOutput = await process.StandardOutput.ReadToEndAsync();
        var standardError = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, standardOutput, standardError);
    }
}