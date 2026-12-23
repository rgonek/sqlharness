using System.Text.Json;

namespace SqlHarness.Core;

/// <summary>
/// Shared nesting limits of the plan path: distilling, saving, reading back and rendering.
/// The operator limit is the binding one; the other limits leave room for everything a plan
/// of that depth contains, so no later stage fails on a plan an earlier stage accepted.
/// </summary>
public static class PlanDepthLimits
{
    /// <summary>Longest supported chain of nested operators.</summary>
    public const int MaximumOperators = 120;

    /// <summary>
    /// Distilled JSON. The root operator is at level 4 (plan, statements, statement, root) and each
    /// nested operator adds two (children array, operator object); warnings add one more:
    /// 2 * 120 + 3 = 243. The rest is room for a result envelope.
    /// </summary>
    public const int DistilledJson = 256;

    /// <summary>
    /// Showplan XML or EXPLAIN JSON. An operator also takes two levels here (RelOp and its operator
    /// element, or Plans and the node), and scalar expressions nest further below an operator.
    /// </summary>
    public const int SourceDocument = 512;

    /// <summary>
    /// EXPLAIN JSON read for metrics. Higher than <see cref="SourceDocument"/> because a plan that is
    /// too deep to save must still yield its measurements; bounded because the readers recurse.
    /// </summary>
    public const int MeasuredExplainJson = 1024;
}

/// <summary>The distilled form of one captured plan, or a null <paramref name="Json"/> when the plan is over a supported limit.</summary>
/// <param name="StatementCount">Statements in the captured document, so later statement ordinals stay correct when it is omitted.</param>
internal sealed record StoredPlan(string? Json, int StatementCount)
{
    internal const string OmittedReason = "exceeds the supported depth or size limits and was not saved";

    internal const string OmittedWarning =
        "Plan evidence gap: an execution plan " + OmittedReason + ". Metrics and result evidence are unaffected.";

    internal static readonly JsonSerializerOptions JsonOptions = new(ArtifactDirectoryPublisher.JsonOptions)
    {
        MaxDepth = PlanDepthLimits.DistilledJson,
    };

    /// <summary>Only an exceeded limit is a gap. An invalid plan still throws <see cref="SqlHarnessSafetyException"/>.</summary>
    internal static StoredPlan Prepare(string document)
    {
        try
        {
            var plan = IsJson(document)
                ? Postgres.PostgresPlanDistiller.Distill(document)
                : PlanDistiller.Distill(document);
            return new StoredPlan(JsonSerializer.Serialize(plan, JsonOptions), plan.Statements.Count);
        }
        catch (SqlHarnessSafetyException exception) when (exception.IsPlanLimit)
        {
            return new StoredPlan(null, ExecutionPlanParser.Parse(document).StatementCount);
        }
    }

    /// <summary>Null when a plan is invalid; the artifact writer then reports that failure in its own phase.</summary>
    internal static IReadOnlyList<StoredPlan>? TryPrepareAll(IReadOnlyList<string> documents)
    {
        try
        {
            return documents.Select(Prepare).ToArray();
        }
        catch (SqlHarnessSafetyException)
        {
            return null;
        }
    }

    internal static bool IsJson(string document)
    {
        var trimmed = document.AsSpan().TrimStart();
        return trimmed.Length > 0 && trimmed[0] is '{' or '[';
    }
}