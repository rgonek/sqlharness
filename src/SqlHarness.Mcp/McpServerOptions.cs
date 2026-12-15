using SqlHarness.Core;

namespace SqlHarness.Mcp;

/// <summary>
/// Startup configuration for one MCP server process. Fixed mode freezes one
/// closed profile and its vars. Request-scoped mode freezes an explicit
/// profile allowlist and resolves each target-dependent call into a fresh
/// immutable scope; calls cannot mutate a selected target or credentials.
/// </summary>
public sealed class McpServerOptions
{
    /// <summary>Resolve a target from each target-dependent tool request.</summary>
    public bool RequestScope { get; init; }

    /// <summary>Profiles permitted for request-scoped mode.</summary>
    public IReadOnlyList<string> AllowedProfiles { get; init; } = [];

    /// <summary>Closed target profile selected by the operator at startup.</summary>
    public string Profile { get; init; } = string.Empty;

    /// <summary>Fixed profile variables (key=value pairs from --var).</summary>
    public IReadOnlyDictionary<string, string> Vars { get; init; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Absolute input roots that allow file inputs. Empty by default, which
    /// means no file inputs are admitted (spec section 5).
    /// </summary>
    public IReadOnlyList<string> InputRoots { get; init; } = [];

    /// <summary>
    /// Process-wide ceiling for one tool's result text in UTF-8 bytes
    /// (4096..1048576, default 262144). A single tool call may raise or lower
    /// the default per-call budget within this ceiling.
    /// </summary>
    public int MaxResultBytes { get; init; } = McpLimits.DefaultProcessResultCeilingBytes;

    /// <summary>
    /// Process-wide time budget for one database call in seconds (1..86400,
    /// default 900). A single tool call may only lower it.
    /// </summary>
    public int MaxOperationSeconds { get; init; } = McpLimits.DefaultMaxOperationSeconds;

    public int MaxQueryTimeoutSeconds { get; init; } = OperationLimits.QueryTimeoutSecondsMax;

    internal int EffectiveMaxQueryTimeoutSeconds => Math.Min(MaxQueryTimeoutSeconds, MaxOperationSeconds);
}