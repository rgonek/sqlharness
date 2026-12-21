using System.Text.Json.Serialization;

namespace SqlHarness.Core;

public sealed record CardinalityMismatch(
    string Variant,
    string PhysicalOp,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Object,
    double EstimatedRowsPerExecution,
    double ActualRowsPerExecution,
    long Executions,
    string Direction,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Factor,
    int NodeId,
    int Statement,
    int Repetition,
    string NodePath,
    int Cursor,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ParameterSet)
{
    internal double AbsoluteRowError => Math.Abs(ActualRowsPerExecution - EstimatedRowsPerExecution) * Executions;
}

internal sealed record OperatorCardinality(double Estimate, double Actual, long Executions)
{
    internal CardinalityMismatch? Mismatch(CompareOperatorReport op, string variant)
    {
        if (op.Statement is not { } statement || op.Repetition is not { } repetition
            || op.NodePath is not { } path || op.Cursor is not { } cursor
            || Math.Abs(Actual - Estimate) * Executions < 1000)
            return null;

        var smaller = Math.Min(Actual, Estimate);
        var larger = Math.Max(Actual, Estimate);
        var factor = smaller == 0 ? (double?)null : Math.Min(larger / smaller, double.MaxValue);
        if (factor is < 10)
            return null;

        return new CardinalityMismatch(variant, op.PhysicalOp, op.Object, Estimate, Actual, Executions,
            Actual > Estimate ? "underestimate" : "overestimate", factor is { } ratio ? Math.Round(ratio, 2) : null,
            op.NodeId, statement, repetition, path, cursor, op.ParameterSet);
    }
}