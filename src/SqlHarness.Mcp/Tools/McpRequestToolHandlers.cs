using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;

using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

using SqlHarness.Core;
using SqlHarness.Core.Mutations;

namespace SqlHarness.Mcp.Tools;

public sealed record McpRequestScopeArgument(string Profile, Dictionary<string, string> Vars);

/// <summary>Request-mode facade. Each target-dependent invocation parses and resolves one immutable scope.</summary>
public sealed class McpRequestToolHandlers(
    McpProcessContext process,
    IMcpClock? clock = null,
    CancellationToken hostShutdown = default,
    Func<McpScope, ISqlHarnessModule>? moduleFactory = null,
    IMutationBrokerClient? mutationBroker = null,
    string? mutationSessionKey = null,
    TextWriter? diagnosticLog = null)
{
    private static readonly JsonSerializerOptions ScopeJsonOptions = new(JsonSerializerDefaults.Web);
    internal McpMutationContinuations Continuations { get; init; } = new();
    private readonly IMcpClock _clock = clock ?? SystemMcpClock.Instance;
    private readonly Func<McpScope, ISqlHarnessModule> _moduleFactory = moduleFactory ?? (scope => process.Decorate(scope.CreateModule(process.CompareConfig, process.Config.Connection)));
    private readonly IMutationBrokerClient _mutationBroker = mutationBroker ?? UnavailableMutationBrokerClient.Instance;
    private readonly string _mutationSessionKey = mutationSessionKey ?? "mcp:" + Guid.NewGuid().ToString("N");

    public Task<CallToolResult> CapabilitiesAsync(RequestContext<CallToolRequestParams> ctx,
        [Description(McpToolCatalog.IncludeDiagnosticsDescription)] bool includeDiagnostics = false,
        [Description(McpToolCatalog.InputRootCursorDescription)] int inputRootCursor = 0,
        CancellationToken ct = default) => TargetFreeAsync("sqlharness_capabilities", ctx, ct, token =>
    {
        ThrowUnknown(ctx, ["includeDiagnostics", "inputRootCursor"]);
        return Task.FromResult(new SqlHarnessOutcome(SqlHarnessExitCode.Success,
            McpOperationMapper.BuildCapabilities(process, includeDiagnostics, inputRootCursor), null));
    });

    public Task<CallToolResult> QueryAsync(RequestContext<CallToolRequestParams> ctx,
        [Description("Request target.")] McpRequestScopeArgument target,
        [Description("Inline SQL, at most 1 MiB.")] string? sql = null,
        [Description("SQL file under an operator input root.")] string? file = null,
        [Description(McpToolCatalog.ParametersDescription)] McpParameterArgument[]? parameters = null,
        [Description(McpToolCatalog.ReadOnlyTimeoutDescription)] int? timeout = null,
        [Description("Presentation row cap 0..500.")] int maxRows = 50,
        [Description("Result text: 4096..1048576 bytes; default 65536; capped by process limit.")] int? maxResultBytes = null,
        [Description(McpToolCatalog.CellCharactersDescription)] int? maxCellChars = null,
        [Description("Seconds 1..86400; may only lower the process limit.")] int? maxOperationSeconds = null,
        [Description(McpToolCatalog.ResultSetOrdinalsDescription), MaxLength(64)] int[]? resultSetOrdinals = null,
        [Description("Validate offline without executing SQL. Missing SQL parameters are reported by name.")] bool dryRun = false,
        CancellationToken ct = default,
        [Description(McpToolCatalog.OperationLabelDescription)] string? label = null,
        [Description(McpToolCatalog.OperationKeepDescription)] bool? keep = null) =>
        Invoke(ctx, "sqlharness_query", target, ["target", "sql", "file", "parameters", "timeout", "maxRows", "maxResultBytes", "maxCellChars", "maxOperationSeconds", "resultSetOrdinals", "dryRun"], handler => handler.QueryAsync(ctx, sql, file, parameters, timeout, maxRows, maxResultBytes, maxCellChars, maxOperationSeconds, resultSetOrdinals, dryRun, ct, label, keep));

    public Task<CallToolResult> MutationAsync(RequestContext<CallToolRequestParams> ctx,
        [Description("Request target.")] McpRequestScopeArgument target,
        [Description("Inline SQL, at most 1 MiB. Exactly one of sql or file.")] string? sql = null,
        [Description("SQL file under an operator input root.")] string? file = null,
        [Description(McpToolCatalog.ParametersDescription)] McpParameterArgument[]? parameters = null,
        [Description("1..300s; omit for config.")] int? timeout = null,
        [Description("Presentation row cap 0..500.")] int maxRows = 50,
        [Description("Database name this change is intended for.")] string? expectDatabase = null,
        [Description("Result text: 4096..1048576 bytes; default 65536; capped by process limit.")] int? maxResultBytes = null,
        [Description(McpToolCatalog.CellCharactersDescription)] int? maxCellChars = null,
        [Description("Seconds 1..86400; may only lower the process limit.")] int? maxOperationSeconds = null,
        [Description("Offline validation only; no execution or approval request.")] bool dryRun = false,
        CancellationToken ct = default) =>
        Invoke(ctx, "sqlharness_mutation", target,
            ["target", "sql", "file", "parameters", "timeout", "maxRows", "expectDatabase", "maxResultBytes", "maxCellChars", "maxOperationSeconds", "dryRun"],
            handler => handler.MutationAsync(ctx, sql, file, parameters, timeout, maxRows, expectDatabase, maxResultBytes, maxCellChars, maxOperationSeconds, dryRun, ct));

    public Task<CallToolResult> MeasureAsync(RequestContext<CallToolRequestParams> ctx,
        [Description("Query source: exactly one of inline sql or file.")] McpSqlSourceArgument query,
        [Description("Request target.")] McpRequestScopeArgument target,
        McpSqlSourceArgument? setup = null,
        [Description(McpToolCatalog.ParametersDescription)] McpParameterArgument[]? parameters = null,
        [Description(McpToolCatalog.ParameterSetFilesDescription), MinLength(1), MaxLength(32)] string[]? parameterSetFiles = null,
        [Description(McpToolCatalog.ParameterSetsDescription), MinLength(1), MaxLength(32)] McpParameterSetArgument[]? parameterSets = null,
        [Description(McpToolCatalog.MatrixDescription)] McpMatrixArgument? matrix = null,
        [Description("Repetitions 1..100.")] int repeat = 5,
        [Description(McpToolCatalog.ReadOnlyTimeoutDescription)] int? timeout = null,
        [Description("Result text: 4096..1048576 bytes; default 65536; capped by process limit.")] int? maxResultBytes = null,
        [Description(McpToolCatalog.CellCharactersDescription)] int? maxCellChars = null,
        [Description("Seconds 1..86400; may only lower the process limit.")] int? maxOperationSeconds = null,
        [Description("Validate offline without executing SQL. Missing SQL parameters are reported by name.")] bool dryRun = false,
        CancellationToken ct = default,
        [Description("Optional optimization subject; provide together with scope.")] string? subject = null,
        [Description("Optional optimization scope; provide together with subject.")] string? scope = null,
        [Description(McpToolCatalog.OperationLabelDescription)] string? label = null,
        [Description(McpToolCatalog.OperationKeepDescription)] bool? keep = null,
        [Description(McpToolCatalog.RollbackFlagDescription)] bool rollbackDml = false,
        [Description(McpToolCatalog.RollbackDatabaseDescription)] string? expectDatabase = null) =>
        Invoke(ctx, "sqlharness_measure", target, ["target", "query", "setup", "parameters", "parameterSets", "parameterSetFiles", "matrix", "repeat", "timeout", "maxResultBytes", "maxCellChars", "maxOperationSeconds", "dryRun", "subject", "scope", "rollbackDml", "expectDatabase"], handler => handler.MeasureAsync(ctx, query, setup, parameters, parameterSetFiles, parameterSets, matrix, repeat, timeout, maxResultBytes, maxCellChars, maxOperationSeconds, dryRun, ct, subject, scope, label, keep, rollbackDml, expectDatabase));

    public Task<CallToolResult> CompareAsync(RequestContext<CallToolRequestParams> ctx,
        [Description("Baseline source.")] McpSqlSourceArgument baseline,
        [Description("Candidate source.")] McpSqlSourceArgument candidate,
        [Description("Request target.")] McpRequestScopeArgument target,
        [Description("Short stable identifier for the SQL being optimized.")] string subject,
        [Description("SQL fragment under test, or exactly 'whole' for the full query.")] string scope,
        McpSqlSourceArgument? setup = null,
        [Description(McpToolCatalog.ParametersDescription)] McpParameterArgument[]? parameters = null,
        [Description("Repetitions 1..100.")] int repeat = 5,
        [Description(McpToolCatalog.ReadOnlyTimeoutDescription)] int? timeout = null,
        [Description("Result comparison mode.")][AllowedValues("ordered", "multiset", "set", "off")] string compareResults = "ordered",
        [Description(McpToolCatalog.MatrixDescription)] McpMatrixArgument? matrix = null,
        [Description(McpToolCatalog.ParameterSetsDescription), MinLength(1), MaxLength(32)] McpParameterSetArgument[]? parameterSets = null,
        [Description(McpToolCatalog.ParameterSetFilesDescription), MinLength(1), MaxLength(32)] string[]? parameterSetFiles = null,
        [Description("Require matching allowNull; otherwise reported separately. Invalid with compareResults off.")] bool compareNullability = false,
        [Description("Result text: 4096..1048576 bytes; default 65536; capped by process limit.")] int? maxResultBytes = null,
        [Description(McpToolCatalog.CellCharactersDescription)] int? maxCellChars = null,
        [Description("Seconds 1..86400; may only lower the process limit.")] int? maxOperationSeconds = null,
        [Description("Validate offline without executing SQL. Missing SQL parameters are reported by name.")] bool dryRun = false,
        CancellationToken ct = default,
        [Description(McpToolCatalog.OperationLabelDescription)] string? label = null,
        [Description(McpToolCatalog.OperationKeepDescription)] bool? keep = null,
        [Description(McpToolCatalog.RollbackFlagDescription)] bool rollbackDml = false,
        [Description(McpToolCatalog.RollbackDatabaseDescription)] string? expectDatabase = null) =>
        Invoke(ctx, "sqlharness_compare", target, ["target", "baseline", "candidate", "subject", "scope", "setup", "parameters", "repeat", "timeout", "compareResults", "matrix", "parameterSets", "parameterSetFiles", "compareNullability", "maxResultBytes", "maxCellChars", "maxOperationSeconds", "dryRun", "rollbackDml", "expectDatabase"], handler => handler.CompareAsync(ctx, baseline, candidate, subject, scope, setup, parameters, repeat, timeout, compareResults, matrix, parameterSets, parameterSetFiles, compareNullability, maxResultBytes, maxCellChars, maxOperationSeconds, dryRun, ct, label, keep, rollbackDml, expectDatabase));

    public Task<CallToolResult> CompareWithoutContextAsync(RequestContext<CallToolRequestParams> ctx,
        [Description("Baseline source.")] McpSqlSourceArgument baseline,
        [Description("Candidate source.")] McpSqlSourceArgument candidate,
        [Description("Request target.")] McpRequestScopeArgument target,
        McpSqlSourceArgument? setup = null,
        [Description(McpToolCatalog.ParametersDescription)] McpParameterArgument[]? parameters = null,
        int repeat = 5,
        [Description(McpToolCatalog.ReadOnlyTimeoutDescription)] int? timeout = null,
        [AllowedValues("ordered", "multiset", "set", "off")] string compareResults = "ordered",
        McpMatrixArgument? matrix = null,
        [MinLength(1), MaxLength(32)] McpParameterSetArgument[]? parameterSets = null,
        [MinLength(1), MaxLength(32)] string[]? parameterSetFiles = null,
        bool compareNullability = false,
        int? maxResultBytes = null,
        [Description(McpToolCatalog.CellCharactersDescription)] int? maxCellChars = null,
        int? maxOperationSeconds = null,
        bool dryRun = false,
        CancellationToken ct = default,
        [Description(McpToolCatalog.OperationLabelDescription)] string? label = null,
        [Description(McpToolCatalog.OperationKeepDescription)] bool? keep = null,
        [Description(McpToolCatalog.RollbackFlagDescription)] bool rollbackDml = false,
        [Description(McpToolCatalog.RollbackDatabaseDescription)] string? expectDatabase = null) =>
        Invoke(ctx, "sqlharness_compare", target, ["target", "baseline", "candidate", "setup", "parameters", "repeat", "timeout", "compareResults", "matrix", "parameterSets", "parameterSetFiles", "compareNullability", "maxResultBytes", "maxCellChars", "maxOperationSeconds", "dryRun", "rollbackDml", "expectDatabase"], handler => handler.CompareWithoutContextAsync(ctx, baseline, candidate, setup, parameters, repeat, timeout, compareResults, matrix, parameterSets, parameterSetFiles, compareNullability, maxResultBytes, maxCellChars, maxOperationSeconds, dryRun, ct, label, keep, rollbackDml, expectDatabase));

    public Task<CallToolResult> WatchAsync(RequestContext<CallToolRequestParams> ctx,
        [Description("Request target.")] McpRequestScopeArgument target,
        [Description("Inline SQL, at most 1 MiB.")] string? sql = null,
        [Description("SQL file under an operator input root.")] string? file = null,
        [Description(McpToolCatalog.ParametersDescription)] McpParameterArgument[]? parameters = null,
        [Description("1..300s; omit for config.")] int? timeout = null,
        [Description("Presentation row cap 0..500.")] int maxRows = 50,
        [Description("Stop predicate on the first row.")] string? until = null,
        [Description("Stop after N unchanged polls.")] int? untilUnchanged = null,
        [Description("Poll interval.")] string? interval = null,
        [Description("Maximum watch time.")] string? maxDuration = null,
        [Description("Result text: 4096..1048576 bytes; default 65536; capped by process limit.")] int? maxResultBytes = null,
        [Description(McpToolCatalog.CellCharactersDescription)] int? maxCellChars = null,
        [Description("Time budget.")] int? maxOperationSeconds = null,
        CancellationToken ct = default,
        [Description(McpToolCatalog.OperationLabelDescription)] string? label = null,
        [Description(McpToolCatalog.OperationKeepDescription)] bool? keep = null) =>
        Invoke(ctx, "sqlharness_watch", target, ["target", "sql", "file", "parameters", "timeout", "maxRows", "until", "untilUnchanged", "interval", "maxDuration", "maxResultBytes", "maxCellChars", "maxOperationSeconds"], handler => handler.WatchAsync(ctx, sql, file, parameters, timeout, maxRows, until, untilUnchanged, interval, maxDuration, maxResultBytes, maxCellChars, maxOperationSeconds, ct, label, keep));

    public Task<CallToolResult> SnapshotAsync(RequestContext<CallToolRequestParams> ctx,
        [Description("capture stores (never overwrites); diff compares without printing cell values.")][AllowedValues("capture", "diff")] string action,
        [Description("Snapshot label.")] string name,
        [Description("Request target.")] McpRequestScopeArgument target,
        [Description("Inline SQL.")] string? sql = null,
        [Description("SQL file under an operator input root.")] string? file = null,
        [Description(McpToolCatalog.ParametersDescription)] McpParameterArgument[]? parameters = null,
        [Description("1..300s; omit for config.")] int? timeout = null,
        [Description("Presentation row cap.")] int maxRows = 50,
        [Description("Result text: 4096..1048576 bytes; default 65536; capped by process limit.")] int? maxResultBytes = null,
        [Description(McpToolCatalog.CellCharactersDescription)] int? maxCellChars = null,
        [Description("Time budget.")] int? maxOperationSeconds = null,
        CancellationToken ct = default,
        [Description(McpToolCatalog.OperationLabelDescription)] string? label = null,
        [Description(McpToolCatalog.OperationKeepDescription)] bool? keep = null) =>
        Invoke(ctx, "sqlharness_snapshot", target, ["target", "action", "name", "sql", "file", "parameters", "timeout", "maxRows", "maxResultBytes", "maxCellChars", "maxOperationSeconds"], handler => handler.SnapshotAsync(ctx, action, name, sql, file, parameters, timeout, maxRows, maxResultBytes, maxCellChars, maxOperationSeconds, ct, label, keep));

    public Task<CallToolResult> PlanAsync(RequestContext<CallToolRequestParams> ctx,
        [Description("Inline plan document.")] string? content = null,
        [Description("Plan file under an operator input root.")] string? file = null,
        [Description("includeText (default true) returns bounded statement text and predicates; false returns metadata only.")] bool includeText = true,
        [Description(McpToolCatalog.CellCharactersDescription)] int? maxCellChars = null,
        CancellationToken ct = default) => TargetFreeAsync("sqlharness_plan", ctx, ct, async token =>
        {
            ThrowUnknown(ctx, ["content", "file", "includeText", "maxCellChars"]);
            var operation = await McpOperationMapper.MapPlanAsync(process.InputRoots, content, file, token);
            var outcome = await process.CreateModule().ExecuteAsync(operation, token);
            return outcome.ExitCode == SqlHarnessExitCode.Success
                ? outcome with { Report = McpPlanTextPolicy.Apply(outcome.Report, includeText) }
                : outcome;
        }, maxCellChars);

    public Task<CallToolResult> ArtifactAsync(RequestContext<CallToolRequestParams> ctx,
        [Description("Saved artifact ID.")] string id,
        [Description(McpToolCatalog.ArtifactSectionDescription)][AllowedValues("summary", "metrics", "operators", "statements", "statement-summary", "matrix-cells", "plan")] string section,
        [Description("Request target.")] McpRequestScopeArgument target,
        [Description(McpToolCatalog.ArtifactCursorDescription)] int? cursor = null,
        [Description(McpToolCatalog.ArtifactVariantDescription)]
        string? variant = null,
        [Description(McpToolCatalog.ArtifactStatementDescription)] int statement = 0,
        [Description(McpToolCatalog.ArtifactParameterSetDescription)] string? parameterSet = null,
        [Description(McpToolCatalog.ArtifactRepetitionDescription)] int? repetition = null,
        [Description("Include plan text and predicates.")] bool includeText = false,
        [Description(McpToolCatalog.CellCharactersDescription)] int? maxCellChars = null,
        [Description("Result byte budget (4096..1048576; process-capped).")]
        [Range(McpLimits.MinCallToolResultBudgetBytes, McpLimits.MaxCallToolResultBudgetBytes)] int? maxResultBytes = null,
        [Description(McpToolCatalog.ArtifactPageSizeDescription)][Range(1, ArtifactReader.MaxPageSourceItems)] int? pageSize = null,
        CancellationToken ct = default) =>
        Invoke(ctx, "sqlharness_artifact", target, ["target", "id", "section", "cursor", "variant", "statement", "parameterSet", "repetition", "includeText", "maxCellChars", "maxResultBytes", "pageSize"], handler => handler.ArtifactAsync(ctx, id, section, cursor, variant, statement, parameterSet, repetition, includeText, maxCellChars, maxResultBytes, pageSize, ct));

    public Task<CallToolResult> AnnotateAsync(RequestContext<CallToolRequestParams> ctx,
        [Description("One to twenty journal operation references to annotate.")]
        [MinLength(1), MaxLength(20)] AnnotationItemArgument[] items,
        [Description("Response detail: receipt (default) or full, which includes resulting labels.")]
        [AllowedValues("receipt", "full")]
        string responseDetail = "receipt",
        [Description("Maximum result bytes, 4096..1048576, capped by the process limit.")]
        [Range(McpLimits.MinCallToolResultBudgetBytes, McpLimits.MaxCallToolResultBudgetBytes)]
        int? maxResultBytes = null,
        CancellationToken ct = default)
    {
        ThrowUnknown(ctx, ["items", "responseDetail", "maxResultBytes", "target"]);
        if (!process.Config.Journal.OperationAnnotations)
            return Task.FromResult(Failure("Operation annotations are disabled.", "sqlharness_annotate", process.MaxResultBytes));

        McpResultBudget budget;
        try { budget = McpResultBudget.Resolve(process.MaxResultBytes, maxResultBytes); }
        catch (ArgumentOutOfRangeException exception)
        { return Task.FromResult(Failure(exception.Message, "sqlharness_annotate", process.MaxResultBytes)); }

        return RunAsync("sqlharness_annotate", ctx, ct, async token =>
        {
            var metadata = McpCallMetadata.Read(ctx?.Params?.Meta);
            return await process.CreateModule().ExecuteAsync(new SqlHarnessAnnotationOperation(async annotationToken =>
            {
                var matchingOn = AnnotateHandler.LoadMatchingFlag(SqlHarnessPaths.ConfigFile);
                var annotated = await AnnotateHandler.ApplyForToolAsync(SqlHarnessPaths.ActivityDatabase,
                    _mutationSessionKey, metadata?.SessionId, items, matchingOn, annotationToken, budget, responseDetail,
                    process.MaxResultBytes);
                return new SqlHarnessOutcome(SqlHarnessExitCode.Success, annotated, null);
            }), token);
        }, resolvedBudget: budget);
    }

    private Task<CallToolResult> Invoke(RequestContext<CallToolRequestParams> ctx, string command, McpRequestScopeArgument target,
        string[] knownArguments,
        Func<McpToolHandlers, Task<CallToolResult>> invoke)
    {
        if (process.Config.Journal.OperationAnnotations &&
            (command is "sqlharness_query" or "sqlharness_measure" or "sqlharness_compare" or "sqlharness_watch" or "sqlharness_snapshot"))
            knownArguments = [.. knownArguments, "label", "keep"];
        if (FindUnknown(ctx, knownArguments) is { } unknown)
            return Task.FromResult(Failure(unknown.Message, command, process.MaxResultBytes));

        McpScope scope;
        try
        {
            scope = process.ResolveScope(ParseTarget(ctx, target));
        }
        catch (McpStartupException exception) when (exception.ExposeSafeMessage)
        {
            return Task.FromResult(Failure(exception.Message, command, process.MaxResultBytes));
        }
        catch (Exception exception) when (exception is McpStartupException or McpMappingException)
        {
            return Task.FromResult(Failure("The MCP request scope is invalid.", command, process.MaxResultBytes));
        }
        var handlers = new McpToolHandlers(scope, _moduleFactory(scope), _clock, hostShutdown, acceptRequestScope: true,
            compareConfig: process.CompareConfig, mutationBroker: _mutationBroker, mutationSessionKey: _mutationSessionKey,
            operationAnnotationsEnabled: process.Config.Journal.OperationAnnotations,
            defaultExecutionTimeoutSeconds: process.Config.Execution.DefaultTimeoutSeconds,
            diagnosticLog: diagnosticLog)
        { Continuations = Continuations };
        return invoke(handlers);
    }

    private Task<CallToolResult> TargetFreeAsync(string command, RequestContext<CallToolRequestParams>? context, CancellationToken ct,
        Func<CancellationToken, Task<SqlHarnessOutcome>> run, int? maxCellChars = null) => RunAsync(command, context, ct, run, maxCellChars);

    private async Task<CallToolResult> RunAsync(string command, RequestContext<CallToolRequestParams>? context, CancellationToken ct,
        Func<CancellationToken, Task<SqlHarnessOutcome>> run, int? maxCellChars = null, McpResultBudget? resolvedBudget = null)
    {
        McpResultBudget budget;
        try
        {
            budget = resolvedBudget ?? McpResultBudget.Resolve(process.MaxResultBytes, null, maxCellChars, McpLimits.MaxCellCharactersLimit);
            budget.Validate();
        }
        catch (ArgumentOutOfRangeException exception)
        {
            var message = exception.ParamName == "callMaximumCellCharacters"
                ? exception.Message
                : "The requested budget is invalid.";
            return Failure(message, command, process.MaxResultBytes);
        }
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, hostShutdown);
            using var reason = McpCallRegistry.Track(linked, ct, hostShutdown, McpCallMetadata.Read(context?.Params?.Meta));
            linked.CancelAfter(TimeSpan.FromSeconds(process.MaxOperationSeconds));
            var outcome = await run(linked.Token);
            // Same rule as RunDbAsync: a non-success outcome under a cancelled token is a cancellation.
            linked.Token.ThrowIfCancellationRequested();
            return await McpResultAdapter.AdaptAndCompleteAsync(outcome, command, budget);
        }
        catch (OperationCanceledException) { return McpCallOutcome.CancelledResult(command, budget); }
        catch (Exception exception) when (exception is McpMappingException or McpInputException or ParameterSetFileException)
        { return McpResultAdapter.Adapt(new SqlHarnessOutcome(SqlHarnessExitCode.Safety, null, exception.Message), command, budget); }
        catch (Exception) { return McpResultAdapter.Adapt(new SqlHarnessOutcome(SqlHarnessExitCode.Safety, null, McpAgentError.InternalMessage, Error: McpAgentError.InternalOutcomeError()), command, budget); }
    }

    private static McpRequestScope ParseTarget(RequestContext<CallToolRequestParams> ctx, McpRequestScopeArgument target)
    {
        JsonElement json;
        if (ctx?.Params?.Arguments?.TryGetValue("target", out var raw) == true && raw is JsonElement element)
            json = element;
        else
            json = JsonSerializer.SerializeToElement(target, ScopeJsonOptions);
        if (json.ValueKind != JsonValueKind.Object)
            throw new McpMappingException("The MCP request scope is invalid.");
        string? profile = null;
        Dictionary<string, string>? vars = null;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in json.EnumerateObject())
        {
            if (!seen.Add(property.Name)) throw new McpMappingException("The MCP request scope is invalid.");
            if (string.Equals(property.Name, "profile", StringComparison.Ordinal))
            {
                if (property.Value.ValueKind != JsonValueKind.String) throw new McpMappingException("The MCP request scope is invalid.");
                profile = property.Value.GetString();
            }
            else if (string.Equals(property.Name, "vars", StringComparison.Ordinal))
            {
                if (property.Value.ValueKind != JsonValueKind.Object) throw new McpMappingException("The MCP request scope is invalid.");
                vars = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var variable in property.Value.EnumerateObject())
                {
                    if (!vars.TryAdd(variable.Name, variable.Value.ValueKind == JsonValueKind.String
                            ? variable.Value.GetString()! : throw new McpMappingException("The MCP request scope is invalid.")))
                        throw new McpMappingException("The MCP request scope is invalid.");
                }
            }
            else throw new McpMappingException("The MCP request scope is invalid.");
        }
        if (profile is null || vars is null) throw new McpMappingException("The MCP request scope is invalid.");
        return new McpRequestScope(profile, vars);
    }

    private static void ThrowUnknown(RequestContext<CallToolRequestParams> ctx, string[] known)
    {
        if (FindUnknown(ctx, known) is { } unknown)
            throw unknown;
    }

    private static McpMappingException? FindUnknown(RequestContext<CallToolRequestParams> ctx, string[] known)
    {
        foreach (var key in ctx?.Params?.Arguments?.Keys ?? [])
            if (!known.Contains(key, StringComparer.OrdinalIgnoreCase))
                return McpMappingException.UnknownArgument(key, known);
        return null;
    }

    private static CallToolResult Failure(string? message, string command, int maxBytes) => McpResultAdapter.Adapt(
        new SqlHarnessOutcome(SqlHarnessExitCode.Safety, null, string.IsNullOrWhiteSpace(message) ? "The tool failed without a safe error." : message),
        command, new McpResultBudget(maxBytes));

    private static CallToolResult InternalFailure(string command, int maxBytes) => McpResultAdapter.Adapt(
        new SqlHarnessOutcome(
            SqlHarnessExitCode.Safety,
            null,
            McpAgentError.InternalMessage,
            Error: McpAgentError.InternalOutcomeError()),
        command, new McpResultBudget(maxBytes));
}