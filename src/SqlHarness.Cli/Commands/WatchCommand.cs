using System.ComponentModel;
using System.Globalization;

using Spectre.Console.Cli;

using SqlHarness.Cli.Infrastructure;
using SqlHarness.Core;

namespace SqlHarness.Cli.Commands;

public sealed class WatchCommand(ISqlHarnessModule module, OutputContext output, Renderer renderer, CliInput input, SqlHarnessConfig config)
    : SqlHarnessCommand<WatchCommand.Settings>(module, output, renderer, config)
{
    private const int DefaultTimeoutSeconds = 30;
    private const int DefaultMaxRows = 50;
    private const int DefaultHistoryLimit = 100;
    private static readonly TimeSpan DefaultInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DefaultMaxDuration = TimeSpan.FromMinutes(15);
    private const int DefaultUntilUnchanged = 3;

    public sealed class Settings : TargetSettings
    {
        [CommandOption("--file <PATH>")] public string? File { get; set; }
        [Description("Bind name[[:type]]=value. Types: nvarchar, nvarchar(max), varchar, varchar(max), char, nchar, int, bigint, smallint, tinyint, bit, decimal, decimal(p,s), numeric, numeric(p,s), float, real, date, time, datetime, datetime2, datetimeoffset, uniqueidentifier, varbinary, varbinary(max), varbinary(n), binary(n). SQL Server only: money, smallmoney, smalldatetime, hierarchyid, geography, geometry. Null: name:null or name:type:null.")]
        [CommandOption("--param <VALUE>")]
        public string[] Parameters { get; set; } = [];
        [Description("SQL execution timeout in seconds (1..300); defaults to execution.defaultTimeoutSeconds from config.json.")][CommandOption("--timeout <SECONDS>")] public int? Timeout { get; set; }
        [CommandOption("--max-rows <COUNT>")][DefaultValue(DefaultMaxRows)] public int MaxRows { get; set; } = DefaultMaxRows;
        [CommandOption("--interval <DURATION>")] public string? Interval { get; set; }
        [CommandOption("--max-duration <DURATION>")] public string? MaxDuration { get; set; }
        [CommandOption("--until <PREDICATE>")] public string? Until { get; set; }
        [CommandOption("--until-unchanged <COUNT>")] public int? UntilUnchanged { get; set; }
        [CommandOption("--history-limit <COUNT>")][DefaultValue(DefaultHistoryLimit)] public int HistoryLimit { get; set; } = DefaultHistoryLimit;
    }

    protected override async Task<int> ExecuteAsync(CommandContext context, Settings settings, CancellationToken ct)
    {
        if (!settings.TryTarget(out var target, out var error)) return Invalid(error);

        var hasUntil = !string.IsNullOrWhiteSpace(settings.Until);
        var hasUntilUnchanged = settings.UntilUnchanged is not null;
        if (hasUntil && hasUntilUnchanged)
            return Invalid("Specify exactly one of --until or --until-unchanged.");

        if (settings.HistoryLimit is < 1 or > 10000)
            return Invalid("--history-limit must be between 1 and 10000.");
        var timeout = settings.Timeout ?? DefaultExecutionTimeoutSeconds;
        if (timeout is < 1 or > 300) return Invalid("--timeout must be 1..300.");

        string? until = null;
        int? untilUnchanged = null;
        if (hasUntil)
            until = settings.Until!.Trim();
        else if (hasUntilUnchanged)
        {
            if (settings.UntilUnchanged is < 1)
                return Invalid("--until-unchanged must be a positive integer.");
            untilUnchanged = settings.UntilUnchanged;
        }
        else
            untilUnchanged = DefaultUntilUnchanged;

        TimeSpan interval;
        if (string.IsNullOrWhiteSpace(settings.Interval))
            interval = DefaultInterval;
        else if (!TryParseDuration(settings.Interval, out interval, out var intervalError))
            return Invalid(intervalError);

        TimeSpan maxDuration;
        if (string.IsNullOrWhiteSpace(settings.MaxDuration))
            maxDuration = DefaultMaxDuration;
        else if (!TryParseDuration(settings.MaxDuration, out maxDuration, out var maxDurationError))
            return Invalid(maxDurationError);

        var hasFile = !string.IsNullOrWhiteSpace(settings.File);
        // Prefer explicit --file when present. Agent shells often redirect an empty stdin,
        // which must not block --file (xor of hasFile and StdinRedirected was too strict).
        if (!hasFile && !input.StdinRedirected)
            return Invalid("Provide exactly one SQL source: --file or redirected stdin.");

        try
        {
            var sql = hasFile ? await SqlInputReader.ReadFileAsync(settings.File!, ct) : await SqlInputReader.ReadStdinAsync(input.Stdin, ct);
            var operation = new SqlHarnessWatchOperation(
                target,
                sql,
                settings.Parameters,
                timeout,
                settings.MaxRows,
                interval,
                maxDuration,
                until,
                untilUnchanged,
                settings.HistoryLimit)
            {
                UsesDefaultTimeout = settings.Timeout is null,
            };
            // Separate NDJSON output path: the existing final JSON below is untouched.
            if (string.Equals(settings.Output, "ndjson", StringComparison.OrdinalIgnoreCase))
            {
                if (settings.Json)
                    return Invalid("Choose only one of --output, --json, or --json-summary.");
                return await DispatchNdjson(operation, ct);
            }
            return await Dispatch(
                operation,
                ResolveOutputMode(settings.Json, output: settings.Output),
                ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (SqlInputTooLargeException) { return InvalidInputTooLarge(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Invalid("Unable to read SQL input file.");
        }
    }

    /// <summary>
    /// Positive integral duration with optional s/m/h suffix (bare number = seconds).
    /// Rejects values whose TimeSpan exceeds 24 hours.
    /// </summary>
    internal static bool TryParseDuration(string text, out TimeSpan duration, out string error)
    {
        duration = default;
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(text))
        {
            error = "Duration must be a positive integral value with optional s, m, or h suffix.";
            return false;
        }

        var trimmed = text.Trim();
        char? unit = null;
        var numberPart = trimmed;
        if (trimmed.Length > 0 && char.IsAsciiLetter(trimmed[^1]))
        {
            unit = char.ToLowerInvariant(trimmed[^1]);
            if (unit is not ('s' or 'm' or 'h'))
            {
                error = "Duration must be a positive integral value with optional s, m, or h suffix.";
                return false;
            }

            numberPart = trimmed[..^1];
        }

        if (numberPart.Length == 0
            || !long.TryParse(numberPart, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            || value <= 0)
        {
            error = "Duration must be a positive integral value with optional s, m, or h suffix.";
            return false;
        }

        // Pure conversion and the 24-hour cap live in Core; this adapter keeps
        // its own format validation and messages. The checks above guarantee a
        // positive value with a supported unit, so failure here is only an
        // overflowed or over-cap duration.
        if (!OperationLimits.TryCreateWatchDuration(value, unit, out duration))
        {
            error = "Duration must not exceed 24 hours.";
            return false;
        }

        return true;
    }
}