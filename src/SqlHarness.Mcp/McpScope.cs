using SqlHarness.Core;
using SqlHarness.Core.Targets;

namespace SqlHarness.Mcp;

/// <summary>
/// Startup failure before the MCP handshake. Messages identify the failed
/// setting or input root; known credentials are redacted by the host.
/// </summary>
public sealed class McpStartupException(string message, Exception? innerException = null)
    : Exception(message, innerException);

/// <summary>A call named a target that cannot be served now. The error is safe to return to the caller.</summary>
public sealed class McpTargetException(SqlHarnessError error, SqlHarnessTargetEcho? target = null) : Exception(error.Message)
{
    public SqlHarnessError Error { get; } = error;

    /// <summary>Set when the target resolved and was refused afterwards.</summary>
    public SqlHarnessTargetEcho? Target { get; } = target;
}

/// <summary>
/// Immutable view of one call: the resolved target, the definitions and settings it was resolved from,
/// and the frozen process limits. Everything the call does uses this one version of the operator files.
/// </summary>
public sealed class McpScope
{
    internal McpScope(
        SqlTargetRequest targetRequest,
        ResolvedTarget resolvedTarget,
        IReadOnlyDictionary<string, TargetProfile> profiles,
        SqlHarnessConfig config,
        IReadOnlyList<string> inputRoots,
        int maxOperationSeconds,
        int maxQueryTimeoutSeconds)
    {
        TargetRequest = targetRequest;
        ResolvedTarget = resolvedTarget;
        Owner = ArtifactOwner.From(resolvedTarget);
        Echo = SqlHarnessTargetEcho.From(resolvedTarget)!;
        Profiles = profiles;
        Config = config;
        InputRoots = inputRoots;
        MaxOperationSeconds = maxOperationSeconds;
        MaxQueryTimeoutSeconds = maxQueryTimeoutSeconds;
    }

    /// <summary>Template and variables of the address the caller named.</summary>
    public SqlTargetRequest TargetRequest { get; }

    public ResolvedTarget ResolvedTarget { get; }

    /// <summary>Artifact owner stamped by live publishes and enforced on MCP artifact reads.</summary>
    public ArtifactOwner Owner { get; }

    /// <summary>Target facts returned with every result of this call.</summary>
    public SqlHarnessTargetEcho Echo { get; }

    /// <summary>Definitions this call was resolved from; Core resolves against the same version.</summary>
    public IReadOnlyDictionary<string, TargetProfile> Profiles { get; }

    /// <summary>Operator settings read for this call.</summary>
    public SqlHarnessConfig Config { get; }

    /// <summary>Normalized absolute input roots (empty means no file inputs).</summary>
    public IReadOnlyList<string> InputRoots { get; }

    /// <summary>
    /// Frozen process-wide time budget for one database call in seconds.
    /// Tool calls may only lower it; the linked deadline always reaches Core.
    /// </summary>
    public int MaxOperationSeconds { get; }

    public int MaxQueryTimeoutSeconds { get; }

    internal static IReadOnlyList<string> ValidateOptions(McpServerOptions options)
    {
        var roots = ValidateInputRoots(options.InputRoots);
        if (options.MaxResultBytes < McpLimits.MinCallToolResultBudgetBytes ||
            options.MaxResultBytes > McpLimits.MaxCallToolResultBudgetBytes)
            throw new McpStartupException("The MCP result budget is invalid.");
        if (options.MaxOperationSeconds < McpLimits.MinOperationSeconds ||
            options.MaxOperationSeconds > McpLimits.MaxOperationSeconds)
            throw new McpStartupException("The MCP operation budget is invalid.");
        if (!OperationLimits.IsQueryTimeoutSeconds(options.MaxQueryTimeoutSeconds, OperationLimits.ConfigurableQueryTimeoutSecondsMax))
            throw new McpStartupException($"--max-query-timeout-seconds must be between 1 and {OperationLimits.ConfigurableQueryTimeoutSecondsMax} seconds.");
        return Array.AsReadOnly(roots.ToArray());
    }

    private static IReadOnlyList<string> ValidateInputRoots(IReadOnlyList<string>? roots)
    {
        if (roots is null || roots.Count == 0)
            return [];
        var normalized = new List<string>(roots.Count);
        foreach (var root in roots)
        {
            var safeRoot = root is null ? string.Empty : McpInputReader.EchoPath(root);
            if (string.IsNullOrWhiteSpace(root) ||
                !Path.IsPathFullyQualified(root) ||
                !Directory.Exists(root))
            {
                var reason = string.IsNullOrWhiteSpace(root)
                    ? "it is empty"
                    : !Path.IsPathFullyQualified(root)
                        ? "it must be an absolute path"
                        : "the directory does not exist";
                throw new McpStartupException($"The MCP input root '{safeRoot}' is invalid because {reason}.");
            }

            var normalizedRoot = McpInputRoots.NormalizeRoot(root);
            if (McpInputRoots.IsFilesystemRoot(normalizedRoot))
                throw new McpStartupException($"The MCP input root '{safeRoot}' is invalid because it cannot be a filesystem root.");
            normalized.Add(normalizedRoot);
        }

        return normalized;
    }
}