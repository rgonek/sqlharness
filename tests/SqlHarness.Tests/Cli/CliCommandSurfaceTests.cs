using System.Diagnostics;
using System.Text.RegularExpressions;


namespace SqlHarness.Tests.Cli;

/// <summary>
/// Plan 060/073: CLI and MCP expose matching command surfaces, including persistent mutation.
/// </summary>
public sealed class CliCommandSurfaceTests
{
    private static readonly string[] Remaining =
    [
        "artifact", "capabilities", "compare", "dashboard", "doctor", "mcp", "measure", "mutation", "plan", "query", "snapshot", "watch",
    ];

    [Theory]
    [InlineData("", "bin:", "profiles:")]
    [InlineData("query --unknown --help", "sqlharness query", "--max-rows")]
    public async Task Home_and_requested_help_are_available_without_a_command_invocation(
        string arguments, string firstMarker, string secondMarker)
    {
        var cli = Path.Combine(AppContext.BaseDirectory, "sqlharness.dll");
        using var process = Process.Start(new ProcessStartInfo("dotnet", $"\"{cli}\" {arguments}")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        });

        Assert.NotNull(process);
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();

        Assert.Equal(0, process.ExitCode);
        Assert.Contains(firstMarker, output, StringComparison.Ordinal);
        Assert.Contains(secondMarker, output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("query")]
    [InlineData("measure")]
    [InlineData("compare")]
    public async Task Read_only_commands_apply_the_cli_timeout_ceiling_in_dry_run(string command)
    {
        var home = Directory.CreateTempSubdirectory("sqlharness-cli-timeout-");
        var sql = Path.Combine(home.FullName, "query.sql");
        var profiles = Path.Combine(home.FullName, "targets.json");
        var config = Path.Combine(home.FullName, "config.json");
        try
        {
            await File.WriteAllTextAsync(sql, "SELECT 1");
            await File.WriteAllTextAsync(profiles, """
                {"probe":{"server":"sqlharness-test.invalid","database":"probe","auth":"integrated","vars":{}}}
                """);
            await File.WriteAllTextAsync(config, """{"journal":{"enabled":false}}""");
            string[] input = command switch
            {
                "query" => ["--file", sql],
                "measure" => ["--query", sql],
                _ => ["--baseline", sql, "--candidate", sql, "--subject", "timeout-probe", "--scope", "whole"],
            };

            foreach (var (timeout, expectedExit) in new[] { ("600", 0), ("900", 0), ("901", 2) })
            {
                var start = new ProcessStartInfo("dotnet")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    Environment = { ["SQLHARNESS_HOME"] = home.FullName },
                };
                string[] args = [Path.Combine(AppContext.BaseDirectory, "sqlharness.dll"), command, "probe", .. input, "--timeout", timeout, "--dry-run"];
                foreach (var arg in args)
                    start.ArgumentList.Add(arg);

                using var process = Process.Start(start)!;
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync();
                var output = (await stdout) + (await stderr);

                Assert.True(process.ExitCode == expectedExit, output);
                if (expectedExit != 0)
                    Assert.Contains("--timeout must be 1..900", output, StringComparison.Ordinal);
            }
        }
        finally
        {
            File.Delete(sql);
            File.Delete(profiles);
            File.Delete(config);
            home.Delete();
        }
    }

    [Theory]
    [InlineData("--version")]
    [InlineData("-v")]
    [InlineData("-V")]
    public async Task Bare_version_exits_without_reading_configuration(string argument)
    {
        var configHome = Directory.CreateTempSubdirectory("sqlharness-version-");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(configHome.FullName, "config.json"), "{invalid");
            var cli = Path.Combine(AppContext.BaseDirectory, "sqlharness.dll");
            using var process = Process.Start(new ProcessStartInfo("dotnet", $"\"{cli}\" {argument}")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                Environment = { ["SQLHARNESS_HOME"] = configHome.FullName },
            });

            Assert.NotNull(process);
            var output = await process.StandardOutput.ReadToEndAsync();
            var error = await process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();

            Assert.Equal(0, process.ExitCode);
            Assert.Matches(@"^\d+\.\d+\.\d+$", output.Trim());
            Assert.Empty(error);
        }
        finally
        {
            File.Delete(Path.Combine(configHome.FullName, "config.json"));
            configHome.Delete();
        }
    }

    [Fact]
    public async Task Malformed_mcp_startup_with_help_preserves_protocol_stdout()
    {
        var cli = Path.Combine(AppContext.BaseDirectory, "sqlharness.dll");
        using var process = Process.Start(new ProcessStartInfo("dotnet", $"\"{cli}\" mcp serve --unknown --help")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        });

        Assert.NotNull(process);
        var output = await process.StandardOutput.ReadToEndAsync();
        var error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();

        Assert.Equal(2, process.ExitCode);
        Assert.Empty(output);
        Assert.Contains("Invalid command line arguments", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Root_help_lists_exactly_the_remaining_commands()
    {
        var cliAssembly = Path.Combine(AppContext.BaseDirectory, "sqlharness.dll");
        using var process = Process.Start(new ProcessStartInfo("dotnet", $"\"{cliAssembly}\" --help")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            Environment = { ["NO_COLOR"] = "1" },
        });

        Assert.NotNull(process);
        var standardOutput = await process.StandardOutput.ReadToEndAsync();
        var standardError = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();

        Assert.True(process.ExitCode == 0, standardError);
        var commands = new List<string>();
        var inCommands = false;
        foreach (var line in standardOutput.Split('\n').Select(l => l.TrimEnd('\r')))
        {
            if (line.StartsWith("COMMANDS", StringComparison.Ordinal)) { inCommands = true; continue; }
            if (!inCommands) continue;
            var match = Regex.Match(line, @"^\s{2,4}(\S+)");
            if (match.Success) commands.Add(match.Groups[1].Value);
        }

        Assert.Equal(Remaining.Order(StringComparer.Ordinal), commands.Order(StringComparer.Ordinal));
    }
}