using System.ComponentModel;

using Spectre.Console.Cli;

using SqlHarness.Core;
using SqlHarness.Core.Mutations;
using SqlHarness.Core.Targets;
using SqlHarness.Dashboard;

namespace SqlHarness.Cli.Commands;

/// <summary>
/// Error sink for `mcp serve`. Production wires process stderr so stdout
/// carries only protocol frames; tests inject a capture writer.
/// </summary>
public sealed class McpHostConsole(TextWriter error)
{
    public TextWriter Error { get; } = error;
}

/// <summary>
/// `mcp serve --targets &lt;address-or-glob&gt;`: start one MCP server process over stdio. The target
/// allowlist is frozen at startup; each call names one address from it. Raw targets and
/// --unsafe-direct are rejected.
/// </summary>
public sealed class McpServeCommand(
    McpHostConsole console,
    IDashboardLauncher launcher,
    IMutationBrokerClient mutationBroker,
    string mutationSessionKey) : AsyncCommand<McpServeCommand.Settings>
{
    public sealed class Settings : CommandSettings
    {
        [CommandOption("--targets <ADDRESS_OR_GLOB>")]
        [Description("Target this server may use: an exact address or a glob such as uat/**. Repeatable and required. The environment must be literal.")]
        public string[] Targets { get; set; } = [];

        [CommandOption("--input-root <DIRECTORY>")]
        [Description("Absolute directory allowing file inputs. Repeatable; empty by default (no file inputs).")]
        public string[] InputRoots { get; set; } = [];

        [CommandOption("--max-result-bytes <BYTES>")]
        [Description("Process result text ceiling 4096..1048576 bytes. Default 262144; per-call budget defaults to 65536 and is clamped to this ceiling.")]
        public int MaxResultBytes { get; set; } = 262144;

        [CommandOption("--max-operation-seconds <SECONDS>")]
        [Description("Process DB time budget 1..86400 seconds. Default 900; a call may only lower it.")]
        public int MaxOperationSeconds { get; set; } = 900;

        [CommandOption("--max-query-timeout-seconds <SECONDS>")]
        [Description("SQL command timeout ceiling for MCP query, measure and compare, 1..86400 seconds. Default 300; bounded by the operation budget.")]
        public int MaxQueryTimeoutSeconds { get; set; } = OperationLimits.QueryTimeoutSecondsMax;

        [CommandOption("--unsafe-direct")]
        [Description("Blocked for mcp serve; MCP v1 has no unsafe-direct.")]
        public bool UnsafeDirect { get; set; }
    }

    protected override Task<int> ExecuteAsync(CommandContext context, Settings settings, CancellationToken ct)
    {
        if (settings.UnsafeDirect)
            return Task.FromResult(Fail("The MCP server does not support --unsafe-direct."));
        if (settings.Targets.Length == 0)
            return Task.FromResult(Fail("The MCP server requires at least one --targets address or glob, for example --targets \"uat/**\"."));

        var options = new SqlHarness.Mcp.McpServerOptions
        {
            Targets = settings.Targets,
            InputRoots = settings.InputRoots,
            MaxResultBytes = settings.MaxResultBytes,
            MaxOperationSeconds = settings.MaxOperationSeconds,
            MaxQueryTimeoutSeconds = settings.MaxQueryTimeoutSeconds,
        };
        return SqlHarness.Mcp.McpHost.RunAsync(
            options,
            Console.OpenStandardInput(),
            Console.OpenStandardOutput(),
            console.Error,
            () => ProfileStore.Load(),
            ct,
            OnStarted(launcher, console.Error),
            mutationBroker,
            mutationSessionKey,
            () => DashboardLock.ReadRunning(SqlHarnessPaths.Home, ProcessInfo.Current) is not null);
    }

    /// <summary>
    /// Side effects of a validated MCP start: dashboard autostart and one background
    /// retention pass. Neither writes to stdout; a failed autostart is one stderr line.
    /// </summary>
    public static Action<SqlHarnessConfig> OnStarted(IDashboardLauncher launcher, TextWriter error)
    {
        ArgumentNullException.ThrowIfNull(launcher);
        ArgumentNullException.ThrowIfNull(error);
        return config =>
        {
            if (StartDashboard(config, launcher) is AutostartResult.Failed)
                error.WriteLine("sqlharness-mcp: dashboard autostart failed; start it with: sqlharness dashboard");
            _ = Task.Run(() => JournalRetention.Run(SqlHarnessPaths.ActivityDatabase, config.Journal, ProcessInfo.Current, TimeProvider.System));
        };
    }

    private static AutostartResult StartDashboard(SqlHarnessConfig config, IDashboardLauncher launcher)
    {
        if (!config.Dashboard.AutoStart)
            return AutostartResult.Disabled;
        try
        {
            // Resolving the launch command can throw (unknown process path); that must not fail mcp serve.
            return DashboardAutostart.TryStart(SqlHarnessPaths.Home, config, ProcessInfo.Current, launcher, DashboardLaunchCommand.Current());
        }
        catch (Exception)
        {
            return AutostartResult.Failed;
        }
    }

    private int Fail(string message)
    {
        console.Error.WriteLine($"sqlharness-mcp: {message}");
        return (int)SqlHarnessExitCode.Safety;
    }
}