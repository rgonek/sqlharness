using System.Reflection;
using System.Text.Json.Serialization;

using SqlHarness.Core.Mutations;
using SqlHarness.Core.Targets;

namespace SqlHarness.Core;

public sealed record SqlHarnessCapabilities(
    string Version,
    string BuildId,
    int ContractVersion,
    IReadOnlyList<SqlHarnessCommandCapability> Commands,
    IReadOnlyList<SqlHarnessEngineSummary> Engines,
    IReadOnlyDictionary<string, object> Limits,
    IReadOnlyList<string> OutputModes,
    SqlHarnessSafetyAnalysis SafetyAnalysis,
    IReadOnlyDictionary<string, IReadOnlyList<string>> OutputModesByCommand,
    SqlHarnessCompareContextCapability CompareContext,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SqlHarnessTargetCapability? Target = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? ParameterTypes = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SqlHarnessEngineGuidance? EngineGuidance = null,
    SqlHarnessMutationCapability? Mutations = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? OperationAnnotations = null);

/// <summary>
/// One platform's operation guidance: facts a caller needs that the shared command descriptions
/// leave out. Query covers safety and effects, Setup the session-temp and parameterized-setup rules,
/// TableIo the identity rules for table IO evidence, Mutation and Rollback the write rules.
/// </summary>
public sealed record SqlHarnessEngineGuidance(
    string Query,
    string Setup,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? TableIo = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Mutation = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Rollback = null);

public sealed record SqlHarnessCompareContextCapability(
    bool RequireContext,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? LabelPattern = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? WholeScope = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? VersionIdentity = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? VersionAssignment = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? HistoryBoundary = null);

public sealed record SqlHarnessCommandCapability(string Name, string Description);

public sealed record SqlHarnessEngineSummary(string Name, string Summary);

/// <summary>Limits in force for a target. A missing value means the target adds no limit of its own.</summary>
public sealed record SqlHarnessTargetLimits(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? QueryTimeoutSeconds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? OperationSeconds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Concurrency = null);

/// <summary>
/// One target as an agent sees it. <see cref="Address"/> is ready to use; <see cref="Template"/> needs
/// its variables filled in. Validation rules, server and credentials are never included.
/// </summary>
public sealed record SqlHarnessTargetCapability(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Address,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Template,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Vars,
    string? Environment,
    string Protection,
    string Platform,
    IReadOnlyList<string> Can,
    string MutationMode,
    bool WriterConfigured,
    SqlHarnessTargetLimits Limits);

public sealed record SqlHarnessMutationCapability(string DefaultMode, string Verification, int ApprovalTimeoutSeconds, bool DashboardReachable);

public sealed record SqlHarnessParameterFileLimits(int MaxFileBytes, int MaxTotalBytes, int MaxMaterializedBytes);


public static class SqlHarnessCapabilitiesProvider
{
    public static SqlHarnessParameterFileLimits ParameterFileLimits { get; } = new(
        ParameterFileIngressBudget.MaximumFileBytes,
        ParameterFileIngressBudget.MaximumTotalBytes,
        ParameterSetResolver.MaximumMaterializedBytes);

    // Bump when the document shape changes. 2: engines became a short { name, summary } list;
    // parameter types, session-temp rules and engine-only limits moved behind a profile.
    // 3: report the active compare-context requirement and version/history semantics.
    // 4: add the persistent mutation command and remove query mutation switches.
    // 6: report whether plan documents are available through the sensitive journal gate.
    // 8: add the opt-in operationAnnotations member.
    // 9: add SQL Server table IO identity rules to engine guidance.
    // 10: replace profile with target; engines list platforms; guidance gains mutation and rollback.
    public const int ContractVersion = 10;

    public static SqlHarnessCompareContextCapability CompareContextPolicy(CompareConfig? config = null)
    {
        if (!(config ?? SqlHarnessConfig.Default.Compare).RequireContext)
            return new SqlHarnessCompareContextCapability(false);

        return new SqlHarnessCompareContextCapability(
            true,
            "^[a-z0-9][a-z0-9._-]{0,63}$",
            "whole",
            "(sessionId, subject, scope)",
            "First-seen SQL hash; baseline precedes candidate on a tie; reused hashes keep their label",
            "Uses full retained journal history before filtering and paging; retention can change labels over time");
    }

    // Parameter types both engines accept; an engine detail adds only what is its own.
    private static readonly string[] SharedParameterTypes =
    [
        "nvarchar", "nvarchar(max)", "nvarchar(n)", "varchar", "varchar(max)", "varchar(n)", "char", "char(n)", "nchar", "nchar(n)", "int", "bigint", "smallint", "tinyint", "bit", "decimal", "decimal(p,s)", "numeric", "numeric(p,s)", "float", "real", "date", "time", "datetime", "datetime2", "datetimeoffset", "uniqueidentifier", "varbinary", "varbinary(max)", "varbinary(n)", "binary(n)",
    ];

    private const string DefaultTargetServer = "informational; authentication depends on transport";

    // One entry per platform. An ordered array: the order of the engines list is part of the contract.
    private static readonly PlatformDetail[] Details = CreateDetails();

    private static PlatformDetail[] CreateDetails()
    {
        PlatformDetail sqlServer = new(
            TargetPlatform.SqlServer,
            "SQL Server and Azure SQL. Read-only Query (allowMutation=false) and CompareSetup admit the documented session/control-flow allowlist; scan every branch regardless of predicate; persistent-mutation classification is unchanged. EXEC/EXECUTE, WAITFOR, GOTO, labels, value-bearing RETURN, and RAISERROR WITH LOG remain denied.",
            [.. SharedParameterTypes, "money", "smallmoney", "smalldatetime", "hierarchyid", "geography", "geometry"],
            new SqlHarnessEngineGuidance(
                "Read-only Query (allowMutation=false) and CompareSetup admit IF/ELSE/BEGIN…END, WHILE with BREAK/CONTINUE, TRY/CATCH, value-less batch RETURN, THROW, RAISERROR without LOG, PRINT, local transactions/savepoints, and LOCAL cursors over admitted SELECTs. Allowed SET options only: NOCOUNT, XACT_ABORT, ARITHABORT, ANSI_NULLS, ANSI_WARNINGS, ANSI_PADDING, QUOTED_IDENTIFIER, CONCAT_NULL_YIELDS_NULL, NUMERIC_ROUNDABORT, DATEFIRST, DATEFORMAT, LOCK_TIMEOUT, DEADLOCK_PRIORITY (LOW, NORMAL, or numeric <= 0), and TRANSACTION ISOLATION LEVEL. Other SET options remain denied, including STATISTICS, SHOWPLAN_*, NOEXEC, PARSEONLY, FMTONLY, ROWCOUNT, IDENTITY_INSERT, CONTEXT_INFO, LANGUAGE, FORCEPLAN, IMPLICIT_TRANSACTIONS, REMOTE_PROC_TRANSACTIONS, and OFFSETS. EXEC/EXECUTE, WAITFOR, GOTO, labels, value-bearing RETURN, RAISERROR WITH LOG, distributed or marked transactions, GLOBAL cursors, cursor variables, SCROLL_LOCKS, and cursor FOR UPDATE remain denied. Every branch and nested statement is classified. Transactions left open at a logical batch boundary are rolled back with a warning; failed cleanup discards the connection and fails the operation. Setup options persist for that case; measured commands restore the state captured after setup.",
                "Create #temps before the first parameter reference, populate afterwards.",
                "SQL Server STATISTICS IO recognizes an exact raw bare # plus eight hexadecimal characters as the anonymous table-variable group before name normalization. Explicit local-temp suffixes retain local-temp identity and normalize to their base name. Other raw forms and legacy values without producer identity remain Unknown with exact names; old saved labels are never reclassified. Anonymous counters aggregate within each run before distributions. This is an empirically characterized rule, not a Microsoft cross-version guarantee.",
                "One unnamed BEGIN TRANSACTION at the start and COMMIT or ROLLBACK at the end of a single batch are allowed. Policy uses the highest risk tier even with ROLLBACK. SET options are not admitted.",
                RollbackBenchmarkPolicy.Guidance),
            DefaultTargetServer,
            [
                "DECLARE scalar variables with analyzed initializers",
                "Plain SET @v = expr to a scalar local declared earlier in the same batch: allowed in query, measured SQL and --setup. The RHS gets the external, stateful and cross-database checks. Compound, cursor and member-variable SET stay denied; session and transaction option SET follow the SQL Server query guidance allowlist",
                "DECLARE @t TABLE (...) then INSERT/UPDATE/DELETE/MERGE/SELECT against it, declared earlier in the same batch. A table variable from --setup is not visible to measured SQL (separate batch): carry data in #temp. OUTPUT INTO @t only when the primary target is also proven local (persistent primary target: MutationNotAllowed). Aliased DML targets and user-defined table types stay denied",
                "TRUNCATE TABLE #temp (unambiguous local temp only)",
                "ALTER TABLE #temp ADD/DROP COLUMN and local CHECK/DEFAULT/NULL/UNIQUE constraints"]);
        PlatformDetail fabric = sqlServer with
        {
            Platform = TargetPlatform.Fabric,
            Summary = "Microsoft Fabric SQL endpoints: query, snapshot, watch and mutation. Measure, compare and TVPs are rejected before connecting; physical connections are not pooled. Statement rules are those of sqlserver.",
            Guidance = sqlServer.Guidance with
            {
                Query = "Table-valued parameters are rejected before connecting; physical connections are not pooled. " + sqlServer.Guidance.Query,
                TableIo = null,
                Rollback = null,
            },
        };
        PlatformDetail postgres = new(
            TargetPlatform.Postgres,
            "PostgreSQL: per-command READ ONLY; a session that does not report standard_conforming_strings=on is refused with exit 2.",
            [.. SharedParameterTypes],
            new SqlHarnessEngineGuidance(
                "Per-command READ ONLY; known administrative effects denied. User functions can still have other effects, so use a least-privilege role.",
                "TEMP setup is read-write under static checks; a setup SELECT can call a user function with persistent effects, so review those functions and use a least-privilege role."),
            "informational; hostname check needs sslMode: verify-full",
            [
                "EXPLAIN over a safe SELECT (plan-only, read-only)",
                "EXPLAIN ANALYZE with full inner-statement effect analysis",
                "SELECT INTO TEMP TABLE with unambiguous single-part name, in --setup only",
                "TRUNCATE [ONLY] of proven current-session temps only, in --setup only; named unqualified or as pg_temp.name; not ON COMMIT DROP. Persistent, mixed, CASCADE, RESTART IDENTITY and other schema-qualified targets stay denied",
                "Temp DML runs in a read-only transaction, where PostgreSQL refuses a persistent target itself, so an unqualified INSERT/UPDATE/DELETE/MERGE target needs no proof; the server reports the miss as exit 2. Session-temp proof for setup DDL (CREATE TEMP recording, DROP TABLE, CREATE INDEX, TRUNCATE) and for the approved mutation path is name-based. That DDL classifies as allowed in every phase but executes only in --setup, the one read-write phase: in query and measured SQL the server refuses it in the read-only transaction (exit 2). An unqualified name assumes the default search_path (pg_temp first) and is not checked against the server; when search_path may differ, write to pg_temp.name, which does not depend on it. A name must be quoted or all-ASCII-unquoted and at most 63 UTF-8 bytes where declared and where used, else never proven (quote or shorten). DROP TABLE of a name unknown offline revokes every proof. See README.md"]);
        return [sqlServer, fabric, postgres];
    }

    /// <summary>The single guidance owner for a platform; a platform without an entry is a programming error, never a fallback.</summary>
    public static SqlHarnessEngineGuidance GuidanceFor(TargetPlatform platform) => DetailFor(platform).Guidance;

    public static IReadOnlyList<string> ParameterTypesFor(TargetPlatform platform) => DetailFor(platform).ParameterTypes;

    private static PlatformDetail DetailFor(TargetPlatform platform) =>
        Details.FirstOrDefault(detail => detail.Platform == platform)
        ?? throw new InvalidOperationException($"No capabilities entry is registered for platform {platform}.");

    /// <summary>
    /// Describes one compiled target for discovery. <paramref name="address"/> fills a template in;
    /// the process limits narrow the target limits so the caller sees what a call will really get.
    /// </summary>
    public static SqlHarnessTargetCapability DescribeTarget(
        string template, TargetProfile profile, SqlHarnessConfig config, string? address = null,
        int? processQueryTimeoutSeconds = null, int? processOperationSeconds = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(config);
        var policy = MutationPolicyResolver.Resolve(profile, config.Mutations);
        var can = profile.Policy?.Can ?? TargetOperations.SupportedBy(profile.Platform);
        if (policy.EffectiveMode == "never")
            can = can.Where(operation => operation != TargetOperations.Mutation).ToArray();
        var usable = address ?? (profile.Vars.Count == 0 ? template : null);
        var configured = config.Concurrency.MaxPerConnection;
        return new SqlHarnessTargetCapability(
            usable,
            usable is null ? template : null,
            usable is null ? profile.Vars.Keys.ToArray() : null,
            profile.Environment,
            TargetProtectionNames.Format(profile.Protection),
            TargetPlatformNames.Format(profile.Platform),
            can,
            policy.EffectiveMode,
            policy.WriterConfigured,
            new SqlHarnessTargetLimits(
                Lower(profile.Policy?.MaxQueryTimeoutSeconds, processQueryTimeoutSeconds),
                Lower(profile.Policy?.MaxOperationSeconds, processOperationSeconds),
                profile.Policy?.MaxConcurrency ?? (configured > 0 ? configured : null)));

        static int? Lower(int? left, int? right) =>
            left is { } first && right is { } second ? Math.Min(first, second) : left ?? right;
    }

    /// <summary>Platform-neutral document: commands, active compare-context policy, modes, shared limits and platform summaries.</summary>
    public static SqlHarnessCapabilities Get(SqlHarnessConfig? config = null, bool dashboardReachable = false) =>
        Build(Details, null, null, config ?? SqlHarnessConfig.Default, dashboardReachable);

    /// <summary>Document scoped to one platform, with the target it was resolved from when there is one. Offline, no connection.</summary>
    public static SqlHarnessCapabilities Get(
        TargetPlatform platform, SqlHarnessTargetCapability? target = null, SqlHarnessConfig? config = null, bool dashboardReachable = false)
    {
        var detail = DetailFor(platform);
        return Build([detail], detail, target, config ?? SqlHarnessConfig.Default, dashboardReachable);
    }

    public static SqlHarnessMutationCapability MutationCapability(MutationsConfig? config, bool dashboardReachable) =>
        new(config?.DefaultMode ?? "never", config?.Verification ?? "click", config?.ApprovalTimeoutSeconds ?? 120, dashboardReachable);

    private sealed record PlatformDetail(
        TargetPlatform Platform,
        string Summary,
        IReadOnlyList<string> ParameterTypes,
        SqlHarnessEngineGuidance Guidance,
        string TargetServer,
        IReadOnlyList<string> SessionTempStatements);

    private static SqlHarnessCapabilities Build(
        IReadOnlyList<PlatformDetail> platforms,
        PlatformDetail? scoped,
        SqlHarnessTargetCapability? target,
        SqlHarnessConfig config,
        bool dashboardReachable)
    {
        var assembly = typeof(SqlHarnessCapabilitiesProvider).Assembly;
        var version = assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        var buildId = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? version;
        var limits = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["queryTimeoutSeconds"] = new { min = OperationLimits.QueryTimeoutSecondsMin, max = OperationLimits.CliQueryTimeoutSecondsMax },
            ["connectionTimeoutSeconds"] = config.Connection.TimeoutSeconds,
            ["queryMaxRows"] = new { min = OperationLimits.MaxRowsMin, max = OperationLimits.MaxRowsMax },
            ["comparisonRowCapPerRun"] = new { min = 0, max = CanonicalComparisonAccumulator.MaximumComparedRows },
            ["comparisonUniqueFingerprintBudgetPerCell"] = new { min = 0, max = ComparisonBudget.DefaultMaxUniqueFingerprints },
            ["repeat"] = new { min = OperationLimits.RepeatMin, max = OperationLimits.RepeatMax },
            ["parameterSets"] = new { min = 1, max = 32, appliesTo = new[] { "namedSets", "parameterSetFiles", "matrixValues" } },
            ["nonScalarParameters"] = ParameterSetResolver.MaximumNonScalarParameters,
            ["combinedParameterRowsAndValues"] = ParameterSetResolver.MaximumCombinedRowsAndValues,
            ["parameterFileIngress"] = new
            {
                maxFileBytes = ParameterFileLimits.MaxFileBytes,
                maxTotalBytes = ParameterFileLimits.MaxTotalBytes,
            },
            ["materializedParameterBytes"] = ParameterFileLimits.MaxMaterializedBytes,
            ["finalCommandParameters"] = ParameterSetResolver.MaximumCommandParameters,
            ["targetIdentity"] = new { server = scoped?.TargetServer ?? DefaultTargetServer, database = "must match the resolved database (ordinal); mismatch is exit 4" },
            ["agentOutputBytes"] = new { min = 4096, max = 1048576, defaultValue = 65536 },
            ["agentCellChars"] = new { min = 0, max = AgentOutputLimits.MaximumCellCharacters, defaultValue = AgentOutputLimits.DefaultCellCharacters },
            ["agentEnvelopeSchemaVersion"] = AgentEnvelopeSchema.Version,
            ["activityJournalStorage"] = new
            {
                errorMessages = "credential-redacted error messages are stored by default",
                sqlTextAndPlans = "journal.storeSensitive",
                planStorage = new
                {
                    state = config.Journal.StoreSensitive ? "stored" : "plans not stored",
                    enabledBy = "journal.storeSensitive",
                },
            },
            ["artifactRead"] = new
            {
                sections = ArtifactReader.SupportedSections,
                manifestVersion = ArtifactReader.CurrentManifestVersion,
                maxReportBytes = ArtifactReader.MaxReportBytes,
                pagedSections = "matrix-cells,operators,plan,statements,statement-summary",
                planSelectors = "variant,statement,parameterSet,repetition,includeText",
                planSourceWindowNodes = ArtifactReader.MaxPlanPageSourceNodes,
                planPaging = "each plan response is byte-budgeted; continuation advances by nodes returned",
                diagnosticEvidence = "metrics provides bounded source-scoped grant/compile and STATISTICS IO ScanCount distributions; statement-summary provides discovery-only statement CPU/elapsed values; statements provides exact per-statement diagnostics and object IO with continuation; missing values are partial or unavailable, not zero",
            },
            ["watchNdjson"] = new { events = new[] { "started", "changed", "completed", "failed" }, schemaVersion = WatchNdjsonWriter.SchemaVersion, sequence = "strictly increasing; one terminal record", history = "none; every change emitted" },
        };
        if (scoped is not null)
            limits["sessionTempStatements"] = scoped.SessionTempStatements;

        return new SqlHarnessCapabilities(
            version,
            buildId,
            ContractVersion,
            [
                new("capabilities", "Describe commands, engines, limits, modes, active compare-context policy, and sensitive plan-storage state. Pass a target or a platform for its parameter types, session-temp rules and engineGuidance."),
                new("doctor", "Check installation and targets."),
                new("query", "Run a bounded query passing the static visible-effects check; CLI --dry-run and MCP dryRun check exact arguments offline and name missing SQL parameters. Persistent changes use mutation. Every output replaces the profile password and Azure CLI access token fetched for the operation; other text, including SQL quoted in server errors, stays readable."),
                new("mutation", "Submit a persistent change through the dashboard mutation policy. CLI approvals use the dashboard; MCP approvals use form elicitation when supported; the dashboard handles clients without form support and forms declined without a decision. CLI --dry-run and MCP dryRun validate offline; report any non-success status without retrying."),
                new("measure", "Measure one query across repeats; CLI --param-set or MCP parameterSets, parameterSetFiles or matrix vary inputs. Each set runs on its own session with setup bound to that set; sets run in order and the first failure stops the run, keeping completed sets. Actual plans can report bounded cardinalityMismatches. Optional offline check: CLI --dry-run or MCP dryRun. Rules for rolled-back DML: engineGuidance.rollback."),
                new("compare", "Compare baseline/candidate measurements and observed rows; MCP parameterSets, parameterSetFiles or matrix use a session/setup per set. Read regression verdict/reasons separately from exit code. Actual plans can report bounded cardinalityMismatches. Optional offline check: CLI --dry-run or MCP dryRun. Rules for rolled-back DML: engineGuidance.rollback."),
                new("watch", "Poll a bounded query passing the static visible-effects check."),
                new("snapshot", "Capture or diff a named result."),
                new("targets", "List the configured target addresses with their protection and allowed operations (targets list). Offline."),
                new("plan", "Distill a saved execution plan offline."),
                new("artifact", "Read saved benchmark evidence offline; plan selection identifies the measured repetition and reports missing evidence. Paged agent output may include the next artifact read; use command help for selectors."),
                new("mcp", "Serve the Core tools to one MCP client over local stdio (mcp serve). File inputs require absolute paths under configured roots; UNC paths are rejected and reads are byte-bounded."),
            ],
            platforms.Select(detail => new SqlHarnessEngineSummary(TargetPlatformNames.Format(detail.Platform), detail.Summary)).ToArray(),
            limits,
            ["text", "json", "json-summary", "agent", "toon"],
            new SqlHarnessSafetyAnalysis(
                SqlSafetyAnalysis.AnalysisKind,
                SqlSafetyAnalysis.ContractVersion,
                SqlSafetyAnalysis.HiddenEffectsVerified,
                SqlSafetyAnalysis.ObjectAndPermissionStatus),
            // Per-command modes. "outputModes" above stays the global union; no command accepts
            // two of --json, --json-summary and --output together; a list without text needs one of its flags.
            OutputModesByCommand(),
            CompareContextPolicy(config.Compare),
            target,
            scoped?.ParameterTypes,
            scoped?.Guidance,
            MutationCapability(config.Mutations, dashboardReachable),
            OperationAnnotations: config.Journal.OperationAnnotations ? true : null);
    }

    private static Dictionary<string, IReadOnlyList<string>> OutputModesByCommand()
    {
        var map = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var command in new[] { "capabilities", "doctor" })
            map[command] = ["json"];
        map["artifact"] = ["json", "agent", "toon"];
        foreach (var command in new[] { "query", "snapshot", "plan" })
            map[command] = ["text", "json", "agent", "toon"];
        map["mutation"] = ["text", "json", "agent", "toon"];
        map["targets"] = ["text", "json"];
        foreach (var command in new[] { "measure", "compare" })
            map[command] = ["text", "json", "json-summary", "agent", "toon"];
        map["watch"] = ["text", "json", "agent", "toon", "ndjson"];
        return map;
    }
}