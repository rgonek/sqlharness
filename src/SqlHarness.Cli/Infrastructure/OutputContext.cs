using System.Globalization;

using SqlHarness.Cli.Commands;
using SqlHarness.Core;

namespace SqlHarness.Cli.Infrastructure;

public sealed class OutputContext(TextWriter writer)
{
    public OutputCaptureWriter Capture { get; } = new(writer);
    public OutputMode Mode { get; private set; } = OutputMode.Text;
    public string Command { get; private set; } = "unknown";
    private string[] Arguments { get; set; } = [];
    public string CommandPath { get; private set; } = "";
    public bool HasHelp => Arguments.TakeWhile(argument => argument != "--")
        .Any(argument => argument is "--help" or "-h");

    internal (string? UnknownFlag, string? MissingValue, string? Surplus) InspectArguments(
        IReadOnlyDictionary<string, bool> options, IReadOnlyList<string> positionals)
    {
        var position = 0;
        var afterSeparator = false;
        for (var index = CommandPath.Split(' ').Length; index < Arguments.Length; index++)
        {
            var argument = Arguments[index];
            if (!afterSeparator && argument == "--")
            {
                afterSeparator = true;
                continue;
            }

            if (!afterSeparator)
            {
                var delimiter = argument.IndexOfAny(['=', ':']);
                var name = delimiter < 0 ? argument : argument[..delimiter];
                if (options.TryGetValue(name, out var takesValue))
                {
                    if (takesValue && delimiter == argument.Length - 1)
                        return (null, name, null);
                    if (takesValue && delimiter < 0)
                    {
                        if (++index == Arguments.Length || Arguments[index] == "--" || IsFlag(Arguments[index]))
                            return (null, name, null);
                    }
                    continue;
                }

                if (IsFlag(name))
                    return (name, null, null);
            }

            position++;
            if (position > positionals.Count)
            {
                var expected = positionals.Count == 0 ? "no positional arguments" : string.Join(" ", positionals);
                return (null, null, $"Unexpected positional argument {position}. Expected {expected}.");
            }
        }
        return default;
    }

    private static bool IsFlag(string value)
    {
        var delimiter = value.IndexOfAny(['=', ':']);
        var name = delimiter < 0 ? value : value[..delimiter];
        return name.Length > 1 && name[0] == '-' &&
            name.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_') &&
            char.IsAsciiLetter(name.TrimStart('-').FirstOrDefault());
    }

    public AgentOutputOptions AgentOptions { get; private set; } = new();
    public void Configure(IEnumerable<string> args)
    {
        Mode = OutputMode.Text;
        var values = Arguments = args.ToArray();
        AgentOptions = new(
            ReadIntegerOption(values, "--max-output-bytes", 65_536),
            ReadIntegerOption(values, "--max-cell-chars", AgentOutputLimits.DefaultCellCharacters));
        Command = values.FirstOrDefault(value => !value.StartsWith("-", StringComparison.Ordinal))?.ToLowerInvariant() ?? "unknown";
        CommandPath = values.Length > 1 && (Command, values[1].ToLowerInvariant()) is (("mcp", "serve") or ("targets", "list" or "migrate"))
            ? $"{Command} {values[1].ToLowerInvariant()}"
            : Command;
        if (TryReadOption(values, "--output", out var format))
            Mode = format?.ToLowerInvariant() switch
            {
                "ndjson" => OutputMode.Ndjson,
                "toon" => OutputMode.Toon,
                _ => OutputMode.Agent,
            };
        else if (values.Contains("--json-summary", StringComparer.OrdinalIgnoreCase)) Mode = OutputMode.JsonSummary;
        else if (values.Contains("--json", StringComparer.OrdinalIgnoreCase)) Mode = OutputMode.Json;
    }

    internal static bool RequestsToon(IReadOnlyList<string> values) =>
        TryReadOption(values, "--output", out var value) && string.Equals(value, "toon", StringComparison.OrdinalIgnoreCase);

    private static bool TryReadOption(IReadOnlyList<string> values, string name, out string? result)
    {
        for (var index = 0; index < values.Count && values[index] != "--"; index++)
        {
            var argument = values[index];
            var delimiter = argument.IndexOfAny(['=', ':']);
            var option = delimiter < 0 ? argument : argument[..delimiter];
            if (!option.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;

            result = delimiter >= 0 ? argument[(delimiter + 1)..] :
                index + 1 < values.Count ? values[index + 1] : null;
            return true;
        }
        result = null;
        return false;
    }

    private static int ReadIntegerOption(IReadOnlyList<string> values, string name, int fallback) =>
        TryReadOption(values, name, out var value) && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
            ? number
            : fallback;

    public long Begin() => Capture.Mark();
    public async Task<int> CompleteAsync(SqlHarnessOutcome outcome, long mark, CancellationToken ct)
    {
        if (outcome.EmissionReceipt is null) return (int)outcome.ExitCode;
        var completed = await outcome.EmissionReceipt.CompleteAsync(Capture.GetAnsiFreeFootprint(mark), ct);
        return completed == SqlHarnessExitCode.LocalStorage ? (int)completed : (int)outcome.ExitCode;
    }
}