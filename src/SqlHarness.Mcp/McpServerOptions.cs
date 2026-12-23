using SqlHarness.Core;

namespace SqlHarness.Mcp;

/// <summary>
/// Startup configuration for one MCP server process. The target allowlist and every process limit are
/// frozen here; target definitions and operator policy are read again for each call.
/// </summary>
public sealed class McpServerOptions
{
    /// <summary>Target addresses or globs this process may serve (<c>--targets</c>), for example <c>uat/**</c>.</summary>
    public IReadOnlyList<string> Targets { get; init; } = [];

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