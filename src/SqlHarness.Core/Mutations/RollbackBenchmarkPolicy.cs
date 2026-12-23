using SqlHarness.Core.Auth;
using SqlHarness.Core.Targets;

namespace SqlHarness.Core.Mutations;

public static class RollbackBenchmarkPolicy
{
    internal const int LockTimeoutMilliseconds = 2000;
    internal const string ElapsedNotice = "Each warmup and repetition was rolled back. SQL elapsed can include lock waits; rollback time is excluded.";
    internal const string Approved = "rollback_benchmark_approved";
    public const string Restrictions = "Rollback DML requires one fixed scalar parameter case without setup or result comparison.";
    public const string Guidance =
        "SQL Server 2016+ rollbackDml (CLI --rollback-dml) requires exact database confirmation and dashboard approval, even under automatic DML policy. " +
        "INSERT/UPDATE/DELETE only, no rowsets, caller transaction control or persistent DDL. " + Restrictions + " " +
        "Each warmup and repetition is rolled back. Triggers that use INSERT EXEC fail under the transaction guard. Locks can escalate and block other sessions through rollback. " +
        "Lock acquisition timeout is 2s and deadlock priority is low. Elapsed includes lock waits. " +
        "Large writes or rollback can grow the log and tempdb. External trigger effects and consumed identity/sequence values are not undone. " +
        "The statements artifact shows observed plan logical/physical reads, CPU and elapsed. Plan reads can be incomplete.";

    /// <summary>A rejection that points at the full rules instead of repeating them.</summary>
    internal static SqlHarnessSafetyException Rejected(string message) => new DescribedSafetyException(
        "safety_rejected", message, "Rules: engineGuidance.rollback in the capabilities of this target.");

    internal static void RequireTarget(SqlTargetRequest request, ResolvedTarget target, string? expectDatabase)
    {
        if (target.Engine != SqlEngine.SqlServer)
            throw Rejected("Rollback DML is supported only on SQL Server.");
        if (string.IsNullOrWhiteSpace(request.Profile))
            throw Rejected("Rollback DML requires a named target profile with a mutation writer.");
        if (!string.Equals(target.Database, expectDatabase, StringComparison.Ordinal))
            throw Rejected("Rollback DML requires expectDatabase to match the resolved database exactly.");
    }

    internal static MutationRequest Prepare(
        SqlTargetRequest request, ResolvedTarget target, string sql, string? candidate,
        IReadOnlyList<SqlHarnessParameterInput> parameters, int timeout, int repeat, string sessionKey, string? runId = null)
    {
        if (parameters.Any(parameter => ParameterKindParser.Parse(parameter) != ParameterKind.Scalar))
            throw Rejected(Restrictions);
        if (!OperationLimits.IsQueryTimeoutSeconds(timeout, OperationLimits.CliQueryTimeoutSecondsMax) ||
            repeat is < 1 or > 100 || string.IsNullOrWhiteSpace(sessionKey))
            throw Rejected("Invalid rollback benchmark timeout, repetitions or session.");

        var classifier = new SqlSafetyClassifier();
        var primary = classifier.Classify(sql, SqlUsage.RollbackBenchmark, target.Database, false);
        CompareOperationPreparer.EnsureSafe(primary, candidate is null ? "query" : "baseline");
        var hasWrite = primary.HasMutation;
        if (candidate is not null)
        {
            var alternative = classifier.Classify(candidate, SqlUsage.RollbackBenchmark, target.Database, false);
            CompareOperationPreparer.EnsureSafe(alternative, "candidate");
            hasWrite |= alternative.HasMutation;
        }
        if (!hasWrite)
            throw Rejected("Rollback DML requires a persistent INSERT, UPDATE or DELETE in the measured SQL.");

        var bound = SqlParameterParser.Bind(parameters);
        SqlParameterReferenceValidator.Validate(bound, sql, candidate);
        MissingParameterCheck.RequireSupplied(target.Engine, bound, candidate is null ? [sql] : [sql, candidate]);
        return new MutationRequest(request.Profile!, request.Vars, SqlEngineNames.Format(target.Engine),
            target.Server, target.Database, sql, parameters, timeout, 1, SqlRiskTiers.Label(SqlRiskTier.Opaque),
            [], sessionKey, new RollbackBenchmarkReview(repeat, candidate, runId ?? Guid.NewGuid().ToString("N")));
    }

    internal static AuthSpec RequireWriter(ResolvedTarget target, TargetProfile profile)
    {
        if (profile.Mutations?.Writer is not { } writer)
            throw Rejected("The mutation writer is not configured.");

        return writer.SameAsReader
            ? target.Auth
            : target.Auth with { SqlUser = writer.SqlUser, PasswordEnvVar = writer.PasswordEnvVar };
    }

    internal static async Task<ResolvedTarget> ApproveAsync(
        SqlHarnessRollbackDmlOptions options, ResolvedTarget target, TargetProfile profile,
        MutationRequest request, CancellationToken ct)
    {
        var writer = RequireWriter(target, profile);
        if (options.ApprovalBroker is not { } broker)
            throw Rejected("Dashboard approval is unavailable for the rollback benchmark.");
        var result = await broker.SubmitAsync(request, progress: null, ct);
        if (!string.Equals(result.Status, Approved, StringComparison.Ordinal))
            throw Rejected($"Rollback benchmark approval failed: {result.Message ?? result.Status}.");
        ct.ThrowIfCancellationRequested();
        return target with { Auth = writer };
    }
}