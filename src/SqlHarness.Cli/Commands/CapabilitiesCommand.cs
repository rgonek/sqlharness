using System.ComponentModel;

using Spectre.Console.Cli;

using SqlHarness.Cli.Infrastructure;
using SqlHarness.Core;
using SqlHarness.Core.Targets;
using SqlHarness.Dashboard;

namespace SqlHarness.Cli.Commands;

[Description("Describe the local SQLHarness command contract, including query and mutation, and the engine contract plus active compare-context and sensitive plan-storage state; with a target or platform, add its parameter types, limits and engineGuidance (offline, never connects).")]
public sealed class CapabilitiesCommand(OutputContext output, Renderer renderer, SqlHarnessConfig config) : AsyncCommand<CapabilitiesCommand.Settings>
{
    public sealed class Settings : CommandSettings
    {
        [CommandArgument(0, "[target]")]
        [Description("Optional target address: describe it and scope the document to its platform. Read offline; secrets are not needed.")]
        public string? Target { get; set; }

        [CommandOption("--platform <PLATFORM>")]
        [Description("Scope the document to sqlserver, fabric or postgres. Exclusive with a target.")]
        public string? Platform { get; set; }

        [CommandOption("--json")]
        [Description("Write one JSON capabilities document.")]
        public bool Json { get; set; }
    }

    protected override Task<int> ExecuteAsync(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        if (!settings.Json)
            return Task.FromResult(Reject("capabilities requires --json."));

        if (settings.Target is not null && settings.Platform is not null)
            return Task.FromResult(RejectTarget("safety_rejected", "Use a target address or --platform, not both."));

        var dashboardReachable = DashboardLock.ReadRunning(SqlHarnessPaths.Home, ProcessInfo.Current) is not null;
        SqlHarnessCapabilities capabilities;
        if (settings.Platform is not null)
        {
            if (!TargetPlatformNames.TryParse(settings.Platform, out var platform))
                return Task.FromResult(RejectTarget("safety_rejected", "--platform must be sqlserver, fabric or postgres."));
            capabilities = SqlHarnessCapabilitiesProvider.Get(platform, null, config, dashboardReachable);
        }
        else if (string.IsNullOrWhiteSpace(settings.Target))
        {
            capabilities = SqlHarnessCapabilitiesProvider.Get(config, dashboardReachable);
        }
        else
        {
            try
            {
                var profiles = ProfileStore.Load();
                var request = TargetResolver.Bind(new SqlTargetRequest(settings.Target, new Dictionary<string, string>()), profiles);
                var profile = profiles[request.Profile!];
                // A template is accepted too: guidance does not depend on the variable values.
                var address = profile.Vars.Count == 0 || request.Vars.Count == 0
                    ? null
                    : TargetResolver.Resolve(request, profiles).Address;
                capabilities = SqlHarnessCapabilitiesProvider.Get(
                    profile.Platform, SqlHarnessCapabilitiesProvider.DescribeTarget(request.Profile!, profile, config, address), config, dashboardReachable);
            }
            catch (UnknownTargetException exception)
            {
                return Task.FromResult(RejectTarget(exception.Code, exception.Message, exception.Hint));
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                return Task.FromResult(RejectTarget("target_unavailable", exception.Message));
            }
        }

        output.Capture.WriteLine(System.Text.Json.JsonSerializer.Serialize(capabilities, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web) { WriteIndented = true }));
        output.Capture.Flush();
        return Task.FromResult((int)SqlHarnessExitCode.Success);
    }

    private int RejectTarget(string code, string message, string? hint = null)
    {
        renderer.RenderError(SqlHarnessExitCode.Safety, message, OutputMode.Json, "capabilities", output.Capture, new SqlHarnessError(code, "validation", message, hint));
        output.Capture.Flush();
        return (int)SqlHarnessExitCode.Safety;
    }

    private int Reject(string message)
    {
        output.Capture.WriteLine(message);
        output.Capture.Flush();
        return (int)SqlHarnessExitCode.Safety;
    }
}