using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

using SqlHarness.Core;
using SqlHarness.Core.Mutations;
using SqlHarness.Core.Targets;

using SqlHarness.Mcp.Tools;

namespace SqlHarness.Mcp;

/// <summary>Safe mapping failure. Diagnostic text can identify argument names without including argument values or SQL.</summary>
public sealed class McpMappingException(string message) : Exception(message)
{
    internal static bool IsSafeArgumentName(string key) =>
        key.Length is > 0 and <= 64 && key.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    internal static McpMappingException UnknownArgument(string key, IEnumerable<string> supported)
    {
        var label = IsSafeArgumentName(key)
            ? $" '{key}'"
            : "";
        return new McpMappingException($"Unknown argument{label}. Supported arguments: {string.Join(", ", supported)}.");
    }
}

/// <summary>Enforced process ceilings reported by capabilities.</summary>
public sealed record McpProcessLimits(int MaxResultBytes, int MaxOperationSeconds, int MaxQueryTimeoutSeconds);
public sealed record McpParameterFileIngressLimits(int MaxFileBytes, int MaxTotalBytes);
public sealed record McpArtifactPageLimits(
    int MinPageSize,
    int MaxPageSize,
    int MatrixCellsDefault,
    int OperatorsDefault,
    int StatementsDefault,
    int StatementSummariesDefault,
    int PlanDefault);

/// <summary>
/// Runtime document of the capabilities tool. <see cref="ConfigurationRef"/> is random per process and
/// is not authorization. Targets and input roots are paged independently: the count is the total,
/// complete is true only when this one response carries the whole list, and the cursor names the next
/// page. <see cref="InputRootsOmitted"/> counts roots of this page that cannot fit any page.
/// Guidance is present only when the call named a target or a platform.
/// </summary>
public sealed record McpCapabilitiesDocument(
    string ConfigurationRef,
    IReadOnlyList<string> TargetPatterns,
    McpProcessLimits ProcessLimits,
    SqlHarnessCompareContextCapability CompareContext,
    SqlHarnessMutationCapability Mutations,
    int ConnectionTimeoutSeconds,
    int DefaultExecutionTimeoutSeconds,
    McpArtifactPageLimits ArtifactPages,
    McpParameterFileIngressLimits ParameterFileIngress,
    int MaterializedParameterBytes)
{
    public IReadOnlyList<SqlHarnessTargetCapability> Targets { get; init; } = [];
    public int TargetCount { get; init; }
    public bool TargetsComplete { get; init; } = true;
    public int? TargetsNextCursor { get; init; }
    public IReadOnlyList<string> InputRoots { get; init; } = [];
    public int InputRootCount { get; init; }
    public bool InputRootsComplete { get; init; } = true;
    public int? InputRootsNextCursor { get; init; }
    public int InputRootsOmitted { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SqlHarnessEngineGuidance? EngineGuidance { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? ParameterTypes { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? OperationAnnotations { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, string>? Diagnostics { get; init; }
}

/// <summary>
/// Plan text policy for the offline plan tool. The caller supplies the plan
/// document, so with <c>includeText</c> true bounded statement text and
/// predicates are returned unchanged; with false both are omitted. Names,
/// metrics and objects are never changed.
/// Length bounds stay with <see cref="AgentOutputProjection"/>. Non-plan
/// reports, including manifest-read artifact sections, pass through unchanged.
/// </summary>
public static partial class McpPlanTextPolicy
{
    public static object? Apply(object? report, bool includeText) =>
        report is DistilledPlan plan ? ApplyPlan(plan, includeText) : report;

    internal static DistilledPlan ApplyPlan(DistilledPlan plan, bool includeText)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return plan with
        {
            Statements = plan.Statements
                .Select(statement => statement with
                {
                    StatementText = Text(statement.StatementText, includeText),
                    Root = ApplyNode(statement.Root, includeText),
                })
                .ToArray(),
        };
    }

    private static PlanNode ApplyNode(PlanNode node, bool includeText) =>
        node with
        {
            Predicate = Text(node.Predicate, includeText),
            Children = node.Children.Select(child => ApplyNode(child, includeText)).ToArray(),
        };

    private static string? Text(string? value, bool includeText)
    {
        if (!includeText || value is null)
            return null;

        return value;
    }
}

/// <summary>
/// Maps MCP tool arguments onto existing Core operations. The mapper never
/// composes shell commands or SQL text: SQL travels verbatim from the caller
/// into Core operations, parameters and matrix values travel as the typed
/// Core parameter model (never joined into or split from text), and
/// every safety check stays inside Core (the dialect classifiers,
/// the parameter binder, and module bounds). There is no second SQL
/// validator here; argument faults below are contract checks with constant
/// messages, and Core re-validates every bound at execution.
/// </summary>
public static partial class McpOperationMapper
{
    private static readonly HashSet<string> CompareResultModes = new(AgentProjectionNames.ComparisonModes, StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> SnapshotActions = new(StringComparer.OrdinalIgnoreCase)
        { "capture", "diff" };
    private static readonly HashSet<string> ArtifactSections = new(StringComparer.OrdinalIgnoreCase)
        { "summary", "metrics", "operators", "statements", "statement-summary", "matrix-cells", "plan" };

    private static readonly TimeSpan DefaultWatchInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DefaultWatchMaxDuration = TimeSpan.FromMinutes(15);
    private const int DefaultWatchUntilUnchanged = 3;
    private const int DefaultQueryMaxRows = 50;
    private const int DefaultRepeat = 5;

    /// <summary>
    /// Describes the process and its exposed targets. A target narrows the list to that one address and
    /// adds its platform guidance; a platform narrows it to the targets of that platform.
    /// </summary>
    public static McpCapabilitiesDocument BuildCapabilities(
        McpProcessContext context, bool includeDiagnostics = false, int inputRootCursor = 0,
        string? target = null, string? platform = null, int targetCursor = 0)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (target is not null && platform is not null)
            throw new McpMappingException("Use target or platform, not both.");
        ThrowIfInvalidCursor(context.InputRoots.Count, inputRootCursor, "input root");

        TargetPlatform? guidance = null;
        SqlHarnessConfig config;
        SqlHarnessTargetCapability[] targets;
        if (target is not null)
        {
            var scope = context.ResolveScope(target);
            config = scope.Config;
            guidance = scope.ResolvedTarget.Platform;
            targets = [Describe(scope.TargetRequest.Profile!, scope.Profiles[scope.TargetRequest.Profile!], scope.ResolvedTarget.Address)];
        }
        else
        {
            if (platform is not null)
                guidance = TargetPlatformNames.TryParse(platform, out var parsed)
                    ? parsed
                    : throw new McpMappingException("Unknown platform. Supported platforms: sqlserver, fabric, postgres.");
            var policy = context.LoadPolicy();
            config = policy.Config;
            targets = policy.Exposed
                .Where(entry => guidance is null || entry.Value.Platform == guidance)
                .Select(entry => Describe(entry.Key, entry.Value, null))
                .ToArray();
        }
        ThrowIfInvalidCursor(targets.Length, targetCursor, "target");

        var document = new McpCapabilitiesDocument(
            context.ConfigurationRef,
            context.TargetPatterns,
            new McpProcessLimits(context.MaxResultBytes, context.MaxOperationSeconds, context.MaxQueryTimeoutSeconds),
            SqlHarnessCapabilitiesProvider.CompareContextPolicy(context.CompareConfig),
            SqlHarnessCapabilitiesProvider.MutationCapability(config.Mutations, context.IsDashboardReachable()),
            config.Connection.TimeoutSeconds,
            config.Execution.DefaultTimeoutSeconds,
            ArtifactPageLimits(),
            ParameterFileIngressLimits(),
            SqlHarnessCapabilitiesProvider.ParameterFileLimits.MaxMaterializedBytes)
        {
            EngineGuidance = guidance is { } scoped ? SqlHarnessCapabilitiesProvider.GuidanceFor(scoped) : null,
            ParameterTypes = guidance is { } typed ? SqlHarnessCapabilitiesProvider.ParameterTypesFor(typed) : null,
            OperationAnnotations = context.OperationAnnotations ? true : null,
            Diagnostics = includeDiagnostics ? LocalDiagnostics(context.InputRoots) : null,
        };
        // The tool has no budget argument, so a page must fit the default call budget as well.
        var maximumBytes = Math.Min(context.MaxResultBytes, McpLimits.DefaultCallToolResultBudgetBytes);
        document = WithTargetPage(document, targets, targetCursor,
            context.InputRoots.Count == 0 ? maximumBytes : maximumBytes - maximumBytes / 4);
        return WithInputRootPage(document, context.InputRoots, inputRootCursor, maximumBytes);

        SqlHarnessTargetCapability Describe(string template, TargetProfile profile, string? address) =>
            SqlHarnessCapabilitiesProvider.DescribeTarget(
                template, profile, config, address, context.MaxQueryTimeoutSeconds, context.MaxOperationSeconds);
    }

    private static McpArtifactPageLimits ArtifactPageLimits() => new(
        1, ArtifactReader.MaxPageSourceItems,
        ArtifactReader.DefaultMatrixCellsPageSourceItems,
        ArtifactReader.DefaultOperatorsPageSourceItems,
        ArtifactReader.DefaultStatementsPageSourceItems,
        ArtifactReader.DefaultStatementsPageSourceItems,
        ArtifactReader.MaxPlanPageSourceNodes);

    private static McpParameterFileIngressLimits ParameterFileIngressLimits() => new(
        SqlHarnessCapabilitiesProvider.ParameterFileLimits.MaxFileBytes,
        SqlHarnessCapabilitiesProvider.ParameterFileLimits.MaxTotalBytes);

    private static void ThrowIfInvalidCursor(int count, int cursor, string label)
    {
        if (cursor < 0 || cursor > count)
            throw new McpMappingException($"The {label} cursor is invalid.");
    }

    /// <summary>
    /// Fills one page of targets. With input roots, the caller keeps a quarter of the budget for them. A
    /// descriptor is small and bounded, so a page always holds at least one and paging terminates.
    /// </summary>
    private static McpCapabilitiesDocument WithTargetPage(
        McpCapabilitiesDocument document, IReadOnlyList<SqlHarnessTargetCapability> targets, int cursor, int maximumBytes)
    {
        var low = Math.Min(1, targets.Count - cursor);
        var high = targets.Count - cursor;
        while (low < high)
        {
            var middle = low + ((high - low + 1) / 2);
            if (McpResultAdapter.FitsRawSuccess(Page(middle), McpToolCatalog.ToolNames[0], maximumBytes))
                low = middle;
            else
                high = middle - 1;
        }
        return Page(low);

        McpCapabilitiesDocument Page(int count)
        {
            var end = cursor + count;
            return document with
            {
                Targets = targets.Skip(cursor).Take(count).ToArray(),
                TargetCount = targets.Count,
                TargetsComplete = cursor == 0 && end == targets.Count,
                TargetsNextCursor = end < targets.Count ? end : null,
            };
        }
    }

    /// <summary>
    /// Fills one page of the enforced input roots, verbatim and in configured
    /// order, starting at <paramref name="cursor"/>. Page size is derived from
    /// the real wire cost: every candidate page is measured as the complete
    /// serialized capabilities CallToolResult (diagnostics included) against
    /// the result budget, so the page always travels whole. A leading root
    /// that cannot fit even alone is counted in InputRootsOmitted and skipped,
    /// so the cursor always advances and paging terminates.
    /// </summary>
    private static McpCapabilitiesDocument WithInputRootPage(
        McpCapabilitiesDocument document, IReadOnlyList<string> roots, int cursor, int maximumBytes)
    {
        var command = McpToolCatalog.ToolNames[0];
        var start = cursor;
        var omitted = 0;
        while (start < roots.Count && !Fits(1))
        {
            omitted++;
            start++;
        }

        if (start == roots.Count)
            return Page(0);

        // Largest count whose page fits; one root is already known to fit.
        var low = 1;
        var high = roots.Count - start;
        while (low < high)
        {
            var middle = low + ((high - low + 1) / 2);
            if (Fits(middle))
                low = middle;
            else
                high = middle - 1;
        }

        return Page(low);

        bool Fits(int count) => McpResultAdapter.FitsRawSuccess(Page(count), command, maximumBytes);

        McpCapabilitiesDocument Page(int count)
        {
            var end = start + count;
            int? next = end < roots.Count ? end : null;
            return document with
            {
                InputRoots = roots.Skip(start).Take(count).ToArray(),
                InputRootCount = roots.Count,
                InputRootsComplete = cursor == 0 && next is null && omitted == 0,
                InputRootsNextCursor = next,
                InputRootsOmitted = omitted,
            };
        }
    }

    private static IReadOnlyDictionary<string, string> LocalDiagnostics(IReadOnlyList<string> inputRoots)
    {
        var diagnostics = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["inputRootCount"] = inputRoots.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
        foreach (var (key, directory) in new (string, string)[]
        {
            ("compareDirExists", SqlHarnessPaths.CompareDir),
            ("snapshotsDirExists", SqlHarnessPaths.SnapshotsDir),
        })
            diagnostics[key] = Directory.Exists(directory) ? "true" : "false";
        return diagnostics;
    }

    public static Task<SqlHarnessQueryOperation> MapQueryAsync(
        McpScope scope,
        string? sql,
        string? file,
        IReadOnlyList<McpParameterArgument>? parameters,
        int? timeout,
        int maxRows,
        CancellationToken ct,
        bool dryRun = false,
        int defaultTimeoutSeconds = ExecutionConfig.DefaultExecutionTimeoutSeconds,
        int? operationBudgetSeconds = null) =>
        MapQueryAsync(scope, new McpSqlSourceArgument { Sql = sql, File = file }, parameters, timeout, maxRows, ct, dryRun, defaultTimeoutSeconds, operationBudgetSeconds);

    internal static async Task<SqlHarnessQueryOperation> MapQueryAsync(
        McpScope scope,
        McpSqlSourceArgument source,
        IReadOnlyList<McpParameterArgument>? parameters,
        int? timeout,
        int maxRows,
        CancellationToken ct,
        bool dryRun = false,
        int defaultTimeoutSeconds = ExecutionConfig.DefaultExecutionTimeoutSeconds,
        int? operationBudgetSeconds = null)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(source);
        var sqlText = await McpInputReader.ReadSqlAsync(source.Sql, source.File, scope, ct);
        // Persistent mutation is never offered over MCP: Core always sees false
        // with no confirmation database, and its classifier enforces read-only
        // plus session-local temp rules.
        return new SqlHarnessQueryOperation(
            scope.TargetRequest, sqlText, [],
            RequireReadOnlyTimeout(scope, timeout, defaultTimeoutSeconds, operationBudgetSeconds), RequireMaxRows(maxRows), AllowMutation: false, ConfirmDatabase: null)
        {
            TypedParameters = MapParameters(parameters),
            UsesDefaultTimeout = timeout is null,
            DryRun = dryRun,
        };
    }

    public static async Task<SqlHarnessMutationOperation> MapMutationAsync(
        McpScope scope,
        string? sql,
        string? file,
        IReadOnlyList<McpScalarParameterArgument>? parameters,
        int? timeout,
        int maxRows,
        string? expectDatabase,
        string sessionKey,
        CancellationToken ct,
        bool dryRun = false,
        int defaultTimeoutSeconds = ExecutionConfig.DefaultExecutionTimeoutSeconds)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionKey);
        var sqlText = await McpInputReader.ReadSqlAsync(sql, file, scope, ct);
        return new SqlHarnessMutationOperation(
            scope.TargetRequest,
            sqlText,
            MapScalarParameters(parameters),
            RequireTimeout(timeout, defaultTimeoutSeconds),
            RequireMaxRows(maxRows),
            expectDatabase)
        {
            DryRun = dryRun,
            UsesDefaultTimeout = timeout is null,
            SessionKey = sessionKey,
        };
    }

    public static async Task<SqlHarnessMeasureOperation> MapMeasureAsync(
        McpScope scope,
        McpSqlSourceArgument query,
        McpSqlSourceArgument? setup,
        IReadOnlyList<McpParameterArgument>? parameters,
        IReadOnlyList<string>? parameterSetFiles,
        int repeat,
        int? timeout,
        CancellationToken ct,
        bool dryRun = false,
        IReadOnlyList<McpParameterSetArgument>? parameterSets = null,
        McpMatrixArgument? matrix = null,
        string? subject = null,
        string? optimizationScope = null,
        int defaultTimeoutSeconds = ExecutionConfig.DefaultExecutionTimeoutSeconds,
        int? operationBudgetSeconds = null)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(query);
        ValidateParameterSetChoices(parameterSets, parameterSetFiles, matrix);
        var querySql = await McpInputReader.ReadSqlAsync(query.Sql, query.File, scope, ct);
        var setupSql = await ReadOptionalSourceAsync(setup, scope, "setup", ct);
        var sets = await MapParameterSetsAsync(parameterSets, parameterSetFiles, scope, ct);
        CompareContext? context;
        try
        {
            context = CompareContext.Parse(subject, optimizationScope, required: false);
        }
        catch (ArgumentException exception)
        {
            throw new McpMappingException(exception.Message);
        }
        return new SqlHarnessMeasureOperation(
            scope.TargetRequest, setupSql, querySql, [],
            RequireReadOnlyTimeout(scope, timeout, defaultTimeoutSeconds, operationBudgetSeconds), RequireRepeat(repeat), sets)
        {
            TypedParameters = MapParameters(parameters),
            UsesDefaultTimeout = timeout is null,
            TypedMatrix = matrix is null ? null : MapMatrix(matrix),
            DryRun = dryRun,
            Context = context,
        };
    }

    public static async Task<SqlHarnessOperation> MapCompareAsync(
        McpScope scope,
        McpSqlSourceArgument baseline,
        McpSqlSourceArgument candidate,
        McpSqlSourceArgument? setup,
        IReadOnlyList<McpParameterArgument>? parameters,
        int repeat,
        int? timeout,
        string? compareResults,
        McpMatrixArgument? matrix,
        CancellationToken ct,
        bool compareNullability = false,
        bool dryRun = false,
        IReadOnlyList<McpParameterSetArgument>? parameterSets = null,
        IReadOnlyList<string>? parameterSetFiles = null,
        string? subject = null,
        string? optimizationScope = null,
        CompareConfig? compareConfig = null,
        int defaultTimeoutSeconds = ExecutionConfig.DefaultExecutionTimeoutSeconds,
        int? operationBudgetSeconds = null)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(candidate);
        ValidateParameterSetChoices(parameterSets, parameterSetFiles, matrix);
        CompareContext? context;
        try
        {
            context = CompareContext.Parse(subject, optimizationScope, (compareConfig ?? SqlHarnessConfig.Default.Compare).RequireContext);
        }
        catch (ArgumentException exception)
        {
            throw new McpMappingException(exception.Message);
        }
        if (compareResults is null || !CompareResultModes.Contains(compareResults))
            throw new McpMappingException("Unknown compare mode. Supported modes: ordered, multiset, set, off.");
        var mode = compareResults.ToLowerInvariant() switch
        {
            "ordered" => ResultComparisonMode.Ordered,
            "multiset" => ResultComparisonMode.Multiset,
            "set" => ResultComparisonMode.Set,
            _ => ResultComparisonMode.Off,
        };
        if (compareNullability && mode == ResultComparisonMode.Off)
            throw new McpMappingException("compareNullability requires compareResults ordered, multiset, or set.");
        var baselineSql = await McpInputReader.ReadSqlAsync(baseline.Sql, baseline.File, scope, ct);
        var candidateSql = await McpInputReader.ReadSqlAsync(candidate.Sql, candidate.File, scope, ct);
        var setupSql = await ReadOptionalSourceAsync(setup, scope, "setup", ct);
        var typedParameters = MapParameters(parameters);
        var parameterSetInputs = await MapParameterSetsAsync(parameterSets, parameterSetFiles, scope, ct);
        var validatedTimeout = RequireReadOnlyTimeout(scope, timeout, defaultTimeoutSeconds, operationBudgetSeconds);
        var validatedRepeat = RequireRepeat(repeat);
        if (matrix is null && parameterSetInputs is null)
            return new SqlHarnessCompareOperation(
                scope.TargetRequest, setupSql, baselineSql, candidateSql,
                [], validatedTimeout, validatedRepeat, mode, compareNullability)
            {
                TypedParameters = typedParameters,
                UsesDefaultTimeout = timeout is null,
                DryRun = dryRun,
                Context = context,
            };
        return new SqlHarnessCompareMatrixOperation(
            scope.TargetRequest, setupSql, baselineSql, candidateSql,
            [], validatedTimeout, validatedRepeat, string.Empty, mode, compareNullability)
        {
            TypedParameters = typedParameters,
            UsesDefaultTimeout = timeout is null,
            TypedMatrix = matrix is null ? null : MapMatrix(matrix),
            ParameterSets = parameterSetInputs,
            DryRun = dryRun,
            Context = context,
        };
    }

    public static async Task<SqlHarnessWatchOperation> MapWatchAsync(
        McpScope scope,
        string? sql,
        string? file,
        IReadOnlyList<McpParameterArgument>? parameters,
        int? timeout,
        int maxRows,
        string? until,
        int? untilUnchanged,
        string? interval,
        string? maxDuration,
        CancellationToken ct,
        int defaultTimeoutSeconds = ExecutionConfig.DefaultExecutionTimeoutSeconds)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var hasUntil = !string.IsNullOrWhiteSpace(until);
        if (hasUntil && untilUnchanged is not null)
            throw new McpMappingException("Specify exactly one of until or untilUnchanged.");
        if (untilUnchanged is < 1)
            throw new McpMappingException("The untilUnchanged argument must be a positive integer.");
        var sqlText = await McpInputReader.ReadSqlAsync(sql, file, scope, ct);
        return new SqlHarnessWatchOperation(
            scope.TargetRequest, sqlText, [],
            RequireTimeout(timeout, defaultTimeoutSeconds), RequireMaxRows(maxRows),
            ParseWatchDuration(interval, DefaultWatchInterval, "interval"),
            ParseWatchDuration(maxDuration, DefaultWatchMaxDuration, "maxDuration"),
            hasUntil ? until!.Trim() : null,
            hasUntil ? null : untilUnchanged ?? DefaultWatchUntilUnchanged)
        {
            TypedParameters = MapParameters(parameters),
            UsesDefaultTimeout = timeout is null,
        };
    }

    public static async Task<SqlHarnessSnapshotOperation> MapSnapshotAsync(
        McpScope scope,
        string? action,
        string? name,
        string? sql,
        string? file,
        IReadOnlyList<McpParameterArgument>? parameters,
        int? timeout,
        int maxRows,
        CancellationToken ct,
        int defaultTimeoutSeconds = ExecutionConfig.DefaultExecutionTimeoutSeconds)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (action is null || !SnapshotActions.Contains(action))
            throw new McpMappingException("Unknown snapshot action. Supported actions: capture, diff.");
        if (string.IsNullOrWhiteSpace(name) || !SnapshotNamePattern().IsMatch(name))
            throw new McpMappingException("The snapshot name must match ^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$.");
        var sqlText = await McpInputReader.ReadSqlAsync(sql, file, scope, ct);
        // Capture never overwrites: force stays false and the Core store
        // rejects an existing name. There is no force argument at all.
        // The frozen scope owner travels on the operation so Core stamps
        // scoped captures and refuses foreign baselines before data.
        return new SqlHarnessSnapshotOperation(
            scope.TargetRequest, sqlText, [],
            RequireTimeout(timeout, defaultTimeoutSeconds), RequireMaxRows(maxRows), name,
            Diff: string.Equals(action, "diff", StringComparison.OrdinalIgnoreCase), Force: false,
            Owner: scope.Owner)
        {
            TypedParameters = MapParameters(parameters),
            UsesDefaultTimeout = timeout is null,
        };
    }

    public static async Task<SqlHarnessPlanOperation> MapPlanAsync(
        IReadOnlyList<string> inputRoots,
        string? content,
        string? file,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(inputRoots);
        var text = await McpInputReader.ReadPlanAsync(content, file, inputRoots, ct);
        var bytes = Encoding.UTF8.GetByteCount(text);
        var lines = text.Length == 0 ? 0 : text.Count(character => character == '\n') + (text[^1] == '\n' ? 0 : 1);
        return new SqlHarnessPlanOperation(text, new OutputFootprint(bytes, lines));
    }

    public static object ReadArtifactSection(McpScope scope, string? id, string? section, int? cursor = null,
        string? variant = null, int statement = 0, string? parameterSet = null, int? repetition = null, bool includeText = false,
        int? pageSize = null)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (section is null || !ArtifactSections.Contains(section))
            throw new McpMappingException("Unknown artifact section. Supported sections: summary, metrics, operators, statements, statement-summary, matrix-cells, plan.");
        if (section != ArtifactReader.PlanSection && (variant is not null || statement != 0 || parameterSet is not null || repetition is not null || includeText))
            throw new McpMappingException("Plan selectors are only valid for the plan section.");
        return ArtifactReader.ReadSection(SqlHarnessPaths.CompareDir, id ?? string.Empty, section, scope.Owner, cursor,
            BuildArtifactPlanSelector(section, variant, statement, parameterSet, repetition), includeText, pageSize);
    }

    public static SqlHarnessArtifactReadOperation MapArtifactRead(McpScope scope, string? id, string? section, int? cursor = null,
        string? variant = null, int statement = 0, string? parameterSet = null, int? repetition = null, bool includeText = false,
        int? pageSize = null)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (section is null || !ArtifactSections.Contains(section))
            throw new McpMappingException("Unknown artifact section. Supported sections: summary, metrics, operators, statements, statement-summary, matrix-cells, plan.");
        // The shared manifest reader pins ids to single directory names under
        // the artifact root and serves only scope-owned safe sections: no raw
        // plans, queries.jsonl, SQL, or snapshot cells can leave through it.
        if (section != ArtifactReader.PlanSection && (variant is not null || statement != 0 || parameterSet is not null || repetition is not null || includeText))
            throw new McpMappingException("Plan selectors are only valid for the plan section.");
        return new SqlHarnessArtifactReadOperation(SqlHarnessPaths.CompareDir, id ?? string.Empty, section,
            scope.Owner, cursor, BuildArtifactPlanSelector(section, variant, statement, parameterSet, repetition), includeText, pageSize);
    }

    private static ArtifactPlanSelector? BuildArtifactPlanSelector(string? section, string? variant, int statement,
        string? parameterSet, int? repetition) =>
        section == ArtifactReader.PlanSection && (variant is not null || statement != 0 || parameterSet is not null || repetition is not null)
            ? new ArtifactPlanSelector(variant ?? string.Empty, statement, parameterSet, repetition) : null;

    private static IReadOnlyList<SqlHarnessParameterInput> MapScalarParameters(IReadOnlyList<McpScalarParameterArgument>? parameters) =>
        MapParameters(parameters?.Select(parameter => parameter is null
            ? throw new McpMappingException("Each parameter requires a non-empty name.")
            : new McpParameterArgument { Name = parameter.Name, Type = parameter.Type, Value = parameter.Value }).ToArray());

    /// <summary>
    /// Hands MCP parameters to Core as the typed model, one input per
    /// argument and in caller order, without building or parsing text: the
    /// value stays whole, and a null value is SQL NULL (typed when a type is
    /// given). Only the argument shape is checked here. Names, duplicates,
    /// unknown types, and bad values stay the Core binder's job; nothing is
    /// echoed here.
    /// </summary>
    public static IReadOnlyList<SqlHarnessParameterInput> MapParameters(IReadOnlyList<McpParameterArgument>? parameters)
    {
        if (parameters is null || parameters.Count == 0)
            return [];
        var inputs = new List<SqlHarnessParameterInput>(parameters.Count);
        foreach (var parameter in parameters)
        {
            if (parameter is null || string.IsNullOrWhiteSpace(parameter.Name))
                throw new McpMappingException("Each parameter requires a non-empty name.");
            if (parameter.Kind is not ("scalar" or "tvp" or "list"))
                throw new McpMappingException($"SQL parameter '@{parameter.Name}' has unknown kind '{parameter.Kind}'.");
            if (parameter.Kind == "scalar" &&
                (parameter.Rows is not null || parameter.RowsFrom is not null || parameter.Values is not null || parameter.ValuesFrom is not null))
                throw new McpMappingException($"Scalar SQL parameter '@{parameter.Name}' cannot include rows, values, or source SQL.");
            if (parameter.Kind == "tvp")
            {
                if ((parameter.Rows is null) == (parameter.RowsFrom is null))
                    throw new McpMappingException($"Table-valued SQL parameter '@{parameter.Name}' requires exactly one of rows or rowsFrom.");
                if (parameter.Values is not null || parameter.ValuesFrom is not null)
                    throw new McpMappingException($"Table-valued SQL parameter '@{parameter.Name}' cannot include values or valuesFrom.");
                if (parameter.Rows is { Length: > 0 } rows)
                {
                    if (rows[0] is null)
                        throw new McpMappingException($"Table-valued SQL parameter '@{parameter.Name}' contains a null row.");
                    var arity = rows[0].Length;
                    if (rows.Any(row => row is null || row.Length != arity))
                        throw new McpMappingException($"Table-valued SQL parameter '@{parameter.Name}' has inline rows with unequal arity.");
                }
            }
            if (parameter.Kind == "list")
            {
                if ((parameter.Values is null) == (parameter.ValuesFrom is null))
                    throw new McpMappingException($"List SQL parameter '@{parameter.Name}' requires exactly one of values or valuesFrom.");
                if (parameter.Rows is not null || parameter.RowsFrom is not null)
                    throw new McpMappingException($"List SQL parameter '@{parameter.Name}' cannot include rows or rowsFrom.");
            }

            inputs.Add(new SqlHarnessParameterInput(parameter.Name, parameter.Type, parameter.Value)
            {
                Kind = parameter.Kind,
                Rows = parameter.Rows?.Select(row => (IReadOnlyList<string?>)row).ToArray(),
                Values = parameter.Values,
                SourceSql = parameter.RowsFrom ?? parameter.ValuesFrom,
            });
        }

        return inputs;
    }

    /// <summary>
    /// Hands the matrix to Core as the typed model. Shape checks only: a
    /// comma, an empty string, and a null (typed NULL) are all legal values
    /// here, and the Core binder decides whether each fits the matrix type.
    /// </summary>
    internal static SqlHarnessParameterMatrixInput MapMatrix(McpMatrixArgument matrix)
    {
        ArgumentNullException.ThrowIfNull(matrix);
        if (string.IsNullOrWhiteSpace(matrix.Name) || string.IsNullOrWhiteSpace(matrix.Type))
            throw new McpMappingException("The matrix requires a non-empty name and type.");
        if (matrix.Values is null || matrix.Values.Count < 1)
            throw new McpMappingException("The matrix requires at least one value.");
        if (matrix.Values.Count > 32)
            throw new McpMappingException("The matrix cannot contain more than 32 values. Split into calls of at most 32 cases; a singleton remainder is supported.");
        return new SqlHarnessParameterMatrixInput(matrix.Name, matrix.Type, matrix.Values);
    }

    private static async Task<string?> ReadOptionalSourceAsync(
        McpSqlSourceArgument? source, McpScope scope, string label, CancellationToken ct)
    {
        if (source is null)
            return null;
        if (string.IsNullOrWhiteSpace(source.Sql) && string.IsNullOrWhiteSpace(source.File))
            return null;
        var hasInline = !string.IsNullOrWhiteSpace(source.Sql);
        var hasFile = !string.IsNullOrWhiteSpace(source.File);
        if (hasInline && hasFile)
            throw new McpMappingException($"Provide exactly one {label} source: inline sql or file.");
        if (hasInline)
        {
            McpInputReader.ThrowIfInlineTooLarge(source.Sql!);
            return source.Sql!;
        }

        return await McpInputReader.ReadTextFileAsync(source.File!, scope.InputRoots, McpLimits.MaxSqlBytes, ct, kind: "SQL input");
    }

    private static async Task<IReadOnlyList<SqlHarnessParameterSetInput>?> ReadParameterSetsOrNullAsync(
        IReadOnlyList<string>? paths, McpScope scope, CancellationToken ct,
        ParameterFileIngressBudget ingressBudget)
    {
        if (paths is null)
            return null;
        return await McpInputReader.ReadParameterSetsAsync(paths, scope, ct, ingressBudget);
    }

    private static void ValidateParameterSetChoices(
        IReadOnlyList<McpParameterSetArgument>? parameterSets,
        IReadOnlyList<string>? parameterSetFiles,
        McpMatrixArgument? matrix)
    {
        var supplied = (parameterSets is not null ? 1 : 0)
            + (parameterSetFiles is not null ? 1 : 0)
            + (matrix is not null ? 1 : 0);
        if (supplied > 1)
            throw new McpMappingException("Use one of parameterSets, parameterSetFiles or matrix.");

        var setCount = parameterSets?.Count ?? parameterSetFiles?.Count;
        if (setCount is not null and (< 1 or > 32))
            throw new McpMappingException("Parameter sets must contain between 1 and 32 sets. Split into calls of at most 32 cases; a singleton remainder is supported.");
    }

    private static async Task<IReadOnlyList<SqlHarnessParameterSetInput>?> MapParameterSetsAsync(
        IReadOnlyList<McpParameterSetArgument>? parameterSets,
        IReadOnlyList<string>? parameterSetFiles,
        McpScope scope,
        CancellationToken ct)
    {
        var ingressBudget = new ParameterFileIngressBudget();
        if (parameterSets is not null)
        {
            var mapped = new SqlHarnessParameterSetInput[parameterSets.Count];
            for (var index = 0; index < parameterSets.Count; index++)
            {
                var set = parameterSets[index];
                if (set is null)
                    throw new McpMappingException("Each parameter set requires a name and parameters.");
                mapped[index] = new SqlHarnessParameterSetInput(set.Name, [])
                {
                    TypedParameters = MapParameters(set.Parameters),
                };
            }
            return mapped;
        }

        return await ReadParameterSetsOrNullAsync(parameterSetFiles, scope, ct, ingressBudget);
    }

    private static int RequireReadOnlyTimeout(
        McpScope scope, int? timeout, int defaultTimeoutSeconds, int? operationBudgetSeconds)
    {
        var maximum = Math.Min(scope.MaxQueryTimeoutSeconds, operationBudgetSeconds ?? scope.MaxOperationSeconds);
        return RequireTimeout(timeout, Math.Min(defaultTimeoutSeconds, maximum), maximum);
    }

    private static int RequireTimeout(
        int? timeout, int defaultTimeoutSeconds, int maximum = OperationLimits.QueryTimeoutSecondsMax)
    {
        // Range lives in Core; the default and the MCP message stay here.
        if (timeout is null)
            timeout = defaultTimeoutSeconds;
        if (!OperationLimits.IsQueryTimeoutSeconds(timeout.Value, maximum))
            throw new McpMappingException($"SQL timeout must be between 1 and {maximum} seconds.");
        return timeout.Value;
    }

    private static int RequireRepeat(int repeat) =>
        // Range lives in Core; the MCP message stays here.
        OperationLimits.IsRepeat(repeat)
            ? repeat
            : throw new McpMappingException("Measurement repetitions must be between 1 and 100.");

    private static int RequireMaxRows(int maxRows) =>
        // Range lives in Core; the MCP message stays here.
        OperationLimits.IsMaxRows(maxRows)
            ? maxRows
            : throw new McpMappingException("Maximum displayed rows must be between 0 and 500.");

    internal static TimeSpan ParseWatchDuration(string? text, TimeSpan @default, string label)
    {
        if (string.IsNullOrWhiteSpace(text))
            return @default;
        var trimmed = text.Trim();
        char? unit = null;
        var numberPart = trimmed;
        if (trimmed.Length > 0 && char.IsAsciiLetter(trimmed[^1]))
        {
            unit = char.ToLowerInvariant(trimmed[^1]);
            numberPart = trimmed[..^1];
        }

        if (unit is not (null or 's' or 'm' or 'h') || numberPart.Length == 0 ||
            !long.TryParse(numberPart, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var value) || value <= 0)
            throw new McpMappingException($"The watch {label} must be a positive integral value with optional s, m, or h suffix.");
        // The checks above guarantee a positive value with a supported unit; the
        // pure conversion and 24-hour cap live in Core, the message stays here.
        if (!OperationLimits.TryCreateWatchDuration(value, unit, out var duration))
            throw new McpMappingException($"The watch {label} must not exceed 24 hours.");
        return duration;
    }

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex SnapshotNamePattern();
}