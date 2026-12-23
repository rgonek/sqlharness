using System.ComponentModel;
using System.Text;
using System.Text.Json;

using Spectre.Console.Cli;

using SqlHarness.Cli.Infrastructure;
using SqlHarness.Core;
using SqlHarness.Core.Targets;

namespace SqlHarness.Cli.Commands;

/// <summary>Offline list of the configured targets. It never prints servers, variable rules or credentials.</summary>
public sealed class TargetsListCommand(OutputContext output, SqlHarnessConfig config) : AsyncCommand<TargetsListCommand.Settings>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public sealed class Settings : CommandSettings
    {
        [CommandOption("--json")]
        [Description("Write one JSON document.")]
        public bool Json { get; set; }
    }

    protected override Task<int> ExecuteAsync(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        SqlHarnessTargetCapability[] targets;
        try
        {
            targets = ProfileStore.Load()
                .OrderBy(entry => entry.Key, StringComparer.Ordinal)
                .Select(entry => SqlHarnessCapabilitiesProvider.DescribeTarget(entry.Key, entry.Value, config))
                .ToArray();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            output.Capture.WriteLine(exception.Message);
            output.Capture.Flush();
            return Task.FromResult((int)SqlHarnessExitCode.Safety);
        }

        if (settings.Json)
            output.Capture.WriteLine(JsonSerializer.Serialize(new { targets }, Json));
        else if (targets.Length == 0)
            output.Capture.WriteLine($"No targets are configured in {SqlHarnessPaths.TargetsFile}.");
        else
            foreach (var target in targets)
                output.Capture.WriteLine($"{target.Address ?? target.Template}  [{target.Protection}, {target.Platform}]  {string.Join(", ", target.Can)}");
        output.Capture.Flush();
        return Task.FromResult((int)SqlHarnessExitCode.Success);
    }
}

/// <summary>One-shot converter. It writes nothing when any profile is refused, so no target is lost silently.</summary>
public sealed class TargetsMigrateCommand(OutputContext output) : AsyncCommand<TargetsMigrateCommand.Settings>
{
    public sealed class Settings : CommandSettings
    {
        [CommandOption("--environment <PROFILE=ENVIRONMENT>")]
        [Description("Environment for a profile that does not declare one. Repeatable.")]
        public string[] Environments { get; set; } = [];

        [CommandOption("--dry-run")]
        [Description("Print the result and the new file without writing it.")]
        public bool DryRun { get; set; }
    }

    protected override Task<int> ExecuteAsync(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        try
        {
            return Task.FromResult((int)Migrate(settings));
        }
        catch (Exception exception) when (exception is SqlHarnessSafetyException or IOException or UnauthorizedAccessException)
        {
            output.Capture.WriteLine(exception.Message);
            return Task.FromResult((int)(exception is SqlHarnessSafetyException ? SqlHarnessExitCode.Safety : SqlHarnessExitCode.LocalStorage));
        }
        finally
        {
            output.Capture.Flush();
        }
    }

    private SqlHarnessExitCode Migrate(Settings settings)
    {
        var environments = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in settings.Environments)
        {
            var separator = item.LastIndexOf('=');
            if (separator < 1 || separator == item.Length - 1 || !environments.TryAdd(item[..separator], item[(separator + 1)..]))
                throw new SqlHarnessSafetyException("Each --environment must be a unique profile=environment pair.");
        }

        var path = SqlHarnessPaths.TargetsFile;
        if (!File.Exists(path))
            throw new SqlHarnessSafetyException($"There is no targets file at {path}.");
        var original = File.ReadAllBytes(path);
        var result = TargetsMigration.Convert(original, environments);
        foreach (var target in result.Migrated)
            output.Capture.WriteLine($"{target.Profile} -> {target.Address}");
        foreach (var profile in result.Refused)
            output.Capture.WriteLine($"refused {profile.Profile}: {profile.Reason}");
        foreach (var note in result.Notes)
            output.Capture.WriteLine($"note: {note}");
        if (result.Document is null)
        {
            output.Capture.WriteLine("Nothing was written. Fix the refused profiles in targets.json and run the command again.");
            return SqlHarnessExitCode.Safety;
        }
        if (settings.DryRun)
        {
            output.Capture.WriteLine(Encoding.UTF8.GetString(result.Document));
            output.Capture.WriteLine("Dry run: nothing was written.");
            return SqlHarnessExitCode.Success;
        }

        var backup = TargetsMigration.Replace(path, result.Document, original);
        output.Capture.WriteLine($"Wrote {path}. The legacy file is kept as {backup}.");
        output.Capture.WriteLine("Update MCP client configurations: mcp serve now takes --targets instead of a profile.");
        return SqlHarnessExitCode.Success;
    }
}