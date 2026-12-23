using System.Text.Json.Serialization;

using SqlHarness.Core;

namespace SqlHarness.Mcp;

/// <summary>
/// MCP agent envelope v3. Required fields are <c>schemaVersion</c>,
/// <c>status</c>, and <c>result</c>. <c>error</c> and <c>truncation</c> are
/// omitted when empty. <c>operationRef</c> is present only for journaled,
/// annotation-enabled eligible calls. <c>target</c> survives every budget. Optional help and nextCall fit within the result budget.
/// </summary>
public sealed record McpAgentEnvelope(
    int SchemaVersion,
    string Status,
    object? Result,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] object? Error = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] McpTruncationInfo? Truncation = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? OperationRef = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Help = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] McpNextCall? NextCall = null)
{
    /// <summary>MCP envelope schema version. Independent of the CLI envelope.</summary>
    public const int Version = 3;

    /// <summary>Present on every result, success or failure, once the call resolved its target.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SqlHarnessTargetEcho? Target { get; init; }
}

public sealed record McpNextCall(string Tool, IReadOnlyDictionary<string, object?> Arguments);

/// <summary>
/// Model-facing MCP error object. Unsealed so later tasks can add fields such
/// as <c>matrixStop</c> without replacing the envelope.
/// </summary>
public record McpAgentError(
    string Code,
    string Phase,
    string Message,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Hint = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SqlHarnessErrorLocation? Location = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MatrixExecutionCoverage? MatrixStop { get; init; }

    public const string InternalCode = "internal_error";
    public const string InternalPhase = "internal";
    public const string InternalMessage = "The tool failed without a safe error.";

    public static McpAgentError Internal(string? message = null) =>
        new(InternalCode, InternalPhase, string.IsNullOrWhiteSpace(message) ? InternalMessage : message);

    public static SqlHarnessError InternalOutcomeError(string? message = null) =>
        new(InternalCode, InternalPhase, string.IsNullOrWhiteSpace(message) ? InternalMessage : message);
}