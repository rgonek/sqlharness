using System.Text.Json;
using System.Text.Json.Serialization;

using SqlHarness.Core.Mutations;

namespace SqlHarness.Core.Targets;

/// <summary>Database platform behind a target. Fabric speaks the SQL Server engine with a smaller operation set.</summary>
public enum TargetPlatform
{
    SqlServer,
    Fabric,
    Postgres,
}

public static class TargetPlatformNames
{
    public const string SqlServer = "sqlserver";
    public const string Fabric = "fabric";
    public const string Postgres = "postgres";

    public static bool TryParse(string? value, out TargetPlatform platform)
    {
        (var known, platform) = value switch
        {
            SqlServer => (true, TargetPlatform.SqlServer),
            Fabric => (true, TargetPlatform.Fabric),
            Postgres => (true, TargetPlatform.Postgres),
            _ => (false, default),
        };
        return known;
    }

    public static string Format(TargetPlatform platform) => platform switch
    {
        TargetPlatform.SqlServer => SqlServer,
        TargetPlatform.Fabric => Fabric,
        _ => Postgres,
    };

    public static SqlEngine Engine(TargetPlatform platform) =>
        platform == TargetPlatform.Postgres ? SqlEngine.Postgres : SqlEngine.SqlServer;
}

/// <summary>Protection class of an environment. Guarded denies writes and benchmarks until the operator loosens it.</summary>
public enum TargetProtection
{
    Open,
    Guarded,
}

public static class TargetProtectionNames
{
    public const string Open = "open";
    public const string Guarded = "guarded";

    public static bool TryParse(string? value, out TargetProtection protection)
    {
        protection = value == Guarded ? TargetProtection.Guarded : TargetProtection.Open;
        return value is Open or Guarded;
    }

    public static string Format(TargetProtection protection) =>
        protection == TargetProtection.Guarded ? Guarded : Open;
}

public static class TargetOperations
{
    public const string Query = "query";
    public const string Snapshot = "snapshot";
    public const string Watch = "watch";
    public const string Measure = "measure";
    public const string Compare = "compare";
    public const string Mutation = "mutation";

    /// <summary>Canonical order used by every surface that lists operations.</summary>
    public static readonly IReadOnlyList<string> All = [Query, Snapshot, Watch, Measure, Compare, Mutation];

    public static IReadOnlyList<string> SupportedBy(TargetPlatform platform) =>
        platform == TargetPlatform.Fabric ? [Query, Snapshot, Watch, Mutation] : All;

    /// <summary>Guarded environments start without benchmarks. Mode never, their default, removes mutation as well.</summary>
    internal static IReadOnlyList<string> DefaultFor(TargetProtection protection) =>
        protection == TargetProtection.Guarded ? [Query, Snapshot, Watch, Mutation] : All;
}

/// <summary>
/// Operator policy as written in targets.json, on an environment or on a target. A target value wins
/// over its environment. <see cref="AllowedOperations"/> replaces the inherited set and
/// <see cref="DeniedOperations"/> then removes from it.
/// </summary>
public sealed record TargetPolicy(
    [property: JsonConverter(typeof(ProfileMutationsConverter))]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ProfileMutations? Mutations = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? MaxQueryTimeoutSeconds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? MaxOperationSeconds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? MaxConcurrency = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? AllowedOperations = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? DeniedOperations = null);

/// <summary>
/// Limits and operations in force for one target after merging protection defaults, environment and
/// target policy. A null limit means only the process limits apply.
/// </summary>
public sealed record EffectiveTargetPolicy(
    IReadOnlyList<string> Can,
    int? MaxQueryTimeoutSeconds = null,
    int? MaxOperationSeconds = null,
    int? MaxConcurrency = null)
{
    internal const int GuardedMaxQueryTimeoutSeconds = 30;
    internal const int GuardedMaxOperationSeconds = 120;
    internal const int MaximumConcurrency = 64;

    internal static EffectiveTargetPolicy Merge(
        TargetPlatform platform, TargetProtection protection, TargetPolicy? environment, TargetPolicy? target)
    {
        IEnumerable<string> allowed = TargetOperations.DefaultFor(protection);
        foreach (var policy in new[] { environment, target })
        {
            if (policy?.AllowedOperations is { } replacement)
                allowed = replacement;
            if (policy?.DeniedOperations is { } denied)
                allowed = allowed.Except(denied, StringComparer.Ordinal);
        }

        var set = allowed.ToHashSet(StringComparer.Ordinal);
        set.IntersectWith(TargetOperations.SupportedBy(platform));
        if (string.Equals(MergeMutations(protection, environment?.Mutations, target?.Mutations)?.Mode, "never", StringComparison.OrdinalIgnoreCase))
            set.Remove(TargetOperations.Mutation);
        var guarded = protection == TargetProtection.Guarded;
        return new EffectiveTargetPolicy(
            TargetOperations.All.Where(set.Contains).ToArray(),
            target?.MaxQueryTimeoutSeconds ?? environment?.MaxQueryTimeoutSeconds ?? (guarded ? GuardedMaxQueryTimeoutSeconds : null),
            target?.MaxOperationSeconds ?? environment?.MaxOperationSeconds ?? (guarded ? GuardedMaxOperationSeconds : null),
            target?.MaxConcurrency ?? environment?.MaxConcurrency);
    }

    internal static ProfileMutations? MergeMutations(
        TargetProtection protection, ProfileMutations? environment, ProfileMutations? target)
    {
        // A guarded target never inherits the global default mode: only targets.json can loosen it.
        var mode = target?.Mode ?? environment?.Mode ?? (protection == TargetProtection.Guarded ? "never" : null);
        var writer = target?.Writer ?? environment?.Writer;
        var acknowledged = target?.AcknowledgeProductionYolo == true || environment?.AcknowledgeProductionYolo == true;
        return mode is null && writer is null && !acknowledged ? null : new ProfileMutations(mode, writer, acknowledged);
    }
}

/// <summary>Reads <c>mutations</c> as a mode string or as the full object.</summary>
internal sealed class ProfileMutationsConverter : JsonConverter<ProfileMutations>
{
    public override ProfileMutations? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.String
            ? new ProfileMutations(reader.GetString())
            : JsonSerializer.Deserialize<ProfileMutations>(ref reader, options);

    public override void Write(Utf8JsonWriter writer, ProfileMutations value, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(writer, value, options);
}

internal sealed record AdmittedTarget(ResolvedTarget Target, SqlTargetRequest Request, int TimeoutSeconds);

/// <summary>
/// Single enforcement point for per-target operator policy, shared by CLI, MCP and the dashboard. It
/// resolves and checks against one loaded document, so a reload cannot pair one version's target with
/// another version's policy.
/// </summary>
internal static class TargetPolicyGate
{
    internal const string Denied = "target_policy_denied";

    /// <param name="defaultTimeout">
    /// The caller did not choose the timeout, so it is lowered to the target limit instead of rejected.
    /// </param>
    internal static AdmittedTarget Admit(
        SqlTargetRequest request, IReadOnlyDictionary<string, TargetProfile> profiles, string operation, int timeoutSeconds, bool defaultTimeout)
    {
        request = TargetResolver.Bind(request, profiles);
        var target = TargetResolver.Resolve(request, profiles);
        if (OperationScope.Current is { } scope)
            scope.Target = target;
        if (!TargetOperations.SupportedBy(target.Platform).Contains(operation, StringComparer.Ordinal))
            FabricEndpoint.RejectBenchmarkCommand(target, operation);

        if (target.Policy is not { } policy)
            return new AdmittedTarget(target, request, timeoutSeconds);
        Require(target, operation);
        if (policy.MaxQueryTimeoutSeconds is not { } maximum || timeoutSeconds <= maximum)
            return new AdmittedTarget(target, request, timeoutSeconds);
        return defaultTimeout
            ? new AdmittedTarget(target, request, maximum)
            : throw new DescribedSafetyException(
                Denied,
                $"SQL timeout {timeoutSeconds} exceeds the {maximum} second limit of target '{target.Address}'.",
                $"Use a timeout of at most {maximum} seconds.");
    }

    /// <summary>
    /// Admits a benchmark that writes and rolls back. It takes locks and fires triggers like any write, so
    /// it needs <c>mutation</c> next to the benchmark operation.
    /// </summary>
    internal static void AdmitRollbackBenchmark(
        SqlTargetRequest request, IReadOnlyDictionary<string, TargetProfile> profiles, bool compare, int timeoutSeconds) =>
        Require(Admit(request, profiles, compare ? TargetOperations.Compare : TargetOperations.Measure, timeoutSeconds, defaultTimeout: false).Target,
            TargetOperations.Mutation);

    internal static void Require(ResolvedTarget target, string operation)
    {
        if (target.Policy is { } policy && !policy.Can.Contains(operation, StringComparer.Ordinal))
            throw new DescribedSafetyException(
                Denied,
                $"Operation '{operation}' is not allowed on target '{target.Address}' ({TargetProtectionNames.Format(target.Protection)}). Allowed: {string.Join(", ", policy.Can)}.",
                "Only the operator can change this policy in targets.json. Do not switch to another target.");
    }
}