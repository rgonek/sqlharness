using System.Text.Json.Serialization;

namespace SqlHarness.Core;

/// <summary>A stable, safe description of a failed SQLHarness operation.</summary>
public sealed record SqlHarnessError(
    string Code,
    string Phase,
    string Message,
    string? Hint = null,
    SqlHarnessErrorLocation? Location = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MatrixExecutionCoverage? MatrixStop { get; init; }

    public static SqlHarnessError From(SqlHarnessExitCode exitCode, string? message, string? phase = null) =>
        new(
            exitCode switch
            {
                SqlHarnessExitCode.Safety => "safety_rejected",
                SqlHarnessExitCode.Authentication => "authentication_failed",
                SqlHarnessExitCode.TargetMismatch => "target_mismatch",
                SqlHarnessExitCode.SqlExecution => "sql_execution_failed",
                SqlHarnessExitCode.LocalStorage => "local_storage_failed",
                SqlHarnessExitCode.WatchMaxDuration => "watch_max_duration",
                SqlHarnessExitCode.SnapshotDifferences => "snapshot_differences",
                SqlHarnessExitCode.Busy => "busy",
                _ => "operation_failed",
            },
            phase ?? exitCode switch
            {
                SqlHarnessExitCode.Safety or SqlHarnessExitCode.TargetMismatch => "validation",
                SqlHarnessExitCode.Authentication => "authentication",
                SqlHarnessExitCode.Busy => "admission",
                SqlHarnessExitCode.SqlExecution => "sql",
                SqlHarnessExitCode.LocalStorage => "artifact",
                _ => "execution",
            },
            string.IsNullOrWhiteSpace(message) ? "The operation failed." : message);
}

public sealed record SqlHarnessErrorLocation(int? Line = null, int? Column = null, string? Path = null);

public sealed record SqlHarnessAgentEnvelope(
    int SchemaVersion,
    string Command,
    string Status,
    int ExitCode,
    object? Result,
    SqlHarnessError? Error,
    object? Truncation = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? OperationRef = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? ParentOperationRef = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Help { get; init; }
}