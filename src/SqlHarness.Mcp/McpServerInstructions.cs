using System.Text;

using SqlHarness.Core.Targets;

namespace SqlHarness.Mcp;

/// <summary>
/// Short text the client shows its model at connect time. It names the exposed environments with their
/// protection class; everything else is in the capabilities tool, which reads the current files.
/// </summary>
internal static class McpServerInstructions
{
    internal const int MaximumCharacters = 1500;
    private const int MaximumTargetsPerEnvironment = 6;

    internal static string Build(McpProcessContext process)
    {
        var text = new StringBuilder(
            "SQLHarness runs bounded SQL against named targets. Call sqlharness_capabilities before the first use and pass target exactly as it lists it. " +
            "The first segment of an address is the environment: never replace it with another one unless the user asks. " +
            "Guarded environments deny writes and benchmarks unless the operator allowed them. Every result repeats its target; check it.");
        foreach (var environment in process.LoadPolicy().Exposed.GroupBy(entry => entry.Value.Environment, StringComparer.Ordinal))
        {
            var addresses = environment.Select(entry => entry.Key).ToArray();
            var rest = addresses.Length - MaximumTargetsPerEnvironment;
            var line = $"\n{environment.Key} ({TargetProtectionNames.Format(environment.First().Value.Protection)}): " +
                string.Join(", ", addresses.Take(MaximumTargetsPerEnvironment)) + (rest > 0 ? $", and {rest} more" : string.Empty);
            if (text.Length + line.Length > MaximumCharacters)
            {
                text.Append("\nMore targets: sqlharness_capabilities.");
                break;
            }
            text.Append(line);
        }
        return text.ToString();
    }
}