using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

using Microsoft.Extensions.AI;

using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

using SqlHarness.Core;
using SqlHarness.Core.Mutations;
using SqlHarness.Core.Targets;

namespace SqlHarness.Mcp.Tools;

/// <summary>
/// Tool handlers. A target tool resolves its address against the current operator files, then maps its
/// arguments through <see cref="McpOperationMapper"/> onto existing Core operations, so Core safety
/// checks stay authoritative.
/// <see cref="RequestContext{T}"/> and <see cref="CancellationToken"/> are
/// SDK-injected (never part of the input schema); the context additionally
/// carries the raw argument keys so unknown properties are rejected here even
/// when the SDK binder only enforces them for scalar-only signatures.
/// Argument faults surface as failed results with safe text (input-path rejections echo only the caller's bounded, credential-filtered path and configured roots);
/// unexpected failures surface as a generic failed result. Every result goes
/// through <see cref="McpResultAdapter"/>, so success, controlled outcomes,
/// and failures all share the small budgeted agent envelope as both
/// structured content and JSON text.
///
/// Database tools (query, measure, compare, watch, snapshot) run
/// concurrently: each call gets its own per-call time budget (the process
/// maximum only lowered), which reaches Core as a linked deadline, and its own
/// cancellation, so cancelling one call never cancels another. Cancellation
/// propagates to Core on every path; a cancelled call reports a stable
/// cancelled result, never the natural watch deadline exit 7. Long calls send
/// throttled stage progress only when the client supplied a progress token,
/// without SQL, parameters, or rows. The host shutdown token is linked into
/// every execution, so closing the process (Ctrl+C/SIGTERM via the host token,
/// stdin EOF via the host's explicit EOF binding -- the SDK alone does not
/// propagate EOF) cancels every in-flight call, as does a protocol
/// cancellation for its own call: no hanging watch and sessions disposed by
/// Core.
/// </summary>
public sealed class McpToolHandlers(
    McpProcessContext process,
    IMcpClock? clock = null,
    CancellationToken hostShutdown = default,
    Func<McpScope, ISqlHarnessModule>? moduleFactory = null,
    IMutationBrokerClient? mutationBroker = null,
    string? mutationSessionKey = null,
    TextWriter? diagnosticLog = null)
{
    internal McpMutationContinuations Continuations { get; init; } = new();
    private readonly IMcpClock _clock = clock ?? SystemMcpClock.Instance;
    private readonly CancellationToken _hostShutdown = hostShutdown;
    private readonly Func<McpScope, ISqlHarnessModule> _moduleFactory = moduleFactory ?? process.CreateModule;
    private readonly IMutationBrokerClient _mutationBroker = mutationBroker ?? UnavailableMutationBrokerClient.Instance;
    private readonly string _mutationSessionKey = mutationSessionKey ?? process.MutationSessionKey;
    private readonly bool _operationAnnotationsEnabled = process.OperationAnnotations;
    private readonly TextWriter? _diagnosticLog = diagnosticLog;

    public Task<CallToolResult> CapabilitiesAsync(
        RequestContext<CallToolRequestParams> ctx,
        [Description("One address: describe only it and add its platform guidance and parameter types. Exclusive with platform.")]
        string? target = null,
        [Description("Describe the targets of one platform and add its guidance.")]
        [AllowedValues("sqlserver", "fabric", "postgres")]
        string? platform = null,
        [Description("Offset into targets; follow targetsNextCursor until it is null.")]
        int targetCursor = 0,
        [Description(McpToolCatalog.IncludeDiagnosticsDescription)]
        bool includeDiagnostics = false,
        [Description(McpToolCatalog.InputRootCursorDescription)]
        int inputRootCursor = 0,
        CancellationToken ct = default) =>
        RunAsync("sqlharness_capabilities", ctx, _ =>
        {
            ThrowIfUnknown(ctx, ["target", "platform", "targetCursor", "includeDiagnostics", "inputRootCursor"]);
            return Task.FromResult(new SqlHarnessOutcome(
                SqlHarnessExitCode.Success,
                McpOperationMapper.BuildCapabilities(process, includeDiagnostics, inputRootCursor, target, platform, targetCursor),
                null));
        }, ct);

    public Task<CallToolResult> QueryAsync(
        RequestContext<CallToolRequestParams> ctx,
        [Description(McpToolCatalog.TargetDescription)]
        string target,
        [Description("Inline SQL, at most 1 MiB. Exactly one of sql or file.")]
        string? sql = null,
        [Description("SQL file under an operator input root. Exactly one of sql or file.")]
        string? file = null,
        [Description(McpToolCatalog.ParametersDescription)]
        McpParameterArgument[]? parameters = null,
        [Description(McpToolCatalog.ReadOnlyTimeoutDescription)]
        int? timeout = null,
        [Description("Presentation row cap 0..500.")]
        int maxRows = 50,
        [Description("Result text: 4096..1048576 bytes; default 65536; capped by process limit.")]
        int? maxResultBytes = null,
        [Description(McpToolCatalog.CellCharactersDescription)]
        int? maxCellChars = null,
        [Description("Seconds 1..86400; may only lower the process limit.")]
        int? maxOperationSeconds = null,
        [Description(McpToolCatalog.ResultSetOrdinalsDescription), MaxLength(64)]
        int[]? resultSetOrdinals = null,
        [Description("Validate offline without executing SQL. Missing SQL parameters are reported by name.")]
        bool dryRun = false,
        CancellationToken ct = default,
        [Description(McpToolCatalog.OperationLabelDescription)] string? label = null,
        [Description(McpToolCatalog.OperationKeepDescription)] bool? keep = null)
    {
        AgentQuerySelection? querySelection = null;
        return RunDbAsync("sqlharness_query", ctx, target, ["target", "sql", "file", "parameters", "timeout", "maxRows", "maxResultBytes", "maxCellChars", "maxOperationSeconds", "resultSetOrdinals", "dryRun", .. AnnotationArgumentNames()], maxResultBytes, maxCellChars, maxOperationSeconds, async (call, module, token, callBudget) =>
        {
            ValidateQueryResultSetOrdinals(resultSetOrdinals);
            var operation = await McpOperationMapper.MapQueryAsync(call, sql, file, parameters, timeout, maxRows, token, dryRun, call.Config.Execution.DefaultTimeoutSeconds, operationBudgetSeconds: OperationBudget(call, callBudget));
            var outcome = await module.ExecuteAsync(McpOperationAnnotations.Apply(operation, label, keep, _operationAnnotationsEnabled), token);
            if (resultSetOrdinals is null || outcome.ExitCode != SqlHarnessExitCode.Success)
                return outcome;
            if (outcome.Report is SqlHarnessDryRunReport)
                return outcome;
            if (outcome.Report is not SqlHarnessQueryReport query || query.ResultSets is null)
                return QuerySelectionFailure(outcome, "The successful query response did not contain result-set evidence.");

            var ordered = resultSetOrdinals.Order().ToArray();
            if (ordered.Any(ordinal => ordinal >= query.ResultSets.Count))
                return QuerySelectionFailure(outcome,
                    $"resultSetOrdinals values must be less than the source result-set count ({query.ResultSets.Count}).");
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(operation.Sql)));
            querySelection = new AgentQuerySelection(query.ResultSets.Count, ordered, hash);
            return outcome;
        }, ct, querySelection: () => querySelection);
    }

    private static SqlHarnessOutcome QuerySelectionFailure(SqlHarnessOutcome original, string message) =>
        new(SqlHarnessExitCode.Safety, null, message,
            EmissionReceipt: original.EmissionReceipt,
            Error: SqlHarnessError.From(SqlHarnessExitCode.Safety, message))
        {
            OperationRef = original.OperationRef,
            Journaled = original.Journaled,
            OperationRefEligible = original.OperationRefEligible,
            ParentOperationRef = original.ParentOperationRef,
            Coverage = original.Coverage,
        };

    public Task<CallToolResult> MutationAsync(
        RequestContext<CallToolRequestParams> ctx,
        [Description(McpToolCatalog.TargetDescription)]
        string target,
        [Description("Inline SQL, at most 1 MiB. Exactly one of sql or file.")]
        string? sql = null,
        [Description("SQL file under an operator input root. Exactly one of sql or file.")]
        string? file = null,
        [Description(McpToolCatalog.ScalarParametersDescription)]
        McpScalarParameterArgument[]? parameters = null,
        [Description("1..300s; omit for config.")]
        int? timeout = null,
        [Description("Presentation row cap 0..500.")]
        int maxRows = 50,
        [Description("Database name this change is intended for.")]
        string? expectDatabase = null,
        [Description("Result text: 4096..1048576 bytes; default 65536; capped by process limit.")]
        int? maxResultBytes = null,
        [Description(McpToolCatalog.CellCharactersDescription)]
        int? maxCellChars = null,
        [Description("Seconds 1..86400; may only lower the process limit.")]
        int? maxOperationSeconds = null,
        [Description("Offline validation only; no execution or approval request.")]
        bool dryRun = false,
        CancellationToken ct = default)
    {
        var startedAt = DateTimeOffset.UtcNow;
        return RunDbAsync("sqlharness_mutation", ctx, target, ["target", "sql", "file", "parameters", "timeout", "maxRows", "expectDatabase", "maxResultBytes", "maxCellChars", "maxOperationSeconds", "dryRun"], maxResultBytes, maxCellChars, maxOperationSeconds, async (call, module, token, callBudget) =>
        {
            var deadline = startedAt + callBudget;
            if (ctx?.Params?.RequestState is not null)
                return await ContinueMutationAsync(ctx, token);
            if (ctx?.Params?.InputResponses is { Count: > 0 })
                return new SqlHarnessOutcome(SqlHarnessExitCode.Safety, null, "Invalid mutation continuation.");
            var operation = await McpOperationMapper.MapMutationAsync(
                call, sql, file, parameters, timeout, maxRows, expectDatabase, _mutationSessionKey, token, dryRun, call.Config.Execution.DefaultTimeoutSeconds);
            var outcome = await module.ExecuteAsync(operation, token);
            if (dryRun || outcome.Report is not SqlHarnessMutationPrepared prepared)
                return outcome;

            var progress = new McpProgressReporter(_clock);
            using var progressCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
            var progressTask = ReportApprovalProgressAsync(ctx, progress, progressCancellation.Token);
            MutationBrokerResult brokerResult;
            try
            {
                var request = prepared.Request with { OperationRef = outcome.Journaled ? outcome.OperationRef : null };
                if (ctx?.Server.ClientCapabilities?.Elicitation?.Form is not null)
                    brokerResult = _mutationBroker is IMcpMutationBrokerClient mcpBroker
                        ? await SubmitMcpMutationAsync(ctx, mcpBroker, request, outcome, call.ResolvedTarget.Protection, deadline, token)
                        : new MutationBrokerResult(MutationStatus.Unavailable, "MCP approval is unavailable.", null);
                else
                    brokerResult = await _mutationBroker.SubmitAsync(request, progress: null, token);
            }
            finally
            {
                await progressCancellation.CancelAsync();
                await progressTask.ConfigureAwait(false);
            }

            return MutationOutcome(brokerResult, outcome);
        }, ct);
    }

    internal static readonly TimeSpan FastCancelFallbackThreshold = TimeSpan.FromMilliseconds(500);

    private async Task<MutationBrokerResult> SubmitMcpMutationAsync(RequestContext<CallToolRequestParams> ctx,
        IMcpMutationBrokerClient broker, MutationRequest request, SqlHarnessOutcome outcome,
        TargetProtection protection, DateTimeOffset deadline, CancellationToken token)
    {
        var begin = await broker.BeginAsync(request, deadline, token);
        if (begin.Result is not null) return begin.Result;
        var review = begin.Review ?? throw new InvalidOperationException("Missing mutation review.");
        ElicitRequestParams prompt;
        try
        {
            var environment = review.Environment;
            var warning = MutationPolicyResolver.IsProtected(environment, protection) ||
                environment.Equals("unknown", StringComparison.OrdinalIgnoreCase);
            var change = review.Request.Tier switch
            {
                "dml" => "Data change",
                "schema" => "Schema change",
                "privilege" => "Permission change",
                "opaque" => "Unclassified SQL",
                _ => review.Request.Tier,
            };
            var target = review.Request;
            var message = $"{(warning ? "WARNING: " : "")}[{environment}] {change} approval\n\nDatabase: {target.Database}\nServer: {target.Server}\nTarget: {TargetAddress.Format(target.Profile, target.Vars)}\n";
            if (target.Parameters.Count > 0)
                message += $"\nParameters:\n{System.Text.Json.JsonSerializer.Serialize(target.Parameters)}\n";

            prompt = new ElicitRequestParams
            {
                Message = $"{message}\nSQL:\n{target.Sql}",
                RequestedSchema = new ElicitRequestParams.RequestSchema
                {
                    Properties = new Dictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>
                    {
                        ["decision"] = new ElicitRequestParams.UntitledSingleSelectEnumSchema { Enum = ["approve", "deny"] },
                    },
                    Required = ["decision"],
                },
            };
            if (ctx.Server.IsMrtrSupported)
            {
                var state = Continuations.Add(ctx, broker, review, outcome, deadline, _clock.UtcNow, _hostShutdown, token);
                throw new InputRequiredException(new Dictionary<string, InputRequest> { ["approval"] = InputRequest.ForElicitation(prompt) }, state);
            }
        }
        catch (InputRequiredException) { throw; }
        catch
        {
            await CancelReservationAsync(broker, review.Handle);
            throw;
        }
        var promptedAt = _clock.UtcNow;
        ElicitResult answer;
        try { answer = await ctx.Server.ElicitAsync(prompt, token); }
        catch
        {
            await CancelReservationAsync(broker, review.Handle);
            throw;
        }
        var elapsed = _clock.UtcNow - promptedAt;
        var handoff = ShouldHandoffToDashboard(answer, explicitCancelAction: answer?.Action == "cancel", elapsed);
        var diagnostic = DescribeDirectApprovalResponse(ctx, answer, elapsed);
        return await DecideMutationAsync(broker, review.Handle, answer, handoff, diagnostic, token);
    }

    private async Task<SqlHarnessOutcome> ContinueMutationAsync(RequestContext<CallToolRequestParams> ctx, CancellationToken token)
    {
        var pending = Continuations.Take(ctx);
        if (pending is null)
            return Continuations.TakeExpired(ctx) is { } expired
                ? ApprovalExpired(expired.Outcome)
                : new SqlHarnessOutcome(SqlHarnessExitCode.Safety, null, "Invalid mutation continuation.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, _hostShutdown);
        var remaining = pending.Deadline - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero)
        {
            await CancelReservationAsync(pending.Broker, pending.Review.Handle);
            return ApprovalExpired(pending.Outcome);
        }
        var elapsed = _clock.UtcNow - pending.PromptedAt;
        ElicitResult? answer = null;
        InputResponse? approvalResponse = null;
        var hasApproval = ctx.Params?.InputResponses?.TryGetValue("approval", out approvalResponse) == true;
        try
        {
            if (hasApproval && approvalResponse is not null)
                answer = approvalResponse.Deserialize(InputResponse.ElicitResultJsonTypeInfo);
        }
        catch (System.Text.Json.JsonException)
        {
            WriteDiagnostic($"mutation elicitation json-error ({DescribeMrtrApprovalResponse(ctx, hasApproval, approvalResponse, null, elapsed)})");
            await CancelReservationAsync(pending.Broker, pending.Review.Handle);
            return new SqlHarnessOutcome(SqlHarnessExitCode.Safety, null, "Invalid mutation approval response.");
        }
        // The dashboard owns the approval timer. After approval, the handoff waits for execution
        // using the original operation budget, even if the approval window closes meanwhile.
        var handoff = ShouldHandoffToDashboard(answer, HasExplicitCancelAction(approvalResponse), elapsed);
        var waitUntil = handoff ? pending.OperationDeadline : pending.Deadline;
        var wait = waitUntil - DateTimeOffset.UtcNow;
        deadline.CancelAfter(wait > TimeSpan.Zero ? wait : TimeSpan.Zero);
        var diagnostic = DescribeMrtrApprovalResponse(ctx, hasApproval, approvalResponse, answer, elapsed);
        var result = await DecideMutationAsync(pending.Broker, pending.Review.Handle, answer, handoff, diagnostic, deadline.Token);
        return MutationOutcome(result, pending.Outcome);
    }

    private static async Task CancelReservationAsync(IMcpMutationBrokerClient broker, string handle)
    {
        try { await broker.CancelAsync(handle, CancellationToken.None); }
        catch (Exception) { }
    }

    private static bool IsDeclinedForm(ElicitResult? answer) =>
        answer is { Action: "decline", Content: null or { Count: 0 } };

    private static bool ShouldHandoffToDashboard(ElicitResult? answer, bool explicitCancelAction, TimeSpan elapsed) =>
        IsDeclinedForm(answer) ||
        (explicitCancelAction &&
         answer is { Action: "cancel", Content: null or { Count: 0 } } &&
         elapsed < FastCancelFallbackThreshold);

    private static bool HasExplicitCancelAction(InputResponse? approvalResponse) =>
        approvalResponse is { RawValue.ValueKind: System.Text.Json.JsonValueKind.Object } &&
        approvalResponse.RawValue.TryGetProperty("action", out var action) &&
        action.ValueKind == System.Text.Json.JsonValueKind.String &&
        string.Equals(action.GetString(), "cancel", StringComparison.Ordinal);

    private async Task<MutationBrokerResult> DecideMutationAsync(IMcpMutationBrokerClient broker, string handle, ElicitResult? answer, bool handoff, string diagnostic, CancellationToken token)
    {
        if (!token.IsCancellationRequested && handoff)
        {
            WriteDiagnostic($"mutation elicitation handoff ({diagnostic})");
            try { return await broker.HandoffToDashboardAsync(handle, token); }
            catch (Exception) { return new MutationBrokerResult("outcome_unknown", "The dashboard handoff outcome is unknown.", null); }
        }
        if (answer?.Action != "accept" || answer.Content is null || !answer.Content.TryGetValue("decision", out var value) ||
            value.ValueKind != System.Text.Json.JsonValueKind.String || value.GetString() is not ("approve" or "deny"))
        {
            WriteDiagnostic($"mutation elicitation cancelled ({diagnostic})");
            var cancelled = await broker.CancelAsync(handle, CancellationToken.None);
            return cancelled.Status == "cancelled" && string.IsNullOrWhiteSpace(cancelled.Message)
                ? cancelled with { Message = $"Mutation approval was cancelled ({diagnostic})." }
                : cancelled;
        }
        if (token.IsCancellationRequested)
        {
            WriteDiagnostic($"mutation elicitation cancelled-after-token ({diagnostic})");
            return await broker.CancelAsync(handle, CancellationToken.None);
        }
        try { return await broker.DecideAsync(handle, value.GetString() == "approve", token); }
        catch (Exception) { return new MutationBrokerResult("outcome_unknown", "The decision outcome is unknown.", null); }
    }

    private void WriteDiagnostic(string message)
    {
        if (_diagnosticLog is null) return;
        lock (_diagnosticLog)
            _diagnosticLog.WriteLine($"sqlharness-mcp: {message}");
    }

    private static string DescribeDirectApprovalResponse(RequestContext<CallToolRequestParams> ctx, ElicitResult? answer, TimeSpan elapsed)
    {
        var protocol = SafeDiagnosticToken(ctx.Server?.NegotiatedProtocolVersion, "unknown");
        var parsedAction = SafeDiagnosticToken(answer?.Action, "null");
        var contentKeys = answer?.Content is { } content ? content.Count.ToString() : "null";
        return $"protocol={protocol}, mrtr=false, elapsedMs={(long)elapsed.TotalMilliseconds}, parsedAction={parsedAction}, contentKeys={contentKeys}";
    }

    private static string DescribeMrtrApprovalResponse(
        RequestContext<CallToolRequestParams> ctx,
        bool hasApproval,
        InputResponse? approvalResponse,
        ElicitResult? answer,
        TimeSpan elapsed)
    {
        var protocol = SafeDiagnosticToken(ctx.Server?.NegotiatedProtocolVersion, "unknown");
        var responseKeys = FormatDiagnosticKeys(ctx.Params?.InputResponses?.Keys);
        var parsedAction = SafeDiagnosticToken(answer?.Action, "null");
        var elapsedMs = (long)elapsed.TotalMilliseconds;
        if (!hasApproval || approvalResponse is null)
            return $"protocol={protocol}, mrtr=true, elapsedMs={elapsedMs}, hasApproval=false, responseKeys=[{responseKeys}], parsedAction={parsedAction}";

        var raw = approvalResponse.RawValue;
        if (raw.ValueKind != System.Text.Json.JsonValueKind.Object)
            return $"protocol={protocol}, mrtr=true, elapsedMs={elapsedMs}, hasApproval=true, responseKeys=[{responseKeys}], rawKind={raw.ValueKind}, parsedAction={parsedAction}";

        var rawKeys = new List<string>();
        var rawAction = "missing";
        var contentShape = "missing";
        foreach (var property in raw.EnumerateObject())
        {
            if (rawKeys.Count < 8)
                rawKeys.Add(SafeDiagnosticToken(property.Name, "<empty>"));
            if (string.Equals(property.Name, "action", StringComparison.Ordinal))
                rawAction = property.Value.ValueKind == System.Text.Json.JsonValueKind.String
                    ? SafeDiagnosticToken(property.Value.GetString(), "<empty>")
                    : $"<{property.Value.ValueKind}>";
            else if (string.Equals(property.Name, "content", StringComparison.Ordinal))
                contentShape = property.Value.ValueKind == System.Text.Json.JsonValueKind.Object
                    ? property.Value.EnumerateObject().Count().ToString()
                    : property.Value.ValueKind == System.Text.Json.JsonValueKind.Null ? "null" : $"<{property.Value.ValueKind}>";
        }
        return $"protocol={protocol}, mrtr=true, elapsedMs={elapsedMs}, hasApproval=true, responseKeys=[{responseKeys}], rawKind=Object, keys=[{string.Join(",", rawKeys)}], rawAction={rawAction}, contentKeys={contentShape}, parsedAction={parsedAction}";
    }

    private static string FormatDiagnosticKeys(IEnumerable<string>? keys)
    {
        if (keys is null) return string.Empty;
        return string.Join(",", keys.Take(8).Select(key => SafeDiagnosticToken(key, "<empty>")));
    }

    private static string SafeDiagnosticToken(string? value, string empty)
    {
        if (string.IsNullOrEmpty(value)) return empty;
        if (value.Length > 32) return "<redacted>";
        foreach (var ch in value)
        {
            if (ch is not ((>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '.' or '_' or '-'))
                return "<redacted>";
        }
        return value;
    }

    private static SqlHarnessOutcome ApprovalExpired(SqlHarnessOutcome prepared) =>
        MutationOutcome(new MutationBrokerResult(MutationStatus.Timeout,
            "The approval window closed before a decision arrived. No SQL was executed. Ask the operator before submitting the mutation again.", null),
            prepared);

    private static SqlHarnessOutcome MutationOutcome(MutationBrokerResult brokerResult, SqlHarnessOutcome outcome)
    {
        var status = IsMutationStatus(brokerResult.Status) ? brokerResult.Status : MutationStatus.Failed;
        brokerResult = brokerResult with { Status = status };
        var error = status == MutationStatus.Success ? null : new SqlHarnessError(status, "mutation", brokerResult.Message ?? status);
        return new SqlHarnessOutcome(MutationExitCode(status), brokerResult, brokerResult.Message, Error: error)
        {
            OperationRef = outcome.OperationRef,
            ParentOperationRef = outcome.ParentOperationRef,
        };
    }

    public Task<CallToolResult> MeasureAsync(
        RequestContext<CallToolRequestParams> ctx,
        [Description(McpToolCatalog.TargetDescription)]
        string target,
        [Description("Exactly one of sql/file.")]
        McpSqlSourceArgument query,
        [Description(McpToolCatalog.SetupDescription)]
        McpSqlSourceArgument? setup = null,
        [Description(McpToolCatalog.ParametersDescription)]
        McpParameterArgument[]? parameters = null,
        [Description(McpToolCatalog.ParameterSetFilesDescription)]
        [MinLength(1), MaxLength(32)] string[]? parameterSetFiles = null,
        [Description(McpToolCatalog.ParameterSetsDescription)]
        [MinLength(1), MaxLength(32)] McpParameterSetArgument[]? parameterSets = null,
        [Description(McpToolCatalog.MatrixDescription)]
        McpMatrixArgument? matrix = null,
        [Description("Repetitions 1..100.")]
        int repeat = 5,
        [Description(McpToolCatalog.ReadOnlyTimeoutDescription)]
        int? timeout = null,
        [Description("Result text: 4096..1048576 bytes; default 65536; capped by process limit.")]
        int? maxResultBytes = null,
        [Description(McpToolCatalog.CellCharactersDescription)]
        int? maxCellChars = null,
        [Description("Seconds 1..86400; may only lower the process limit.")]
        int? maxOperationSeconds = null,
        [Description("Validate offline without executing SQL. Missing SQL parameters are reported by name.")]
        bool dryRun = false,
        CancellationToken ct = default,
        [Description("Optional optimization subject; provide together with scope.")]
        string? subject = null,
        [Description("Optional optimization scope; provide together with subject.")]
        string? scope = null,
        [Description(McpToolCatalog.OperationLabelDescription)] string? label = null,
        [Description(McpToolCatalog.OperationKeepDescription)] bool? keep = null,
        [Description(McpToolCatalog.RollbackFlagDescription)] bool rollbackDml = false,
        [Description(McpToolCatalog.RollbackDatabaseDescription)] string? expectDatabase = null) =>
        RunDbAsync("sqlharness_measure", ctx, target, ["target", "query", "setup", "parameters", "parameterSets", "parameterSetFiles", "matrix", "repeat", "timeout", "maxResultBytes", "maxCellChars", "maxOperationSeconds", "dryRun", "subject", "scope", "rollbackDml", "expectDatabase", .. AnnotationArgumentNames()], maxResultBytes, maxCellChars, maxOperationSeconds, async (call, module, token, callBudget) =>
        {
            var operation = await McpOperationMapper.MapMeasureAsync(call, query, setup, parameters, parameterSetFiles, repeat, timeout, token, dryRun, parameterSets, matrix, subject, scope, call.Config.Execution.DefaultTimeoutSeconds, operationBudgetSeconds: OperationBudget(call, callBudget));
            var rollback = BenchmarkRollbackOptions(rollbackDml, expectDatabase);
            if (rollback is not null)
                operation = operation with { RollbackDml = rollback };
            return await module.ExecuteAsync(McpOperationAnnotations.Apply(operation, label, keep, _operationAnnotationsEnabled), token);
        }, ct);

    public Task<CallToolResult> CompareAsync(
        RequestContext<CallToolRequestParams> ctx,
        [Description(McpToolCatalog.TargetDescription)]
        string target,
        [Description("Exactly one of sql/file.")]
        McpSqlSourceArgument baseline,
        [Description("Exactly one of sql/file.")]
        McpSqlSourceArgument candidate,
        [Description("Short stable identifier for the SQL being optimized.")]
        string subject,
        [Description("SQL fragment under test, or exactly 'whole' for the full query.")]
        string scope,
        [Description(McpToolCatalog.SetupDescription)]
        McpSqlSourceArgument? setup = null,
        [Description(McpToolCatalog.ParametersDescription)]
        McpParameterArgument[]? parameters = null,
        [Description("Repetitions 1..100.")]
        int repeat = 5,
        [Description(McpToolCatalog.ReadOnlyTimeoutDescription)]
        int? timeout = null,
        [Description("Result comparison mode.")]
        [AllowedValues("ordered", "multiset", "set", "off")]
        string compareResults = "ordered",
        [Description(McpToolCatalog.MatrixDescription)]
        McpMatrixArgument? matrix = null,
        [Description(McpToolCatalog.ParameterSetsDescription), MinLength(1), MaxLength(32)]
        McpParameterSetArgument[]? parameterSets = null,
        [Description(McpToolCatalog.ParameterSetFilesDescription), MinLength(1), MaxLength(32)]
        string[]? parameterSetFiles = null,
        [Description("Require matching allowNull; otherwise reported separately. Invalid with compareResults off.")]
        bool compareNullability = false,
        [Description("Result text: 4096..1048576 bytes; default 65536; capped by process limit.")]
        int? maxResultBytes = null,
        [Description(McpToolCatalog.CellCharactersDescription)]
        int? maxCellChars = null,
        [Description("Seconds 1..86400; may only lower the process limit.")]
        int? maxOperationSeconds = null,
        [Description("Validate offline without executing SQL. Missing SQL parameters are reported by name.")]
        bool dryRun = false,
        CancellationToken ct = default,
        [Description(McpToolCatalog.OperationLabelDescription)] string? label = null,
        [Description(McpToolCatalog.OperationKeepDescription)] bool? keep = null,
        [Description(McpToolCatalog.RollbackFlagDescription)] bool rollbackDml = false,
        [Description(McpToolCatalog.RollbackDatabaseDescription)] string? expectDatabase = null) =>
        RunDbAsync("sqlharness_compare", ctx, target, ["target", "baseline", "candidate", "subject", "scope", "setup", "parameters", "parameterSets", "parameterSetFiles", "matrix", "repeat", "timeout", "compareResults", "compareNullability", "maxResultBytes", "maxCellChars", "maxOperationSeconds", "dryRun", "rollbackDml", "expectDatabase", .. AnnotationArgumentNames()], maxResultBytes, maxCellChars, maxOperationSeconds, async (call, module, token, callBudget) =>
        {
            var operation = await McpOperationMapper.MapCompareAsync(call, baseline, candidate, setup, parameters, repeat, timeout, compareResults, matrix, token, compareNullability, dryRun, parameterSets, parameterSetFiles, subject, scope, process.CompareConfig, call.Config.Execution.DefaultTimeoutSeconds, operationBudgetSeconds: OperationBudget(call, callBudget));
            operation = WithCompareRollbackOptions(ctx, operation, rollbackDml, expectDatabase, compareResults, compareNullability);
            return await module.ExecuteAsync(McpOperationAnnotations.Apply(operation, label, keep, _operationAnnotationsEnabled), token);
        }, ct);

    public Task<CallToolResult> CompareWithoutContextAsync(
        RequestContext<CallToolRequestParams> ctx,
        [Description(McpToolCatalog.TargetDescription)]
        string target,
        McpSqlSourceArgument baseline,
        McpSqlSourceArgument candidate,
        [Description(McpToolCatalog.SetupDescription)]
        McpSqlSourceArgument? setup = null,
        McpParameterArgument[]? parameters = null,
        int repeat = 5,
        [Description(McpToolCatalog.ReadOnlyTimeoutDescription)]
        int? timeout = null,
        [AllowedValues("ordered", "multiset", "set", "off")] string compareResults = "ordered",
        McpMatrixArgument? matrix = null,
        [MinLength(1), MaxLength(32)] McpParameterSetArgument[]? parameterSets = null,
        [MinLength(1), MaxLength(32)] string[]? parameterSetFiles = null,
        bool compareNullability = false,
        int? maxResultBytes = null,
        [Description(McpToolCatalog.CellCharactersDescription)]
        int? maxCellChars = null,
        int? maxOperationSeconds = null,
        bool dryRun = false,
        CancellationToken ct = default,
        [Description(McpToolCatalog.OperationLabelDescription)] string? label = null,
        [Description(McpToolCatalog.OperationKeepDescription)] bool? keep = null,
        [Description(McpToolCatalog.RollbackFlagDescription)] bool rollbackDml = false,
        [Description(McpToolCatalog.RollbackDatabaseDescription)] string? expectDatabase = null) =>
        RunDbAsync("sqlharness_compare", ctx, target, ["target", "baseline", "candidate", "setup", "parameters", "parameterSets", "parameterSetFiles", "matrix", "repeat", "timeout", "compareResults", "compareNullability", "maxResultBytes", "maxCellChars", "maxOperationSeconds", "dryRun", "rollbackDml", "expectDatabase", .. AnnotationArgumentNames()], maxResultBytes, maxCellChars, maxOperationSeconds, async (call, module, token, callBudget) =>
        {
            var operation = await McpOperationMapper.MapCompareAsync(call, baseline, candidate, setup, parameters, repeat, timeout, compareResults, matrix, token, compareNullability, dryRun, parameterSets, parameterSetFiles, compareConfig: new CompareConfig { RequireContext = false }, defaultTimeoutSeconds: call.Config.Execution.DefaultTimeoutSeconds, operationBudgetSeconds: OperationBudget(call, callBudget));
            operation = WithCompareRollbackOptions(ctx, operation, rollbackDml, expectDatabase, compareResults, compareNullability);
            return await module.ExecuteAsync(McpOperationAnnotations.Apply(operation, label, keep, _operationAnnotationsEnabled), token);
        }, ct);

    /// <summary>One SQL command can never outlast its operation, so a longer timeout is refused before connecting.</summary>
    private static int OperationBudget(McpScope call, TimeSpan callBudget) =>
        Math.Min((int)callBudget.TotalSeconds, call.ResolvedTarget.Policy?.MaxOperationSeconds ?? int.MaxValue);

    private SqlHarnessOperation WithCompareRollbackOptions(
        RequestContext<CallToolRequestParams> ctx, SqlHarnessOperation operation, bool rollbackDml,
        string? expectDatabase, string compareResults, bool compareNullability)
    {
        if (BenchmarkRollbackOptions(rollbackDml, expectDatabase) is not { } rollback)
            return operation;
        var explicitResultMode = ctx?.Params?.Arguments?.Keys.Any(
            key => key.Equals("compareResults", StringComparison.OrdinalIgnoreCase)) == true;
        if (operation is not SqlHarnessCompareOperation fixedCompare || compareNullability ||
            explicitResultMode && !compareResults.Equals("off", StringComparison.OrdinalIgnoreCase))
            throw new McpMappingException(RollbackBenchmarkPolicy.Restrictions);
        return fixedCompare with { RollbackDml = rollback };
    }

    private SqlHarnessRollbackDmlOptions? BenchmarkRollbackOptions(bool enabled, string? expectDatabase)
    {
        if (enabled)
            return new SqlHarnessRollbackDmlOptions(expectDatabase, _mutationBroker, _mutationSessionKey);
        if (expectDatabase is not null)
            throw new McpMappingException("expectDatabase requires rollbackDml on benchmarks.");
        return null;
    }

    public Task<CallToolResult> WatchAsync(
        RequestContext<CallToolRequestParams> ctx,
        [Description(McpToolCatalog.TargetDescription)]
        string target,
        [Description("Inline SQL, at most 1 MiB. Exactly one of sql or file.")]
        string? sql = null,
        [Description("SQL file under an operator input root. Exactly one of sql or file.")]
        string? file = null,
        [Description(McpToolCatalog.ParametersDescription)]
        McpParameterArgument[]? parameters = null,
        [Description("1..300s; omit for config.")]
        int? timeout = null,
        [Description("Presentation row cap 0..500.")]
        int maxRows = 50,
        [Description("Stop predicate on the first row. Exactly one of until or untilUnchanged.")]
        string? until = null,
        [Description("Stop after N unchanged polls. Exactly one of until or untilUnchanged; default 3.")]
        int? untilUnchanged = null,
        [Description("Poll interval like 30s (s/m/h suffix, at most 24h). Default 30s.")]
        string? interval = null,
        [Description("Maximum watch time like 15m (s/m/h suffix, at most 24h). Default 15m.")]
        string? maxDuration = null,
        [Description("Result text: 4096..1048576 bytes; default 65536; capped by process limit.")]
        int? maxResultBytes = null,
        [Description(McpToolCatalog.CellCharactersDescription)]
        int? maxCellChars = null,
        [Description("Seconds 1..86400; may only lower the process limit.")]
        int? maxOperationSeconds = null,
        CancellationToken ct = default,
        [Description(McpToolCatalog.OperationLabelDescription)] string? label = null,
        [Description(McpToolCatalog.OperationKeepDescription)] bool? keep = null) =>
        RunDbAsync("sqlharness_watch", ctx, target, ["target", "sql", "file", "parameters", "timeout", "maxRows", "until", "untilUnchanged", "interval", "maxDuration", "maxResultBytes", "maxCellChars", "maxOperationSeconds", .. AnnotationArgumentNames()], maxResultBytes, maxCellChars, maxOperationSeconds, async (call, module, token, remaining) =>
        {
            var operation = await McpOperationMapper.MapWatchAsync(call, sql, file, parameters, timeout, maxRows, until, untilUnchanged, interval, maxDuration, token, call.Config.Execution.DefaultTimeoutSeconds);
            operation = McpOperationAnnotations.Apply(operation, label, keep, _operationAnnotationsEnabled);
            // The watch deadline is bounded by the remaining request budget, so
            // a natural max-duration stop stays a controlled exit 7 inside it.
            if (operation.MaxDuration > remaining)
                operation = operation with { MaxDuration = remaining };
            return await module.ExecuteAsync(operation, token);
        }, ct);

    public Task<CallToolResult> SnapshotAsync(
        RequestContext<CallToolRequestParams> ctx,
        [Description(McpToolCatalog.TargetDescription)]
        string target,
        [Description("capture stores (never overwrites); diff compares without printing cell values.")]
        [AllowedValues("capture", "diff")]
        string action,
        [Description("Snapshot label matching ^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$.")]
        string name,
        [Description("Inline SQL, at most 1 MiB. Exactly one of sql or file.")]
        string? sql = null,
        [Description("SQL file under an operator input root. Exactly one of sql or file.")]
        string? file = null,
        [Description(McpToolCatalog.ParametersDescription)]
        McpParameterArgument[]? parameters = null,
        [Description("1..300s; omit for config.")]
        int? timeout = null,
        [Description("Presentation row cap 0..500.")]
        int maxRows = 50,
        [Description("Result text: 4096..1048576 bytes; default 65536; capped by process limit.")]
        int? maxResultBytes = null,
        [Description(McpToolCatalog.CellCharactersDescription)]
        int? maxCellChars = null,
        [Description("Seconds 1..86400; may only lower the process limit.")]
        int? maxOperationSeconds = null,
        CancellationToken ct = default,
        [Description(McpToolCatalog.OperationLabelDescription)] string? label = null,
        [Description(McpToolCatalog.OperationKeepDescription)] bool? keep = null) =>
        RunDbAsync("sqlharness_snapshot", ctx, target, ["target", "action", "name", "sql", "file", "parameters", "timeout", "maxRows", "maxResultBytes", "maxCellChars", "maxOperationSeconds", .. AnnotationArgumentNames()], maxResultBytes, maxCellChars, maxOperationSeconds, async (call, module, token, _) =>
        {
            var operation = await McpOperationMapper.MapSnapshotAsync(call, action, name, sql, file, parameters, timeout, maxRows, token, call.Config.Execution.DefaultTimeoutSeconds);
            return await module.ExecuteAsync(McpOperationAnnotations.Apply(operation, label, keep, _operationAnnotationsEnabled), token);
        }, ct);

    public Task<CallToolResult> PlanAsync(
        RequestContext<CallToolRequestParams> ctx,
        [Description("Inline plan document (Showplan XML or EXPLAIN JSON), at most 1 MiB. Exactly one of content or file.")]
        string? content = null,
        [Description("Plan file under an operator input root. Exactly one of content or file.")]
        string? file = null,
        [Description("includeText (default true) returns bounded statement text and predicates; false returns metadata only.")]
        bool includeText = true,
        [Description(McpToolCatalog.CellCharactersDescription)]
        int? maxCellChars = null,
        CancellationToken ct = default) =>
        RunAsync("sqlharness_plan", ctx, async token =>
        {
            ThrowIfUnknown(ctx, ["content", "file", "includeText", "maxCellChars"]);
            var outcome = await process.CreateModule().ExecuteAsync(await McpOperationMapper.MapPlanAsync(process.InputRoots, content, file, token), token);
            return outcome.ExitCode == SqlHarnessExitCode.Success
                ? outcome with { Report = McpPlanTextPolicy.Apply(outcome.Report, includeText) }
                : outcome;
        }, ct, maxCellChars);

    public Task<CallToolResult> ArtifactAsync(
        RequestContext<CallToolRequestParams> ctx,
        [Description(McpToolCatalog.TargetDescription)]
        string target,
        [Description("Saved artifact ID.")]
        string id,
        [Description(McpToolCatalog.ArtifactSectionDescription)]
        [AllowedValues("summary", "metrics", "operators", "statements", "statement-summary", "matrix-cells", "plan")]
        string section,
        [Description(McpToolCatalog.ArtifactCursorDescription)]
        int? cursor = null,
        [Description(McpToolCatalog.ArtifactVariantDescription)]
        string? variant = null,
        [Description(McpToolCatalog.ArtifactStatementDescription)]
        int statement = 0,
        [Description(McpToolCatalog.ArtifactParameterSetDescription)]
        string? parameterSet = null,
        [Description(McpToolCatalog.ArtifactRepetitionDescription)]
        int? repetition = null,
        [Description("Include plan text and predicates.")]
        bool includeText = false,
        [Description(McpToolCatalog.CellCharactersDescription)]
        int? maxCellChars = null,
        [Description("Result byte budget.")]
        [Range(McpLimits.MinCallToolResultBudgetBytes, McpLimits.MaxCallToolResultBudgetBytes)]
        int? maxResultBytes = null,
        [Description(McpToolCatalog.ArtifactPageSizeDescription)]
        [Range(1, ArtifactReader.MaxPageSourceItems)]
        int? pageSize = null,
        CancellationToken ct = default) =>
        ReadArtifactAsync(ctx, target, id, section, cursor, variant, statement, parameterSet, repetition, includeText,
            maxCellChars, maxResultBytes, pageSize, ct);

    private Task<CallToolResult> ReadArtifactAsync(RequestContext<CallToolRequestParams> ctx, string target, string id, string section,
        int? cursor, string? variant, int statement, string? parameterSet, int? repetition, bool includeText,
        int? maxCellChars, int? maxResultBytes, int? pageSize, CancellationToken ct)
    {
        McpResultBudget budget;
        try { budget = McpResultBudget.Resolve(process.MaxResultBytes, maxResultBytes, maxCellChars, McpLimits.MaxCellCharactersLimit); }
        catch (ArgumentOutOfRangeException exception)
        {
            return Task.FromResult(Fail(SqlHarnessExitCode.Safety, BudgetMessage(exception), "sqlharness_artifact"));
        }
        if (!TryResolve("sqlharness_artifact", ctx, target,
                ["target", "id", "section", "cursor", "variant", "statement", "parameterSet", "repetition", "includeText", "maxCellChars", "maxResultBytes", "pageSize"],
                budget, out var call, out var refused))
            return Task.FromResult(refused);
        return RunAsync("sqlharness_artifact", ctx, token => _moduleFactory(call).ExecuteAsync(
            McpOperationMapper.MapArtifactRead(call, id, section, cursor, variant, statement, parameterSet, repetition, includeText, pageSize), token),
            ct, maxCellChars, budget, call.Echo);
    }

    public Task<CallToolResult> AnnotateAsync(
        RequestContext<CallToolRequestParams> ctx,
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
        ThrowIfUnknown(ctx, ["items", "responseDetail", "maxResultBytes"]);
        if (!_operationAnnotationsEnabled)
            return Task.FromResult(Fail(SqlHarnessExitCode.Safety, "Operation annotations are disabled.", "sqlharness_annotate"));

        McpResultBudget budget;
        try
        {
            budget = McpResultBudget.Resolve(process.MaxResultBytes, maxResultBytes);
        }
        catch (ArgumentOutOfRangeException exception)
        {
            return Task.FromResult(Fail(SqlHarnessExitCode.Safety, exception.Message, "sqlharness_annotate"));
        }

        return RunAsync("sqlharness_annotate", ctx, async token =>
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
        }, ct, resolvedBudget: budget);
    }

    /// <summary>
    /// Rejects unknown argument keys before any mapping or execution. Keys
    /// compare case-insensitively (matching binder behavior); the rejection
    /// names the rejected field and lists supported names without echoing values.
    /// </summary>
    private static void ThrowIfUnknown(RequestContext<CallToolRequestParams> ctx, string[] known)
    {
        var keys = ctx?.Params?.Arguments?.Keys;
        if (keys is null)
            return;
        foreach (var key in keys)
        {
            var recognized = false;
            foreach (var name in known)
            {
                if (string.Equals(name, key, StringComparison.OrdinalIgnoreCase))
                {
                    recognized = true;
                    break;
                }
            }

            if (!recognized)
                throw McpMappingException.UnknownArgument(key, known);
        }
    }

    private string[] AnnotationArgumentNames() =>
        _operationAnnotationsEnabled ? McpToolCatalog.OperationAnnotationArguments : [];

    private static void ValidateQueryResultSetOrdinals(IReadOnlyList<int>? ordinals)
    {
        if (ordinals is null)
            return;
        if (ordinals.Count > 64)
            throw new McpMappingException("resultSetOrdinals accepts at most 64 values.");
        if (ordinals.Any(ordinal => ordinal < 0))
            throw new McpMappingException("resultSetOrdinals values must be zero or greater.");
        if (ordinals.Distinct().Count() != ordinals.Count)
            throw new McpMappingException("resultSetOrdinals values must be unique.");
    }

    private async Task<CallToolResult> RunAsync(string command, RequestContext<CallToolRequestParams>? context, Func<CancellationToken, Task<SqlHarnessOutcome>> run, CancellationToken ct, int? maxCellChars = null, McpResultBudget? resolvedBudget = null, SqlHarnessTargetEcho? target = null)
    {
        McpResultBudget budget;
        try
        {
            budget = resolvedBudget ?? McpResultBudget.Resolve(process.MaxResultBytes, null, maxCellChars, McpLimits.MaxCellCharactersLimit);
            budget.Validate();
        }
        catch (ArgumentOutOfRangeException exception)
        {
            return Fail(SqlHarnessExitCode.Safety, BudgetMessage(exception), command);
        }
        try
        {
            // Discovery and local tools are bounded by the process time
            // budget through this token.
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _hostShutdown);
            using var reason = McpCallRegistry.Track(linked, ct, _hostShutdown, McpCallMetadata.Read(context?.Params?.Meta));
            linked.CancelAfter(TimeSpan.FromSeconds(process.MaxOperationSeconds));
            var outcome = await run(linked.Token);
            // Same rule as RunDbAsync: a non-success outcome under a cancelled token is a cancellation.
            linked.Token.ThrowIfCancellationRequested();
            return await McpResultAdapter.AdaptAndCompleteAsync(WithTarget(outcome, target), command, budget, arguments: context?.Params?.Arguments);
        }
        catch (OperationCanceledException)
        {
            return McpCallOutcome.CancelledResult(command, budget, target);
        }
        catch (McpTargetException exception)
        {
            return Refuse(exception, command, budget);
        }
        catch (Exception exception) when (exception is McpMappingException
            or McpInputException
            or ParameterSetFileException)
        {
            // Contract rejections carry safe text; input-path rejections may echo the caller's own
            // credential-filtered, length-bounded path and the configured input roots.
            return Fail(SqlHarnessExitCode.Safety, exception.Message, command, budget, target);
        }
        catch (ArtifactReadException exception)
        {
            return Fail(exception.ExitCode, exception.Message, command, budget, target);
        }
        catch (Exception)
        {
            return InternalFailure(command, budget, target);
        }
    }

    /// <summary>
    /// Executes one database call with the resolved budgets. Concurrent calls
    /// each run here with their own linked deadline and cancellation.
    /// </summary>
    private async Task<CallToolResult> RunDbAsync(
        string command,
        RequestContext<CallToolRequestParams> context,
        string address,
        string[] knownArguments,
        int? maxResultBytes,
        int? maxCellChars,
        int? maxOperationSeconds,
        Func<McpScope, ISqlHarnessModule, CancellationToken, TimeSpan, Task<SqlHarnessOutcome>> run,
        CancellationToken ct,
        Func<AgentQuerySelection?>? querySelection = null)
    {
        McpResultBudget budget;
        TimeSpan callBudget;
        try
        {
            budget = McpResultBudget.Resolve(process.MaxResultBytes, maxResultBytes, maxCellChars, McpLimits.MaxCellCharactersLimit);
            callBudget = TimeSpan.FromSeconds(
                McpLimits.ResolveOperationSeconds(process.MaxOperationSeconds, maxOperationSeconds));
        }
        catch (ArgumentOutOfRangeException exception)
        {
            return Fail(SqlHarnessExitCode.Safety, BudgetMessage(exception), command);
        }

        if (!TryResolve(command, context, address, knownArguments, budget, out var call, out var refused))
            return refused;
        var target = call.Echo;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _hostShutdown);
            using var reason = McpCallRegistry.Track(linked, ct, _hostShutdown, McpCallMetadata.Read(context?.Params?.Meta));
            linked.CancelAfter(callBudget);
            var progress = new McpProgressReporter(_clock);
            await progress.ReportAsync(context, command, McpProgressReporter.Started, linked.Token);
            SqlHarnessOutcome outcome;
            try
            {
                outcome = await run(call, _moduleFactory(call), linked.Token, callBudget);
            }
            catch (Exception exception) when (exception is McpMappingException
                or McpInputException
                or ParameterSetFileException)
            {
                // Contract rejections carry safe text; input-path rejections may echo the caller's own
                // credential-filtered, length-bounded path and the configured input roots.
                return Fail(SqlHarnessExitCode.Safety, exception.Message, command, budget, target);
            }
            catch (ArtifactReadException exception)
            {
                return Fail(exception.ExitCode, exception.Message, command, budget, target);
            }

            // Core may translate provider cancellation into a failure outcome
            // after disposing its session. Keep the MCP contract stable by
            // checking the linked request budget before adapting that outcome.
            if (outcome.Report is not MutationBrokerResult)
                linked.Token.ThrowIfCancellationRequested();
            if (outcome.Report is not MutationBrokerResult && !linked.IsCancellationRequested)
                await progress.ReportAsync(context, command, McpProgressReporter.Finished, linked.Token);
            return await McpResultAdapter.AdaptAndCompleteAsync(WithTarget(outcome, target), command, budget, querySelection?.Invoke(), context?.Params?.Arguments);
        }
        catch (OperationCanceledException)
        {
            return McpCallOutcome.CancelledResult(command, budget, target);
        }
        catch (InputRequiredException) { throw; }
        catch (Exception)
        {
            return Fail(SqlHarnessExitCode.SqlExecution, null, command, budget, target);
        }
    }

    /// <summary>
    /// Rejects unknown arguments, then resolves the address. Every failure is a finished result, so a
    /// caller never runs with a target it did not name.
    /// </summary>
    private bool TryResolve(
        string command, RequestContext<CallToolRequestParams> context, string address, string[] knownArguments,
        McpResultBudget budget, [NotNullWhen(true)] out McpScope? scope, [NotNullWhen(false)] out CallToolResult? refused)
    {
        scope = null;
        refused = null;
        try
        {
            ThrowIfUnknown(context, knownArguments);
            scope = process.ResolveScope(address);
            return true;
        }
        catch (McpMappingException exception)
        {
            refused = Fail(SqlHarnessExitCode.Safety, exception.Message, command, budget);
        }
        catch (McpTargetException exception)
        {
            refused = Refuse(exception, command, budget);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            refused = InternalFailure(command, budget);
        }
        return false;
    }

    private static CallToolResult Refuse(McpTargetException exception, string command, McpResultBudget budget) =>
        McpResultAdapter.Adapt(
            new SqlHarnessOutcome(SqlHarnessExitCode.Safety, null, exception.Message, Error: exception.Error) { Target = exception.Target },
            command, budget);

    /// <summary>Results built here or by the broker carry no target of their own.</summary>
    private static SqlHarnessOutcome WithTarget(SqlHarnessOutcome outcome, SqlHarnessTargetEcho? target) =>
        outcome.Target is null && target is not null ? outcome with { Target = target } : outcome;

    private static string BudgetMessage(ArgumentOutOfRangeException exception) =>
        exception.ParamName == "callMaximumCellCharacters" ? exception.Message : "The requested budget is invalid.";

    private CallToolResult Fail(
        SqlHarnessExitCode exitCode, string? message, string command, McpResultBudget? budget = null, SqlHarnessTargetEcho? target = null) =>
        McpResultAdapter.Adapt(
            new SqlHarnessOutcome(
                exitCode,
                null,
                string.IsNullOrWhiteSpace(message) ? "The tool failed without a safe error." : message)
            { Target = target },
            command,
            budget ?? new McpResultBudget(process.MaxResultBytes));

    private static CallToolResult InternalFailure(string command, McpResultBudget budget, SqlHarnessTargetEcho? target = null) =>
        McpResultAdapter.Adapt(
            new SqlHarnessOutcome(
                SqlHarnessExitCode.Safety,
                null,
                McpAgentError.InternalMessage,
                Error: McpAgentError.InternalOutcomeError())
            { Target = target },
            command,
            budget);

    private static async Task ReportApprovalProgressAsync(
        RequestContext<CallToolRequestParams>? context,
        McpProgressReporter progress,
        CancellationToken ct)
    {
        if (context?.Params?.ProgressToken is null)
            return;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                await progress.ReportAsync(context, "sqlharness_mutation", "awaiting_approval", ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private static SqlHarnessExitCode MutationExitCode(string status) => status switch
    {
        MutationStatus.Success => SqlHarnessExitCode.Success,
        MutationStatus.DatabaseMismatch => SqlHarnessExitCode.TargetMismatch,
        MutationStatus.Failed or MutationStatus.OutcomeUnknown => SqlHarnessExitCode.SqlExecution,
        _ => SqlHarnessExitCode.Safety,
    };

    private static bool IsMutationStatus(string status) => status is
        MutationStatus.Success or MutationStatus.Disabled or MutationStatus.Unavailable or MutationStatus.Timeout or
        MutationStatus.Denied or MutationStatus.Busy or MutationStatus.NotAMutation or MutationStatus.DatabaseMismatch or
        MutationStatus.PrincipalProtected or MutationStatus.Failed or MutationStatus.OutcomeUnknown or "cancelled";
}

internal sealed class UnavailableMutationBrokerClient : IMutationBrokerClient
{
    internal static readonly UnavailableMutationBrokerClient Instance = new();
    private UnavailableMutationBrokerClient() { }

    public Task<MutationBrokerResult> SubmitAsync(MutationRequest request, IProgress<string>? progress, CancellationToken ct) =>
        Task.FromResult(new MutationBrokerResult(MutationStatus.Unavailable, null, null));
}

/// <summary>
/// Explicit tool catalog: exactly the 9 MCP tools, registered one by one
/// by name. No assembly scanning (WithToolsFromAssembly) is used anywhere on
/// this path, so adding a public method can never silently widen the surface.
/// Annotations are conservative local-effect hints only: benchmark and
/// snapshot capture write data and journal accounting may write to disk, so they
/// never claim readOnly; hints never replace policy enforcement.
/// </summary>
public static class McpToolCatalog
{
    internal const string ReadOnlyTimeoutDescription =
        "SQL command timeout in seconds, bounded by the call budget; omit for the configured default.";

    internal const string TargetDescription = "Target address exactly as sqlharness_capabilities lists it, with every {variable} filled in.";

    public const string CapabilitiesDescription =
        "Call first. Lists exposed targets (address or template with vars, environment, protection, platform, can, limits, mutationMode), process limits, compareContext, inputRoots and mutation policy. Pass target or platform for engineGuidance (admitted statements, setup, tableIo, mutation, rollback) and parameterTypes. Targets and settings are read per call; refresh after target_policy_denied, unknown_target or a reconnect. Timeouts in seconds; an omitted SQL timeout uses defaultExecutionTimeoutSeconds lowered to the target limit. Error message and hint keep up to max(maxCellChars, 2048) characters.";
    public const string CellCharactersDescription = "0..4096; default 2048.";
    public const string IncludeDiagnosticsDescription = "Add inputRootCount and local directory existence flags.";
    public const string InputRootCursorDescription = "Offset into inputRoots; follow inputRootsNextCursor until it is null.";
    public const string OperationLabelDescription = "Optional plain-text label, max 120 Unicode code points.";
    public const string OperationKeepDescription = "Mark useful; operation and marker may expire under journal retention.";
    private const string OperationAnnotationToolDescription = " Optional label and keep flag are stored with the local journal entry.";
    public const string SetupDescription = "Once per measured session; setup locals do not carry into measured SQL. Rules: engineGuidance.setup.";
    public const string ParametersDescription = "Scalars: culture-invariant text or JSON null. SQL Server also accepts kind tvp (rows or rowsFrom) and list (values or valuesFrom); source SQL must be read-only.";
    internal const string ScalarParametersDescription = "Scalar values: culture-invariant text or JSON null.";
    public const string ParameterSetFilesDescription = "1..32 .sqljson files under input roots (16 MiB/file; 32 MiB total raw bytes per call); scalar/typed entries; exclusive with parameterSets/matrix; fixed names must not overlap.";
    public const string ParameterSetsDescription = "1..32 named sets with matching parameter shapes; exclusive with parameterSetFiles/matrix; fixed names must not overlap.";
    public const string MatrixDescription = "1..32 distinct values for one parameter; exclusive with parameterSets/parameterSetFiles; fixed names must not overlap.";
    internal const string RollbackFlagDescription = "Opt into approved DML with rollback for every execution, including warmups. Requires expectDatabase; SQL Server only. Rules: engineGuidance.rollback. Compare reports cost without result comparison.";
    internal const string RollbackDatabaseDescription = "Exact resolved database name, required with rollbackDml.";
    public const string MutationDescription = "Persistent change (DML/DDL/GRANT/EXEC) on the target. Rules: engineGuidance.mutation. Dashboard policy decides. When approval is required, form-capable MCP clients ask the operator; the dashboard handles clients without form support and forms declined without a decision. The broker accepts only the assigned channel's decision. Any status other than success: stop and report; do not retry.";
    public const string MeasureDescription = "Measure repeats. Optimization: subject+textual scope, independent of compare.requireContext. Ordered sets: isolated sessions/setup; failure stops, completed sets retained. Stability: per-set, not cross-set equivalence. TVP/list: no valueHash; low-entropy excluded from unkeyed hashes. statementEvidence: per-case collected counters, not total cost. cardinalityMismatches: largest observed operator row-estimation errors, with plan locations. Optional saved diagnostics; no diagnostic read is required for every optimization: artifactId via sqlharness_artifact sections metrics/statements holds memory, compile, IO. Exact repetitions/row limits: section=statements.";
    public const string CompareDescription = "Compare baseline/candidate measures+rows. subject/scope follow frozen compare.requireContext (capabilities). Session/setup per set; failure stops, completed cells retained. Verdict/reasons, not exitCode: pass=no policy elapsed regression, not improvement. Equivalence follows selected order/duplicates/nullability, not domain equivalence. Dry-run validates only; execution not run; reports setup/baseline/candidate classifications. statementEvidence: counters per variant/set/cell, not total cost. cardinalityMismatches: largest observed operator row-estimation errors, with plan locations. Optional saved diagnostics; no diagnostic read is required for every optimization: artifactId via sqlharness_artifact sections metrics/statements holds memory, compile, IO. Exact repetitions/row limits: section=statements.";
    public const string ArtifactSectionDescription = "metrics: grant/compile by planDocumentOrdinal/planQueryOrdinal; STATISTICS IO ScanCount. statements: planDiagnostics, object logicalReads/lobLogicalReads, separate Showplan ActualScans. Missing=unavailable/partial, not zero; exact identities. Operators capped; planShapeStable is shape only; null=insufficient evidence. statement-summary: variant/set/cell/ordinal/hash CPU/elapsed; no operators/repetition; missing values unavailable/null.";
    public const string ArtifactCursorDescription = "Zero-based cursor; continuation by section.";
    public const string ArtifactVariantDescription = "Plan selector: measure/set=query; compare=baseline|candidate.";
    public const string ArtifactStatementDescription = "plan: statement ordinal (zero-based).";
    public const string ArtifactParameterSetDescription = "plan measure parameter-set name.";
    public const string ArtifactRepetitionDescription = "plan repetition; default last measured; missing plan stays missing.";
    public const string ArtifactPageSizeDescription = "Max 512; defaults matrix-cells/operators 32, statements/statement-summary/plan 128; byte budget may return fewer.";
    public const string ArtifactDescription = "Saved artifact offline; maxResultBytes defaults to 65536, capped by process limit. Follow nextCall when present or pass continuation as cursor. Plan clipping gives omittedChildCount/omittedSubtreeCount; statements pages give exact source identities.";
    public const string WatchDescription = "Poll a bounded query until its stop condition or duration limit. The same static check of visible effects as sqlharness_query applies. Poll output has no continuation; inspect emitted polls, source omissions, and projection omissions in this response.";
    public const string ResultSetOrdinalsDescription = "Zero-based unique non-negative source ordinals; max 64; checked after execution.";
    public const string QueryDescription = "Run a bounded query. A static check admits only text without visible persistent effects (engineGuidance.query); the database role, prepared outside SQLHarness, limits hidden effects. Duration per execution, not benchmark evidence. Estimated rows are optimizer estimates; actualRows observed; executions count operators. Dry-run: validation: passed; execution: not-run. Output help distinguishes row limits from preview limits. resultSetOrdinals: null preserves output, [] selects none; source order. Success adds sourceResultSetCount, selectedResultSetOrdinals and queryHash (uppercase SHA-256 of exact resolved SQL UTF-8).";
    public const string PlanDescription = "Distill a plan document offline. includeText (default true) returns bounded statement text and predicates; false returns metadata only. Clipped nodes report omittedChildCount and omittedSubtreeCount.";
    public const string RepetitionDescription = "Measured repetition for section=plan; default is the identified last measured run. A run without a saved plan reports missing evidence, never an earlier plan.";
    private const string AnnotationToolName = "sqlharness_annotate";
    private const string AnnotationToolDescription = "Set an optional plain-text label and keep flag on 1..20 eligible journaled operations by operationRef. responseDetail defaults to receipt (operationRef, status, tool, keep; no label); 'full' includes resulting labels. maxResultBytes is process-capped. Unknown, expired, foreign, or out-of-scope references share one per-item result. Oversized full responses roll back the batch; use receipt at the operator ceiling. Journaled call; no operationRef.";

    public static readonly IReadOnlyList<string> ToolNames =
    [
        "sqlharness_capabilities",
        "sqlharness_query",
        "sqlharness_mutation",
        "sqlharness_measure",
        "sqlharness_compare",
        "sqlharness_watch",
        "sqlharness_snapshot",
        "sqlharness_plan",
        "sqlharness_artifact",
    ];

    internal static readonly string[] OperationAnnotationArguments = ["label", "keep"];

    public static IReadOnlyList<McpServerTool> CreateTools(
        McpProcessContext process,
        IMcpClock? clock = null,
        CancellationToken hostShutdown = default,
        Func<McpScope, ISqlHarnessModule>? moduleFactory = null,
        IMutationBrokerClient? mutationBroker = null,
        string? mutationSessionKey = null,
        McpMutationContinuations? continuations = null,
        TextWriter? diagnosticLog = null)
    {
        ArgumentNullException.ThrowIfNull(process);
        var handlers = new McpToolHandlers(process, clock, hostShutdown, moduleFactory, mutationBroker, mutationSessionKey, diagnosticLog)
        {
            Continuations = continuations ?? new(),
        };
        var factory = new ToolFactory(handlers, process.MaxQueryTimeoutSeconds, process.OperationAnnotations);
        var compare = process.CompareConfig.RequireContext ? nameof(McpToolHandlers.CompareAsync) : nameof(McpToolHandlers.CompareWithoutContextAsync);
        var tools = new List<McpServerTool>(McpLimits.MaxTools)
        {
            factory.Tool(ToolNames[0], nameof(McpToolHandlers.CapabilitiesAsync), CapabilitiesDescription, true, false, true, false),
            factory.Tool(ToolNames[1], nameof(McpToolHandlers.QueryAsync), QueryDescription, true, false, null, true, true),
            factory.Tool(ToolNames[2], nameof(McpToolHandlers.MutationAsync), MutationDescription, null, false, null, true),
            factory.Tool(ToolNames[3], nameof(McpToolHandlers.MeasureAsync), MeasureDescription, null, false, null, true, true),
            factory.Tool(ToolNames[4], compare, CompareDescription, null, false, null, true, true),
            factory.Tool(ToolNames[5], nameof(McpToolHandlers.WatchAsync), WatchDescription, true, false, null, true, true),
            factory.Tool(ToolNames[6], nameof(McpToolHandlers.SnapshotAsync), "Capture a named result (never overwrites) or diff live results against it.", null, false, null, true, true),
            factory.Tool(ToolNames[7], nameof(McpToolHandlers.PlanAsync), PlanDescription, true, false, true, false),
            factory.Tool(ToolNames[8], nameof(McpToolHandlers.ArtifactAsync), ArtifactDescription, true, false, true, false),
        };
        if (process.OperationAnnotations)
            tools.Add(factory.Tool(AnnotationToolName, nameof(McpToolHandlers.AnnotateAsync), AnnotationToolDescription, false, false, true, false));
        return tools;
    }

    public static void Wire(
        ModelContextProtocol.Server.McpServerOptions options,
        McpProcessContext process,
        IMcpClock? clock = null,
        CancellationToken hostShutdown = default,
        Func<McpScope, ISqlHarnessModule>? moduleFactory = null,
        IMutationBrokerClient? mutationBroker = null,
        string? mutationSessionKey = null,
        McpMutationContinuations? continuations = null,
        TextWriter? diagnosticLog = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        var collection = new McpServerPrimitiveCollection<McpServerTool>();
        foreach (var tool in CreateTools(process, clock, hostShutdown, moduleFactory, mutationBroker, mutationSessionKey, continuations, diagnosticLog)) collection.Add(tool);
        options.ToolCollection = collection;
    }

    /// <summary>Builds the tools and the few schema details the SDK cannot infer from a method signature.</summary>
    private sealed class ToolFactory
    {
        private readonly McpToolHandlers _handlers;
        private readonly AIJsonSchemaCreateOptions _schemaOptions;
        private readonly bool _operationAnnotationsEnabled;

        public ToolFactory(McpToolHandlers handlers, int maxQueryTimeoutSeconds, bool operationAnnotationsEnabled)
        {
            _handlers = handlers;
            _operationAnnotationsEnabled = operationAnnotationsEnabled;
            _schemaOptions = AIJsonSchemaCreateOptions.Default with
            {
                TransformSchemaNode = (context, schema) =>
                {
                    if (context.TypeInfo.Type == typeof(int[]) &&
                        schema is JsonObject objectSchema &&
                        objectSchema["description"]?.GetValue<string>() == ResultSetOrdinalsDescription &&
                        objectSchema["items"] is JsonObject itemSchema)
                    {
                        objectSchema.Remove("minimum");
                        itemSchema["minimum"] = 0;
                    }

                    if (schema is JsonObject timeoutSchema &&
                        timeoutSchema["description"]?.GetValue<string>() == ReadOnlyTimeoutDescription)
                    {
                        timeoutSchema["minimum"] = OperationLimits.QueryTimeoutSecondsMin;
                        timeoutSchema["maximum"] = maxQueryTimeoutSeconds;
                    }

                    return schema;
                },
                IncludeParameter = parameter =>
                    _operationAnnotationsEnabled || !OperationAnnotationArguments.Contains(parameter.Name, StringComparer.Ordinal),
            };
        }

        public McpServerTool Tool(string name, string method, string description, bool? readOnly, bool? destructive, bool? idempotent, bool? openWorld, bool annotationCapable = false) =>
            new McpNestedArgumentTool(McpServerTool.Create(
                typeof(McpToolHandlers).GetMethod(method) ?? throw new InvalidOperationException($"Unknown MCP tool method '{method}'."),
                _handlers,
                new McpServerToolCreateOptions
                {
                    Name = name,
                    Description = annotationCapable && _operationAnnotationsEnabled ? description + OperationAnnotationToolDescription : description,
                    ReadOnly = readOnly,
                    Destructive = destructive,
                    Idempotent = idempotent,
                    OpenWorld = openWorld,
                    SchemaCreateOptions = _schemaOptions,
                }));
    }
}