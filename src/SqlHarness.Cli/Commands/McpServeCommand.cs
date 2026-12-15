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
/// `mcp serve`: start one MCP server process over stdio in fixed mode
/// (`mcp serve &lt;profile&gt; --var key=value`) or request-scoped mode
/// (`mcp serve --request-scope --allow-profile &lt;profile&gt;`). The selected
/// profile and vars, or the explicit profile allowlist, are frozen at startup;
/// request scopes are resolved immutably per call, with no mutable selection.
/// Raw targets, --unsafe-direct, and unsupported startup options are rejected.
/// </summary>
public sealed class McpServeCommand(
    McpHostConsole console,
    IDashboardLauncher launcher,
    IMutationBrokerClient mutationBroker,
    string mutationSessionKey) : AsyncCommand<McpServeCommand.Settings>
{
    public sealed class Settings : CommandSettings
    {
        [CommandArgument(0, "[<profile>]")]
        [Description("Closed target profile frozen for this server process.")]
        public string? Profile { get; set; }

        [CommandOption("--request-scope")]
        [Description("Resolve a closed target profile from each target-dependent request.")]
        public bool RequestScope { get; set; }

        [CommandOption("--allow-profile <PROFILE>")]
        [Description("Profile permitted for request-scoped mode. Required and repeatable with --request-scope.")]
        public string[] AllowedProfiles { get; set; } = [];

        [CommandOption("--var <KEY=VALUE>")]
        [Description("Profile variable fixed at startup.")]
        public string[] Vars { get; set; } = [];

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
        if (settings.RequestScope)
        {
            if (!string.IsNullOrWhiteSpace(settings.Profile) || settings.Vars.Length != 0)
                return Task.FromResult(Fail("Request-scoped mode cannot include a startup profile or --var."));
            if (settings.AllowedProfiles.Length == 0 || settings.AllowedProfiles.Any(string.IsNullOrWhiteSpace))
                return Task.FromResult(Fail("Request-scoped mode requires at least one --allow-profile."));
            if (settings.AllowedProfiles.Distinct(StringComparer.OrdinalIgnoreCase).Count() != settings.AllowedProfiles.Length)
                return Task.FromResult(Fail("Each --allow-profile value must be unique."));
        }
        else if (settings.AllowedProfiles.Length != 0)
        {
            return Task.FromResult(Fail("--allow-profile requires --request-scope."));
        }
        else if (string.IsNullOrWhiteSpace(settings.Profile))
        {
            return Task.FromResult(Fail("The MCP server requires a closed profile."));
        }

        var vars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in settings.Vars)
        {
            var separator = item.IndexOf('=');
            if (separator < 1)
                return Task.FromResult(Fail("Each --var must use key=value format."));
            var key = item[..separator];
            if (string.IsNullOrWhiteSpace(key))
                return Task.FromResult(Fail("Each --var must use key=value format."));
            try
            {
                vars.Add(key, item[(separator + 1)..]);
            }
            catch (ArgumentException)
            {
                return Task.FromResult(Fail("Each --var key must be unique."));
            }
        }

        var options = new SqlHarness.Mcp.McpServerOptions
        {
            RequestScope = settings.RequestScope,
            AllowedProfiles = settings.AllowedProfiles,
            Profile = settings.Profile ?? string.Empty,
            Vars = vars,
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